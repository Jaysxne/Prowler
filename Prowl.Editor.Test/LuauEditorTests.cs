// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Reflection;

using Prowl.Editor.Importers;
using Prowl.Editor.Inspector;
using Prowl.Editor.Luau;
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
        foreach (string folder in (string[])["Runtime", "Editor", "Plugins"])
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
    public void APlaceAddedToAList_IsLeftEmpty()
    {
        foreach (EngineObject made in (EngineObject[])[new GameObject(), new PointLight(), new Material()])
        {
            var target = new GameObject("Target");
            List<EngineObject?> list = [target, made];
            LuauScriptEditor.LeaveAddedEmpty(list, before: 2);
            Assert.Equal([target, made], list);
            LuauScriptEditor.LeaveAddedEmpty(list, before: 1);
            Assert.Equal([target, null], list);
            Assert.True(made.IsDisposed && !target.IsDisposed);
        }
    }

    [Fact]
    public void SceneFile_KeepsScriptAndProperties()
    {
        Guid guid = Write("Spin.luau", "local T = {}\nT.Properties = { speed = 1, target = GameObject, all = { GameObject } }\nreturn T");
        var scene = new Scene(SceneMode.Edit);
        GameObject go = new("Spinner"), target = new("Target");
        LuauScript script = go.AddComponent<LuauScript>();
        script.Script = Load<LuauScriptAsset>(guid);
        script.Set("speed", 8d);
        script.Set("target", target);
        script.Set("all", new[] { target, go });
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
        Assert.Equal([(GameObject)loaded.Get("target")!, loaded.GameObject], (List<GameObject>)loaded.Get("all")!);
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

        // The editor has this before any reload. Set up during one, it would lose the logs it listens to, and fail later tests.
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(CliServer).TypeHandle);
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
                Assert.Contains("Value: () -> number", new LuauDefinitions().Text);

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
        try
        {
            Assert.Contains("LUAU_RAN 3 from C# 1, 2, 3", RunPlayerHeadless(output, frames: 10));
            Assert.NotEmpty(Directory.GetFiles(output, "*prowl_luau*", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(output, "*prowl_luau_analysis*", SearchOption.AllDirectories)); // Only for the editor
        }
        finally { TryDeleteDir(output); }
    }

    #region Type checking

    private string[] Mistakes(string source)
    {
        Write("Checked.luau", source);
        return [.. LuauProblems.CheckNow().Where(found => found.Path.EndsWith("Checked.luau", StringComparison.Ordinal)).Select(found => $"{found.Line}: {found.Message}")];
    }

    [Fact]
    public void Checker_FindsNothingWrongWithWorkingScripts()
    {
        Assert.Empty(Mistakes("""
            local Player = {}
            Player.Properties = { speed = 90, tint = Color.new(1, 0, 0, 1), target = GameObject, enemies = { GameObject } }
            shots = 0

            local function aim(player) player.aimed = true end

            function Player:Start()
                self.angle = 0
                self.seen = {}
                for _, enemy in self.enemies do print(enemy.Name, enemy.Transform.Position) end
                table.insert(self.enemies, self.target)
                print(#self.enemies, self.enemies[1].Name)
                aim(self)
                task.wait(1)
                print(self.GameObject.Name, self.tint.R, self.aimed)
                local body = self:GetComponent(Rigidbody3D)
                if body then body.Mass = 3 end
                local light = self.GameObject:AddComponent(PointLight)
                light.Intensity = 2
                light.Color = Color.new(1, 1, 1, 1)
                for i, child in self.GameObject:GetComponentsInChildren(MeshRenderer) do
                    child.Enabled = false
                    self.seen[i] = child
                end
            end

            function Player:Update(dt)
                self.angle += self.speed * dt
                self.Transform.LocalEulerAngles = Float3.new(0, self.angle, 0)
                self.Transform.Position += self.Transform.Forward * self.speed * dt
                if Input.GetKeyDown(KeyCode.Space) or Input.GetKeyDown("Return") then
                    shots += 1
                    self:Fire(2 * Float3.UnitY)
                end
                print(Float3.Distance(self.Transform.Position, self.target.Transform.Position), Maths.Min(1, 2) + 1)
            end

            function Player:Fire(direction)
                self.last = direction
                if self.last then self.GameObject:Dispose() end
            end

            function Player:OnCollisionBegin(collision) print(collision) end

            return Player
            """));
    }

    [Theory]
    [InlineData("self.Transfrom.Position = Float3.Zero", "Checked has no Transfrom. Did you mean Transform?")]
    [InlineData("self.Transform.Position = 5", "Expected this to be Float3, but got number")]
    [InlineData("self.Transform = nil", "Checked.Transform can't be set")]
    [InlineData("for _, enemy in self.enemies do print(enemy.Nmae) end", "GameObject has no Nmae. Did you mean Name?")]
    [InlineData("self.Transform:Rotat()", "Transform has no Rotat. Did you mean Rotate?")]
    [InlineData("print(self.sped)", "Checked has no sped. Did you mean speed?")]
    [InlineData("self.GameObject:AddComponent(PointLight).Intesity = 3", "PointLight has no Intesity. Did you mean Intensity?")]
    [InlineData("Input.GetKeyDown(KeyCode.Spce)", "KeyCode has no Spce. Did you mean Space?")]
    [InlineData("dt.Foo()", "number")]
    [InlineData("Inptu.GetKeyDown('Space')", "There is nothing called Inptu")]
    [InlineData("local x = self.Transform.Position + 'a'", "Float3 and string")]
    public void Checker_FindsMistakes(string line, string message)
    {
        string mistake = Assert.Single(Mistakes($"local Checked = {{}}\nChecked.Properties = {{ speed = 1, enemies = {{ GameObject }} }}\nfunction Checked:Update(dt)\n\t{line}\nend\nreturn Checked"));
        Assert.StartsWith("4: ", mistake);
        Assert.Contains(message, mistake);
    }

    [Fact]
    public void Checker_ReportsLessCertainMistakesWhenAsked()
    {
        const string Source = "local Checked = {}\nfunction Checked:Start()\n\tself:GetComponent(Rigidbody3D).Mass = 2\nend\nreturn Checked";
        Assert.Empty(Mistakes(Source));
        Assert.Contains("could be nil", Assert.Single(Mistakes("--!strict\n" + Source)));
        Assert.Empty(Mistakes("--!nocheck\nnothing.at.all()"));
    }

    [Fact]
    public void Checker_FollowsRequires()
    {
        Write("Lib/Words.luau", "local Words = {}\nfunction Words.twice(text: string): string return text .. text end\nreturn Words");
        string[] mistakes = Mistakes("local Words = require('Lib/Words')\nWords.twice(5)\nWords.thrice('a')\nrequire('Lib/Wrods')");
        Assert.Equal(3, mistakes.Length);
        Assert.Contains("string, but got number", mistakes[0]);
        Assert.Contains("thrice", mistakes[1]);
        Assert.Contains("There is no script at Lib/Wrods", mistakes[2]);
    }

    [Fact]
    public void Checker_LeavesWrittenMistakesToTheImport()
    {
        Assert.Empty(Mistakes("local = 5"));
        Assert.Single(_errors);
    }

    // A function of the script follows, so this reads as a type with the script's name. That crashed the editor.
    [Theory]
    [InlineData("type")]
    [InlineData("export type ")]
    [InlineData("type function")]
    public void Checker_ReadsATypeBeingWrittenAboveAFunction(string written)
    {
        string above = written.EndsWith("function", StringComparison.Ordinal) ? "Checked()\nend" : "";
        Assert.Empty(Mistakes($"local Checked = {{}}\nChecked.Properties = {{ speed = 1 }}\n{written} {above}\nfunction Checked:Start()\n\tself.speed = 2\nend\nreturn Checked"));
    }

    #endregion
}
