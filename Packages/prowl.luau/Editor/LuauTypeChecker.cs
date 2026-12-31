// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

using Prowl.Editor.Luau.Native;

namespace Prowl.Editor.Luau;

/// <summary>A script as the checker sees it.</summary>
/// <param name="Path">Its path in the project, which names it.</param>
/// <param name="Source">What is written in it.</param>
/// <param name="Properties">The type of each value it lists in its <c>Properties</c>, as lines of <c>name:type</c>.</param>
/// <param name="Modules">The paths of the scripts it requires, by the names it uses.</param>
internal sealed record LuauCheckedScript(string Path, string Source, string Properties, IReadOnlyDictionary<string, string> Modules);

/// <summary>A mistake the type checker found. Lines and columns start at 1.</summary>
internal readonly record struct LuauDiagnostic(string Path, int Line, int Column, string Message)
{
    public override string ToString() => $"{Path}:{Line}: {Message}";
}

/// <summary>Finds mistakes in scripts without running them, with Luau's own type checker and the types of the engine.</summary>
internal static unsafe class LuauTypeChecker
{
    private sealed class Run
    {
        public required IReadOnlyDictionary<string, LuauCheckedScript> Scripts;
        public readonly List<LuauDiagnostic> Found = [];
        public readonly Dictionary<string, nint> Text = [with(StringComparer.Ordinal)];
        public Exception? Failure;

        // Luau keeps no hold of what it is given, so everything lives until the run ends.
        public byte* Utf8(string text)
        {
            if (!Text.TryGetValue(text, out nint pointer)) Text[text] = pointer = Marshal.StringToCoTaskMemUTF8(text);
            return (byte*)pointer;
        }
    }

    [ThreadStatic] private static Run? s_run;

    /// <summary>
    /// Checks scripts, along with how they use each other. Blocks for as long as that takes, and can be called on any thread.
    /// </summary>
    public static List<LuauDiagnostic> Check(LuauDefinitions definitions, IReadOnlyCollection<LuauCheckedScript> scripts)
    {
        const int StackBytes = 16 * 1024 * 1024; // The checker follows types into each other as deep as they go
        var run = new Run { Scripts = scripts.ToDictionary(script => script.Path, StringComparer.Ordinal) };
        var thread = new Thread(() =>
        {
            s_run = run;
            try { Check(run, definitions); }
            catch (Exception ex) { run.Failure = ex; }
            finally
            {
                s_run = null;
                foreach (nint text in run.Text.Values) Marshal.FreeCoTaskMem(text);
            }
        }, StackBytes) { Name = "Luau type checker", IsBackground = true, Priority = ThreadPriority.BelowNormal };
        thread.Start();
        thread.Join();
        if (run.Failure != null) ExceptionDispatchInfo.Throw(run.Failure);
        return [.. run.Found.Distinct().OrderBy(found => found.Path, StringComparer.Ordinal).ThenBy(found => found.Line).ThenBy(found => found.Column)];
    }

    private static void Check(Run run, LuauDefinitions definitions)
    {
        if (LuauAnalysisNative.pa_abi() != LuauAnalysisNative.Abi) throw new InvalidOperationException("prowl_luau_analysis is of another version than this package.");

        var host = new LuauAnalysisHost { Read = &OnRead, Resolve = &OnResolve, Report = &OnReport };
        byte* error = null;
        nint checker = LuauAnalysisNative.pa_new(&host, run.Utf8(definitions.Text), run.Utf8(LuauDefinitions.SelfType), run.Utf8(definitions.Callbacks), run.Utf8(definitions.ShownNames), &error);
        if (checker == 0) throw new InvalidOperationException($"The engine's types can't be described to Luau: {Marshal.PtrToStringUTF8((nint)error)}");
        try
        {
            foreach (string path in run.Scripts.Keys) LuauAnalysisNative.pa_check(checker, run.Utf8(path));
        }
        finally { LuauAnalysisNative.pa_free(checker); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte* OnRead(byte* module, byte** properties)
    {
        if (!s_run!.Scripts.TryGetValue(Text(module), out LuauCheckedScript? script)) return null;
        *properties = s_run.Utf8(script.Properties);
        return s_run.Utf8(script.Source);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte* OnResolve(byte* from, byte* name)
        => s_run!.Scripts.TryGetValue(Text(from), out LuauCheckedScript? script) && script.Modules.TryGetValue(Text(name), out string? path) ? s_run.Utf8(path) : null;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnReport(byte* module, int line, int column, int endLine, int endColumn, byte* message)
        => s_run!.Found.Add(new LuauDiagnostic(Text(module), line, column, Text(message)));

    private static string Text(byte* text) => Marshal.PtrToStringUTF8((nint)text)!;
}
