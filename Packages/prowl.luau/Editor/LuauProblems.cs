// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Editor.Core;
using Prowl.Editor.Importers;
using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Scripting;
using Prowl.Ember;
using Prowl.Runtime;
using Prowl.Runtime.Luau;

namespace Prowl.Editor.Luau;

/// <summary>
/// Checks the project's scripts for mistakes in the background, whenever one of them or the C# they use changes, and warns of
/// new ones in the Console. They run all the same, as Luau finds out for itself what a value is.
/// </summary>
internal static class LuauProblems
{
    private const int MaxLogged = 50;

    /// <summary>What a check needs of a script, taken on the main thread.</summary>
    internal sealed record Script(string Path, string Source, IReadOnlyList<LuauProperty> Properties, Dictionary<string, string> Modules, bool CanRun);

    private static IReadOnlyList<LuauDiagnostic> s_found = [];
    private static int s_requests;
    [ReloadIgnore] private static int s_isRunning;
    [ReloadIgnore] private static readonly Lock s_defining = new();
    [ReloadIgnore] private static LuauDefinitions? s_definitions;
    [ReloadIgnore] private static int s_definedFor;

    /// <summary>The mistakes in a script as of the last check.</summary>
    public static IEnumerable<LuauDiagnostic> In(string path) => s_found.Where(found => found.Path == path);

    /// <summary>Has the scripts checked soon. Asking again before that adds nothing.</summary>
    public static void Request()
    {
        if (EditorApplication.Instance == null || Program.BuildMode) return;
        Interlocked.Increment(ref s_requests);
        if (Interlocked.Exchange(ref s_isRunning, 1) == 0) _ = Task.Run(RunAsync);
    }

    private static async Task RunAsync()
    {
        const int SettleMilliseconds = 300; // Files often change together
        int handled = Volatile.Read(ref s_requests);
        try
        {
            do
            {
                // Scripts often change along with the C# they use, which has to be compiled before they can be told wrong.
                do await Task.Delay(SettleMilliseconds);
                while (IsCurrent() && (ScriptAssemblyManager.IsCompiling || EditorAssetBackend.Instance == null));
                handled = Volatile.Read(ref s_requests);
                List<Script> scripts = [];
                EditorApplication.RunOnMainThread(() =>
                {
                    if (IsCurrent())
                    {
                        LuauImporter.Watch(); // There were no assets to watch yet when the project opened
                        LuauImporter.Relink();
                    }
                    scripts = Collect();
                });
                IReadOnlyList<LuauDiagnostic> found = scripts.Count == 0 ? [] : Check(scripts);
                EditorApplication.RunOnMainThread(() => Show(found));
                if (scripts.Count > 0 && IsCurrent() && Project.Current is { } project) LuauLanguageServer.Update(project.RootPath);
            }
            while (IsCurrent() && handled != Volatile.Read(ref s_requests));
        }
        catch (OperationCanceledException) { } // The editor is closing
        catch (Exception ex) { Debug.LogWarning($"Luau scripts can't be checked for mistakes, though they still run. {ex.Message}"); }
        finally { Volatile.Write(ref s_isRunning, 0); }

        // One that came as this was ending found it still running.
        if (IsCurrent() && handled != Volatile.Read(ref s_requests) && Interlocked.Exchange(ref s_isRunning, 1) == 0) _ = Task.Run(RunAsync);
    }

    /// <summary>Checks the project's scripts now, and returns the mistakes.</summary>
    internal static IReadOnlyList<LuauDiagnostic> CheckNow() => Check(Collect());

    // Whether this is still the build in use, and not one that a recompile replaced while it was checking.
    private static bool IsCurrent() => RuntimeUtils.AssemblySource().Contains(typeof(LuauProblems).Assembly);

    /// <summary>The project's scripts as they are saved. For the main thread.</summary>
    internal static List<Script> Collect()
    {
        if (!IsCurrent() || EditorAssetBackend.Instance is not { } assets) return [];
        var scripts = new List<Script>();
        foreach (AssetEntry entry in assets.GetAllEntries().Where(LuauImporter.IsImported).ToArray())
        {
            if (AssetDatabase.Load<LuauScriptAsset>(entry.Guid) is not { } script) continue;
            var modules = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (LuauModuleLink link in script.Modules)
                if (assets.GuidToPath(link.Script) is { } path) modules[link.Name] = path;
            scripts.Add(new Script(entry.Path, script.Source, script.Properties, modules, script.Error.Length == 0));
        }
        return scripts;
    }

    /// <summary>A script as it is being written, with what is known of it from when it was saved. For the main thread.</summary>
    internal static Script Unsaved(string path, string source, Script? saved)
    {
        if (saved != null && saved.Source == source) return saved;
        var modules = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string name in LuauScriptAsset.RequiredNames(source))
            if (LuauImporter.Resolve(path, name) is var guid && guid != Guid.Empty && EditorAssetBackend.Instance?.GuidToPath(guid) is { } module) modules[name] = module;
        return new Script(path, source, saved?.Properties ?? [], modules, CanRun: true);
    }

    /// <summary>The types scripts can use now. Takes a while when the C# they come from has changed, and can run on any thread.</summary>
    internal static LuauDefinitions Definitions()
    {
        lock (s_defining)
        {
            int build = LuauTypes.LoadedAssemblies();
            if (s_definitions is { } known && s_definedFor == build) return known;
            s_definedFor = build;
            return s_definitions = new LuauDefinitions();
        }
    }

    /// <summary>Scripts as the checker takes them.</summary>
    internal static LuauCheckedScript[] Describe(IEnumerable<Script> scripts, LuauDefinitions definitions)
        => [.. scripts.Select(script => new LuauCheckedScript(script.Path, script.Source,
            string.Concat(script.Properties.Select(property => $"{property.Name}:{definitions.PropertyType(property) ?? "any"}\n")), script.Modules))];

    private static IReadOnlyList<LuauDiagnostic> Check(List<Script> scripts)
    {
        LuauDefinitions definitions = Definitions();
        // One that can't be read at all has had its own error since it was imported.
        HashSet<string> broken = [.. scripts.Where(script => !script.CanRun).Select(script => script.Path)];
        return [.. LuauTypeChecker.Check(definitions, Describe(scripts, definitions)).Where(found => !broken.Contains(found.Path))];
    }

    private static void Show(IReadOnlyList<LuauDiagnostic> found)
    {
        if (!IsCurrent()) return;
        HashSet<string> known = [.. s_found.Select(problem => problem.ToString())];
        s_found = found;
        string[] news = [.. found.Select(problem => problem.ToString()).Where(text => !known.Contains(text)).Distinct()];
        foreach (string text in news.Take(MaxLogged)) Debug.LogWarning(text);
        if (news.Length > MaxLogged) Debug.LogWarning($"{news.Length - MaxLogged} more mistakes were found in Luau scripts");
    }
}
