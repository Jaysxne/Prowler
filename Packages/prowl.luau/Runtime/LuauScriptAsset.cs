// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using Prowl.Echo;
using Prowl.Vector;

namespace Prowl.Runtime.Luau;

/// <summary>One of the values a script lists in its <c>Properties</c>, to be set per object in the inspector.</summary>
public sealed class LuauProperty
{
    /// <summary>The name, as the script reads it from self.</summary>
    public string Name = "";

    /// <summary>The full name of the type it holds, or holds a list of.</summary>
    public string TypeName = "";

    /// <summary>Whether it holds a list, written as <c>{ GameObject }</c>.</summary>
    public bool IsList;

    /// <summary>What it is until set. Null for a reference, and for a list, which is empty until then.</summary>
    public object? Default;

    /// <summary>The type it holds, a <see cref="List{T}"/> for a list. Null if there is no such type any more.</summary>
    public Type? Type => ItemType is { } type && IsList ? typeof(List<>).MakeGenericType(type) : ItemType;

    /// <summary>The type it holds, or that its list does.</summary>
    public Type? ItemType => TypeName switch
    {
        "number" => typeof(double),
        "string" => typeof(string),
        "boolean" => typeof(bool),
        _ => LuauTypes.Find(TypeName),
    };

    /// <summary>Whether it refers to an object or asset rather than holding a value.</summary>
    public bool IsReference => !IsList && ItemType is { } type && typeof(EngineObject).IsAssignableFrom(type);
}

/// <summary>Another script that one requires, by the name it uses.</summary>
public sealed class LuauModuleLink
{
    public string Name = "";
    public Guid Script;
}

/// <summary>
/// A <c>.luau</c> file. Put one on an object with a <see cref="LuauScript"/>, or use it from other scripts through
/// <c>require</c>.
/// </summary>
public sealed partial class LuauScriptAsset : Asset, ILuauHost
{
    [SerializeField] private string _source = "";
    [SerializeField] private string _error = "";
    [SerializeField] private string _propertyError = "";
    [SerializeField] private List<LuauProperty> _properties = [];
    [SerializeField] private List<LuauModuleLink> _modules = [];

    [SerializeIgnore] private Dictionary<string, LuauScriptAsset>? _added;

    public LuauScriptAsset() { }

    /// <summary>Makes a script from source, for one that isn't a file in the project.</summary>
    /// <param name="name">What errors call it, and <c>getscript</c> finds it by.</param>
    /// <param name="source">The script.</param>
    /// <param name="findModule">Finds the asset a name in a <c>require</c> means, for an importer. Null to add them with <see cref="AddModule"/>.</param>
    public static LuauScriptAsset FromSource(string name, string source, Func<string, Guid>? findModule = null)
    {
        var script = new LuauScriptAsset { Name = name };
        script._source = source;
        script.ReadDeclarations();
        if (findModule != null)
            foreach (string module in RequiredNames(source))
                if (findModule(module) is var guid && guid != Guid.Empty)
                    script._modules.Add(new LuauModuleLink { Name = module, Script = guid });
        return script;
    }

    public string Source { get { EnsureLoaded(); return _source; } }

    /// <summary>The mistake in how the script is written that stops it from running, or empty.</summary>
    public string Error { get { EnsureLoaded(); return _error; } }

    /// <summary>
    /// Why the script's properties couldn't be read, or empty. They are read with an engine that does nothing, so a
    /// script that needs an answer from it outside its functions can fail here and still run.
    /// </summary>
    public string PropertyError { get { EnsureLoaded(); return _propertyError; } }

    /// <summary>What the script lists in its <c>Properties</c>, in the order it does.</summary>
    public IReadOnlyList<LuauProperty> Properties { get { EnsureLoaded(); return _properties; } }

    /// <summary>The scripts this one requires.</summary>
    public IReadOnlyList<LuauModuleLink> Modules { get { EnsureLoaded(); return _modules; } }

    /// <summary>Makes a script available to this one's <c>require</c> under a name.</summary>
    public void AddModule(string name, LuauScriptAsset script) => (_added ??= [])[name] = script;

    /// <summary>The script a name in this one's <c>require</c> means, or null.</summary>
    internal LuauScriptAsset? FindModule(string name)
    {
        if (_added?.GetValueOrDefault(name) is { } added) return added;
        foreach (LuauModuleLink link in Modules)
            if (link.Name == name) return AssetDatabase.Load<LuauScriptAsset>(link.Script);
        return null;
    }

    /// <summary>The names a script passes to <c>require</c> as plain text.</summary>
    public static IEnumerable<string> RequiredNames(string source)
        => Require().Matches(source).Select(match => match.Groups[1].Value).Distinct();

    /// <summary>
    /// The paths a name in a <c>require</c> can mean, best first: beside the script that says it, then from the root.
    /// </summary>
    public static IEnumerable<string> CandidatePaths(string script, string name)
    {
        const string Extension = ".luau";
        string file = name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) ? name : name + Extension;
        yield return AssetFileSource.Combine(script, file);
        if (!name.StartsWith('.')) yield return AssetFileSource.Combine("", file);
    }

    [GeneratedRegex("""\brequire\s*\(?\s*["']([^"'\r\n]+)["']""")]
    private static partial Regex Require();

    protected override long EstimateBytes() => _source.Length * 2L;

    // Runs the script with an engine that does nothing, to see what it returns.
    private void ReadDeclarations()
    {
        LuauVm? vm = null;
        try
        {
            vm = new LuauVm(this, declareOnly: true) { TimeLimit = 2 };
            _error = vm.Check(ChunkName, _source) ?? "";
            if (_error.Length > 0) return;

            // A module can return anything, and only a table can have properties.
            if (vm.Bootstrap("module", null, "") is not LuauTable declared || vm.Bootstrap("properties", null, declared) is not LuauTable properties) return;

            foreach (string name in vm.Keys(properties))
            {
                object? item = vm.Bootstrap("item", null, properties, name);
                if (Describe(name, item ?? properties[name]) is not { } property) continue;
                property.IsList = item != null;
                _properties.Add(property);
            }

            // A table keeps no order, so the source gives it.
            int start = Math.Max(0, _source.IndexOf("Properties", StringComparison.Ordinal));
            _properties = [.. _properties.OrderBy(property => Regex.Match(_source[start..], $@"\b{Regex.Escape(property.Name)}\b\s*=") is { Success: true } match ? match.Index : int.MaxValue)
                .ThenBy(property => property.Name, StringComparer.Ordinal)];
        }
        catch (LuauError error)
        {
            _propertyError = error.Message;
        }
        finally
        {
            vm?.Close();
        }
    }

    private static LuauProperty? Describe(string name, object? value) => value switch
    {
        double => new LuauProperty { Name = name, TypeName = "number", Default = value },
        string => new LuauProperty { Name = name, TypeName = "string", Default = value },
        bool => new LuauProperty { Name = name, TypeName = "boolean", Default = value },
        Type type when typeof(EngineObject).IsAssignableFrom(type) => new LuauProperty { Name = name, TypeName = type.FullName!.Replace('+', '.') },
        ValueType when LuauTypes.IsAllowed(value.GetType()) => new LuauProperty { Name = name, TypeName = value.GetType().FullName!.Replace('+', '.'), Default = value },
        _ => null, // Other tables and the like start out as the script says, and have nothing to edit them with
    };

    string? ILuauHost.ResolveModule(string requester, string name, out string error)
    {
        error = "";
        return null;
    }

    (string Chunk, string Source) ILuauHost.ReadModule(string key) => (ChunkName, _source);

    /// <summary>What errors call the script.</summary>
    internal string ChunkName => AssetPath.Length > 0 ? AssetPath : Name;
}
