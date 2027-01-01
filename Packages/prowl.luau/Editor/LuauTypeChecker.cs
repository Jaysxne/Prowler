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

/// <summary>A mistake the type checker found. Lines and columns start at 1, and columns count bytes of UTF-8.</summary>
internal readonly record struct LuauDiagnostic(string Path, int Line, int Column, string Message)
{
    public int EndLine { get; init; }
    public int EndColumn { get; init; }

    /// <summary>Whether the script can't be read at all because of it.</summary>
    public bool IsSyntax { get; init; }

    public override string ToString() => $"{Path}:{Line}: {Message}";
}

/// <summary>What a <see cref="LuauSuggestion"/> is, as in the native checker.</summary>
internal enum LuauSuggestionKind { Value, Function, Event, Class, Type, Local, Keyword, Text }

/// <summary>Something that can be written at a place in a script, or is there.</summary>
/// <param name="Gives">Its type in short, or what calling it returns.</param>
/// <param name="Text">How it is used, with a line for each way to.</param>
/// <param name="IsMethod">Whether it is called on an object, with a colon.</param>
internal sealed record LuauSuggestion(string Name, LuauSuggestionKind Kind, string Gives, string Text, bool IsMethod);

/// <summary>
/// Luau's own type checker with the types of the engine, which finds mistakes in scripts without running them and knows what
/// can be written in them. Takes a while to make, and then keeps what it has worked out of scripts that stay the same. For
/// one thread at a time, which it blocks.
/// </summary>
internal sealed unsafe class LuauTypeChecker : IDisposable
{
    // What the native side asks for and tells during one call.
    private sealed class Run
    {
        public required IReadOnlyDictionary<string, LuauCheckedScript> Scripts;
        public readonly List<LuauDiagnostic> Found = [];
        public readonly List<LuauSuggestion> Suggested = [];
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

    private nint _checker;
    private Dictionary<string, LuauCheckedScript> _scripts = [with(StringComparer.Ordinal)];

    public LuauTypeChecker(LuauDefinitions definitions) => Do(run =>
    {
        if (LuauAnalysisNative.pa_abi() != LuauAnalysisNative.Abi) throw new InvalidOperationException("prowl_luau_analysis is of another version than this package.");

        var host = new LuauAnalysisHost { Read = &OnRead, Resolve = &OnResolve, Report = &OnReport, Suggest = &OnSuggest };
        byte* error = null;
        _checker = LuauAnalysisNative.pa_new(&host, run.Utf8(definitions.Text), run.Utf8(LuauDefinitions.SelfType), run.Utf8(definitions.Callbacks), run.Utf8(definitions.ShownNames), &error);
        if (_checker == 0) throw new InvalidOperationException($"The engine's types can't be described to Luau: {Marshal.PtrToStringUTF8((nint)error)}");
    });

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _checker, 0) is not 0 and var checker) LuauAnalysisNative.pa_free(checker);
    }

    /// <summary>Sets every script there is. What was worked out of ones that are the same as before is kept.</summary>
    public void SetScripts(IReadOnlyCollection<LuauCheckedScript> scripts)
    {
        Dictionary<string, LuauCheckedScript> before = _scripts;
        _scripts = scripts.ToDictionary(script => script.Path, StringComparer.Ordinal);
        string[] changed = [.. before.Keys.Union(_scripts.Keys).Where(path => !IsSame(before.GetValueOrDefault(path), _scripts.GetValueOrDefault(path)))];
        if (changed.Length == 0) return;
        Do(run =>
        {
            foreach (string path in changed) LuauAnalysisNative.pa_changed(_checker, run.Utf8(path));
        });
    }

    /// <summary>The mistakes in scripts, and in those they require.</summary>
    public List<LuauDiagnostic> Check(params IEnumerable<string> paths)
        => [.. Do(run =>
        {
            foreach (string path in paths) LuauAnalysisNative.pa_check(_checker, run.Utf8(path));
        }).Found.Distinct().OrderBy(found => found.Path, StringComparer.Ordinal).ThenBy(found => found.Line).ThenBy(found => found.Column)];

    /// <summary>Everything that can be written at a place in a script. The line starts at 0, and the column counts bytes of UTF-8.</summary>
    public List<LuauSuggestion> Complete(string path, int line, int column)
        => Do(run => LuauAnalysisNative.pa_complete(_checker, run.Utf8(path), line, column)).Suggested;

    /// <summary>What is at a place in a script, or null if that has no type.</summary>
    public LuauSuggestion? Describe(string path, int line, int column)
        => Do(run => LuauAnalysisNative.pa_describe(_checker, run.Utf8(path), line, column)).Suggested.FirstOrDefault();

    /// <summary>Checks scripts, along with how they use each other.</summary>
    public static List<LuauDiagnostic> Check(LuauDefinitions definitions, IReadOnlyCollection<LuauCheckedScript> scripts)
    {
        using var checker = new LuauTypeChecker(definitions);
        checker.SetScripts(scripts);
        return checker.Check(scripts.Select(script => script.Path));
    }

    private static bool IsSame(LuauCheckedScript? a, LuauCheckedScript? b)
        => a != null && b != null && a.Source == b.Source && a.Properties == b.Properties
            && a.Modules.Count == b.Modules.Count && a.Modules.All(module => b.Modules.GetValueOrDefault(module.Key) == module.Value);

    private Run Do(Action<Run> work)
    {
        const int StackBytes = 16 * 1024 * 1024; // The checker follows types into each other as deep as they go
        var run = new Run { Scripts = _scripts };
        var thread = new Thread(() =>
        {
            s_run = run;
            try { work(run); }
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
        return run;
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
    private static void OnReport(byte* module, int line, int column, int endLine, int endColumn, int severity, byte* message)
        => s_run!.Found.Add(new LuauDiagnostic(Text(module), line, column, Text(message)) { EndLine = endLine, EndColumn = endColumn, IsSyntax = severity != 0 });

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnSuggest(byte* name, int kind, int isMethod, byte* gives, byte* text)
        => s_run!.Suggested.Add(new LuauSuggestion(Text(name), (LuauSuggestionKind)kind, Text(gives), Text(text), isMethod != 0));

    private static string Text(byte* text) => Marshal.PtrToStringUTF8((nint)text)!;
}
