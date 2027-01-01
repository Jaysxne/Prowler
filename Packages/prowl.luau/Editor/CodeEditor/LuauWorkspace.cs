// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Ember;

namespace Prowl.Editor.Luau;

/// <summary>
/// The type checker the open scripts share, which sees them as they are being written and the rest of the project as it is
/// saved. Made when first needed, and freed when no script is open.
/// </summary>
internal static class LuauWorkspace
{
    // For the main thread.
    [ReloadIgnore] private static readonly List<LuauSession> s_open = [];
    [ReloadIgnore] private static IReadOnlyList<LuauProblems.Script>? s_saved;

    // For whoever has the lock.
    [ReloadIgnore] private static readonly Lock s_lock = new();
    [ReloadIgnore] private static LuauTypeChecker? s_checker;
    [ReloadIgnore] private static LuauDefinitions? s_checkerFor;

    public static void Open(LuauSession session) => s_open.Add(session);

    public static void Close(LuauSession session)
    {
        if (!s_open.Remove(session) || s_open.Count > 0) return;
        s_saved = null;
        _ = Task.Run(() =>
        {
            lock (s_lock)
            {
                s_checker?.Dispose(); // Made again if one was opened since
                s_checker = null;
                s_checkerFor = null;
            }
        });
    }

    /// <summary>Has the project's scripts looked at again when they are next needed.</summary>
    public static void OnScriptsChanged() => s_saved = null;

    /// <summary>Asks the checker something in the background. For the main thread.</summary>
    public static Task<T> Ask<T>(Func<LuauTypeChecker, T> question, CancellationToken ct)
    {
        IReadOnlyList<LuauProblems.Script> saved = s_saved ??= LuauProblems.Collect();
        var scripts = saved.ToDictionary(script => script.Path, StringComparer.Ordinal);
        foreach (LuauSession session in s_open)
            scripts[session.Path] = LuauProblems.Unsaved(session.Path, session.Text, scripts.GetValueOrDefault(session.Path));
        return Task.Run(() =>
        {
            lock (s_lock)
            {
                ct.ThrowIfCancellationRequested();
                LuauDefinitions definitions = LuauProblems.Definitions();
                if (s_checker == null || s_checkerFor != definitions)
                {
                    s_checker?.Dispose();
                    s_checker = null;
                    s_checker = new LuauTypeChecker(definitions);
                    s_checkerFor = definitions;
                }
                s_checker.SetScripts(LuauProblems.Describe(scripts.Values, definitions));
                ct.ThrowIfCancellationRequested();
                return question(s_checker);
            }
        }, ct);
    }
}
