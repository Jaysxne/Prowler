// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;

using Prowl.PaperUI;
using Prowl.Editor.Projects.Scripting;
using Prowl.Runtime;
using Prowl.Runtime.Luau;
using Prowl.Vector;

namespace Prowl.Editor.Luau;

/// <summary>
/// Everything scripts can use, written as a Luau definition file for its type checker: the engine's types, its packages' and
/// the project's own, with the members, overloads and conversions a script's calls go through.
/// </summary>
internal sealed class LuauDefinitions
{
    /// <summary>The type of <c>self</c> in a script, which it adds its own fields to.</summary>
    public const string SelfType = "LuauSelf";

    private const string ObjectType = "LuauObject";
    private const string ClassSuffix = "__class";

    // Names in the definitions that aren't for the engine's types, or can't be. Luau's own globals win over a type's name.
    private static readonly HashSet<string> s_reserved = new(StringComparer.Ordinal)
    {
        SelfType, ObjectType, "LuauClass", "LuauEvent", "any", "unknown", "never", "nil", "boolean", "number", "string", "thread", "buffer", "vector", "userdata",
        "table", "math", "bit32", "utf8", "coroutine", "task", "print", "warn", "error", "assert", "type", "typeof", "select", "pairs", "ipairs", "next",
        "pcall", "xpcall", "require", "import", "getscript", "isvalid", "setmetatable", "getmetatable", "rawget", "rawset", "rawequal", "rawlen",
        "tostring", "tonumber", "unpack", "newproxy", "gcinfo", "os", "debug", "integer", "class",
    };

    private static readonly HashSet<string> s_keywords = new(StringComparer.Ordinal)
    {
        "and", "break", "do", "else", "elseif", "end", "false", "for", "function", "if", "in", "local", "nil", "not", "or", "repeat", "return", "then",
        "true", "until", "while", "read", "write",
    };

    private static readonly (string Method, string Name)[] s_operators =
    [
        ("op_Addition", "__add"), ("op_Subtraction", "__sub"), ("op_Multiply", "__mul"), ("op_Division", "__div"), ("op_Modulus", "__mod"),
        ("op_UnaryNegation", "__unm"), ("op_LessThan", "__lt"), ("op_LessThanOrEqual", "__le"),
    ];

    private readonly Dictionary<Type, string> _names = [];
    private readonly HashSet<string> _taken = new(s_reserved, StringComparer.Ordinal);
    private readonly Dictionary<string, (string? Parent, List<string> Members)> _declared = new(StringComparer.Ordinal);
    private readonly Queue<Type> _pending = new();
    private readonly Dictionary<Type, List<Type>> _conversions = [];
    private readonly List<(Type Operand, string Name, LuauOverload Overload)> _operators = [];
    private readonly Dictionary<Assembly, bool> _isDescribed = [];
    private readonly NullabilityInfoContext _nullability = new();
    private readonly StringBuilder _aliases = new(), _types = new(), _globals = new(), _shown = new();
    private readonly bool _isPortable;
    private int _aliasCount;
    private bool _isShort; // Whether the functions being written leave conversions out

    /// <summary>The definition file.</summary>
    public string Text { get; }

    /// <summary>The functions Prowl calls on a script, each with the type of what it is given, as lines of <c>name:type</c>.</summary>
    public string Callbacks { get; }

    /// <summary>What to call the types whose names in the file aren't what a person would, as lines of <c>name:shown</c>.</summary>
    public string ShownNames { get; }

    /// <summary>The names of what every script has on <c>self</c> without adding it.</summary>
    public static IEnumerable<string> SelfMembers => typeof(LuauScript).GetMembers(BindingFlags.Public | BindingFlags.Instance)
        .Where(member => member is not (MethodBase { IsSpecialName: true } or ConstructorInfo or Type)).Select(member => member.Name).Append("Component").Distinct();

    /// <summary>The names scripts can use for a type of value, leaving out types that only have functions.</summary>
    public IEnumerable<string> TypeNames
    {
        get
        {
            IReadOnlyDictionary<string, Type> types = LuauTypes.All();
            return _names.Where(pair => !IsStatic(pair.Key) && types.GetValueOrDefault(pair.Value) == pair.Key).Select(pair => pair.Value);
        }
    }

    /// <summary>Writes the definitions of every type scripts can name now. Takes a while, and can run on any thread.</summary>
    /// <param name="isPortable">
    /// Whether they are for a language server other than Prowl's own, which has to take them as they are. Checking all there is
    /// to say takes one too long, so lists share a type, a parameter is only what it is called, and the libraries under the
    /// engine are left out.
    /// </param>
    public LuauDefinitions(bool isPortable = false)
    {
        _isPortable = isPortable;
        IReadOnlyDictionary<string, Type> index = LuauTypes.All();

        // Types keep the short name scripts know them by. One that lost its to another is only met through members.
        foreach ((string name, Type type) in index)
            if (name == type.Name && !type.IsNested && IsScriptType(type) && _taken.Add(name)) _names[type] = name;
        var globals = new List<KeyValuePair<string, Type>>(index.Where(pair => pair.Key == pair.Value.Name && !pair.Value.IsNested && !s_reserved.Contains(pair.Key)));
        foreach (Type type in _names.Keys)
        {
            _pending.Enqueue(type);
            FindConversions(type);
            FindOperators(type);
        }

        foreach ((string name, Type type) in globals)
            if (IsIdentifier(name) && (!_isPortable || IsScriptType(type))) _globals.Append(CultureInfo.InvariantCulture, $"declare {name}: {ClassOf(type)}\n");
        string script = Read(typeof(LuauScript)), connection = Read(typeof(LuauConnection));
        Callbacks = string.Concat(Enum.GetNames<LuauCallback>().Select(name => $"{name}:{CallbackArgument(name)}\n"));

        while (_pending.TryDequeue(out Type? type)) WriteType(type);

        foreach (string name in _declared.Keys.ToArray()) Append(name);

        Text = $$"""
            export type LuauClass<T> = { read __instance: T }
            export type LuauEvent<F> = { read Connect: (any, F) -> {{connection}} }
            export type LuauList<T> = { [number]: T, read Count: number, read Length: number, Add: (any, T) -> (), Insert: (any, number, T) -> (), Remove: (any, T) -> boolean, RemoveAt: (any, number) -> (), Contains: (any, T) -> boolean, IndexOf: (any, T) -> number, Clear: (any) -> () }
            {{_aliases}}
            declare extern type {{ObjectType}} with
            ToString: (any) -> string
            Equals: (any, any) -> boolean
            GetHashCode: (any) -> number
            GetType: (any) -> any
            end
            {{_types}}
            declare extern type {{SelfType}} extends {{script}} with
            Component: {{script}}
            end
            {{_globals}}
            declare function warn(...: any): ()
            declare function isvalid(object: any): boolean
            declare function getscript(target: any, name: string?): any
            declare function import(name: string): any
            declare _G: any
            declare task: {
                wait: (seconds: number?) -> number,
                spawn: (work: thread | ((...any) -> ...any), ...any) -> thread,
                defer: (work: thread | ((...any) -> ...any), ...any) -> thread,
                delay: (seconds: number, work: thread | ((...any) -> ...any), ...any) -> thread,
                cancel: (thread: thread) -> (),
            }
            """.ReplaceLineEndings("\n");
        ShownNames = _shown.ToString();
    }

    /// <summary>The Luau type of one of a script's properties, or null when it isn't known.</summary>
    public string? PropertyType(LuauProperty property)
    {
        string? type = property.TypeName switch
        {
            "number" or "string" or "boolean" => property.TypeName,
            _ => property.ItemType is not { } item ? null
                : item == typeof(double) ? "number"
                : _names.GetValueOrDefault(item),
        };
        return type != null && property.IsList ? $"{{{type}}}" : type;
    }

    // Nil for a callback that is given nothing.
    private string CallbackArgument(string name) => name switch
    {
        nameof(LuauCallback.Update) or nameof(LuauCallback.LateUpdate) or nameof(LuauCallback.FixedUpdate) => "number",
        _ => typeof(LuauScript).GetMethod(name) is { } method
            && method.GetParameters() is [{ } parameter] ? Read(parameter.ParameterType) : "",
    };

    #region Naming types

    // The name of an extern type for a .NET one, to be written later if it hasn't been.
    private string NameOf(Type type)
    {
        if (_names.TryGetValue(type, out string? name)) return name;
        string shown = Show(type), plain = string.Concat(shown.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_'));
        if (plain.Length == 0 || !char.IsAsciiLetter(plain[0])) plain = "Type" + plain;
        name = plain;
        for (int i = 2; !_taken.Add(name); i++) name = plain + i.ToString(CultureInfo.InvariantCulture);
        _names[type] = name;
        if (name != shown) _shown.Append(CultureInfo.InvariantCulture, $"{name}:{shown}\n");
        _pending.Enqueue(type);
        return name;
    }

    private static string Show(Type type)
    {
        if (type.IsArray) return Show(type.GetElementType()!) + "[]";
        string name = type.Name.Split('`')[0];
        for (Type? outer = type.DeclaringType; outer != null; outer = outer.DeclaringType) name = $"{outer.Name.Split('`')[0]}.{name}";
        return type.IsGenericType ? $"{name}<{string.Join(", ", type.GetGenericArguments().Select(Show))}>" : name;
    }

    // What a type is as a value, to call its functions or pass it on.
    private string ClassOf(Type type) => !IsScriptType(type) ? "any" : _isPortable ? PortableClassOf(type) : IsStatic(type) ? NameOf(type) + ClassSuffix : $"{NameOf(type)}{ClassSuffix} & LuauClass<{NameOf(type)}>";

    // Written where it is used. A name for each is what takes a language server longest.
    private string PortableClassOf(Type type)
    {
        if (typeof(Delegate).IsAssignableFrom(type) || type.IsGenericType) return "any";
        string members = $"{{ {string.Join(", ", ClassMembers(type, NameOf(type)))} }}";
        if (IsStatic(type)) return members;
        bool isCallable = !type.IsEnum && !type.IsAbstract && !typeof(Component).IsAssignableFrom(type);
        return $"{members} & LuauClass<{NameOf(type)}>{(isCallable ? $" & ((...any) -> {NameOf(type)})" : "")}";
    }

    private static bool IsStatic(Type type) => type.IsAbstract && type.IsSealed;

    private static bool IsNumber(Type type) => !type.IsEnum && Type.GetTypeCode(type) is >= TypeCode.SByte and <= TypeCode.Decimal;

    // Whether a type's members are worth writing out: scripts can use any object they are handed, but .NET's own are rare.
    private bool IsWritten(Type type)
        => type.IsVisible && !type.ContainsGenericParameters && Depth(type) <= 3 && (_isPortable ? !type.IsGenericType && IsScriptType(type) : IsScriptType(type) || IsCollection(type));

    private bool IsScriptType(Type type) => !type.IsArray && type.IsVisible && (_isDescribed.TryGetValue(type.Assembly, out bool described) ? described : _isDescribed[type.Assembly] = IsDescribed(type.Assembly));

    // The engine, its packages and the project's own code. The libraries under them have thousands of types that scripts can
    // use but hardly do, and the editor's are for its own code, so nothing said about those is a mistake.
    private static bool IsDescribed(Assembly assembly)
    {
        if (assembly == typeof(GameObject).Assembly || assembly == typeof(Float3).Assembly || assembly == typeof(Paper).Assembly) return true;
        string editor = typeof(Core.EditorApplication).Assembly.GetName().Name!;
        return assembly.GetName().Name != editor && (LuauTypes.UsesEngine(assembly) || ScriptAssemblyManager.IsScriptAssembly(assembly))
            && !Array.Exists(assembly.GetReferencedAssemblies(), reference => reference.Name == editor);
    }

    private static bool IsCollection(Type type)
        => type.IsArray ? type.GetArrayRank() == 1 && IsPlain(type.GetElementType()!) : ItemOf(type) != null && type.GetGenericArguments().All(IsPlain);

    private static bool IsPlain(Type type) => LuauOverload.IsUsable(type) && type.IsVisible;

    private static int Depth(Type type)
        => 1 + (type.IsArray ? Depth(type.GetElementType()!) : type.IsGenericType ? type.GetGenericArguments().Max(Depth) : 0);

    /// <summary>What looping over a type gives, or null if it is no sequence.</summary>
    private static Type? ItemOf(Type type)
    {
        if (type == typeof(string)) return null;
        if (type.IsArray) return type.GetElementType();
        return Interface(type, typeof(IEnumerable<>))?.GetGenericArguments()[0];
    }

    private static Type? Interface(Type type, Type definition)
        => type.IsGenericType && type.GetGenericTypeDefinition() == definition ? type
            : Array.Find(type.GetInterfaces(), found => found.IsGenericType && found.GetGenericTypeDefinition() == definition);

    #endregion

    #region Types of values

    /// <summary>The type a script gets when it reads a value of a .NET type.</summary>
    private string Read(Type type)
    {
        if (type.IsByRef) type = type.GetElementType()!;
        if (Nullable.GetUnderlyingType(type) is { } underlying) return Optional(Read(underlying));
        if (type.IsGenericParameter) return "T";
        if (type.IsEnum) return IsWritten(type) ? NameOf(type) : "any";
        if (type == typeof(bool)) return "boolean";
        if (type == typeof(string) || type == typeof(char)) return "string";
        if (IsNumber(type)) return "number";
        if (typeof(MulticastDelegate).IsAssignableFrom(type) && type != typeof(MulticastDelegate)) return Function(type, called: true);
        if (type.ContainsGenericParameters) return ItemOf(type) is { IsGenericParameter: true } ? "{ [number]: T }" : "any";
        if (type == typeof(LuauFunction)) return "((...any) -> ...any)";
        if (_isPortable && Depth(type) <= 3 && IsCollection(type) && Interface(type, typeof(IDictionary<,>)) == null) return $"LuauList<{Read(ItemOf(type)!)}>";
        return type != typeof(object) && type != typeof(LuauTable) && IsWritten(type) ? NameOf(type) : "any";
    }

    /// <summary>The type of everything a script can give for a value of a .NET type.</summary>
    private string Write(Type type)
    {
        if (type.IsByRef) type = type.GetElementType()!;
        if (Nullable.GetUnderlyingType(type) is { } underlying) return Optional(Write(underlying));
        if (type == typeof(Type)) return "(LuauClass<any> | string)";
        if (type.IsEnum) return IsWritten(type) ? $"({NameOf(type)} | string | number)" : "any";
        if (typeof(MulticastDelegate).IsAssignableFrom(type) && type != typeof(MulticastDelegate)) return Function(type, called: false);
        if (type.IsGenericParameter) return "T";

        // What can stand for an interface isn't known here.
        if (type.IsInterface) return "any";

        List<string> options = [Read(type)];
        if (options[0] == "any" || (_isPortable && ItemOf(type) != null && type != typeof(string))) return "any";
        if (type.ContainsGenericParameters) return options[0];
        if (type.IsArray || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))) options.Add($"{{ {Write(ItemOf(type)!)} }}");
        if (!_isShort && _conversions.TryGetValue(type, out List<Type>? sources)) options.AddRange(sources.Where(source => !_isPortable || source == typeof(string) || source == typeof(bool) || IsNumber(source)).Select(Read).Where(source => source != "any"));
        return options.Contains("any") ? "any" : options.Count == 1 ? options[0] : $"({string.Join(" | ", options.Distinct())})";
    }

    private static string Optional(string type) => type == "any" || type.EndsWith('?') ? type : type + "?";

    private string Function(Type type, bool called)
    {
        MethodInfo invoke = type.GetMethod("Invoke")!;
        ParameterInfo[] parameters = invoke.GetParameters();
        if (!Array.TrueForAll(parameters, p => LuauOverload.IsUsable(p.ParameterType)) || !LuauOverload.IsUsable(invoke.ReturnType)) return "any";

        // One a script calls takes what a method would. One it gives is called with what the engine has, and what it returns
        // when nothing is wanted of it is ignored.
        string takes = string.Join(", ", parameters.Select(p => called ? Write(p.ParameterType) : Read(p.ParameterType)));
        string returns = invoke.ReturnType == typeof(void) ? called ? "()" : "...any" : called ? Read(invoke.ReturnType) : Write(invoke.ReturnType);
        return $"(({takes}) -> {returns})";
    }

    private bool MayBeNull(NullabilityInfo info, bool reading) => (reading ? info.ReadState : info.WriteState) == NullabilityState.Nullable;

    #endregion

    #region Conversions and operators

    // A value is also taken where its type converts to the one wanted, by an operator of either.
    private void FindConversions(Type type)
    {
        foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            if (method.Name != "op_Implicit" || method.GetParameters() is not [{ ParameterType: { } from }]) continue;
            Type to = method.ReturnType;
            // What a script's number, text or vector is held as is the only kind of it that converts.
            if (from.IsByRefLike || to.IsByRefLike || (IsNumber(from) && from != typeof(float)) || IsNumber(to)) continue;
            if (!_conversions.TryGetValue(to, out List<Type>? sources)) _conversions[to] = sources = [];
            if (!sources.Contains(from)) sources.Add(from);
        }
    }

    // Each operator is listed on both of the types it takes, as Luau looks at the left one first and .NET has it on either.
    private void FindOperators(Type type)
    {
        foreach ((string method, string name) in s_operators)
        {
            if (LuauBinding.Of(type).Static(method) is not { Kind: MemberKind.Method } member) continue;
            foreach (LuauOverload overload in member.Overloads)
                foreach (Type operand in overload.Parameters.Append(type).Distinct())
                {
                    if (!IsScriptType(operand)) continue;
                    _operators.Add((operand, name, overload));
                }
        }
    }

    #endregion

    #region Writing types

    private void WriteType(Type type)
    {
        string name = NameOf(type);
        if (!IsStatic(type))
        {
            Type? parent = type.BaseType;
            while (_isPortable && parent is { IsGenericType: true }) parent = parent.BaseType;
            if (parent != null && (parent == typeof(object) || parent == typeof(ValueType) || parent == typeof(Enum) || !IsWritten(parent))) parent = null;
            var members = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (!type.IsEnum)
                foreach (Type owner in type.IsInterface ? [type, .. type.GetInterfaces()] : (Type[])[type])
                    foreach (MemberInfo member in owner.GetMembers(BindingFlags.Public | BindingFlags.Instance))
                        if (IsNew(member, type, parent) && seen.Add(member.Name) && LuauBinding.Of(type).Instance(member.Name) is { } found) WriteMember(members, found, member, type);
            WriteOperators(members, type);
            WriteItems(members, type, parent);
            Declare(name, parent == null ? ObjectType : NameOf(parent), members);
        }

        if (!_isPortable && !type.IsArray && IsScriptType(type) && !type.IsGenericType) WriteClass(type, name);
    }

    // Luau wants a type before the ones that extend it.
    private void Declare(string name, string? parent, List<string> members) => _declared[name] = (parent, members);

    private void Append(string name)
    {
        if (!_declared.Remove(name, out (string? Parent, List<string> Members) type)) return;
        (string? parent, List<string> members) = type;
        if (parent != null) Append(parent);
        _types.Append("declare extern type ").Append(name);
        if (parent != null) _types.Append(" extends ").Append(parent);
        _types.Append(" with\n");
        foreach (string member in members) _types.Append(member).Append('\n');
        _types.Append("end\n");
    }

    // Whether a member has to be written for a type, rather than come from the one it extends.
    private bool IsNew(MemberInfo member, Type type, Type? parent)
    {
        if (member is MethodBase { IsSpecialName: true } or ConstructorInfo or Type) return false;
        if (_isPortable && member.Name is ("Equals" or "GetHashCode" or "ToString")) return false;
        if (member.DeclaringType == typeof(object) || member.DeclaringType == typeof(ValueType)) return false;
        if (parent == null) return true;
        if (member.DeclaringType != type && !member.DeclaringType!.IsAssignableFrom(parent)) return true;
        return member.DeclaringType == type && !(member is MethodInfo method && method.GetBaseDefinition().DeclaringType is { } first && first != type && first.IsAssignableFrom(parent));
    }

    private void WriteClass(Type type, string name)
    {
        Declare(name + ClassSuffix, null, ClassMembers(type, name));
        _shown.Append(CultureInfo.InvariantCulture, $"{name}{ClassSuffix}:{Show(type)}\n");
    }

    private List<string> ClassMembers(Type type, string name)
    {
        var members = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (type.IsEnum)
        {
            foreach (string value in Enum.GetNames(type)) members.Add($"{Key(value)}: {name}");
        }
        else
        {
            foreach (MemberInfo member in type.GetMembers(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy))
                if (member is not MethodBase { IsSpecialName: true } && member.DeclaringType != typeof(object) && seen.Add(member.Name)
                    && LuauBinding.Of(type).Static(member.Name) is { } found)
                    WriteMember(members, found, member, type);
            foreach (Type nested in type.GetNestedTypes())
                if (!nested.IsGenericTypeDefinition && !nested.ContainsGenericParameters && seen.Add(nested.Name)) members.Add($"{Key(nested.Name)}: {ClassOf(nested)}");

            if (!type.IsAbstract && !typeof(Component).IsAssignableFrom(type))
            {
                List<string> constructors = Signatures(LuauBinding.Of(type).Constructors, null, name), calls = Signatures(LuauBinding.Of(type).Constructors, "any", name);
                if (type.IsValueType && !constructors.Contains($"(...any) -> {name}")) { constructors.Add($"() -> {name}"); calls.Add($"(any) -> {name}"); }
                if (constructors.Count > 0)
                {
                    members.Add($"new: {Overloaded(constructors)}");
                    if (!_isPortable) members.Add($"__call: {Overloaded(calls)}");
                }
            }
        }
        return members;
    }

    private void WriteMember(List<string> members, LuauMember member, MemberInfo info, Type type)
    {
        string key = Key(member.Name);
        switch (member.Kind)
        {
            case MemberKind.Method:
                bool generic = Array.Exists(member.Overloads, overload => overload.TypeArguments > 0);
                string signature = Overloaded(Signatures(member.Overloads, member.IsStatic ? null : "any", null));
                if (generic)
                {
                    // Type parameters can't be declared inside an extern type.
                    string alias = "LuauGeneric" + _aliasCount++.ToString(CultureInfo.InvariantCulture);
                    _aliases.Append(CultureInfo.InvariantCulture, $"{(_isPortable ? "" : "export ")}type {alias} = {signature}\n");
                    signature = alias;
                }
                members.Add($"{key}: {signature}");
                break;

            case MemberKind.Event:
                members.Add($"{key}: LuauEvent<{Function(member.Event!.EventHandlerType!, called: false)}>");
                break;

            case MemberKind.Value:
                NullabilityInfo nullability = info is PropertyInfo property ? _nullability.Create(property) : _nullability.Create((FieldInfo)info);
                string read = Read(member.ValueType), write = Write(member.ValueType);
                if (MayBeNull(nullability, reading: true)) read = Optional(read);
                if (MayBeNull(nullability, reading: false)) write = Optional(write);
                members.Add($"{key}: {read}");
                if (member.Set != null && !_isPortable) members.Add($"{Key("__set_" + member.Name)}: {(write == read ? "true" : write)}");
                break;
        }
    }

    private void WriteOperators(List<string> members, Type type)
    {
        foreach (IGrouping<string, LuauOverload> group in _operators.Where(found => found.Operand == type).GroupBy(found => found.Name, found => found.Overload))
            members.Add($"{group.Key}: {Overloaded(Signatures([.. group], null, null))}");
    }

    private void WriteItems(List<string> members, Type type, Type? parent)
    {
        LuauBinding binding = LuauBinding.Of(type);
        if (Interface(type, typeof(IDictionary<,>)) is { } dictionary && typeof(IDictionary).IsAssignableFrom(type))
        {
            Type[] pair = dictionary.GetGenericArguments();
            members.Add($"[{Write(pair[0])}]: {Read(pair[1])}");
            WriteLoop(members, Read(pair[0]), Read(pair[1]));
            return;
        }

        if (ItemOf(type) is { } item && (parent == null || ItemOf(parent) == null))
        {
            if (typeof(IList).IsAssignableFrom(type) || type.IsArray) members.Add($"[number]: {Read(item)}");
            else WriteIndexer(members, binding);
            WriteLoop(members, "number", Read(item));
            return;
        }
        WriteIndexer(members, binding);
    }

    private void WriteIndexer(List<string> members, LuauBinding binding)
    {
        // Only one can be declared, so of several any key does.
        PropertyInfo[] indexers = Array.FindAll(binding.Indexers, indexer => LuauOverload.IsUsable(indexer.PropertyType) && LuauOverload.IsUsable(indexer.GetIndexParameters()[0].ParameterType));
        if (indexers.Length == 1) members.Add($"[{Write(indexers[0].GetIndexParameters()[0].ParameterType)}]: {Read(indexers[0].PropertyType)}");
        else if (indexers.Length > 1) members.Add("[any]: any");
    }

    private static void WriteLoop(List<string> members, string key, string value)
    {
        members.Add("__len: (any) -> number");
        members.Add($"__iter: (any) -> ((any, {Optional(key)}) -> ({key}, {value}), any)");
    }

    #endregion

    #region Functions

    private static string Overloaded(List<string> signatures)
        => signatures.Count == 1 ? signatures[0] : string.Join(" & ", signatures.Distinct().Select(signature => $"({signature})"));

    // Each overload as a function type. One with a params array takes the array or its items, and one with a type argument
    // takes the type's name as well.
    private List<string> Signatures(LuauOverload[] overloads, string? self, string? returns)
    {
        var result = new List<string>();

        // Luau weighs every overload against every other, which takes it too long for a function with dozens that each take
        // several types. Those list the types themselves, and let anything else through.
        const int Many = 8;
        bool generic = Array.Exists(overloads, overload => overload.TypeArguments > 0);

        // A language server refuses the whole file over one of those, and can't choose between a list and what lets anything
        // through. What they return is worth more than what they take.
        const int ManyPortable = 6;
        if (_isPortable && !generic && overloads.Length > ManyPortable)
        {
            string[] given = [.. overloads.Select(Returned).Distinct()];
            return [$"(...any) -> {returns ?? (given is [{ } same] ? same : "any")}"];
        }

        _isShort = overloads.Length > Many;
        foreach (LuauOverload overload in overloads)
        {
            // GetComponent(Type) and the like, which say less of what they return than GetComponent<T>() does.
            if (generic && overload.TypeArguments == 0 && overload.Parameters is [{ } first, ..] && first == typeof(Type)) continue;
            if (overload.TypeArguments > 0)
            {
                result.Add("<T>" + Signature(overload, self, returns, "LuauClass<T>", asArray: false));
                result.Add($"({(self == null ? "" : self + ", ")}string, ...any) -> any");
                continue;
            }
            if (overload.ParamsElement != null) result.Add(Signature(overload, self, returns, null, asArray: true));
            result.Add(Signature(overload, self, returns, null, asArray: false));
        }
        if (_isShort) result.Add("(...any) -> any");
        _isShort = false;
        return [.. result.Distinct()];
    }

    private string Returned(LuauOverload overload)
    {
        if (Enumerable.Range(0, overload.Infos.Length).Any(overload.IsReturned)) return "any";
        return overload.ReturnsValue ? Read(((MethodInfo)overload.Method).ReturnType) : "()";
    }

    private string Signature(LuauOverload overload, string? self, string? returns, string? typeArgument, bool asArray)
    {
        var takes = new List<string>();
        var gives = new List<string>();
        if (self != null) takes.Add(self);
        if (typeArgument != null) takes.Add("type: " + typeArgument);

        if (returns != null) gives.Add(returns);
        else if (overload.ReturnsValue)
        {
            var method = (MethodInfo)overload.Method;
            string read = Read(method.ReturnType);
            gives.Add(MayBeNull(_nullability.Create(method.ReturnParameter), reading: true) ? Optional(read) : read);
        }

        for (int i = 0; i < overload.Infos.Length; i++)
        {
            ParameterInfo info = overload.Infos[i];
            Type type = overload.Parameters[i];
            if (overload.IsReturned(i)) gives.Add(MayBeNull(_nullability.Create(info), reading: true) ? Optional(Read(type)) : Read(type));
            if (overload.IsOut(i)) continue;

            if (i == overload.Infos.Length - 1 && overload.ParamsElement is { } element && !asArray)
            {
                takes.Add("..." + Write(element));
                continue;
            }
            string write = Write(type);
            if (info.IsOptional || MayBeNull(_nullability.Create(info), reading: false)) write = Optional(write);
            takes.Add(info.Name is { } name && IsIdentifier(name) && name != "self" ? $"{name}: {write}" : write);
        }

        string result = gives.Count == 1 ? gives[0] : $"({string.Join(", ", gives)})";
        return $"({string.Join(", ", takes)}) -> {result}";
    }

    private static bool IsIdentifier(string name)
        => name.Length > 0 && !char.IsAsciiDigit(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') && !s_keywords.Contains(name);

    private static string Key(string name) => IsIdentifier(name) ? name : $"[\"{name}\"]";

    #endregion
}
