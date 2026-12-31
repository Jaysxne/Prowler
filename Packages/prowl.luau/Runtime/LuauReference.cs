// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Linq.Expressions;
using System.Reflection;

using Prowl.Runtime.Luau.Native;

namespace Prowl.Runtime.Luau;

/// <summary>A table or function held from .NET. Stops working, quietly, when the scene its script runs in is gone.</summary>
public abstract class LuauReference
{
    internal readonly LuauVm _vm;
    internal readonly int _ref;

    internal LuauReference(LuauVm vm, int reference)
    {
        _vm = vm;
        _ref = reference;
    }

    // On the finalizer thread, where the VM can't be touched.
    ~LuauReference() => _vm?.ReleaseLater(_ref);

    /// <summary>Whether the scene this came from is still running.</summary>
    public bool IsAlive => _vm is { IsClosed: false }; // A hot reload carries this over without its state
}

/// <summary>A Luau table.</summary>
public sealed class LuauTable : LuauReference
{
    internal LuauTable(LuauVm vm, int reference) : base(vm, reference) { }

    /// <summary>A field of the table, not looking at its metatable. Numbers are doubles and vectors Float3.</summary>
    public object? this[string key]
    {
        get => _vm.GetField(this, key);
        set => _vm.SetField(this, key, value);
    }

    /// <summary>An item of the table, the first being 1.</summary>
    public object? this[int index] => _vm.GetItem(this, index);

    /// <summary>How many items the table has as a list.</summary>
    public int Length => _vm.GetLength(this);
}

/// <summary>A Luau function.</summary>
public sealed class LuauFunction : LuauReference
{
    private readonly LuauScript? _owner;

    internal LuauFunction(LuauVm vm, int reference, LuauScript? owner) : base(vm, reference) => _owner = owner;

    /// <summary>
    /// Calls the function and returns its first result. An error in it is logged, and gives null. Does nothing once the
    /// script that made it is gone.
    /// </summary>
    public object? Invoke(params object?[] arguments) => Run(arguments, typeof(object));

    private object? Run(object?[] arguments, Type returnType)
    {
        if (!IsAlive || _owner is { IsDisposed: true }) return Default(returnType);
        if (!_vm.IsOwnThread)
        {
            Debug.LogErrorOnce("Luau.Thread", "A Luau function was called from another thread, which it can't run on. It was skipped.");
            return Default(returnType);
        }
        return _vm.Invoke(this, _owner, arguments, returnType) ?? Default(returnType);
    }

    private static object? Default(Type type) => type.IsValueType && type != typeof(void) ? Activator.CreateInstance(type) : null;

    /// <summary>A delegate that calls this function, or null for a type with parameters scripts can't be given.</summary>
    internal Delegate? ToDelegate(Type type)
    {
        MethodInfo invoke = type.GetMethod("Invoke")!;
        ParameterInfo[] infos = invoke.GetParameters();
        if (!LuauOverload.IsUsable(invoke.ReturnType) || invoke.ReturnType.IsByRef) return null;
        if (Array.Exists(infos, p => p.ParameterType.IsByRef || !LuauOverload.IsUsable(p.ParameterType))) return null;

        ParameterExpression[] parameters = Array.ConvertAll(infos, p => Expression.Parameter(p.ParameterType, p.Name));
        Expression arguments = Expression.NewArrayInit(typeof(object), Array.ConvertAll(parameters, p => Expression.Convert(p, typeof(object))));
        Func<object?[], Type, object?> run = Run;
        Expression call = Expression.Invoke(Expression.Constant(run), arguments, Expression.Constant(invoke.ReturnType));
        Expression body = invoke.ReturnType == typeof(void) ? call : Expression.Convert(call, invoke.ReturnType);
        return Expression.Lambda(type, body, parameters).Compile();
    }
}

/// <summary>An event of an object, as scripts see it: <c>button.OnClick:Connect(function() ... end)</c>.</summary>
public sealed class LuauEvent
{
    private readonly LuauVm _vm;
    private readonly object? _target;
    private readonly EventInfo _event;

    internal LuauEvent(LuauVm vm, object? target, EventInfo info)
    {
        _vm = vm;
        _target = target;
        _event = info;
    }

    /// <summary>Calls a function every time the event happens, until it is disconnected or its script is gone.</summary>
    public LuauConnection Connect(LuauFunction function)
    {
        Delegate handler = function.ToDelegate(_event.EventHandlerType!)
            ?? throw new NotSupportedException($"The event {_event.Name} passes values scripts can't be given.");
        _event.AddEventHandler(_target, handler);
        var connection = new LuauConnection(() => _event.RemoveEventHandler(_target, handler));
        _vm.Own(connection);
        return connection;
    }
}

/// <summary>A function connected to an event.</summary>
public sealed class LuauConnection
{
    private Action? _disconnect;

    internal LuauConnection(Action disconnect) => _disconnect = disconnect;

    public bool Connected => _disconnect != null;

    public void Disconnect()
    {
        Action? disconnect = _disconnect;
        _disconnect = null;
        disconnect?.Invoke();
    }
}

/// <summary>Stands in for whatever a script asks the engine for while only its property list is being read.</summary>
internal sealed class LuauStub
{
    public static readonly LuauStub Instance = new();
}

/// <summary>An error for the script that is running to see, with a message that needs no .NET type or stack.</summary>
internal sealed class LuauError(string message) : Exception(message);
