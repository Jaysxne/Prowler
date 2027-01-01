// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using Prowl.Echo;
using Prowl.Ember;
using Prowl.PaperUI;

namespace Prowl.Runtime.Luau;

/// <summary>A property of a script set on one object. References have fields of their own, so scenes and prefabs track them.</summary>
public sealed class LuauPropertyValue
{
    public string Name = "";
    public object? Value;
    public EngineObject? Reference;

    /// <summary>The objects of a list, null where none is picked yet. Null for anything but a list.</summary>
    public List<EngineObject?>? References;
}

/// <summary>
/// Runs a <see cref="LuauScriptAsset"/> on an object. The script returns a table whose functions are named after the
/// callbacks a C# component has, such as <c>Start</c> and <c>Update</c>.
/// </summary>
[AddComponentMenu("Scripting/Luau Script", "\uf121")]
[ComponentIcon("\uf121")]
public sealed class LuauScript : Component
{
    [SerializeField] private LuauScriptAsset? _script;
    [SerializeField, HideInInspector] private List<LuauPropertyValue> _values = [];

    [SerializeIgnore, ReloadIgnore] private LuauInstance? _instance;
    [SerializeIgnore, ReloadIgnore] private bool _failed;
    [SerializeIgnore] private bool _running;

    // Kept, as an object being destroyed can no longer say which scene it is in.
    [SerializeIgnore] private LuauWorld? _world;

    /// <summary>The script this runs. Setting it while running stops the old one and starts the new one.</summary>
    public LuauScriptAsset? Script
    {
        get => _script;
        set
        {
            if (ReferenceEquals(_script, value)) return;
            bool running = _running;
            if (running) StopScript();
            Drop();
            _script = value;
            if (running) StartScript();
        }
    }

    /// <summary>Whether the script is loaded and live on this object.</summary>
    public bool IsLive => _instance is { IsUsable: true };

    /// <summary>A field of the running script, or of its properties while it isn't running.</summary>
    public object? Get(string name)
    {
        if (_instance is { IsUsable: true } instance) return instance.Table[name];
        LuauProperty? property = Property(name);
        LuauPropertyValue? value = Find(name);
        if (property is { IsList: true }) return ListOf(property, value is { References: { } items } ? items : []);
        if (value == null || !Fits(value)) return property?.Default;
        return value.References ?? (ReferenceEquals(value.Reference, null) ? value.Value : value.Reference);
    }

    /// <summary>What a list has now, for the inspector: with the places nothing is picked for, unless the running script changed it.</summary>
    internal IList GetList(LuauProperty property)
    {
        List<EngineObject?> set = Find(property.Name)?.References ?? [];
        if (_instance is { IsUsable: true } instance)
        {
            List<EngineObject?> now = [];
            if (instance.Table[property.Name] is LuauTable table)
                for (int i = 1; i <= table.Length; i++) now.Add(table[i] as EngineObject);
            if (!now.SequenceEqual(set.Where(item => Holds(property, item)), ReferenceEqualityComparer.Instance)) set = now;
        }
        return ListOf(property, set);
    }

    private static IList ListOf(LuauProperty property, List<EngineObject?> items)
    {
        if (property.Type is not { } type) return new List<EngineObject?>(items);
        var list = (IList)Activator.CreateInstance(type)!;
        foreach (EngineObject? item in items) list.Add(Holds(property, item) ? item : null);
        return list;
    }

    private static bool Holds(LuauProperty property, EngineObject? item) => item.IsValid() && property.ItemType?.IsInstanceOfType(item) != false;

    /// <summary>
    /// Sets a property on this object, in the running script too if there is one. A list takes any array or list of
    /// objects, and the script gets those that exist.
    /// </summary>
    public void Set(string name, object? value)
    {
        LuauPropertyValue? entry = Find(name);
        if (entry == null) _values.Add(entry = new LuauPropertyValue { Name = name });
        entry.Reference = value as EngineObject;
        entry.References = value is IEnumerable<EngineObject?> items and not EngineObject ? [.. items]
            : value == null && Property(name) is { IsList: true } ? [] : null;
        entry.Value = value is EngineObject || entry.References != null ? null : RuntimeHelpers.GetObjectValue(value);
        if (_instance is { IsUsable: true } instance) instance.Apply(entry);
    }

    /// <summary>Whether a property was set on this object, rather than being as the script has it.</summary>
    public bool IsSet(string name) => Find(name) != null;

    /// <summary>Puts a property back to what the script says.</summary>
    public void Reset(string name)
    {
        if (_values.RemoveAll(value => value.Name == name) == 0) return;
        if (_instance is not { IsUsable: true } instance) return;
        LuauProperty? property = Property(name);
        instance.Table[name] = property is { IsList: true } ? instance.Vm.NewList([]) : RuntimeHelpers.GetObjectValue(property?.Default);
    }

    /// <summary>
    /// Calls a function of the script with this object as self, and returns its first result. Null if the script isn't
    /// running, has no such function, or fails, which is logged.
    /// </summary>
    public object? Call(string function, params object?[] arguments) => GetInstance()?.Call(function, arguments);

    private LuauPropertyValue? Find(string name) => _values.Find(value => value.Name == name);

    private LuauProperty? Property(string name) => _script.IsValid() ? _script!.Properties.FirstOrDefault(property => property.Name == name) : null;

    internal IEnumerable<LuauPropertyValue> Values => _values;

    /// <summary>Whether a value is a list where the script now wants one, and isn't where it doesn't.</summary>
    internal bool Fits(LuauPropertyValue value) => Property(value.Name) is not { } property || property.IsList == (value.References != null);

    /// <summary>The objects of a list that are there and of its type, as a Luau list can't have gaps.</summary>
    internal List<EngineObject> Filled(LuauPropertyValue value)
    {
        LuauProperty? property = Property(value.Name);
        return [.. value.References!.Where(item => property == null ? item.IsValid() : Holds(property, item)).Select(item => item!)];
    }

    #region Running

    /// <summary>The running script, made now if this object is in a playing world and it can be.</summary>
    internal LuauInstance? GetInstance()
    {
        if (_instance is { IsUsable: true }) return _instance;
        if (_failed || _script.IsNotValid() || !IsInPlayingWorld || !Scene.TryGetModule(out LuauWorld? world)) return null;
        _instance = world.Create(this, _script!);
        _failed = _instance == null;
        return _instance;
    }

    private void Drop()
    {
        if (_instance is { IsUsable: true } instance) instance.Vm.Disown(this);
        _instance = null;
        _failed = false;
    }

    private void StartScript()
    {
        _running = true;
        GetInstance()?.Spawn(LuauCallback.OnEnable);
        if (HasStarted) _instance?.Spawn(LuauCallback.Start);
    }

    private void StopScript()
    {
        Run(LuauCallback.OnDisable);
        _running = false;
    }

    /// <summary>Starts the script over: one that failed before, or one whose state is gone.</summary>
    internal void Restart()
    {
        Drop();
        if (_running) StartScript();
    }

    private void Run(LuauCallback callback, double? seconds = null, object? argument = null) => _instance?.Run(callback, seconds, argument);

    private void Spawn(LuauCallback callback, object? argument = null) => _instance?.Spawn(callback, argument);

    public override void OnEnable()
    {
        _running = true;
        Scene.TryGetModule(out LuauWorld? world);
        if (!ReferenceEquals(world, _world)) Drop(); // Moved from another scene, whose scripts have their own state
        _world = world;
        world?.Add(this);
        GetInstance()?.Spawn(LuauCallback.OnEnable);
    }

    public override void OnDisable()
    {
        StopScript();
        _world?.Remove(this);
    }

    protected override void OnDispose()
    {
        Run(LuauCallback.OnDispose);
        Drop();
        base.OnDispose();
    }

    // Edits made without going through Set, such as an undo.
    public override void OnValidate()
    {
        if (_instance is not { IsUsable: true } instance) return;
        foreach (LuauPropertyValue value in _values) instance.Apply(value);
    }

    public override void Start() => Spawn(LuauCallback.Start);
    public override void Update() => Run(LuauCallback.Update, Time.DeltaTime);
    public override void LateUpdate() => Run(LuauCallback.LateUpdate, Time.DeltaTime);
    public override void FixedUpdate() => Run(LuauCallback.FixedUpdate, Time.FixedDeltaTime);
    public override void DrawGizmos() => Run(LuauCallback.DrawGizmos);
    public override void OnGui(Paper paper) => Run(LuauCallback.OnGui, argument: paper);

    public override void OnCollisionBegin(Collision collision) => Spawn(LuauCallback.OnCollisionBegin, collision);
    public override void OnCollisionStay(Collision collision) => Run(LuauCallback.OnCollisionStay, argument: collision);
    public override void OnCollisionEnd(Collision collision) => Spawn(LuauCallback.OnCollisionEnd, collision);
    public override void OnTriggerEnter(Rigidbody3D other) => Spawn(LuauCallback.OnTriggerEnter, other);
    public override void OnTriggerStay(Rigidbody3D other) => Run(LuauCallback.OnTriggerStay, argument: other);
    public override void OnTriggerExit(Rigidbody3D other) => Spawn(LuauCallback.OnTriggerExit, other);
    public override void OnCharacterEnter(CharacterController character) => Spawn(LuauCallback.OnCharacterEnter, character);
    public override void OnCharacterStay(CharacterController character) => Run(LuauCallback.OnCharacterStay, argument: character);
    public override void OnCharacterExit(CharacterController character) => Spawn(LuauCallback.OnCharacterExit, character);

    #endregion
}
