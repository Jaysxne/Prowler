// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

using Prowl.Ember;
using Prowl.Runtime.Luau.Native;
using Prowl.Vector;

using static Prowl.Runtime.Luau.Native.LuauNative;

namespace Prowl.Runtime.Luau;

/// <summary>What a VM asks of whoever runs it.</summary>
internal interface ILuauHost
{
    /// <summary>The key of the module a script requires, or null with a reason.</summary>
    string? ResolveModule(string requester, string name, out string error);

    /// <summary>A module's name for messages, and its source.</summary>
    (string Chunk, string Source) ReadModule(string key);
}

/// <summary>A Luau state and the .NET objects it holds. Used from the thread that made it only.</summary>
[ReloadIgnore]
internal sealed unsafe partial class LuauVm
{
    private const int ObjectTag = 1;

    private enum Builtin
    {
        Index, NewIndex, Namecall, Call, Equal, ToText, Length, Iterate, Step,
        Add, Subtract, Multiply, Divide, Modulo, Negate, Less, LessEqual,
        VectorIndex, VectorNewIndex, VectorNamecall,
        FindType, Print, Warn, Report, ResolveModule, LoadModule, GetOwner, SetOwner, IsValid, Passes, Copy, IsType, IsObjectType, GetScript,
        Count,
    }

    [ReloadIgnore] private static readonly ConcurrentDictionary<nint, LuauVm> s_vms = new();

    private readonly ILuauHost _host;
    private readonly int _thread = Environment.CurrentManagedThreadId;
    private readonly nint _main;
    private nint _current;
    private int _depth;

    private readonly List<object?> _objects = [];
    private readonly List<int> _uses = [];
    private readonly Stack<int> _freeSlots = [];
    private readonly Dictionary<object, int> _slots = new(SharedComparer.Instance);
    private readonly int _objectCache, _objectMeta;

    private readonly List<(LuauMember Member, Type Type)> _methods = [];
    private readonly Dictionary<LuauMember, int> _methodRefs = [];

    private readonly ConcurrentQueue<int> _released = new();
    private readonly Dictionary<string, int> _bootstrap = [];

    /// <summary>
    /// Whether this only reads what a script declares. Engine calls then do nothing and give back a stand in, so a
    /// script can be read on any thread and without a scene.
    /// </summary>
    public bool DeclareOnly { get; }

    /// <summary>Seconds a call from the engine may run before it is stopped, so an endless loop doesn't hang the game.</summary>
    public double TimeLimit { get; set; } = 10;

    /// <summary>The component whose code is running.</summary>
    public LuauScript? CurrentOwner { get; private set; }

    public bool IsClosed { get; private set; }

    /// <summary>Closes every state there is, before the code they call into is unloaded.</summary>
    public static void CloseAll()
    {
        foreach (LuauVm vm in s_vms.Values) vm.Close();
    }

    public bool IsOwnThread => Environment.CurrentManagedThreadId == _thread;

    /// <summary>Memory the scripts use.</summary>
    public int MemoryKilobytes => pl_memory_kb(_main);

    /// <summary>.NET objects scripts currently hold.</summary>
    public int HeldObjects => _objects.Count - _freeSlots.Count;

    public LuauVm(ILuauHost host, bool declareOnly = false)
    {
        if (pl_abi() != Abi) throw new InvalidOperationException("The prowl_luau native library doesn't match this version of prowl.luau. Rebuild it, see .build/README.md.");

        _host = host;
        DeclareOnly = declareOnly;
        _main = pl_new(&OnCall, &OnFree, &OnAtom, ObjectTag);
        if (_main == 0) throw new OutOfMemoryException("Could not create a Luau state.");
        _current = _main;
        s_vms[_main] = this;

        for (int i = 0; i < (int)Builtin.Count; i++) _methods.Add(default);

        nint state = _main;
        pl_new_table(state, 0, 0);
        pl_new_table(state, 0, 1);
        SetText(state, "__mode", "v");
        pl_set_metatable(state, -2);
        _objectCache = Ref(state);

        pl_new_table(state, 0, 24);
        SetText(state, "__type", "object");
        SetText(state, "__metatable", "locked");
        foreach ((string name, Builtin function) in ((string, Builtin)[])[
            ("__index", Builtin.Index), ("__newindex", Builtin.NewIndex), ("__namecall", Builtin.Namecall), ("__call", Builtin.Call),
            ("__eq", Builtin.Equal), ("__tostring", Builtin.ToText), ("__len", Builtin.Length), ("__iter", Builtin.Iterate),
            ("__add", Builtin.Add), ("__sub", Builtin.Subtract), ("__mul", Builtin.Multiply), ("__div", Builtin.Divide),
            ("__mod", Builtin.Modulo), ("__unm", Builtin.Negate), ("__lt", Builtin.Less), ("__le", Builtin.LessEqual)])
            SetFunction(state, name, function);
        _objectMeta = Ref(state);

        // Every vector shares one metatable, set through any of them.
        pl_push_vector(state, 0, 0, 0);
        pl_new_table(state, 0, 4);
        SetText(state, "__metatable", "locked");
        SetFunction(state, "__index", Builtin.VectorIndex);
        SetFunction(state, "__newindex", Builtin.VectorNewIndex);
        SetFunction(state, "__namecall", Builtin.VectorNamecall);
        pl_set_metatable(state, -2);
        pl_set_top(state, 0);

        try { RunBootstrap(state); }
        catch
        {
            Close();
            throw;
        }
    }

    private void RunBootstrap(nint state)
    {
        using Stream stream = typeof(LuauVm).Assembly.GetManifestResourceStream("Bootstrap.luau")
            ?? throw new InvalidOperationException("Bootstrap.luau is missing from prowl.luau.");
        using var reader = new StreamReader(stream);
        if (!Load(state, "=prowl.luau", reader.ReadToEnd(), 0)) throw new InvalidOperationException(TakeError(state));

        pl_new_table(state, 0, 16);
        foreach ((string name, Builtin function) in ((string, Builtin)[])[
            ("findtype", Builtin.FindType), ("print", Builtin.Print), ("warn", Builtin.Warn), ("report", Builtin.Report),
            ("resolve", Builtin.ResolveModule), ("load", Builtin.LoadModule), ("getowner", Builtin.GetOwner),
            ("setowner", Builtin.SetOwner), ("isvalid", Builtin.IsValid), ("passes", Builtin.Passes), ("copy", Builtin.Copy),
            ("istype", Builtin.IsType), ("isobjecttype", Builtin.IsObjectType),
            ("getscript", Builtin.GetScript)])
            SetFunction(state, name, function);

        if (pl_call(state, 1, 1) != 0) throw new InvalidOperationException(TakeError(state));
        for (int i = pl_next(state, 1, 0); i >= 0; i = pl_next(state, 1, i))
        {
            _bootstrap[ReadString(state, -2)!] = Ref(state);
            pl_set_top(state, 1);
        }
        pl_set_top(state, 0);
        pl_sandbox(state);
    }

    /// <summary>Ends every script. References and delegates made from this VM do nothing from here on.</summary>
    public void Close()
    {
        if (IsClosed) return;
        IsClosed = true;
        foreach (LuauConnection connection in _connections.Values.SelectMany(list => list).Concat(_unowned).ToArray()) TryDisconnect(connection);
        _connections.Clear();
        _unowned.Clear();
        pl_close(_main);
        s_vms.TryRemove(_main, out _);
        _objects.Clear();
        _slots.Clear();
    }

    #region Running

    /// <summary>Calls a function the bootstrap returned, and returns its result. Throws a <see cref="LuauError"/> if it fails.</summary>
    internal object? Bootstrap(string name, LuauScript? owner, params ReadOnlySpan<object?> arguments)
    {
        nint state = _current;
        Reserve(state, arguments.Length + 8);
        int top = pl_top(state);
        pl_push_ref(state, _bootstrap[name]);
        foreach (object? argument in arguments) Push(state, argument);
        if (!Protected(state, arguments.Length, 1, owner, out string error)) throw new LuauError(error);
        object? result = Read(state, -1);
        pl_set_top(state, top);
        return result;
    }

    /// <summary>Calls a script's callback as <c>instance:Name(seconds or argument)</c>, logging an error in it.</summary>
    internal void Callback(LuauFunction function, LuauTable instance, LuauScript owner, double? seconds, object? argument)
    {
        nint state = _current;
        Reserve(state, 8);
        int top = pl_top(state);
        pl_push_ref(state, function._ref);
        pl_push_ref(state, instance._ref);
        if (seconds is { } number) pl_push_number(state, number);
        else Push(state, argument);
        if (!Protected(state, 2, 0, owner, out string error)) Report(owner, error);
        pl_set_top(state, top);
    }

    internal object? Invoke(LuauFunction function, LuauScript? owner, object?[] arguments, Type returnType)
    {
        nint state = _current;
        Reserve(state, arguments.Length + 8);
        int top = pl_top(state);

        // One with nothing to return may wait, so it gets a thread of its own.
        bool spawns = returnType == typeof(void);
        if (spawns) pl_push_ref(state, _bootstrap["spawn"]);
        pl_push_ref(state, function._ref);
        foreach (object? argument in arguments) Push(state, argument);

        object? result = null;
        if (!Protected(state, arguments.Length + (spawns ? 1 : 0), 1, owner, out string error)) Report(owner, error);
        else if (!spawns && TryConvert(state, -1, returnType, out result) == NoMatch)
            Report(owner, $"a function had to return {Article(returnType.Name)}, and returned {Describe(state, -1)}");
        pl_set_top(state, top);
        return result;
    }

    private bool Protected(nint state, int arguments, int results, LuauScript? owner, out string error)
    {
        LuauScript? previous = CurrentOwner;
        CurrentOwner = owner;
        if (_depth++ == 0) pl_set_time_limit(_main, TimeLimit);
        try
        {
            bool succeeded = pl_call(state, arguments, results) == 0;
            error = succeeded ? "" : TakeError(state);
            return succeeded;
        }
        finally
        {
            if (--_depth == 0) pl_set_time_limit(_main, 0);
            CurrentOwner = previous;
        }
    }

    /// <summary>Compiles source onto the stack as a function. Leaves an error message instead when it returns false.</summary>
    private static bool Load(nint state, string chunk, string source, int env)
    {
        // Every name that isn't the standard library's may be looked up late or change, such as Time.DeltaTime, so the
        // compiler must not resolve it once as the script loads.
        string[] names = env == 0 ? [] : [.. Identifier().Matches(source).Select(match => match.Value).Where(name => !s_library.Contains(name)).Distinct()];
        byte** globals = (byte**)NativeMemory.AllocZeroed((nuint)(names.Length + 1), (nuint)sizeof(byte*));
        try
        {
            for (int i = 0; i < names.Length; i++) globals[i] = (byte*)Marshal.StringToCoTaskMemUTF8(names[i]);
            byte[] text = Encoding.UTF8.GetBytes(source + "\0"), name = Encoding.UTF8.GetBytes(chunk + "\0");
            fixed (byte* data = text, chunkName = name)
                return pl_load(state, chunkName, data, (nuint)(text.Length - 1), globals, env) == 0;
        }
        finally
        {
            for (int i = 0; i < names.Length; i++) Marshal.FreeCoTaskMem((nint)globals[i]);
            NativeMemory.Free(globals);
        }
    }

    /// <summary>What is wrong with the way a script is written, or null. Doesn't run it.</summary>
    public string? Check(string chunk, string source)
    {
        string? error = Load(_main, "=" + chunk, source, 0) ? null : ReadString(_main, -1);
        pl_set_top(_main, -2);
        return error;
    }

    [GeneratedRegex("[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex Identifier();

    private static readonly HashSet<string> s_library =
    [
        "assert", "error", "getmetatable", "setmetatable", "ipairs", "pairs", "next", "pcall", "xpcall", "print", "warn", "rawequal", "rawget",
        "rawlen", "rawset", "select", "tonumber", "tostring", "type", "typeof", "unpack", "bit32", "buffer", "coroutine", "debug", "math", "os",
        "string", "table", "utf8", "vector", "task",
    ];

    private static string TakeError(nint state)
    {
        string error = ReadString(state, -1) ?? "unknown error";
        pl_set_top(state, -2);
        return Clean(error);
    }

    // A trace goes through how errors are raised and scripts are loaded, which says nothing about the script.
    private static string Clean(string trace) => string.Join('\n', trace.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Where(line => !line.StartsWith("[C] function ", StringComparison.Ordinal) && !line.StartsWith("prowl.luau:", StringComparison.Ordinal)));

    internal void Report(LuauScript? owner, string error)
    {
        if (DeclareOnly) return;
        string where = owner.IsValid() && owner!.GameObject.IsValid() ? $"[{owner.GameObject.Name}] " : "";
        Debug.LogError(where + Clean(error));
    }

    private static void Reserve(nint state, int slots)
    {
        if (pl_check_stack(state, slots) == 0) throw new LuauError("stack overflow");
    }

    private static int Ref(nint state)
    {
        int reference = pl_ref(state, -1);
        pl_set_top(state, -2);
        return reference;
    }

    internal void ReleaseLater(int reference)
    {
        if (!IsClosed) _released.Enqueue(reference);
    }

    internal void Release(int reference)
    {
        if (!IsClosed) pl_unref(_main, reference);
    }

    /// <summary>Runs once a frame: lets go of what .NET no longer holds, then resumes threads whose wait is over.</summary>
    public void Step(double seconds)
    {
        while (_released.TryDequeue(out int reference)) pl_unref(_main, reference);
        try { Bootstrap("step", null, seconds); }
        catch (LuauError error) { Report(null, error.Message); }
    }

    /// <summary>Collects everything unreachable at once, rather than bit by bit.</summary>
    public void Collect() => pl_collect(_main);

    #endregion

    #region Tables

    internal object? GetField(LuauTable table, string key)
    {
        nint state = _current;
        if (IsClosed) return null;
        Reserve(state, 4);
        int top = pl_top(state);
        pl_push_ref(state, table._ref);
        PushString(state, key);
        pl_raw_get(state, -2);
        object? value = Read(state, -1);
        pl_set_top(state, top);
        return value;
    }

    internal void SetField(LuauTable table, string key, object? value)
    {
        nint state = _current;
        if (IsClosed) return;
        Reserve(state, 4);
        int top = pl_top(state);
        pl_push_ref(state, table._ref);
        PushString(state, key);
        Push(state, value);
        pl_raw_set(state, -3);
        pl_set_top(state, top);
    }

    /// <summary>Makes a table that lists objects.</summary>
    internal LuauTable NewList(IReadOnlyList<EngineObject> items)
    {
        nint state = _current;
        Reserve(state, 4);
        int top = pl_top(state);
        pl_new_table(state, items.Count, 0);
        for (int i = 0; i < items.Count; i++)
        {
            Push(state, items[i]);
            pl_raw_set_index(state, top + 1, i + 1);
        }
        var table = new LuauTable(this, pl_ref(state, top + 1));
        pl_set_top(state, top);
        return table;
    }

    internal object? GetItem(LuauTable table, int index)
    {
        nint state = _current;
        if (IsClosed) return null;
        Reserve(state, 4);
        int top = pl_top(state);
        pl_push_ref(state, table._ref);
        pl_raw_get_index(state, -1, index);
        object? value = Read(state, -1);
        pl_set_top(state, top);
        return value;
    }

    internal int GetLength(LuauTable table)
    {
        nint state = _current;
        if (IsClosed) return 0;
        Reserve(state, 2);
        int top = pl_top(state);
        pl_push_ref(state, table._ref);
        int length = pl_length(state, -1);
        pl_set_top(state, top);
        return length;
    }

    /// <summary>The string keys of a table.</summary>
    internal List<string> Keys(LuauTable table)
    {
        nint state = _current;
        List<string> keys = [];
        Reserve(state, 5);
        int top = pl_top(state);
        pl_push_ref(state, table._ref);
        for (int i = pl_next(state, top + 1, 0); i >= 0; i = pl_next(state, top + 1, i))
        {
            if (ReadString(state, -2) is { } key) keys.Add(key);
            pl_set_top(state, top + 1);
        }
        pl_set_top(state, top);
        return keys;
    }

    private void SetText(nint state, string key, string value)
    {
        PushString(state, key);
        PushString(state, value);
        pl_raw_set(state, -3);
    }

    private void SetFunction(nint state, string key, Builtin function)
    {
        PushString(state, key);
        PushFunction(state, (int)function, key);
        pl_raw_set(state, -3);
    }

    // Luau keeps the name's address rather than a copy, so each name is made once and never freed.
    private static readonly ConcurrentDictionary<string, nint> s_functionNames = new();

    private static void PushFunction(nint state, int id, string name)
        => pl_push_function(state, id, (byte*)s_functionNames.GetOrAdd(name, static name => Marshal.StringToCoTaskMemUTF8(name)));

    #endregion

    #region Objects

    // Enums are shared by value, so each has one identity in Luau. Everything else is by reference.
    private sealed class SharedComparer : IEqualityComparer<object>
    {
        public static readonly SharedComparer Instance = new();

        public new bool Equals(object? a, object? b) => ReferenceEquals(a, b) || (a is Enum && a.Equals(b));
        public int GetHashCode(object value) => value is Enum ? value.GetHashCode() : RuntimeHelpers.GetHashCode(value);
    }

    private void PushObject(nint state, object value, bool shared)
    {
        pl_push_ref(state, _objectCache);
        if (shared && _slots.TryGetValue(value, out int slot))
        {
            if (pl_raw_get_index(state, -1, slot) == LuauType.Userdata)
            {
                pl_remove(state, -2);
                return;
            }
            pl_set_top(state, -2);
        }
        else
        {
            if (!_freeSlots.TryPop(out slot))
            {
                slot = _objects.Count;
                _objects.Add(null);
                _uses.Add(0);
            }
            _objects[slot] = value;
            if (shared) _slots[value] = slot;
        }

        // Counted first. Making the new userdata can collect the slot's previous one, which must not free it.
        _uses[slot]++;
        pl_push_object(state, slot, ObjectTag);
        pl_push_ref(state, _objectMeta);
        pl_set_metatable(state, -2);
        if (shared)
        {
            pl_push_value(state, -1);
            pl_raw_set_index(state, -3, slot);
        }
        pl_remove(state, -2);
    }

    private object? ObjectAt(nint state, int index)
    {
        int slot = pl_to_object(state, index, ObjectTag);
        return slot < 0 ? null : _objects[slot];
    }

    private void Free(int slot)
    {
        if (IsClosed || --_uses[slot] > 0) return;
        if (_objects[slot] is { } value && _slots.TryGetValue(value, out int owned) && owned == slot) _slots.Remove(value);
        _objects[slot] = null;
        _freeSlots.Push(slot);
    }

    private readonly Dictionary<LuauScript, List<LuauConnection>> _connections = new(ReferenceEqualityComparer.Instance);
    private readonly List<LuauConnection> _unowned = [];

    /// <summary>Keeps a connection until the running script, or without one the VM, goes away.</summary>
    internal void Own(LuauConnection connection)
    {
        List<LuauConnection> list = _unowned;
        if (CurrentOwner is { } owner && !_connections.TryGetValue(owner, out list!)) _connections[owner] = list = [];
        list.RemoveAll(existing => !existing.Connected);
        list.Add(connection);
    }

    internal void Disown(LuauScript owner)
    {
        if (!_connections.Remove(owner, out List<LuauConnection>? connections)) return;
        foreach (LuauConnection connection in connections) TryDisconnect(connection);
    }

    private static void TryDisconnect(LuauConnection connection)
    {
        try { connection.Disconnect(); }
        catch (Exception ex) { Debug.LogException("Could not disconnect a Luau function from an event", ex); }
    }

    #endregion

    #region Calls from Luau

    // Nothing may leave these but a return value: an exception can't unwind through the native frames above.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnCall(nint state, int id)
    {
        LuauVm? vm = null;
        nint previous = 0;
        LuauScript? owner = null;
        try
        {
            vm = s_vms[pl_main(state)];
            previous = vm._current;
            owner = vm.CurrentOwner;
            vm._current = state;
            return vm.Dispatch(state, id);
        }
        catch (Exception ex)
        {
            while (ex is TargetInvocationException { InnerException: { } inner }) ex = inner;
            PushString(state, ex is LuauError ? ex.Message : $"{ex.GetType().Name}: {ex.Message}");
            return -1;
        }
        finally
        {
            if (vm != null)
            {
                vm._current = previous;
                if (id != (int)Builtin.SetOwner) vm.CurrentOwner = owner;
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnFree(nint main, int slot)
    {
        if (s_vms.TryGetValue(main, out LuauVm? vm)) vm.Free(slot);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnAtom(byte* text, nuint length) => LuauAtoms.Get(Encoding.UTF8.GetString(text, (int)length));

    private int Dispatch(nint state, int id)
    {
        if (id >= (int)Builtin.Count)
        {
            (LuauMember member, Type type) = _methods[id];
            if (member.IsStatic) return Call(state, member.Name, member.Overloads, null, 1, type);
            object target = pl_type(state, 1) switch
            {
                LuauType.Vector => ReadVector(state, 1),
                LuauType.Table => ComponentOf(state, 1), // self:GetComponent(...), from the script's own table
                _ => ObjectAt(state, 1),
            }
                ?? throw new LuauError($"call {member.Name} with a colon, as in object:{member.Name}()");
            if (!type.IsInstanceOfType(target)) throw new LuauError($"{member.Name} is a method of {type.Name}, and was given {Describe(state, 1)}");
            return Call(state, member.Name, member.Overloads, target, 2, type);
        }

        switch ((Builtin)id)
        {
            case Builtin.Index: return Index(state, Self(state));
            case Builtin.NewIndex: return NewIndex(state, Self(state));
            case Builtin.Namecall: return Namecall(state, Self(state));
            case Builtin.Call: return Construct(state, Self(state), 2);
            case Builtin.Equal:
                pl_push_boolean(state, Equals(ObjectAt(state, 1), ObjectAt(state, 2)) ? 1 : 0);
                return 1;
            case Builtin.ToText:
                PushString(state, Self(state) switch { LuauStub => "", { } self => self.ToString() ?? "" });
                return 1;
            case Builtin.Length:
                pl_push_number(state, Self(state) switch
                {
                    LuauStub => 0,
                    ICollection collection => collection.Count,
                    IEnumerable sequence => Enumerable.Count(sequence.Cast<object?>()),
                    { } self => throw new LuauError($"{self.GetType().Name} has no length"),
                });
                return 1;
            case Builtin.Iterate: return Iterate(state, Self(state));
            case Builtin.Step: return StepIterator(state);

            case Builtin.Add: return Operate(state, "op_Addition", "add");
            case Builtin.Subtract: return Operate(state, "op_Subtraction", "subtract");
            case Builtin.Multiply: return Operate(state, "op_Multiply", "multiply");
            case Builtin.Divide: return Operate(state, "op_Division", "divide");
            case Builtin.Modulo: return Operate(state, "op_Modulus", "take the remainder of");
            case Builtin.Negate: return Operate(state, "op_UnaryNegation", "negate", 1);
            case Builtin.Less: return Operate(state, "op_LessThan", "compare");
            case Builtin.LessEqual: return Operate(state, "op_LessThanOrEqual", "compare");

            case Builtin.VectorIndex: return IndexInstance(state, ReadVector(state, 1));
            case Builtin.VectorNamecall: return Namecall(state, ReadVector(state, 1));
            case Builtin.VectorNewIndex: throw new LuauError("a vector's parts can't be set. Make a new one, such as Float3.new(x, y, z)");

            case Builtin.FindType: return FindType(state);
            case Builtin.Print:
                if (!DeclareOnly) Debug.Log(ReadString(state, 1) ?? "");
                return 0;
            case Builtin.Warn:
                if (!DeclareOnly) Debug.LogWarning(ReadString(state, 1) ?? "");
                return 0;
            case Builtin.Report:
                Report(CurrentOwner, ReadString(state, 1) ?? "unknown error");
                return 0;

            case Builtin.ResolveModule:
                if (DeclareOnly) return PushStub(state);
                string name = ReadString(state, 2) ?? throw new LuauError("require needs the path of a script, as text");
                PushString(state, _host.ResolveModule(ReadString(state, 1)!, name, out string error) ?? throw new LuauError(error));
                return 1;
            case Builtin.LoadModule:
                (string chunk, string source) = _host.ReadModule(ReadString(state, 1)!);
                return Load(state, "=" + chunk, source, 2) ? 1 : throw new LuauError(TakeError(state));

            case Builtin.GetOwner:
                Push(state, CurrentOwner);
                return 1;
            case Builtin.SetOwner:
                CurrentOwner = ObjectAt(state, 1) as LuauScript;
                return 0;
            case Builtin.IsValid:
                pl_push_boolean(state, pl_type(state, 1) is not (LuauType.Nil or LuauType.None) && ObjectAt(state, 1) is not EngineObject { IsDisposed: true } ? 1 : 0);
                return 1;

            case Builtin.Passes:
                pl_push_number(state, Passes(KeyName(state, 1)));
                return 1;
            case Builtin.Copy:
                Push(state, Read(state, 1));
                return 1;
            case Builtin.IsType:
                pl_push_boolean(state, ObjectAt(state, 1) is LuauTypeRef ? 1 : 0);
                return 1;
            case Builtin.IsObjectType:
                pl_push_boolean(state, ObjectAt(state, 1) is LuauTypeRef listed && typeof(EngineObject).IsAssignableFrom(listed.Type) ? 1 : 0);
                return 1;
            case Builtin.GetScript: return GetScript(state);

            default: throw new LuauError("unknown function");
        }
    }

    private object Self(nint state) => ObjectAt(state, 1) ?? throw new LuauError("not an engine object");

    // Whether a script's self passes a name on to its component: 0 for no, 1 to read it, 2 to set it as well.
    private static int Passes(string name)
    {
        if (LuauInstance.IsCallback(name)) return 0;
        LuauMember? member = LuauBinding.Of(typeof(LuauScript)).Instance(name);
        return member == null ? 0 : member.Set == null ? 1 : 2;
    }

    // getscript(target, name): the table of another script, on an object or the object a component is on.
    private int GetScript(nint state)
    {
        if (DeclareOnly) return PushStub(state);
        string? name = pl_type(state, 2) is LuauType.Nil or LuauType.None ? null : ReadString(state, 2) ?? throw new LuauError("getscript needs the name of a script, as text");
        object? target = pl_type(state, 1) == LuauType.Table ? ComponentOf(state, 1) : ObjectAt(state, 1);
        if (target is LuauScript script && name == null) return PushInstance(state, script);

        GameObject on = target switch
        {
            GameObject found => found,
            Component component => component.GameObject,
            _ => throw new LuauError($"getscript needs a GameObject or a component, and was given {Describe(state, 1)}"),
        };
        foreach (LuauScript candidate in on.GetComponents<LuauScript>())
            if (candidate.Script is { } asset && (name == null || asset.Name == name)) return PushInstance(state, candidate);
        pl_push_nil(state);
        return 1;
    }

    private int PushInstance(nint state, LuauScript script)
    {
        // One in another scene has a state of its own, whose tables can't be used here.
        Push(state, script.GetInstance() is { } instance && ReferenceEquals(instance.Vm, this) ? instance.Table : null);
        return 1;
    }

    private int FindType(nint state)
    {
        Type? type = ReadString(state, 1) is { } name ? LuauTypes.Find(name) : null;
        if (type == null) return 0;
        Push(state, type);
        return 1;
    }

    private int PushStub(nint state)
    {
        PushObject(state, LuauStub.Instance, shared: true);
        return 1;
    }

    // Reading a script's declarations may use plain values such as Color, and nothing with an effect.
    private bool IsStubbed(Type type) => DeclareOnly && !type.IsEnum && type.Namespace != "Prowl.Vector";

    private static string KeyName(nint state, int index) => pl_to_atom(state, index) is >= 0 and int atom ? LuauAtoms.Name(atom) : ReadString(state, index)!;

    private int Index(nint state, object self)
    {
        if (self is LuauStub) return PushStub(state);
        if (self is not LuauTypeRef reference) return IndexInstance(state, self);

        Type type = reference.Type;
        string name = pl_type(state, 2) == LuauType.String ? KeyName(state, 2) : throw new LuauError($"{type.Name} is a type, and has members only by name");
        RequireAllowed(type);
        if (name == "new") return PushMethod(state, s_new, type);

        LuauMember? member = LuauBinding.Of(type).Static(name);
        if (member == null)
        {
            string? suggestion = LuauBinding.Of(type).Suggest(name, isStatic: true);
            throw new LuauError(LuauBinding.Of(type).Instance(name) != null
                ? $"{name} belongs to each {type.Name}, not to the type itself"
                : $"{type.Name} has no {name}{(suggestion == null ? "" : $". Did you mean {suggestion}?")}");
        }
        if (IsStubbed(type) && member.Kind != MemberKind.Type) return PushStub(state);
        return PushMember(state, member, null, type);
    }

    private static void RequireAllowed(Type type)
    {
        if (!LuauTypes.IsAllowed(type)) throw new LuauError($"scripts can't use the type {type.FullName}");
    }

    private int IndexInstance(nint state, object self)
    {
        Type type = self.GetType();
        LuauType key = pl_type(state, 2);
        LuauBinding binding = LuauBinding.Of(type);
        if (key == LuauType.String)
        {
            string name = KeyName(state, 2);
            if (binding.Instance(name) is { } member) return PushMember(state, member, self, type);
            if (binding.Indexers.Length == 0)
            {
                string? suggestion = binding.Suggest(name, isStatic: false);
                throw new LuauError($"{type.Name} has no {name}{(suggestion == null ? "" : $". Did you mean {suggestion}?")}");
            }
        }

        if (key == LuauType.Number && self is IList list)
        {
            double position = pl_to_number(state, 2);
            Push(state, position >= 1 && position <= list.Count ? list[(int)position - 1] : null);
            return 1;
        }

        if (self is IDictionary dictionary)
        {
            Type keyType = type.IsGenericType ? type.GetGenericArguments()[0] : typeof(object);
            object? found = Expect(state, 2, keyType, "the key");
            Push(state, found == null ? null : dictionary[found]);
            return 1;
        }

        foreach (PropertyInfo indexer in binding.Indexers)
        {
            if (indexer.GetGetMethod() == null || TryConvert(state, 2, indexer.GetIndexParameters()[0].ParameterType, out object? index) == NoMatch) continue;
            Push(state, indexer.GetValue(self, [index]));
            return 1;
        }
        throw new LuauError($"{type.Name} can't be indexed with {Describe(state, 2)}");
    }

    private int PushMember(nint state, LuauMember member, object? target, Type type)
    {
        switch (member.Kind)
        {
            case MemberKind.Value:
                if (member.Get == null) throw new LuauError($"{type.Name}.{member.Name} can only be set");
                Push(state, member.Get(target));
                return 1;
            case MemberKind.Method:
                return PushMethod(state, member, type);
            case MemberKind.Event:
                Push(state, new LuauEvent(this, target, member.Event!));
                return 1;
            default:
                Push(state, member.Nested);
                return 1;
        }
    }

    // Stands for every type's constructors, one per type through the key below.
    private static readonly LuauMember s_new = new() { Kind = MemberKind.Method, Name = "new", IsStatic = true };
    private readonly Dictionary<Type, int> _constructorRefs = [];

    private int PushMethod(nint state, LuauMember member, Type type)
    {
        bool constructor = ReferenceEquals(member, s_new);
        if (constructor ? _constructorRefs.TryGetValue(type, out int reference) : _methodRefs.TryGetValue(member, out reference))
        {
            pl_push_ref(state, reference);
            return 1;
        }

        if (constructor) member = new LuauMember { Kind = MemberKind.Method, Name = "new", IsStatic = true, Overloads = LuauBinding.Of(type).Constructors };
        PushFunction(state, _methods.Count, member.Name);
        _methods.Add((member, type));
        reference = pl_ref(state, -1);
        if (constructor) _constructorRefs[type] = reference;
        else _methodRefs[member] = reference;
        return 1;
    }

    private int NewIndex(nint state, object self)
    {
        if (self is LuauStub) return 0;
        bool isStatic = self is LuauTypeRef;
        Type type = self is LuauTypeRef reference ? reference.Type : self.GetType();
        if (isStatic) RequireAllowed(type);

        if (pl_type(state, 2) == LuauType.String)
        {
            string name = KeyName(state, 2);
            LuauBinding binding = LuauBinding.Of(type);
            LuauMember? member = isStatic ? binding.Static(name) : binding.Instance(name);
            if (isStatic && IsStubbed(type)) return 0;
            if (member is { Kind: MemberKind.Value })
            {
                if (member.Set == null) throw new LuauError($"{type.Name}.{name} can't be set");
                member.Set(isStatic ? null : self, Expect(state, 3, member.ValueType, $"{type.Name}.{name}"));
                return 0;
            }
            if (member is { Kind: MemberKind.Event }) throw new LuauError($"{type.Name}.{name} is an event. Use {name}:Connect(function)");
            if (member != null) throw new LuauError($"{type.Name}.{name} can't be set");
            if (isStatic || binding.Indexers.Length == 0)
            {
                string? suggestion = binding.Suggest(name, isStatic);
                throw new LuauError($"{type.Name} has no {name}{(suggestion == null ? "" : $". Did you mean {suggestion}?")}");
            }
        }

        if (self is IDictionary dictionary)
        {
            Type[] arguments = type.IsGenericType ? type.GetGenericArguments() : [typeof(object), typeof(object)];
            object key = Expect(state, 2, arguments[0], "the key") ?? throw new LuauError("the key can't be nil");
            if (pl_type(state, 3) == LuauType.Nil) dictionary.Remove(key);
            else dictionary[key] = Expect(state, 3, arguments[^1], "the value");
            return 0;
        }

        foreach (PropertyInfo indexer in isStatic ? [] : LuauBinding.Of(type).Indexers)
        {
            if (indexer.GetSetMethod() == null || TryConvert(state, 2, indexer.GetIndexParameters()[0].ParameterType, out object? index) == NoMatch) continue;
            // Lists start at 1 in scripts, as Luau's own do.
            if (self is IList && index is int position) index = position - 1;
            indexer.SetValue(self, Expect(state, 3, indexer.PropertyType, "the value"), [index]);
            return 0;
        }
        if (self is Array array && pl_type(state, 2) == LuauType.Number)
        {
            array.SetValue(Expect(state, 3, type.GetElementType()!, "the value"), (int)pl_to_number(state, 2) - 1);
            return 0;
        }
        throw new LuauError($"{type.Name} can't be indexed with {Describe(state, 2)}");
    }

    private int Namecall(nint state, object self)
    {
        if (self is LuauStub) return PushStub(state);

        int atom = -1;
        byte* text = pl_namecall(state, &atom);
        string name = atom >= 0 ? LuauAtoms.Name(atom) : Marshal.PtrToStringUTF8((nint)text)!;

        // A type's functions are called with a dot, but a colon says clearly enough what was meant.
        Type type = self is LuauTypeRef reference ? reference.Type : self.GetType();
        if (self is LuauTypeRef)
        {
            RequireAllowed(type);
            if (name == "new") return Construct(state, self, 2);
            if (IsStubbed(type)) return PushStub(state);
        }

        LuauBinding binding = LuauBinding.Of(type);
        LuauMember? member = self is LuauTypeRef ? binding.Static(name) : binding.Instance(name);
        switch (member?.Kind)
        {
            case MemberKind.Method:
                return Call(state, name, member.Overloads, self is LuauTypeRef ? null : self, 2, type);

            // A field or property holding a delegate.
            case MemberKind.Value when typeof(Delegate).IsAssignableFrom(member.ValueType):
                Delegate function = member.Get!(self is LuauTypeRef ? null : self) as Delegate ?? throw new LuauError($"{type.Name}.{name} is not set");
                return Call(state, name, [.. LuauOverload.Usable([function.GetType().GetMethod("Invoke")!])], function, 2, type);

            case null:
                string? suggestion = binding.Suggest(name, self is LuauTypeRef);
                throw new LuauError($"{type.Name} has no {name}{(suggestion == null ? "" : $". Did you mean {suggestion}?")}");

            default:
                throw new LuauError($"{type.Name}.{name} is not a function");
        }
    }

    private int Construct(nint state, object self, int first)
    {
        if (self is LuauStub) return PushStub(state);
        if (self is Delegate function) return Call(state, "the function", [.. LuauOverload.Usable([function.GetType().GetMethod("Invoke")!])], function, first, function.GetType());
        if (self is not LuauTypeRef reference) throw new LuauError($"{self.GetType().Name} can't be called");
        RequireAllowed(reference.Type);
        return Call(state, "new", LuauBinding.Of(reference.Type).Constructors, null, first, reference.Type);
    }

    private int Operate(nint state, string method, string verb, int operands = 2)
    {
        if (DeclareOnly && (ObjectAt(state, 1) is LuauStub || ObjectAt(state, 2) is LuauStub)) return PushStub(state);

        List<LuauOverload> overloads = [];
        for (int i = 1; i <= operands; i++)
        {
            Type? type = pl_type(state, i) == LuauType.Vector ? typeof(Float3) : ObjectAt(state, i)?.GetType();
            if (type != null && LuauBinding.Of(type).Static(method) is { Kind: MemberKind.Method } found) overloads.AddRange(found.Overloads);
        }
        pl_set_top(state, operands); // A negation is given its operand twice
        if (Bind(state, [.. overloads], 1, out object?[] arguments) is { } overload)
        {
            Push(state, overload.Invoke(null, arguments));
            return 1;
        }
        throw new LuauError(operands == 1 ? $"can't {verb} {Describe(state, 1)}" : $"can't {verb} {Describe(state, 1)} and {Describe(state, 2)}");
    }

    private int Iterate(nint state, object self)
    {
        if (self is not (IEnumerable or LuauStub)) throw new LuauError($"can't loop over {self.GetType().Name}");

        // A collection is copied, so the loop may add to it or remove from it.
        IEnumerator items = self switch
        {
            LuauStub => Array.Empty<object>().GetEnumerator(),
            IDictionary dictionary => Entries(dictionary).GetEnumerator(),
            ICollection collection => collection.Cast<object?>().ToArray().GetEnumerator(),
            _ => ((IEnumerable)self).GetEnumerator(),
        };
        PushFunction(state, (int)Builtin.Step, "next");
        PushObject(state, new LuauIterator(items), shared: false);
        return 2;
    }

    private static List<DictionaryEntry> Entries(IDictionary dictionary)
    {
        // Looped over plainly, a generic dictionary gives its own kind of pair.
        List<DictionaryEntry> entries = [];
        IDictionaryEnumerator each = dictionary.GetEnumerator();
        while (each.MoveNext()) entries.Add(each.Entry);
        return entries;
    }

    private sealed class LuauIterator(IEnumerator items)
    {
        public readonly IEnumerator Items = items;
        public int Position;
    }

    private int StepIterator(nint state)
    {
        var iterator = (LuauIterator)Self(state);
        if (!iterator.Items.MoveNext())
        {
            (iterator.Items as IDisposable)?.Dispose();
            pl_push_nil(state);
            return 1;
        }

        if (iterator.Items.Current is DictionaryEntry entry)
        {
            Push(state, entry.Key);
            Push(state, entry.Value);
        }
        else
        {
            pl_push_number(state, ++iterator.Position);
            Push(state, iterator.Items.Current);
        }
        return 2;
    }

    #endregion

    #region Overloads

    // Calls whichever overload fits the arguments from an index up, and pushes what it returns, then its out parameters.
    private int Call(nint state, string name, LuauOverload[] overloads, object? target, int first, Type type)
    {
        string full = name == "new" ? $"{type.Name}.new" : $"{type.Name}.{name}";
        if (target == null && IsStubbed(type)) return PushStub(state);
        if (name == "new")
        {
            if (typeof(Component).IsAssignableFrom(type)) throw new LuauError($"{type.Name} is a component. Add one with gameObject:AddComponent({type.Name})");
            if (type.IsAbstract) throw new LuauError($"{type.Name} can't be made with new");
            if (type.IsValueType && pl_top(state) < first)
            {
                Push(state, Activator.CreateInstance(type));
                return 1;
            }
        }

        if (Bind(state, overloads, first, out object?[] arguments) is not { } overload) throw new LuauError(Mismatch(state, full, overloads, first));

        object? result = overload.Invoke(target, arguments);
        int count = 0;
        Reserve(state, arguments.Length + 8);
        if (overload.ReturnsValue || name == "new")
        {
            Push(state, result);
            count++;
        }
        for (int i = 0; i < arguments.Length; i++)
        {
            if (!overload.IsReturned(i)) continue;
            Push(state, arguments[i]);
            count++;
        }
        return count;
    }

    private LuauOverload? Bind(nint state, LuauOverload[] overloads, int first, out object?[] arguments)
    {
        LuauOverload? best = null;
        int bestCost = int.MaxValue;
        arguments = [];
        foreach (LuauOverload candidate in overloads)
        {
            LuauOverload overload = candidate;
            int start = first, cost = 0;
            if (candidate.TypeArguments > 0)
            {
                // Costs more than an ordinary overload taking a Type, which is the same call without the generic.
                if (TryConvert(state, start++, typeof(Type), out object? argument) == NoMatch || argument == null) continue;
                if (candidate.Close((Type)argument) is not { } closed) continue;
                overload = closed;
                cost = 5;
            }

            int fit = Fit(state, overload, start, out object?[] values);
            if (fit == NoMatch || fit + cost >= bestCost) continue;
            best = overload;
            bestCost = fit + cost;
            arguments = values;
            if (bestCost == 0) break;
        }
        return best;
    }

    private int Fit(nint state, LuauOverload overload, int first, out object?[] values)
    {
        int given = pl_top(state) - first + 1, cost = 0, next = first;
        values = [];
        if (given < overload.RequiredCount || (overload.ParamsElement == null && given > overload.InputCount)) return NoMatch;

        values = new object?[overload.Parameters.Length];
        for (int i = 0; i < values.Length; i++)
        {
            if (overload.IsOut(i)) continue;
            Type parameter = overload.Parameters[i];

            if (i == values.Length - 1 && overload.ParamsElement is { } element)
            {
                // Either the array itself, or its items one by one.
                if (given == overload.InputCount && TryConvert(state, next, parameter, out values[i]) is not NoMatch and int whole) return cost + whole;
                int count = Math.Max(0, given - overload.InputCount + 1);
                Array items = Array.CreateInstance(element, count);
                for (int j = 0; j < count; j++)
                {
                    int item = TryConvert(state, next + j, element, out object? value);
                    if (item == NoMatch) return NoMatch;
                    items.SetValue(value, j);
                    cost += item;
                }
                values[i] = items;
                return cost + 2;
            }

            bool missing = next - first >= given || pl_type(state, next) == LuauType.Nil;
            if (missing && overload.Infos[i].IsOptional)
            {
                object? value = overload.Infos[i].DefaultValue;
                if (value is null or DBNull or Missing) value = parameter.IsValueType && Nullable.GetUnderlyingType(parameter) == null ? Activator.CreateInstance(parameter) : null;
                else if (parameter.IsEnum && value is not Enum) value = Enum.ToObject(parameter, value);
                values[i] = value;
                cost++; // An overload without the parameter fits better
                next++;
                continue;
            }

            int one = TryConvert(state, next++, parameter, out values[i]);
            if (one == NoMatch) return NoMatch;
            cost += one;
        }
        return cost;
    }

    private string Mismatch(nint state, string name, LuauOverload[] overloads, int first)
    {
        List<string> given = [];
        for (int i = first; i <= pl_top(state); i++) given.Add(Describe(state, i));
        if (overloads.Length == 0) return $"{name} can't be called from a script";
        const int Shown = 6;
        string takes = string.Join("\n  ", overloads.Take(Shown).Select(overload => name + overload));
        return $"{name} can't be called with ({string.Join(", ", given)}). It takes:\n  {takes}{(overloads.Length > Shown ? $"\n  and {overloads.Length - Shown} more" : "")}";
    }

    #endregion
}
