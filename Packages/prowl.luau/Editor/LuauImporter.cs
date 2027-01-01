// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Prowl.Editor.Core;
using Prowl.Editor.GUI.Registries;
using Prowl.Editor.Luau;
using Prowl.Runtime;
using Prowl.Runtime.Luau;

namespace Prowl.Editor.Importers;

/// <summary>Imports <c>.luau</c> files as <see cref="LuauScriptAsset"/>.</summary>
[ImporterFor(Extension)]
public sealed class LuauImporter : AssetImporter
{
    public const string Extension = ".luau";

    public override int Version => 1;

    public override bool Import(ImportContext ctx)
    {
        // The path in the project, for errors to say. A file outside it, such as a package's, is found by its GUID.
        string path = EditorAssetBackend.Instance?.GuidToPath(ctx.AssetGuid) ?? Path.GetFileName(ctx.AbsolutePath);
        LuauScriptAsset script = LuauScriptAsset.FromSource(ctx.FileName, File.ReadAllText(ctx.AbsolutePath), name => Resolve(path, name));
        foreach (LuauModuleLink module in script.Modules) ctx.AddDependency(module.Script);
        ctx.SetMainAsset(script);

        // Said here as well as in OnChanged, which isn't told of a file imported by itself, such as one saved in the editor.
        LuauWorkspace.OnScriptsChanged();
        LuauProblems.Request();

        // Imported all the same. An object keeps its script and what is set on it while a mistake is fixed.
        if (script.Error.Length > 0) Debug.LogError($"{path}: {script.Error}");
        else if (script.PropertyError.Length > 0) Debug.LogWarning($"{path}: its properties can't be shown in the inspector. {script.PropertyError}");
        return true;
    }

    /// <summary>The script a name in a <c>require</c> means, or empty.</summary>
    internal static Guid Resolve(string script, string name)
    {
        if (EditorAssetBackend.Instance is not { } assets) return Guid.Empty;
        return LuauScriptAsset.CandidatePaths(script, name).Select(assets.PathToGuid).FirstOrDefault(guid => guid != Guid.Empty);
    }

    // Detached first: hot reload carries old subscriptions over.
    [InitializeOnLoad]
    private static void Register()
    {
        EditorRegistries.RegisterFileIcon(Extension, Theming.EditorIcons.FileCode);
        AssetTypeStyles.Register(Extension, new AssetTypeStyle { Badge = "LUAU", Color = System.Drawing.Color.FromArgb(96, 165, 250) });
        EditorAssetBackend.OnAssetMoved -= OnMoved;
        EditorAssetBackend.OnAssetMoved += OnMoved;
        Watch();
        Relink(retry: true); // Properties that name the project's C# types can only be read once it has compiled
        EditorApplication.RunOnMainThread(ImportEarlier);
        LuauProblems.Request();
    }

    // Scripts found before this package first loaded were taken for files of no known kind.
    private static void ImportEarlier()
    {
        if (EditorAssetBackend.Instance is { } assets && assets.GetAllEntries().Any(entry => IsScript(entry.Path) && entry.ImporterType != nameof(LuauImporter)))
            assets.Refresh();
    }

    /// <summary>Follows changes in the open project's scripts.</summary>
    internal static void Watch()
    {
        if (EditorAssetBackend.Instance is not { } assets) return;
        assets.OnAssetsImported -= OnChanged;
        assets.OnAssetsImported += OnChanged;
        assets.OnAssetsDeleted -= OnChanged;
        assets.OnAssetsDeleted += OnChanged;
    }

    private static void OnMoved(string from, string to) => OnChanged([from, to]);

    private static void OnChanged(string[] paths)
    {
        if (!paths.Any(IsScript)) return;
        LuauWorkspace.OnScriptsChanged();
        Relink();
        LuauProblems.Request();
    }

    private static bool IsScript(string path) => path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether an asset is a script this has imported.</summary>
    internal static bool IsImported(AssetEntry entry) => IsScript(entry.Path) && entry.ImporterType == nameof(LuauImporter);

    private static bool s_relinking;

    /// <summary>Imports again every script whose requires now lead somewhere else, as a file they name came, went or moved.</summary>
    /// <param name="retry">Whether to import ones whose properties couldn't be read again too.</param>
    internal static void Relink(bool retry = false)
    {
        if (EditorAssetBackend.Instance is not { } assets || s_relinking) return;
        s_relinking = true;
        try
        {
            foreach (AssetEntry entry in assets.GetAllEntries().Where(IsImported).ToArray())
            {
                if (AssetDatabase.Load<LuauScriptAsset>(entry.Guid) is not { } script) continue;
                Dictionary<string, Guid> now = LuauScriptAsset.RequiredNames(script.Source).Select(name => (Name: name, Guid: Resolve(entry.Path, name)))
                    .Where(link => link.Guid != Guid.Empty).ToDictionary(link => link.Name, link => link.Guid);
                if ((retry && script.PropertyError.Length > 0) || now.Count != script.Modules.Count || script.Modules.Any(link => now.GetValueOrDefault(link.Name) != link.Script)) assets.Reimport(entry.Guid);
            }
        }
        finally { s_relinking = false; }
    }
}
