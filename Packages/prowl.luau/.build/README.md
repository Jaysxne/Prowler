# Native Luau libraries

The libraries in `Plugins/runtimes/<rid>/native/` are [Luau](https://github.com/luau-lang/luau) 0.712 (commit
`9e2984fd0334414a2ef62ceede0c06dab7574d55`), unmodified, with `native/prowl_luau.cpp` over it. That file gives C# a small
interface in which no Luau error or C++ exception crosses into .NET.

Those in `Editor/Plugins/runtimes/<rid>/native/` are Luau's type checker with `native/prowl_luau_analysis.cpp` over it. Only
the editor loads them, and they aren't put in built games.

## Updating

1. Check out the Luau release you want.
2. With [Zig](https://ziglang.org) 0.16 on the path, run this. It works from any platform, and builds for all of them.

   ```
   bash Packages/prowl.luau/.build/native/build.sh <luau folder>
   ```
3. Copy Luau's `LICENSE.txt` and `lua_LICENSE.txt` over the two in `Plugins/runtimes/` if they changed, and change the
   version above.
4. Run the tests:

   ```
   dotnet test --project Prowl.Runtime.Test/Prowl.Runtime.Test.csproj --filter-class Prowl.Runtime.Test.LuauTests
   dotnet test --project Prowl.Editor.Test/Prowl.Editor.Test.csproj --filter-class Prowl.Editor.Test.LuauEditorTests
   ```

`prowl_luau.cpp` and `Runtime/Native/LuauNative.cs` have to change together, for every platform, and so do
`prowl_luau_analysis.cpp` and `Editor/Native/LuauAnalysisNative.cs`. A mismatch corrupts memory
rather than giving a clear error.
