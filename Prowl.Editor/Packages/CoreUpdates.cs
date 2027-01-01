// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

using Prowl.Runtime;

namespace Prowl.Editor.Packages;

/// <param name="ReplacesCopy">Whether the project has a copy of its own, which the update replaces.</param>
public sealed record CoreUpdate(string Name, string From, string To, bool ReplacesCopy = false);

/// <summary>Updates of core packages waiting to be offered when the project is next opened.</summary>
public sealed class CoreUpdates
{
    private sealed class FileModel
    {
        public List<CoreUpdate> Updates { get; set; } = [];
        public Dictionary<string, string> Skipped { get; set; } = [];
    }

    private readonly string _path;

    public CoreUpdates(string libraryFolder) => _path = Path.Combine(libraryFolder, "PendingCoreUpdates.json");

    private FileModel Load()
    {
        try { return File.Exists(_path) ? IndexJson.Read<FileModel>(File.ReadAllText(_path)) : new(); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return new(); }
    }

    private void Save(FileModel model)
    {
        try { PackageJson.WriteAtomic(_path, IndexJson.Write(model)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.LogWarning($"[Packages] Could not save {_path}: {ex.Message}");
        }
    }

    public void Record(IEnumerable<CoreUpdate> updates)
    {
        FileModel model = Load();
        model.Updates = [.. updates];
        Save(model);
    }

    public void Skip(CoreUpdate update)
    {
        FileModel model = Load();
        model.Skipped[update.Name] = update.To;
        Save(model);
    }

    /// <summary>What to offer now: updates found earlier, and packages this editor carries newer, a project's own copies included.</summary>
    public IReadOnlyList<CoreUpdate> Pending(IReadOnlyList<InstalledPackage> installed)
    {
        FileModel model = Load();
        var found = new Dictionary<string, CoreUpdate>(StringComparer.OrdinalIgnoreCase);
        foreach (CoreUpdate update in model.Updates) found[update.Name] = update;

        foreach (InstalledPackage p in installed)
            if (BundledPackages.Current?.Find(p.Name) is { } bundled && BundledPackages.SupportsEngine(bundled.Engine)
                && (p.SourceScheme == "prowl" || IsPlainCopy(p)) && !(found.TryGetValue(p.Name, out CoreUpdate? other) && IsNewer(other.To, bundled.Version)))
                found[p.Name] = new CoreUpdate(p.Name, p.Version, bundled.Version, IsPlainCopy(p));

        // A pinned package is never offered one, nor a version already reached or skipped.
        return [.. found.Values.Where(u => installed.FirstOrDefault(p => p.Name.Equals(u.Name, StringComparison.OrdinalIgnoreCase)) is { Pin: null } p
            && IsNewer(u.To, IsPlainCopy(p) ? VersionOfCopy(p) : p.Resolved)
            && !(model.Skipped.GetValueOrDefault(u.Name) is { } skipped && PackageVersion.ParseOrNull(skipped) is { } passed && passed.Equals(PackageVersion.ParseOrNull(u.To))))];
    }

    private static bool IsNewer(string version, string? than)
        => PackageVersion.ParseOrNull(version) is { } to && PackageVersion.ParseOrNull(than) is { } have && to > have;

    // Put in the project's folder by hand or from disk. One made with Make Local Copy is there to be changed.
    private static bool IsPlainCopy(InstalledPackage p) => p is { Source: PackageSource.Local, State: FolderState.Local, IsLocalCopy: false };

    // A copy of the source names a version only for a hotfix. Without one it is taken for this engine's first.
    private static string VersionOfCopy(InstalledPackage p)
        => p.Version.Length > 0 ? p.Version
            : p.Folder is { } folder && PackageDescriptor.TryRead(folder, out _) is { Hotfix.Length: > 0 } descriptor ? descriptor.Hotfix
            : BundledPackages.EngineVersion;
}
