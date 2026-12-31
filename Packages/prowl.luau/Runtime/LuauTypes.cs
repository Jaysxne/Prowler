// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

using Prowl.Ember;
using Prowl.Vector;

namespace Prowl.Runtime.Luau;

/// <summary>A .NET type as scripts see it: its static members, and its constructors through <c>new</c>.</summary>
internal sealed class LuauTypeRef(Type type)
{
    public Type Type { get; } = type;

    public override string ToString() => Type.Name;
}

/// <summary>
/// The types scripts can name: public ones of the engine, its packages and the project. The .NET libraries
/// can't be named, though this is not a sandbox to run untrusted scripts in: the engine's own API is all there.
/// </summary>
public static class LuauTypes
{
    // By which assemblies there are, as a project's own load after its assets import. All of these are emptied by a hot
    // reload, along with everything else worked out from the outgoing build.
    private static readonly ReloadCache<int, Dictionary<string, Type>> s_index = new(_ => BuildIndex());
    private static readonly ReloadCache<Type, LuauTypeRef> s_refs = new(type => new LuauTypeRef(type));
    private static readonly ReloadCache<Assembly, bool> s_allowed = new(IsScriptable);

    /// <summary>The type a script means by a name, with or without its namespace, or null if there is none.</summary>
    public static Type? Find(string name) => s_index[LoadedAssemblies()].GetValueOrDefault(name);

    /// <summary>Every type scripts can name, by its full name and, unless another took it, its short one.</summary>
    internal static IReadOnlyDictionary<string, Type> All() => s_index[LoadedAssemblies()];

    /// <summary>Stands for the set of assemblies there are, to tell when it has changed.</summary>
    internal static int LoadedAssemblies()
    {
        var hash = new HashCode();
        foreach (Assembly assembly in RuntimeUtils.AssemblySource()) hash.Add(RuntimeHelpers.GetHashCode(assembly));
        return hash.ToHashCode();
    }

    /// <summary>Whether scripts can use a type by name.</summary>
    public static bool IsAllowed(Type type) => type.IsVisible && s_allowed[type.Assembly];

    internal static LuauTypeRef RefTo(Type type) => s_refs[type];

    // .NET and Microsoft's libraries are signed, while the engine's and a project's own are not, unless the project
    // chooses to. One that is has to use the runtime.
    private static bool IsScriptable(Assembly assembly)
        => !assembly.IsDynamic && (assembly.GetName().GetPublicKeyToken() is null or { Length: 0 } || UsesEngine(assembly));

    internal static bool UsesEngine(Assembly assembly)
    {
        AssemblyName runtime = typeof(GameObject).Assembly.GetName();
        if (assembly.GetName().Name == runtime.Name) return true;
        try { return Array.Exists(assembly.GetReferencedAssemblies(), reference => reference.Name == runtime.Name); }
        catch (PlatformNotSupportedException) { return false; } // Native AOT
    }

    private static Dictionary<string, Type> BuildIndex()
    {
        var index = new Dictionary<string, Type>(StringComparer.Ordinal);
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (Assembly assembly in RuntimeUtils.AssemblySource())
        {
            if (!s_allowed[assembly]) continue;
            bool usesEngine = UsesEngine(assembly);
            foreach (Type type in RuntimeUtils.GetLoadableTypes(assembly))
            {
                if (!type.IsVisible || type.IsGenericTypeDefinition || type.FullName == null) continue;
                index.TryAdd(type.FullName.Replace('+', '.'), type);

                // Nested types are reached through the one they are in.
                if (type.IsNested) continue;
                int rank = Rank(type, usesEngine);
                if (ranks.TryGetValue(type.Name, out int taken) && taken <= rank) continue;
                ranks[type.Name] = rank;
                index[type.Name] = type;
            }
        }
        return index;
    }

    // Which type a short name means when several share it: the engine's everyday ones, then the project's.
    private static int Rank(Type type, bool usesEngine) => type.Namespace switch
    {
        "Prowl.Runtime" => 0,
        "Prowl.Vector" => 1,
        "Prowl.Runtime.Resources" => 2,
        { } space when space.StartsWith("Prowl.Runtime", StringComparison.Ordinal) => 4,
        { } space when space.StartsWith("Prowl.Editor", StringComparison.Ordinal) => 6,
        { } space when space.StartsWith("Prowl.", StringComparison.Ordinal) => 5,
        _ => usesEngine ? 3 : 7, // 7 is a library, or C# of the project's that needs nothing of the engine
    };
}

/// <summary>Member names as small numbers Luau keeps on its strings, so a lookup needs no text. Shared by every VM.</summary>
internal static class LuauAtoms
{
    private static readonly ConcurrentDictionary<string, int> s_ids = new(StringComparer.Ordinal);
    private static string[] s_names = new string[256];
    private static int s_count;

    /// <summary>The number for a name, or -1 once Luau's limit is reached, when the name has to be read instead.</summary>
    public static int Get(string name)
    {
        if (s_ids.TryGetValue(name, out int id)) return id;
        lock (s_ids)
        {
            if (s_ids.TryGetValue(name, out id)) return id;
            if (s_count >= short.MaxValue) return -1;
            if (s_count == s_names.Length)
            {
                string[] grown = new string[s_names.Length * 2];
                s_names.CopyTo(grown, 0);
                s_names = grown;
            }
            s_names[s_count] = name;
            s_ids[name] = s_count;
            return s_count++;
        }
    }

    public static string Name(int id) => s_names[id];
}

internal enum MemberKind { None, Value, Method, Event, Type }

/// <summary>One public member name of a type: a field or property, a set of overloads, an event or a nested type.</summary>
internal sealed class LuauMember
{
    public required MemberKind Kind { get; init; }
    public required string Name { get; init; }

    public LuauOverload[] Overloads { get; init; } = [];
    public EventInfo? Event { get; init; }
    public Type? Nested { get; init; }

    public Type ValueType { get; init; } = typeof(object);
    public bool IsStatic { get; init; }
    public Func<object?, object?>? Get { get; init; }
    public Action<object?, object?>? Set { get; init; }
}

/// <summary>The reflection scripts go through to use a type, looked up once per name.</summary>
internal sealed class LuauBinding
{
    private static readonly ReloadCache<Type, LuauBinding> s_bindings = new(type => new LuauBinding(type));

    private readonly Type _type;
    private readonly ConcurrentDictionary<string, LuauMember?> _instance = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LuauMember?> _static = new(StringComparer.Ordinal);

    private LuauBinding(Type type) => _type = type;

    public static LuauBinding Of(Type type) => s_bindings[type];

    public LuauMember? Instance(string name) => _instance.GetOrAdd(name, static (name, self) => self.Find(name, BindingFlags.Instance), this);

    public LuauMember? Static(string name) => _static.GetOrAdd(name, static (name, self) => self.Find(name, BindingFlags.Static | BindingFlags.FlattenHierarchy), this);

    public LuauOverload[] Constructors => field ??= [.. LuauOverload.Usable(_type.GetConstructors())];

    /// <summary>The type's indexers.</summary>
    public PropertyInfo[] Indexers => field ??= Array.FindAll(
        _type.GetProperties(BindingFlags.Public | BindingFlags.Instance), property => property.GetIndexParameters().Length == 1);

    /// <summary>A name close to one that doesn't exist, to suggest: scripts often get only the capitals wrong.</summary>
    public string? Suggest(string name, bool isStatic)
    {
        BindingFlags flags = BindingFlags.Public | (isStatic ? BindingFlags.Static | BindingFlags.FlattenHierarchy : BindingFlags.Instance);
        foreach (MemberInfo member in _type.GetMembers(flags))
            if (member.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && member.Name != name)
                return member.Name;
        return null;
    }

    private LuauMember? Find(string name, BindingFlags where)
    {
        const string Constructor = "new";
        BindingFlags flags = BindingFlags.Public | where;
        MemberInfo[] found = _type.GetMember(name, flags);
        if (found.Length == 0 && _type.IsInterface)
            foreach (Type parent in _type.GetInterfaces())
                if (LuauBinding.Of(parent).Find(name, where) is { } inherited) return inherited;
        if (found.Length == 0 || name == Constructor) return null;

        // A property hidden by one of the same name in a derived type comes after it.
        switch (found[0])
        {
            case FieldInfo fieldInfo:
                return new LuauMember
                {
                    Kind = MemberKind.Value, Name = name, ValueType = fieldInfo.FieldType, IsStatic = fieldInfo.IsStatic,
                    Get = fieldInfo.GetValue,
                    Set = fieldInfo.IsInitOnly || fieldInfo.IsLiteral ? null : fieldInfo.SetValue,
                };

            case PropertyInfo property when property.GetIndexParameters().Length == 0 && LuauOverload.IsUsable(property.PropertyType):
                MethodInvoker? getter = property.GetGetMethod() is { } get ? MethodInvoker.Create(get) : null;
                MethodInvoker? setter = property.GetSetMethod() is { } set && !IsInitOnly(set) ? MethodInvoker.Create(set) : null;
                return new LuauMember
                {
                    Kind = MemberKind.Value, Name = name, ValueType = property.PropertyType,
                    IsStatic = (property.GetGetMethod() ?? property.GetSetMethod())?.IsStatic ?? false,
                    Get = getter == null ? null : target => getter.Invoke(target),
                    Set = setter == null ? null : (target, value) => setter.Invoke(target, value),
                };

            case EventInfo info:
                return new LuauMember { Kind = MemberKind.Event, Name = name, Event = info, IsStatic = info.AddMethod?.IsStatic ?? false };

            case Type nested when !nested.IsGenericTypeDefinition:
                return new LuauMember { Kind = MemberKind.Type, Name = name, Nested = nested, IsStatic = true };

            case MethodInfo:
                LuauOverload[] overloads = [.. LuauOverload.Usable(Array.ConvertAll(Array.FindAll(found, m => m is MethodInfo), m => (MethodBase)m))];
                return overloads.Length == 0 ? null : new LuauMember { Kind = MemberKind.Method, Name = name, Overloads = overloads, IsStatic = overloads[0].Method.IsStatic };

            default:
                return null;
        }
    }

    private static bool IsInitOnly(MethodInfo setter)
        => Array.Exists(setter.ReturnParameter.GetRequiredCustomModifiers(), type => type == typeof(IsExternalInit));
}

/// <summary>One method or constructor, with what is needed to call it from a script.</summary>
internal sealed class LuauOverload
{
    private readonly MethodInvoker? _method;
    private readonly ConstructorInvoker? _constructor;

    public MethodBase Method { get; }
    public Type[] Parameters { get; }
    public ParameterInfo[] Infos { get; }

    /// <summary>Parameters a script passes: all but the out ones, which are returned instead.</summary>
    public int InputCount { get; }

    public int RequiredCount { get; }

    /// <summary>The element type of a trailing params array, or null.</summary>
    public Type? ParamsElement { get; }

    public bool ReturnsValue { get; }

    /// <summary>How many type arguments a script passes first, as in <c>FindResource(Texture2D, "Paint")</c>.</summary>
    public int TypeArguments { get; }

    private readonly ConcurrentDictionary<Type, LuauOverload?> _closed = new();

    private LuauOverload(MethodBase method)
    {
        Method = method;
        Infos = method.GetParameters();
        Parameters = Array.ConvertAll(Infos, p => p.ParameterType.IsByRef ? p.ParameterType.GetElementType()! : p.ParameterType);
        TypeArguments = method.IsGenericMethodDefinition ? method.GetGenericArguments().Length : 0;
        ReturnsValue = method is MethodInfo info && info.ReturnType != typeof(void);

        for (int i = 0; i < Infos.Length; i++)
        {
            if (IsOut(i)) continue;
            InputCount++;
            if (!Infos[i].IsOptional && !Infos[i].IsDefined(typeof(ParamArrayAttribute))) RequiredCount = InputCount;
        }
        if (Infos.Length > 0 && Infos[^1].IsDefined(typeof(ParamArrayAttribute)) && Parameters[^1].IsArray) ParamsElement = Parameters[^1].GetElementType();

        if (TypeArguments > 0) return;
        if (method is ConstructorInfo constructor) _constructor = ConstructorInvoker.Create(constructor);
        else _method = MethodInvoker.Create(method);
    }

    public bool IsOut(int index) => Infos[index].IsOut && !Infos[index].IsIn;

    /// <summary>Whether a parameter's value is handed back to the script: out and ref ones.</summary>
    public bool IsReturned(int index) => Infos[index].ParameterType.IsByRef && !Infos[index].IsIn;

    public object? Invoke(object? target, Span<object?> arguments)
        => _constructor != null ? _constructor.Invoke(arguments) : _method!.Invoke(target, arguments);

    /// <summary>This generic method for one type argument, or null if it doesn't meet the constraints.</summary>
    public LuauOverload? Close(Type argument) => _closed.GetOrAdd(argument, static (argument, self) =>
    {
        try { return new LuauOverload(((MethodInfo)self.Method).MakeGenericMethod(argument)); }
        catch (ArgumentException) { return null; }
    }, this);

    public static IEnumerable<LuauOverload> Usable(IEnumerable<MethodBase> methods)
    {
        foreach (MethodBase method in methods)
        {
            if (method.GetCustomAttribute<ObsoleteAttribute>() is { IsError: true }) continue;
            if (method.IsGenericMethodDefinition && method.GetGenericArguments().Length != 1) continue;
            if (!Array.TrueForAll(method.GetParameters(), p => IsUsable(p.ParameterType))) continue;
            if (method is MethodInfo info && !IsUsable(info.ReturnType)) continue;
            yield return new LuauOverload(method);
        }
    }

    /// <summary>Whether a value of a type can be boxed and handed over. Spans and pointers can't.</summary>
    public static bool IsUsable(Type type)
    {
        if (type.IsByRef) type = type.GetElementType()!;
        return !type.IsPointer && !type.IsFunctionPointer && !type.IsByRefLike;
    }

    public override string ToString()
    {
        List<string> parameters = [];
        for (int i = 0; i < Infos.Length; i++)
            if (!IsOut(i)) parameters.Add($"{Infos[i].Name}: {Parameters[i].Name}{(Infos[i].IsOptional ? "?" : "")}");
        return $"({string.Join(", ", parameters)})";
    }
}
