// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

using Prowl.Ember;
using Prowl.Runtime.Luau;
using Prowl.Runtime.Resources;

[assembly: Prowl.Runtime.EngineModule(typeof(LuauModule))]

namespace Prowl.Runtime.Luau;

/// <summary>Plugs Luau into the engine.</summary>
public sealed class LuauModule : EngineModule
{
    public override void Initialize() => RuntimeImporters.Register(new LuauRuntimeImporter());

    // Also before a hot reload replaces this package's own assembly, which native code must not call into after.
    public override void Shutdown() => LuauVm.CloseAll();

    public override SceneModule CreateSceneModule(Scene scene) => new LuauWorld();
}

/// <summary>Loads <c>.luau</c> files from a folder or zip mounted while the game runs, such as a mod's.</summary>
public sealed class LuauRuntimeImporter : RuntimeImporter
{
    public override IReadOnlyList<string> Extensions { get; } = [".luau"];

    public override Type AssetType => typeof(LuauScriptAsset);

    public override void Import(RuntimeImportContext context)
    {
        LuauScriptAsset script = LuauScriptAsset.FromSource(System.IO.Path.GetFileNameWithoutExtension(context.Path), context.ReadAllText(),
            name => context.Find<LuauScriptAsset>(name) is { } found ? found.AssetID : Guid.Empty);
        context.SetMain(script);
        if (script.Error.Length > 0) Debug.LogError(script.Error);
    }
}

internal enum LuauCallback
{
    OnEnable, Start, Update, LateUpdate, FixedUpdate, OnDisable, OnDispose, DrawGizmos, OnGui,
    OnCollisionBegin, OnCollisionStay, OnCollisionEnd, OnTriggerEnter, OnTriggerStay, OnTriggerExit,
    OnCharacterEnter, OnCharacterStay, OnCharacterExit,
}

/// <summary>A script's table on one object, with the functions the engine calls on it.</summary>
[ReloadIgnore]
internal sealed class LuauInstance
{
    private static readonly string[] s_names = Enum.GetNames<LuauCallback>();

    private readonly LuauScript _owner;
    private readonly LuauFunction?[] _functions = new LuauFunction?[s_names.Length];

    public LuauVm Vm { get; }
    public LuauTable Table { get; }
    public string Key { get; }

    public LuauInstance(LuauVm vm, LuauScript owner, string key)
    {
        Vm = vm;
        Key = key;
        _owner = owner;
        object? type = vm.Bootstrap("class", null, key);
        Table = (LuauTable)vm.Bootstrap("instance", owner, type, owner)!;
        FindFunctions(type);
        foreach (LuauPropertyValue value in owner.Values) Apply(value);
    }

    public bool IsUsable => !Vm.IsClosed;

    public static bool IsCallback(string name) => Array.IndexOf(s_names, name) >= 0;

    private void FindFunctions(object? type)
    {
        for (int i = 0; i < s_names.Length; i++) _functions[i] = Vm.Bootstrap("method", null, type, s_names[i]) as LuauFunction;
    }

    /// <summary>Moves on to the script's new functions, keeping everything the object has in its fields.</summary>
    public void Rebind()
    {
        object? type = Vm.Bootstrap("class", null, Key);
        Vm.Bootstrap("rebind", _owner, Table, type);
        FindFunctions(type);
    }

    public void Apply(LuauPropertyValue value)
    {
        if (!_owner.Fits(value)) return; // The script has since made it a list, or no longer one
        Table[value.Name] = value.References != null ? Vm.NewList(_owner.Filled(value))
            : ReferenceEquals(value.Reference, null) ? System.Runtime.CompilerServices.RuntimeHelpers.GetObjectValue(value.Value) : value.Reference;
    }

    /// <summary>Calls a function directly, for ones run too often to give each call a thread. They can't wait.</summary>
    public void Run(LuauCallback callback, double? seconds, object? argument)
    {
        if (_functions[(int)callback] is { } function && IsUsable) Vm.Callback(function, Table, _owner, seconds, argument);
    }

    /// <summary>Calls a function on a thread of its own, so it can wait.</summary>
    public void Spawn(LuauCallback callback, object? argument = null)
    {
        if (_functions[(int)callback] is not { } function || !IsUsable) return;
        try { Vm.Bootstrap("spawn", _owner, function, Table, argument); }
        catch (LuauError error) { Vm.Report(_owner, error.Message); }
    }

    public object? Call(string name, object?[] arguments)
    {
        if (Vm.Bootstrap("method", null, Vm.Bootstrap("class", null, Key), name) is not LuauFunction function)
        {
            Vm.Report(_owner, $"{Key} has no function {name}");
            return null;
        }
        return Vm.Invoke(function, _owner, [Table, .. arguments], typeof(object));
    }
}

/// <summary>The scripts of one scene. They share one Luau state, made when the first needs it.</summary>
public sealed class LuauWorld : SceneModule, ILuauHost, IReloadAware
{
    [ReloadIgnore] private LuauVm? _vm;
    private readonly Dictionary<string, LuauScriptAsset> _assets = [];
    private readonly List<LuauScript> _scripts = [];
    private readonly HashSet<LuauScriptAsset> _changed = [];

    public LuauWorld() => AssetDatabase.Reloaded += OnReloaded;

    /// <summary>How much memory the scene's scripts use.</summary>
    public int MemoryKilobytes => _vm?.MemoryKilobytes ?? 0;

    /// <summary>The state itself, for tests.</summary>
    internal LuauVm? Vm => _vm;

    internal void Add(LuauScript script)
    {
        if (!_scripts.Contains(script)) _scripts.Add(script);
    }

    internal void Remove(LuauScript script) => _scripts.Remove(script);

    internal LuauInstance? Create(LuauScript script, LuauScriptAsset asset)
    {
        if (_vm is { IsClosed: true }) Close();
        _vm ??= new LuauVm(this);
        try { return new LuauInstance(_vm, script, KeyOf(asset)); }
        catch (LuauError error)
        {
            _vm.Report(script, error.Message);
            return null;
        }
    }

    public override void BeforeUpdate()
    {
        // A hot reload of the game's C# reloads this package with it, which closes the state, so every script starts over.
        if (_vm is null or { IsClosed: true })
        {
            Close();
            foreach (LuauScript script in _scripts.ToArray()) script.Restart();
        }

        if (_changed.Count > 0) ApplyChanges();
        _vm?.Step(Scene.Clock.DeltaTime);
    }

    private void OnReloaded(Asset asset, ReloadReason reason)
    {
        if (asset is LuauScriptAsset script && _vm != null)
            lock (_changed) _changed.Add(script);
    }

    // A changed file takes effect in the running game. One with a mistake in it changes nothing until that is fixed.
    private void ApplyChanges()
    {
        LuauScriptAsset[] changed;
        lock (_changed)
        {
            changed = [.. _changed];
            _changed.Clear();
        }

        foreach (LuauScriptAsset asset in changed)
        {
            if (_vm == null || asset.Error.Length > 0) continue;
            try
            {
                var reloaded = (LuauTable)_vm.Bootstrap("reload", null, KeyOf(asset))!;
                var keys = new HashSet<string>();
                for (int i = 1; i <= reloaded.Length; i++) keys.Add((string)reloaded[i]!);
                foreach (LuauScript script in _scripts.ToArray())
                    if (script.IsLive && script.GetInstance() is { } instance && keys.Contains(instance.Key)) instance.Rebind();
            }
            catch (LuauError error) { _vm.Report(null, error.Message); }
        }

        // Ones that couldn't start may be able to now.
        foreach (LuauScript script in _scripts.ToArray())
            if (!script.IsLive) script.Restart();
    }

    void IReloadAware.OnReloadDetach(ReloadState state) => _vm?.Close();

    private void Close()
    {
        _vm?.Close();
        _vm = null;
        _assets.Clear();
    }

    public override void Dispose()
    {
        AssetDatabase.Reloaded -= OnReloaded;
        Close();
    }

    private string KeyOf(LuauScriptAsset asset)
    {
        string key = $"{asset.ChunkName}#{asset.InstanceID}";
        _assets[key] = asset;
        return key;
    }

    string? ILuauHost.ResolveModule(string requester, string name, out string error)
    {
        LuauScriptAsset? module = _assets[requester].FindModule(name);
        error = module.IsValid() ? "" : $"there is no script at {name}";
        return module.IsValid() ? KeyOf(module!) : null;
    }

    (string Chunk, string Source) ILuauHost.ReadModule(string key) => (_assets[key].ChunkName, _assets[key].Source);
}
