// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Echo;
using Prowl.Runtime.Luau;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using Xunit;

namespace Prowl.Runtime.Test;

/// <summary>Things for scripts to call that the engine has no convenient example of.</summary>
public class LuauProbe : Component
{
    public static readonly List<string> Log = [];
    public static void Note(string text) => Log.Add(text);

    public event Action<string, int>? Happened;
    public void Raise(string text, int number) => Happened?.Invoke(text, number);
    public bool HasListeners => Happened != null;

    public Func<int, int>? Doubler;
    public Action? Done;
    public List<int> Numbers = [10, 20, 30];
    public Dictionary<string, int> Ages = new() { ["ann"] = 30 };
    public Color Tint;
    public Space Mode;
    public enum Space { World, Local }

    public string Pick(int value) => "int";
    public string Pick(float value) => "float";
    public string Pick(string value) => "string";
    public string Pick(Float3 value) => "vector";
    public string Pick(Space value) => "enum";
    public bool TryHalve(int value, out int half) { half = value / 2; return value % 2 == 0; }
    public int Sum(params int[] values) => values.Sum();
    public string Greet(string name, string greeting = "Hello") => $"{greeting} {name}";
    public void Fail() => throw new InvalidOperationException("on purpose");
    public Type Which(Type type) => type;
}

public class LuauTests : RuntimeTestBase
{
    private readonly List<string> _errors = [], _logs = [];

    public LuauTests()
    {
        LuauProbe.Log.Clear();
        Debug.OnLog += Capture;
    }

    public override void Dispose()
    {
        Debug.OnLog -= Capture;
        base.Dispose();
    }

    private void Capture(LogEvent log) => (log.Severity is LogSeverity.Error or LogSeverity.Exception ? _errors : _logs).Add(log.Message);

    private static LuauScriptAsset Asset(string body, string name = "Test") => LuauScriptAsset.FromSource(name, "local Test = {}\n" + body + "\nreturn Test\n");

    private (Scene Scene, LuauScript Script, LuauProbe Probe) Run(string body, Action<LuauScript>? setup = null)
    {
        Scene scene = CreateScene(enable: true);
        GameObject go = CreateGameObject();
        LuauProbe probe = go.AddComponent<LuauProbe>();
        LuauScript script = go.AddComponent<LuauScript>();
        script.Script = Asset(body);
        setup?.Invoke(script);
        scene.Add(go);
        Tick(scene);
        return (scene, script, probe);
    }

    // Runs the lines in Start, with "probe" being the object's LuauProbe, and returns what they noted.
    private string[] Lines(string lines)
    {
        Run($"function Test:Start()\nlocal probe = self:GetComponent(LuauProbe)\nlocal function note(v) LuauProbe.Note(tostring(v)) end\n{lines}\nend");
        Assert.Empty(_errors);
        return [.. LuauProbe.Log];
    }

    private string Failure(string lines)
    {
        Run($"function Test:Start()\nlocal probe = self:GetComponent(LuauProbe)\n{lines}\nend");
        return Assert.Single(_errors);
    }

    [Fact]
    public void Callbacks_RunInOrder()
    {
        (Scene scene, LuauScript script, _) = Run("""
            local note = LuauProbe.Note
            function Test:OnEnable() note("enable") end
            function Test:Start() note("start") end
            function Test:FixedUpdate(dt) note("fixed") end
            function Test:Update(dt) note("update") self.elapsed = (self.elapsed or 0) + dt end
            function Test:LateUpdate(dt) note("late") end
            function Test:OnDisable() note("disable") end
            function Test:OnDispose() note("dispose") end
            """);
        Tick(scene);
        Assert.Equal("enable", LuauProbe.Log[0]);
        Assert.Equal(["fixed", "update", "late"], LuauProbe.Log.TakeLast(3));
        Assert.Single(LuauProbe.Log, "start");
        Assert.Equal(FrameDelta * 2, (float)(double)script.Get("elapsed")!, 0.0001f);

        script.Enabled = false;
        Assert.Equal("disable", LuauProbe.Log[^1]);
        script.GameObject.Dispose();
        Assert.Equal("dispose", LuauProbe.Log[^1]);
        Assert.Empty(_errors);
    }

    [Fact]
    public void Script_MovesItsObject()
    {
        (Scene scene, LuauScript script, _) = Run("""
            Test.Properties = { speed = 2 }
            function Test:Update(dt)
                self.Transform.Position += Float3.new(1, 0, 0) * self.speed
            end
            """);
        Tick(scene);
        Assert.Equal(4, script.Transform.Position.X, 0.001f);
        Assert.Empty(_errors);
    }

    [Fact]
    public void Overloads_PickTheBestFit() => Assert.Equal(["int", "float", "string", "vector", "enum"], Lines("""
        note(probe:Pick(1)) note(probe:Pick(1.5)) note(probe:Pick("a")) note(probe:Pick(Float3.new(1, 2, 3))) note(probe:Pick(LuauProbe.Space.Local))
        """));

    [Fact]
    public void Calls_ReturnOutsTakeParamsAndDefaults() => Assert.Equal(["true 4", "6", "0", "Hello Jay", "Hi Jay"], Lines("""
        local even, half = probe:TryHalve(8)
        note(`{even} {half}`)
        note(probe:Sum(1, 2, 3)) note(probe:Sum())
        note(probe:Greet("Jay")) note(probe:Greet("Jay", "Hi"))
        """));

    [Fact]
    public void Collections_IndexFromOneAndLoop() => Assert.Equal(["10", "nil", "3", "1=10", "2=21", "3=30", "30", "nil", "7", "bob=7"], Lines("""
        note(probe.Numbers[1]) note(probe.Numbers[4]) note(#probe.Numbers)
        probe.Numbers[2] = 21
        for i, n in probe.Numbers do note(`{i}={n}`) end
        note(probe.Ages.ann) note(probe.Ages.eve)
        probe.Ages.ann = nil
        probe.Ages.bob = 7
        note(probe.Ages.bob)
        for name, age in probe.Ages do note(`{name}={age}`) end
        """));

    [Fact]
    public void Values_ConvertBothWays() => Assert.Equal(["Local", "World", "0.5", "true", "LuauProbe", "9", "5"], Lines("""
        probe.Mode = LuauProbe.Space.Local note(probe.Mode)
        probe.Mode = "World" note(probe.Mode)
        probe.Tint = Color.new(0.5, 0, 0, 1) note(probe.Tint.R)
        note(self.GameObject == probe.GameObject)
        note(probe:Which(LuauProbe))
        probe.Numbers = { 4, 5 } note(probe.Numbers[1] + probe.Numbers[2])
        note(Float3.Distance(Float3.new(0, 0, 0), Float3.new(3, 4, 0)))
        """));

    [Fact]
    public void Operators_UseTheTypesOwn() => Assert.Equal(["true", "true"], Lines("""
        local turn = Quaternion.AxisAngle(Float3.new(0, 1, 0), math.pi / 2)
        local turned = turn * Float3.new(1, 0, 0)
        note(math.abs(turned.X) < 0.001 and math.abs(math.abs(turned.Z) - 1) < 0.001)
        note(math.abs((turn * turn).Y - 1) < 0.001)
        """));

    [Fact]
    public void Delegates_AreLuauFunctions()
    {
        (_, _, LuauProbe probe) = Run("""
            function Test:Start()
                local probe = self:GetComponent(LuauProbe)
                probe.Doubler = function(n) return n * 2 end
                probe.Done = function() task.wait() LuauProbe.Note("done") end
                probe.Happened:Connect(function(text, number) LuauProbe.Note(text .. number) end)
            end
            """);
        Assert.Equal(42, probe.Doubler!(21));
        probe.Raise("x", 5);
        Assert.Equal(["x5"], LuauProbe.Log);
        probe.Done!();
        Tick(probe.GameObject.Scene!);
        Assert.Equal(["x5", "done"], LuauProbe.Log);
        Assert.Empty(_errors);
    }

    [Fact]
    public void Connections_EndWithTheirScript()
    {
        (_, LuauScript script, LuauProbe probe) = Run("""
            function Test:Start() self:GetComponent(LuauProbe).Happened:Connect(function() LuauProbe.Note("heard") end) end
            """);
        Assert.True(probe.HasListeners);
        script.Dispose();
        Assert.False(probe.HasListeners);
        Assert.Empty(_errors);
    }

    [Fact]
    public void Tasks_WaitInSceneTime()
    {
        (Scene scene, _, _) = Run("""
            function Test:Start()
                task.spawn(function() task.wait(0.05) LuauProbe.Note("spawned") end)
                local late = task.delay(0.02, function() LuauProbe.Note("cancelled") end)
                task.cancel(late)
                task.defer(LuauProbe.Note, "deferred")
                task.wait(0.03)
                LuauProbe.Note("waited")
            end
            """);
        Tick(scene, 10);
        Assert.Equal(["deferred", "waited", "spawned"], LuauProbe.Log);
        Assert.Empty(_errors);
    }

    [Fact]
    public void Tasks_EndWithTheirObject()
    {
        (Scene scene, LuauScript script, _) = Run("function Test:Start() task.wait(0.05) LuauProbe.Note('late') end");
        script.GameObject.Dispose();
        Tick(scene, 10);
        Assert.Empty(LuauProbe.Log);
        Assert.Empty(_errors);
    }

    [Fact]
    public void DestroyedObjects_ReadAsNil()
    {
        (Scene scene, LuauScript script, _) = Run("""
            function Test:Update()
                if self.target then LuauProbe.Note(isvalid(self.target)) end
            end
            """.Replace("LuauProbe.Note(isvalid(self.target))", "LuauProbe.Note(tostring(isvalid(self.target)))"));
        GameObject target = CreateGameObject();
        scene.Add(target);
        script.Set("target", target);
        Tick(scene);
        target.Dispose();
        Tick(scene);
        Assert.Equal(["true", "false"], LuauProbe.Log);
        Assert.Empty(_errors);
    }

    [Fact]
    public void Errors_SayWhereAndWhat()
    {
        string error = Failure("probe.Numbres = 1");
        Assert.Contains("Test:4:", error);
        Assert.Contains("LuauProbe has no Numbres", error);
    }

    [Theory]
    [InlineData("probe:greet('x')", "Did you mean Greet?")]
    [InlineData("probe:Greet({}, 1)", "Greet(name: String, greeting: String?)")]
    [InlineData("probe:Fail()", "InvalidOperationException: on purpose")]
    [InlineData("probe.HasListeners = true", "can't be set")]
    [InlineData("probe.Mode = 'Nowhere'", "can't be set to string")]
    [InlineData("LuauProbe.new()", "AddComponent(LuauProbe)")]
    [InlineData("nothing.here = 1", "attempt to index nil with 'here'")]
    [InlineData("require('nowhere')", "there is no script at nowhere")]
    [InlineData("import('System.IO.File')", "there is no type called System.IO.File")]
    public void Errors_Explain(string line, string expected)
    {
        string error = Failure(line);
        Assert.Contains(expected, error);
        Assert.Contains("Test:4", error);
    }

    [Fact]
    public void OneScriptsError_LeavesTheRestRunning()
    {
        (Scene scene, _, _) = Run("function Test:Update() error('broken') end");
        GameObject other = CreateGameObject();
        other.AddComponent<LuauScript>().Script = Asset("function Test:Update() LuauProbe.Note('fine') end", "Other");
        scene.Add(other);
        Tick(scene, 2);
        Assert.Equal(3, _errors.Count);
        Assert.Equal(["fine", "fine"], LuauProbe.Log);
    }

    [Fact]
    public void EndlessLoop_IsStopped()
    {
        (Scene scene, LuauScript script, _) = Run("function Test:Update() if self.go then while true do end end end");
        scene.GetModule<LuauWorld>().Vm!.TimeLimit = 0.1;
        script.Set("go", true);
        Tick(scene);
        Assert.Contains("ran for too long", Assert.Single(_errors));
    }

    [Fact]
    public void Properties_AreReadInOrderWithTheirTypes()
    {
        LuauScriptAsset asset = Asset("""
            local paint = AssetDatabase.FindResource(Texture2D, "Paint")
            local slow = Time.DeltaTime * 2
            Test.Properties = {
                speed = 90, label = "hi", active = true, offset = Float3.new(1, 2, 3),
                tint = Color.new(1, 0, 0, 1), mode = LuauProbe.Space.Local, target = GameObject, list = { 1 },
            }
            """);
        Assert.Equal("", asset.Error + asset.PropertyError);
        Assert.Equal(["speed", "label", "active", "offset", "tint", "mode", "target"], asset.Properties.Select(p => p.Name));
        Assert.Equal([typeof(double), typeof(string), typeof(bool), typeof(Float3), typeof(Color), typeof(LuauProbe.Space), typeof(GameObject)], asset.Properties.Select(p => p.Type));
        Assert.Equal(90d, asset.Properties[0].Default);
        Assert.True(asset.Properties[^1].IsReference);
    }

    [Fact]
    public void Properties_AreSetPerObject()
    {
        const string Body = """
            Test.Properties = { speed = 1, list = { 0 }, tint = Color.new(1, 0, 0, 1), target = GameObject }
            function Test:Start()
                self.list[1] += self.speed
                self.tint.G = self.speed
                LuauProbe.Note(`{self.speed} {self.list[1]} {self.tint.G} {if self.target then self.target.Name else "none"}`)
            end
            """;
        LuauScriptAsset asset = Asset(Body);
        Scene scene = CreateScene(enable: true);
        GameObject first = CreateGameObject("First"), second = CreateGameObject("Second");
        LuauScript a = first.AddComponent<LuauScript>(), b = second.AddComponent<LuauScript>();
        a.Script = b.Script = asset;
        b.Set("speed", 5);
        b.Set("target", first);
        scene.Add(first);
        scene.Add(second);
        Tick(scene);
        Assert.Empty(_errors);
        Assert.Equal(["1 1 1 none", "5 5 5 First"], LuauProbe.Log);
        Assert.Equal(1d, a.Get("speed"));
        b.Reset("speed");
        Assert.Equal(1d, b.Get("speed"));
    }

    private const string Lists = """
        Test.Properties = { enemies = { GameObject }, lamps = { PointLight }, plain = { Color }, many = { GameObject, GameObject }, named = { item = GameObject } }
        function Test:Start()
            local names = {}
            for _, enemy in self.enemies do table.insert(names, enemy.Name) end
            LuauProbe.Note(`{#self.enemies}:{table.concat(names, ",")} {#self.lamps} {#self.plain} {#self.many}`)
        end
        function Test:Drop() table.remove(self.enemies, 1) end
        """;

    [Fact]
    public void ListProperties_AreReadWithTheirType()
    {
        LuauScriptAsset asset = Asset(Lists);
        Assert.Equal("", asset.Error + asset.PropertyError);
        Assert.Equal([("enemies", typeof(List<GameObject>)), ("lamps", typeof(List<PointLight>))], asset.Properties.Select(p => (p.Name, p.Type)));
        Assert.All(asset.Properties, p => Assert.True(p.IsList && !p.IsReference && p.Default == null));
    }

    [Fact]
    public void ListProperties_ReachTheScriptAsATable()
    {
        GameObject one = CreateGameObject("One"), two = CreateGameObject("Two"), gone = CreateGameObject("Gone");
        gone.Dispose();
        (_, LuauScript script, _) = Run(Lists, script => script.Set("enemies", new GameObject?[] { one, null, gone, two }));
        Assert.Empty(_errors);
        Assert.Equal(["2:One,Two 0 1 2"], LuauProbe.Log);

        // The inspector keeps the places nothing is picked for, until the script changes the list.
        LuauProperty enemies = script.Script!.Properties[0];
        Assert.Equal([one, null, null, two], script.GetList(enemies).Cast<GameObject?>());
        script.Call("Drop");
        Assert.Equal([two], script.GetList(enemies).Cast<GameObject?>());

        script.Set("enemies", new List<GameObject> { one });
        Assert.Same(one, ((LuauTable)script.Get("enemies")!)[1]);
        script.Reset("enemies");
        Assert.Equal(0, ((LuauTable)script.Get("enemies")!).Length);
    }

    [Fact]
    public void ListProperties_StartEmpty_ForEachObject()
    {
        LuauScriptAsset asset = Asset("Test.Properties = { all = { GameObject } }\nfunction Test:Start() table.insert(self.all, self.GameObject) LuauProbe.Note(tostring(#self.all)) end");
        Scene scene = CreateScene(enable: true);
        for (int i = 0; i < 2; i++)
        {
            GameObject go = CreateGameObject();
            go.AddComponent<LuauScript>().Script = asset;
            scene.Add(go);
        }
        Tick(scene);
        Assert.Empty(_errors);
        Assert.Equal(["1", "1"], LuauProbe.Log);
    }

    [Fact]
    public void ListProperties_IgnoreWhatTheScriptNoLongerWants()
    {
        GameObject one = CreateGameObject("One");
        const string Note = "\nfunction Test:Start() LuauProbe.Note(`{type(self.one)} {type(self.many)} {#self.lamps}`) end";
        (_, LuauScript script, _) = Run("Test.Properties = { one = GameObject, many = { GameObject }, lamps = { PointLight } }" + Note, script =>
        {
            script.Set("one", new[] { one });
            script.Set("many", one);
            script.Set("lamps", new[] { one });
        });
        Assert.Empty(_errors);
        Assert.Equal(["nil table 0"], LuauProbe.Log);
    }

    [Fact]
    public void ListProperties_SurviveSerialization()
    {
        GameObject root = CreateGameObject("Root"), child = CreateGameObject("Child");
        child.SetParent(root);
        LuauScript script = root.AddComponent<LuauScript>();
        script.Script = Asset(Lists);
        script.Set("enemies", new[] { child, null, root });

        Scene scene = CreateScene();
        scene.Add(root);
        GameObject copy = GameObject.Instantiate(root)!;
        Assert.Equal([copy.Children.Single(), null, copy], ((List<GameObject>)copy.GetComponent<LuauScript>()!.Get("enemies")!).Cast<GameObject?>());
        copy.Dispose();

        var asset = Serializer.Deserialize<LuauScriptAsset>(EchoObject.ReadFromString(Serializer.Serialize(typeof(object), script.Script)!.WriteToString()));
        Assert.Equal(typeof(List<GameObject>), asset!.Properties[0].Type);
    }

    [Fact]
    public void Properties_SurviveSerialization()
    {
        GameObject root = CreateGameObject("Root"), child = CreateGameObject("Child");
        child.SetParent(root);
        LuauScript script = root.AddComponent<LuauScript>();
        script.Script = Asset("Test.Properties = { speed = 1, tint = Color.new(1, 1, 1, 1), child = GameObject, mode = LuauProbe.Space.World }");
        script.Set("speed", 7.5);
        script.Set("tint", new Color(0f, 1f, 0f, 1f));
        script.Set("child", child);
        script.Set("mode", LuauProbe.Space.Local);

        Scene scene = CreateScene();
        scene.Add(root);
        GameObject copy = GameObject.Instantiate(root)!;
        LuauScript copied = copy.GetComponent<LuauScript>()!;
        Assert.Equal(7.5, copied.Get("speed"));
        Assert.Equal(new Color(0f, 1f, 0f, 1f), copied.Get("tint"));
        Assert.Equal(LuauProbe.Space.Local, copied.Get("mode"));
        Assert.Same(copy.Children.Single(), copied.Get("child"));
        copy.Dispose();
    }

    [Fact]
    public void Asset_SurvivesSerialization()
    {
        LuauScriptAsset asset = Asset("Test.Properties = { speed = 3, tint = Color.new(1, 0, 0, 1) }");
        var copy = Serializer.Deserialize<LuauScriptAsset>(EchoObject.ReadFromString(Serializer.Serialize(typeof(object), asset)!.WriteToString()));
        Assert.Equal(asset.Source, copy!.Source);
        Assert.Equal(3d, copy.Properties[0].Default);
        Assert.Equal(new Color(1f, 0f, 0f, 1f), copy.Properties[1].Default);
    }

    [Fact]
    public void SyntaxError_IsKeptOnTheAsset()
    {
        LuauScriptAsset asset = LuauScriptAsset.FromSource("Broken", "local x = = 1");
        Assert.Contains("Broken:1:", asset.Error);
    }

    [Fact]
    public void Properties_ThatCantBeRead_LeaveTheScriptRunning()
    {
        LuauScriptAsset asset = Asset("local fast = Time.DeltaTime > 100\nfunction Test:Start() LuauProbe.Note(tostring(fast)) end");
        Assert.Equal("", asset.Error);
        Assert.Contains("Test:2:", asset.PropertyError);
        Run("local fast = Time.DeltaTime > 100\nfunction Test:Start() LuauProbe.Note(tostring(fast)) end");
        Assert.Equal(["false"], LuauProbe.Log);
    }

    [Fact]
    public void Require_SharesOneModule()
    {
        LuauScriptAsset counter = LuauScriptAsset.FromSource("Counter", "local n = 0\nreturn { next = function() n += 1 return n end }");
        LuauScriptAsset asset = Asset("local Counter = require('./Counter')\nfunction Test:Start() LuauProbe.Note(tostring(Counter.next())) end");
        asset.AddModule("./Counter", counter);
        Scene scene = CreateScene(enable: true);
        for (int i = 0; i < 2; i++)
        {
            GameObject go = CreateGameObject();
            go.AddComponent<LuauScript>().Script = asset;
            scene.Add(go);
        }
        Tick(scene);
        Assert.Empty(_errors);
        Assert.Equal(["1", "2"], LuauProbe.Log);
        Assert.Equal(["./Counter"], LuauScriptAsset.RequiredNames(asset.Source));
    }

    [Fact]
    public void Require_InACircle_Fails()
    {
        LuauScriptAsset a = LuauScriptAsset.FromSource("A", "return require('B')"), b = LuauScriptAsset.FromSource("B", "return require('A')");
        a.AddModule("B", b);
        b.AddModule("A", a);
        Scene scene = CreateScene(enable: true);
        GameObject go = CreateGameObject();
        go.AddComponent<LuauScript>().Script = a;
        scene.Add(go);
        Tick(scene, 3);
        Assert.Contains("circle", Assert.Single(_errors));
    }

    [Fact]
    public void Inheritance_ThroughAMetatable()
    {
        LuauScriptAsset enemy = LuauScriptAsset.FromSource("Enemy", "local E = {}\nE.__index = E\nfunction E:Start() LuauProbe.Note('base ' .. self:Kind()) end\nreturn E");
        LuauScriptAsset bat = LuauScriptAsset.FromSource("Bat", "local Enemy = require('Enemy')\nlocal Bat = setmetatable({}, Enemy)\nfunction Bat:Kind() return 'bat' end\nreturn Bat");
        bat.AddModule("Enemy", enemy);
        Assert.Equal("", bat.Error + bat.PropertyError);
        Scene scene = CreateScene(enable: true);
        GameObject go = CreateGameObject();
        go.AddComponent<LuauScript>().Script = bat;
        scene.Add(go);
        Tick(scene);
        Assert.Empty(_errors);
        Assert.Equal(["base bat"], LuauProbe.Log);
    }

    [Fact]
    public void Scripts_ReachEachOther()
    {
        (Scene scene, LuauScript script, _) = Run("function Test:Hit(by) self.health = (self.health or 10) - by return self.health end");
        GameObject other = CreateGameObject();
        LuauScript attacker = other.AddComponent<LuauScript>();
        attacker.Script = Asset("""
            Test.Properties = { target = GameObject }
            function Test:Start()
                LuauProbe.Note(tostring(getscript(self.target, "Test"):Hit(3)))
                LuauProbe.Note(tostring(getscript(self.target, "Missing")))
            end
            """, "Attacker");
        attacker.Set("target", script.GameObject);
        scene.Add(other);
        Tick(scene);
        Assert.Empty(_errors);
        Assert.Equal(["7", "nil"], LuauProbe.Log);
        Assert.Equal(5d, script.Call("Hit", 2));
    }

    // The script the README shows, run as it is there.
    [Fact]
    public void ReadmeScript_Runs()
    {
        DirectoryInfo folder = new(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "Prowl.slnx"))) folder = folder.Parent!;
        string readme = File.ReadAllText(Path.Combine(folder.FullName, "Packages", "prowl.luau", "README.md")).ReplaceLineEndings("\n");
        int start = readme.IndexOf("```lua\n", StringComparison.Ordinal) + 7;
        LuauScriptAsset asset = LuauScriptAsset.FromSource("Spinner", readme[start..readme.IndexOf("```", start, StringComparison.Ordinal)]);
        Assert.Equal("", asset.Error + asset.PropertyError);
        Assert.Equal(["speed", "color", "target", "enemies"], asset.Properties.Select(p => p.Name));

        Scene scene = CreateScene(enable: true);
        GameObject go = CreateGameObject();
        go.AddComponent<LuauScript>().Script = asset;
        scene.Add(go);
        for (int i = 0; i < 100; i++) Tick(scene);
        Assert.Empty(_errors);
        Assert.NotEqual(0f, go.Transform.LocalEulerAngles.Y);
    }

    [Fact]
    public void MountedFolder_LoadsScriptsAndTheirModules()
    {
        string folder = Path.Combine(Path.GetTempPath(), "ProwlLuauTest", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(folder, "Lib"));
        File.WriteAllText(Path.Combine(folder, "Lib", "Name.luau"), "return 'modded'");
        File.WriteAllText(Path.Combine(folder, "Mod.luau"), "local name = require('./Lib/Name')\nlocal M = {}\nfunction M:Start() LuauProbe.Note(name) end\nreturn M");
        new LuauModule().Initialize();
        var backend = new SourceAssetBackend(new FolderAssetSource(folder));
        AssetDatabase.Mount(backend);
        try
        {
            Scene scene = CreateScene(enable: true);
            GameObject go = CreateGameObject();
            go.AddComponent<LuauScript>().Script = AssetDatabase.FindResource<LuauScriptAsset>("Mod");
            scene.Add(go);
            Tick(scene);
            Assert.Empty(_errors);
            Assert.Equal(["modded"], LuauProbe.Log);
        }
        finally
        {
            AssetDatabase.Unmount(backend);
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void Object_MovedToAnotherScene_StartsOverThere()
    {
        (Scene first, LuauScript script, _) = Run("function Test:OnEnable() self.n = (self.n or 0) + 1 end\nfunction Test:Update() self.updated = true end");
        Scene second = CreateScene(enable: true);
        first.Remove(script.GameObject);
        second.Add(script.GameObject);
        first.Dispose();
        Tick(second);
        Assert.Equal(1d, script.Get("n"));
        Assert.Equal(true, script.Get("updated"));
        Assert.Empty(_errors);
    }

    [Fact]
    public void Script_SetWhileRunning_Starts()
    {
        Scene scene = CreateScene(enable: true);
        GameObject go = CreateGameObject();
        scene.Add(go);
        LuauScript script = go.AddComponent<LuauScript>();
        Tick(scene, 2);
        script.Script = Asset("function Test:Start() LuauProbe.Note('a') end\nfunction Test:OnDisable() LuauProbe.Note('a off') end");
        script.Script = Asset("function Test:Start() LuauProbe.Note('b') end");
        Assert.Equal(["a", "a off", "b"], LuauProbe.Log);
        Assert.Empty(_errors);
    }

    [Fact]
    public void Globals_AreEachScriptsOwn()
    {
        (Scene scene, _, _) = Run("leaked = 1\n_G.shared = 2");
        GameObject other = CreateGameObject();
        other.AddComponent<LuauScript>().Script = Asset("function Test:Start() LuauProbe.Note(`{leaked} {_G.shared}`) end", "Other");
        scene.Add(other);
        Tick(scene);
        Assert.Empty(_errors);
        Assert.Equal(["nil 2"], LuauProbe.Log);
    }

    [Fact]
    public void EditMode_RunsNothing()
    {
        using (EditMode())
        {
            Scene scene = CreateScene(enable: true);
            GameObject go = CreateGameObject();
            go.AddComponent<LuauScript>().Script = Asset("LuauProbe.Note('loaded')\nfunction Test:Start() LuauProbe.Note('start') end");
            scene.Add(go);
            Tick(scene, 2);
        }
        Assert.Empty(LuauProbe.Log);
        Assert.Empty(_errors);
    }

    [Fact]
    public void Physics_CallbacksReachTheScript()
    {
        (Scene scene, LuauScript script, _) = Run("function Test:OnTriggerEnter(other) LuauProbe.Note(other.GameObject.Name) end");
        GameObject body = CreateGameObject("Ball");
        Rigidbody3D rigidbody = body.AddComponent<Rigidbody3D>();
        scene.Add(body);
        script.OnTriggerEnter(rigidbody);
        Assert.Equal(["Ball"], LuauProbe.Log);
        Assert.Empty(_errors);
    }

    [Fact]
    public void Print_GoesToTheLog()
    {
        Run("function Test:Start() print('a', 1, nil, true) end");
        Assert.Contains("a 1 nil true", _logs);
    }

    [Fact]
    public void HeldObjects_AreLetGo()
    {
        (Scene scene, _, _) = Run("function Test:Update() for i = 1, 100 do local c = Color.new(i, 0, 0, 1) local g = self.GameObject end end");
        LuauVm vm = scene.GetModule<LuauWorld>().Vm!;
        Tick(scene, 50);
        vm.Collect();
        Assert.True(vm.HeldObjects < 60, $"{vm.HeldObjects} objects are still held");
        Assert.Empty(_errors);
    }

    [Fact]
    public void Update_AllocatesLittle()
    {
        (Scene scene, _, _) = Run("function Test:Update(dt) self.t = (self.t or 0) + dt self.Transform.Position = Float3.new(self.t, 0, 0) end");
        Tick(scene, 30);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) scene.GetModule<LuauWorld>().Scene.Update();
        long each = (GC.GetAllocatedBytesForCurrentThread() - before) / 100;
        Assert.True(each < 4096, $"{each} bytes a frame");
    }
}
