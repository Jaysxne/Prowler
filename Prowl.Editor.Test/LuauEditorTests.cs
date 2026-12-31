// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Reflection;

using Prowl.Editor.Importers;
using Prowl.Editor.Packages;
using Prowl.Editor.Projects.Scripting;
using Prowl.Runtime;
using Prowl.Runtime.Luau;
using Prowl.Runtime.Resources;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>Luau scripts as files in a project: importing, requiring each other, editing while the game runs, and in a build.</summary>
public class LuauEditorTests : EditorTestHarness
{
    private readonly List<string> _errors = [], _logs = [];

    public LuauEditorTests()
    {
        EditorRegistries.Initialize();
        EditorRegistries.OnProjectOpened();
        LuauImporter.Watch();
        Debug.OnLog += Capture;
    }

    public override void Dispose()
    {
        Debug.OnLog -= Capture;
        base.Dispose();
    }

    private void Capture(LogEvent log) => (log.Severity is LogSeverity.Error or LogSeverity.Exception ? _errors : _logs).Add(log.Message);

    private Guid Write(string path, string source)
    {
        WriteScript(path, source);
        return Assets.ImportFile(path);
    }

    private void Edit(string path, Guid guid, string source)
    {
        WriteScript(path, source);
        Assets.Reimport(guid);
    }

    /// <summary>Installs the package the way a project has it, with its source for the project to compile.</summary>
    private void InstallPackage()
    {
        string from = Path.Combine(RepoPaths.Root, "Packages", "prowl.luau"), to = Path.Combine(Project.PackagesPath, "prowl.luau");
        foreach (string folder in (string[])["Runtime", "Plugins"])
            PackageFiles.CopyDirectory(Path.Combine(from, folder), Path.Combine(to, folder), cancel: TestContext.Current.CancellationToken);
        File.Copy(Path.Combine(from, "package.json"), Path.Combine(to, "package.json"));
        Assets.Refresh();
    }

    private static (Scene Scene, LuauScript Script) Play(Guid guid)
    {
        var scene = new Scene(SceneMode.Game);
        scene.Activate();
        var go = new GameObject("Player");
        LuauScript script = go.AddComponent<LuauScript>();
        script.Script = Load<LuauScriptAsset>(guid);
        scene.Add(go);
        Tick(scene);
        return (scene, script);
    }

    [Fact]
    public void File_ImportsWithItsProperties()
    {
        Guid guid = Write("Scripts/Spin.luau", "local Spin = {}\nSpin.Properties = { speed = 45, label = 'x' }\nreturn Spin");
        LuauScriptAsset script = Load<LuauScriptAsset>(guid)!;
        Assert.Equal("Spin", script.Name);
        Assert.Equal(["speed", "label"], script.Properties.Select(p => p.Name));

        ReopenDatabase();
        Assert.Equal(45d, Load<LuauScriptAsset>(guid)!.Properties[0].Default);
        Assert.Empty(_errors);
    }

    [Fact]
    public void SyntaxError_NamesTheFileAndLine()
    {
        Guid guid = Write("Bad.luau", "local a = 1\nlocal = 2");
        Assert.Contains("Bad.luau", Assert.Single(_errors));
        Assert.Contains(":2:", _errors[0]);
        Assert.NotEqual("", Load<LuauScriptAsset>(guid)!.Error);
    }

    [Fact]
    public void Template_IsAValidScript()
    {
        string path = AssetAbsolutePath("My Script 2.luau");
        Assert.True(LuauMenus.WriteScript(path, "My Script 2"));
        LuauScriptAsset script = Load<LuauScriptAsset>(Assets.ImportFile("My Script 2.luau"))!;
        Assert.Equal("", script.Error + script.PropertyError);
        Assert.Contains("function MyScript2:Update(dt)", script.Source);
        Assert.Equal("speed", Assert.Single(script.Properties).Name);
    }

    [Fact]
    public void Require_FindsFilesBesideAndFromTheRoot()
    {
        Guid near = Write("Scripts/Near.luau", "return 'near'");
        Guid far = Write("Shared/Far.luau", "return 'far'");
        Guid guid = Write("Scripts/Main.luau", "local a = require('./Near')\nlocal b = require('Shared/Far')\nlocal c = require('../Shared/Far')\nreturn {}");
        Assert.Equal([near, far, far], Load<LuauScriptAsset>(guid)!.Modules.Select(m => m.Script));
        Assert.Equal(new[] { near, far }.Order(), Assets.GetHardDependencies(guid).Order());
    }

    [Fact]
    public void Require_IsRelinked_WhenTheFileComesLaterAndWhenItMoves()
    {
        Guid guid = Write("Main.luau", "local T = {}\nlocal v = require('Late')\nreturn T");
        Assert.Empty(Load<LuauScriptAsset>(guid)!.Modules);

        WriteScript("Late.luau", "return 1");
        Assets.Refresh();
        Guid late = Assets.PathToGuid("Late.luau");
        Assert.NotEqual(Guid.Empty, late);
        Assert.Equal(late, Assert.Single(Load<LuauScriptAsset>(guid)!.Modules).Script);

        Assert.True(Assets.MoveAsset("Late.luau", "Renamed.luau"));
        Assert.Empty(Load<LuauScriptAsset>(guid)!.Modules);
    }

    [Fact]
    public void EditingAFile_ChangesTheRunningGame_AndKeepsItsState()
    {
        const string Source = "local T = {}\nfunction T:Start() self.count = 0 end\nfunction T:Update() self.count += STEP end\nreturn T";
        Guid guid = Write("Count.luau", Source.Replace("STEP", "1"));
        using (EnterPlayMode())
        {
            (Scene scene, LuauScript script) = Play(guid);
            Tick(scene);
            Assert.Equal(2d, script.Get("count"));

            Edit("Count.luau", guid, Source.Replace("STEP", "10"));
            Tick(scene);
            Assert.Equal(12d, script.Get("count"));
            Assert.Empty(_errors);

            // A mistake leaves the last good version running.
            Edit("Count.luau", guid, "local T = {");
            Tick(scene);
            Assert.Equal(22d, script.Get("count"));
            Assert.Single(_errors);

            Edit("Count.luau", guid, Source.Replace("STEP", "100"));
            Tick(scene);
            Assert.Equal(122d, script.Get("count"));
            scene.Dispose();
        }
    }

    [Fact]
    public void EditingAModule_ChangesTheScriptsThatRequireIt()
    {
        Guid module = Write("Speed.luau", "return 1");
        Guid guid = Write("Main.luau", "local T = {}\nlocal speed = require('Speed')\nfunction T:Update() self.speed = speed end\nreturn T");
        using (EnterPlayMode())
        {
            (Scene scene, LuauScript script) = Play(guid);
            Assert.Equal(1d, script.Get("speed"));
            Edit("Speed.luau", module, "return 2");
            Tick(scene);
            Assert.Equal(2d, script.Get("speed"));
            scene.Dispose();
        }
        Assert.Empty(_errors);
    }

    [Fact]
    public void SceneFile_KeepsScriptAndProperties()
    {
        Guid guid = Write("Spin.luau", "local T = {}\nT.Properties = { speed = 1, target = GameObject }\nreturn T");
        var scene = new Scene(SceneMode.Edit);
        GameObject go = new("Spinner"), target = new("Target");
        LuauScript script = go.AddComponent<LuauScript>();
        script.Script = Load<LuauScriptAsset>(guid);
        script.Set("speed", 8d);
        script.Set("target", target);
        scene.Add(go);
        scene.Add(target);
        Guid sceneGuid = CreateSceneAsset(scene);

        Open(Load<SceneAsset>(sceneGuid)!);
        LuauScript loaded = Scene.Main!.Objects.Select(o => o.GetComponent<LuauScript>()).First(c => c.IsValid())!;
        Assert.NotSame(script, loaded);
        Assert.Same(Load<LuauScriptAsset>(guid), loaded.Script);
        Assert.Equal(8d, loaded.Get("speed"));
        Assert.Equal("Target", ((GameObject)loaded.Get("target")!).Name);
        Assert.Same(Scene.Main, ((GameObject)loaded.Get("target")!).Scene);
        Assert.Empty(_errors);
    }

    [Fact]
    public void PropertiesOfCSharpTypes_AreReadOnceTheyCompile()
    {
        Guid guid = Write("Main.luau", "local T = {}\nT.Properties = { team = Team.Blue }\nreturn T");
        Assert.NotEqual("", Load<LuauScriptAsset>(guid)!.PropertyError);

        Assembly game = CompileGameAssembly("Team.cs", "public enum Team { Red, Blue }");
        Func<IEnumerable<Assembly>> source = RuntimeUtils.AssemblySource;
        try
        {
            RuntimeUtils.AssemblySource = () => source().Append(game);
            LuauImporter.Relink(retry: true);
            Assert.Equal("Blue", Assert.Single(Load<LuauScriptAsset>(guid)!.Properties).Default!.ToString());
        }
        finally { RuntimeUtils.AssemblySource = source; }
        Assert.Empty(_errors);
    }

    // A project compiles the package along with its own C#, so every recompile replaces the package's assembly as well.
    [Fact]
    public void RecompilingAProject_ReplacesThePackageToo_AndStartsScriptsOver()
    {
        const BindingFlags Statics = BindingFlags.NonPublic | BindingFlags.Static;
        InstallPackage();
        void Compile(int value)
        {
            WriteScript("Score.cs", $"public static class Score {{ public static int Value() => {value}; }}");
            ScriptCompiler.CompileResult result = ScriptCompiler.CompileAll(Project);
            Assert.True(result.Success, result.Errors);
        }

        Compile(1);
        Func<IEnumerable<Assembly>> source = RuntimeUtils.AssemblySource;
        try
        {
            ScriptAssemblyManager.LoadAssemblies(Project);
            RuntimeUtils.AssemblySource = () => source().Where(a => a != typeof(LuauScript).Assembly).Concat(ScriptAssemblyManager.LiveAssemblies()).Distinct();
            Type Live(string name) => ScriptAssemblyManager.LiveAssemblies().Select(a => a.GetType(name)).First(t => t != null)!;
            object? Get(Component script, string name) => script.GetType().GetMethod("Get")!.Invoke(script, [name]);

            using (EnterPlayMode())
            {
                var scene = new Scene(SceneMode.Game);
                scene.Activate();
                var go = new GameObject("Player");
                Component script = go.AddComponent(Live(typeof(LuauScript).FullName!));
                object asset = Live(typeof(LuauScriptAsset).FullName!).GetMethod("FromSource")!.Invoke(null,
                    ["Main", "local T = {}\nfunction T:Update() self.score = Score.Value(); self.ticks = (self.ticks or 0) + 1 end\nreturn T", null])!;
                script.GetType().GetProperty("Script")!.SetValue(script, asset);
                scene.Add(go);
                Tick(scene);
                Tick(scene);
                Assert.Equal((1d, 2d), (Get(script, "score"), Get(script, "ticks")));

                Compile(2);
                Assert.True((bool)typeof(ScriptAssemblyManager).GetMethod("TryHotReload", Statics)!.Invoke(null, [Project])!);
                Component reloaded = go.GetComponents().Single();
                Assert.NotSame(script.GetType(), reloaded.GetType());
                Tick(scene);
                Assert.Equal((2d, 1d), (Get(reloaded, "score"), Get(reloaded, "ticks")));
                scene.Dispose();
            }
        }
        finally
        {
            RuntimeUtils.AssemblySource = source;
            // Kept in statics, these would make a later test's first load look like a hot reload.
            Type manager = typeof(ScriptAssemblyManager);
            ((System.Collections.IList)manager.GetField("s_scriptAssemblies", Statics)!.GetValue(null)!).Clear();
            manager.GetField("s_scriptContext", Statics)!.SetValue(null, null);
            ((System.Collections.IDictionary)manager.GetField("s_loadedPlugins", Statics)!.GetValue(null)!).Clear();
        }
        Assert.Empty(_errors);
    }

    [Fact]
    [Trait("Category", "Build")]
    public void BuiltGame_RunsLuau()
    {
        InstallPackage();
        WriteScript("Game.cs", "using Prowl.Runtime; public class Marker : Component { public static string Text => \"from C#\"; }");
        CompileGameAssembly();
        Write("Lib/Words.luau", "return { hello = 'LUAU_RAN' }");
        Guid guid = Write("Main.luau", """
            local Words = require("Lib/Words")
            local Main = {}
            Main.Properties = { times = 1 }
            function Main:Start()
                task.wait(0)
                print(Words.hello, self.times, Marker.Text, self.Transform.Position + Float3.new(1, 2, 3))
            end
            return Main
            """);
        var scene = new Scene(SceneMode.Edit);
        var go = new GameObject("Root");
        LuauScript script = go.AddComponent<LuauScript>();
        script.Script = Load<LuauScriptAsset>(guid);
        script.Set("times", 3d);
        scene.Add(go);
        string output = RunBuild(CreateSceneAsset(scene, "Main.scene"));
        try { Assert.Contains("LUAU_RAN 3 from C# 1, 2, 3", RunPlayerHeadless(output, frames: 10)); }
        finally { TryDeleteDir(output); }
    }
}
