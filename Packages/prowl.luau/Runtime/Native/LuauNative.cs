// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Prowl.Runtime.Luau.Native;

internal enum LuauType
{
    None = -1,
    Nil,
    Boolean,
    LightUserdata,
    Number,
    Vector,
    String,
    Table,
    Function,
    Userdata,
    Thread,
    Buffer,
}

/// <summary>
/// The functions of <c>.build/native/prowl_luau.cpp</c>. None raises a Luau error, so none unwinds through managed code.
/// Ones that touch nothing but the stack skip the garbage collector's bookkeeping, as they are called constantly.
/// </summary>
internal static unsafe class LuauNative
{
    private const string Library = "prowl_luau";

    /// <summary>What <c>pl_abi</c> has to return for these signatures to be right.</summary>
    internal const int Abi = 1;

    [DllImport(Library)] internal static extern int pl_abi();
    [DllImport(Library)] internal static extern nint pl_new(delegate* unmanaged[Cdecl]<nint, int, int> call, delegate* unmanaged[Cdecl]<nint, int, void> free, delegate* unmanaged[Cdecl]<byte*, nuint, int> atom, int tag);
    [DllImport(Library)] internal static extern void pl_close(nint state);
    [DllImport(Library), SuppressGCTransition] internal static extern nint pl_main(nint state);
    [DllImport(Library)] internal static extern void pl_set_time_limit(nint state, double seconds);
    [DllImport(Library)] internal static extern void pl_sandbox(nint state);
    [DllImport(Library)] internal static extern int pl_load(nint state, byte* chunk, byte* source, nuint length, byte** mutableGlobals, int env);
    [DllImport(Library)] internal static extern int pl_call(nint state, int nargs, int nresults);

    [DllImport(Library)] internal static extern void pl_push_function(nint state, int id, byte* name);
    [DllImport(Library)] internal static extern void pl_push_object(nint state, int slot, int tag);
    [DllImport(Library), SuppressGCTransition] internal static extern int pl_to_object(nint state, int index, int tag);

    [DllImport(Library)] internal static extern int pl_check_stack(nint state, int extra);
    [DllImport(Library), SuppressGCTransition] internal static extern int pl_top(nint state);
    [DllImport(Library), SuppressGCTransition] internal static extern void pl_set_top(nint state, int index);
    [DllImport(Library), SuppressGCTransition] internal static extern void pl_push_value(nint state, int index);
    [DllImport(Library), SuppressGCTransition] internal static extern void pl_remove(nint state, int index);
    [DllImport(Library), SuppressGCTransition] internal static extern void pl_insert(nint state, int index);
    [DllImport(Library), SuppressGCTransition] internal static extern LuauType pl_type(nint state, int index);

    [DllImport(Library), SuppressGCTransition] internal static extern double pl_to_number(nint state, int index);
    [DllImport(Library), SuppressGCTransition] internal static extern int pl_to_boolean(nint state, int index);
    [DllImport(Library), SuppressGCTransition] internal static extern float* pl_to_vector(nint state, int index);
    [DllImport(Library), SuppressGCTransition] internal static extern byte* pl_to_string(nint state, int index, nuint* length);
    [DllImport(Library)] internal static extern int pl_to_atom(nint state, int index);
    [DllImport(Library)] internal static extern byte* pl_namecall(nint state, int* atom);

    [DllImport(Library), SuppressGCTransition] internal static extern void pl_push_nil(nint state);
    [DllImport(Library), SuppressGCTransition] internal static extern void pl_push_number(nint state, double value);
    [DllImport(Library), SuppressGCTransition] internal static extern void pl_push_boolean(nint state, int value);
    [DllImport(Library), SuppressGCTransition] internal static extern void pl_push_vector(nint state, float x, float y, float z);
    [DllImport(Library)] internal static extern void pl_push_string(nint state, byte* value, nuint length);

    [DllImport(Library)] internal static extern void pl_new_table(nint state, int array, int fields);
    [DllImport(Library), SuppressGCTransition] internal static extern LuauType pl_raw_get(nint state, int index);
    [DllImport(Library), SuppressGCTransition] internal static extern LuauType pl_raw_get_index(nint state, int index, int key);
    [DllImport(Library)] internal static extern int pl_raw_set(nint state, int index);
    [DllImport(Library)] internal static extern void pl_raw_set_index(nint state, int index, int key);
    [DllImport(Library)] internal static extern int pl_length(nint state, int index);
    [DllImport(Library)] internal static extern int pl_next(nint state, int index, int iterator);
    [DllImport(Library)] internal static extern int pl_set_metatable(nint state, int index);

    [DllImport(Library)] internal static extern int pl_ref(nint state, int index);
    [DllImport(Library)] internal static extern void pl_unref(nint state, int reference);
    [DllImport(Library), SuppressGCTransition] internal static extern LuauType pl_push_ref(nint state, int reference);

    [DllImport(Library)] internal static extern int pl_memory_kb(nint state);
    [DllImport(Library)] internal static extern void pl_collect(nint state);

#pragma warning disable CA2255 // Runs once as the assembly loads, which is the point.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Install() => Install(typeof(LuauNative).Assembly, Library);

    /// <summary>
    /// Finds an assembly's native library in the runtimes folder beside an app built without a runtime identifier, which
    /// nothing else probes. Anywhere else the host's own resolvers take over.
    /// </summary>
    internal static void Install(Assembly owner, string library)
    {
        try { NativeLibrary.SetDllImportResolver(owner, (name, _, _) => name == library ? Resolve(library) : IntPtr.Zero); }
        catch (InvalidOperationException) { }
    }

    private static IntPtr Resolve(string library)
    {
        (string os, string file) = OperatingSystem.IsWindows() ? ("win", $"{library}.dll")
            : OperatingSystem.IsMacOS() ? ("osx", $"lib{library}.dylib") : ("linux", $"lib{library}.so");
        string rid = $"{os}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";
        string path = Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", file);
        return File.Exists(path) && NativeLibrary.TryLoad(path, out IntPtr handle) ? handle : IntPtr.Zero;
    }
}
