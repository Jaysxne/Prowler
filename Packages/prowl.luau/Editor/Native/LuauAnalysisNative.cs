// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Prowl.Ember;
using Prowl.Runtime.Luau.Native;

namespace Prowl.Editor.Luau.Native;

/// <summary>What the native checker calls to read scripts, and to tell what it finds in them.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct LuauAnalysisHost
{
    [ReloadIgnore] public delegate* unmanaged[Cdecl]<byte*, byte**, byte*> Read;
    [ReloadIgnore] public delegate* unmanaged[Cdecl]<byte*, byte*, byte*> Resolve;
    [ReloadIgnore] public delegate* unmanaged[Cdecl]<byte*, int, int, int, int, int, byte*, void> Report;
    [ReloadIgnore] public delegate* unmanaged[Cdecl]<byte*, int, int, byte*, byte*, void> Suggest;
}

/// <summary>The functions of <c>.build/native/prowl_luau_analysis.cpp</c>. A checker is for one thread at a time.</summary>
internal static unsafe class LuauAnalysisNative
{
    private const string Library = "prowl_luau_analysis";

    /// <summary>What <c>pa_abi</c> has to return for these signatures to be right.</summary>
    internal const int Abi = 2;

    [DllImport(Library)] internal static extern int pa_abi();
    [DllImport(Library)] internal static extern nint pa_new(LuauAnalysisHost* host, byte* definitions, byte* selfBase, byte* callbacks, byte* names, byte** error);
    [DllImport(Library)] internal static extern void pa_free(nint checker);
    [DllImport(Library)] internal static extern int pa_check(nint checker, byte* module);
    [DllImport(Library)] internal static extern int pa_complete(nint checker, byte* module, int line, int column);
    [DllImport(Library)] internal static extern int pa_describe(nint checker, byte* module, int line, int column);
    [DllImport(Library)] internal static extern void pa_changed(nint checker, byte* module);

#pragma warning disable CA2255 // Runs once as the assembly loads, which is the point.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Install() => LuauNative.Install(typeof(LuauAnalysisNative).Assembly, Library);
}
