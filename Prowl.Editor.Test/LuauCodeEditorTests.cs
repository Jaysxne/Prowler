// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Core;
using Prowl.Editor.GUI.ScriptEditor;
using Prowl.Editor.Importers;
using Prowl.Editor.Luau;
using Prowl.OrigamiUI;
using Prowl.Runtime;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>Luau in the built in script editor: colours, indenting, mistakes, completion and types.</summary>
public class LuauCodeEditorTests : EditorTestHarness
{
    private const string Before = "local Player = {}\nPlayer.Properties = { speed = 90 }\nlocal count = 1\nfunction Player:Update(dt)\n\t";
    private const string After = "\nend\nfunction Player:Fire(direction, power)\n\tself.last = direction\nend\nreturn Player";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public LuauCodeEditorTests()
    {
        EditorRegistries.Initialize();
        EditorRegistries.OnProjectOpened();
        LuauImporter.Watch();
    }

    private CodeLanguageSession Edit(string text, string path = "Player.luau")
        => ScriptLanguages.For(AssetAbsolutePath(path))!.CreateSession(new CodeDocument(text))!;

    // With the line inside a script's Update, and | where the caret is.
    private async Task<(CodeLanguageSession Session, string Text, CodeCompletionList? List)> Complete(string line, string before = Before, string after = After)
    {
        string text = before + line + after;
        int caret = before.Length + line.IndexOf('|');
        text = text.Remove(caret, 1);
        CodeLanguageSession session = Edit(text);
        return (session, text, await session.GetCompletionsAsync(caret, CodeCompletionTrigger.Invoke, Cancel));
    }

    private static string Shown(CodeQuickInfo? info) => string.Concat(info!.Signature.Select(part => part.Text));

    [Theory]
    [InlineData("<T>(self: Test<T>) -> T", "", "Test<T>] This T is the function's own, not the one of Test")]
    [InlineData("<T>(self: Test<T>) -> T", "x:", "Test<T>] This T is the function's own, not the one of Test")]
    [InlineData("<T>(other: Test<number>) -> T", "", "Test<number>] Test refers to itself here with other types")]
    [InlineData("(self: Test<T>) -> T", "", null)]
    [InlineData("<U>(self: Test<T>, other: U) -> U", "", null)]
    public async Task RecursiveTypeWithOtherParameters_IsAMistake(string function, string line, string? mistake)
    {
        foreach (string mode in (string[])["", "--!strict\n"])
        {
            string[] found = await Mistakes($"{mode}type Test<T> = {{ Do: {function}, var: T }}\nlocal x = (nil :: any) :: Test<Texture>\n{line}\n");
            found = [.. found.Where(text => text.StartsWith("Warning", StringComparison.Ordinal))];
            if (mistake == null) Assert.Empty(found);
            else Assert.StartsWith("Warning [" + mistake, Assert.Single(found));
        }
    }

    // Going over the assemblies for each of thousands of suggestions took seconds.
    [Fact]
    public async Task Completion_DoesNotGoOverTheAssembliesForEachSuggestion()
    {
        await Complete("G|");
        int asked = 0;
        Func<IEnumerable<System.Reflection.Assembly>> source = RuntimeUtils.AssemblySource;
        try
        {
            RuntimeUtils.AssemblySource = () => { Interlocked.Increment(ref asked); return source(); };
            (_, _, CodeCompletionList? list) = await Complete("G|");
            Assert.True(list!.Items.Count > 1000);
        }
        finally { RuntimeUtils.AssemblySource = source; }
        Assert.InRange(asked, 1, 20);
    }

    #region Other scripts

    private const string Health = """
        local Health = {}
        Health.Properties = { max = 100, target = GameObject }
        type Own = { n: number }
        function Health:Start() self.owner = getscript(self, "Player") end
        function Health:Damage(amount: number, from: GameObject?): boolean return true end
        function Health:Get() return self.max end
        function Health:Keep(own: Own): Own return own end
        function Health.Make(size: number) return size end
        return Health
        """;

    private static LuauCheckedScript Script(string path, string source) => new(path, source.ReplaceLineEndings("\n"), "", new Dictionary<string, string>());

    private static LuauCheckedScript Player(string line)
        => Script("Player.luau", $"local Player = {{}}\nPlayer.Properties = {{ speed = 5 }}\nfunction Player:Start()\n\tself.health = getscript(self, \"Health\")\n\tlocal health = getscript(self, \"Health\")\n{line}\nend\nreturn Player");

    private static LuauSuggestion[] Offered(LuauTypeChecker checker, string line, params LuauCheckedScript[] others)
    {
        checker.SetScripts([Player(line), .. others]);
        return [.. checker.Complete("Player.luau", 5, line.Length)];
    }

    [Fact]
    public void GottenScript_HasItsOwnMembers()
    {
        using var checker = new LuauTypeChecker(LuauProblems.Definitions());
        LuauCheckedScript health = Script("Sub/Health.luau", Health);

        LuauSuggestion[] offered = Offered(checker, "health.", health);
        Assert.Equal("max: number", offered.Single(found => found.Name == "max").Text);
        Assert.Equal("target: GameObject", offered.Single(found => found.Name == "target").Text);
        Assert.Equal("owner: Player?", offered.Single(found => found.Name == "owner").Text);
        Assert.Contains(offered, found => found.Name == "Transform");
        LuauSuggestion damage = offered.Single(found => found.Name == "Damage");
        Assert.Equal(("Damage(amount: number, from: GameObject?): boolean", true), (damage.Text, damage.IsMethod));
        Assert.Equal("Get(): number", offered.Single(found => found.Name == "Get").Text); // Over the component's own
        Assert.Equal("Keep(own: any): any", offered.Single(found => found.Name == "Keep").Text);
        Assert.False(offered.Single(found => found.Name == "Make").IsMethod);

        offered = Offered(checker, "self.health:", health);
        Assert.Contains(offered, found => found.Name == "Damage");
        Assert.DoesNotContain(offered, found => found.Name is "max" or "Make");
        Assert.Contains(Offered(checker, "health.owner.", health), found => found.Name == "speed");
        Assert.DoesNotContain(Offered(checker, "h", health), found => found.Name.StartsWith("getscript_", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("if health then health:Damage(3) print(health.max, health.Transform, health:Get()) end", null)]
    [InlineData("if health then health:Damage('a') end", "Expected this to be number, but got string")]
    [InlineData("if health then print(health.mx) end", "Health has no mx. Did you mean max?")]
    [InlineData("print(getscript(self, 'Nope').x, getscript(self).y)", null)]
    public void GottenScript_IsChecked(string line, string? mistake)
    {
        using var checker = new LuauTypeChecker(LuauProblems.Definitions());
        checker.SetScripts([Player(line), Script("Sub/Health.luau", Health)]);
        Assert.Equal(mistake == null ? [] : [mistake], checker.Check("Player.luau").Select(found => found.Message));
    }

    [Fact]
    public void GottenScript_FollowsChangesToIt()
    {
        using var checker = new LuauTypeChecker(LuauProblems.Definitions());
        Assert.Empty(Offered(checker, "health."));
        Assert.Contains(Offered(checker, "health.", Script("Health.luau", Health)), found => found.Name == "max");
        Assert.Contains(Offered(checker, "health.", Script("Health.luau", Health.Replace("max", "most"))), found => found.Name == "most");
        Assert.Empty(Offered(checker, "health."));
    }

    [Fact]
    public void GottenScripts_WithOneName_HaveWhatAnyDoes()
    {
        using var checker = new LuauTypeChecker(LuauProblems.Definitions());
        LuauSuggestion[] offered = Offered(checker, "health.", Script("A/Health.luau", Health), Script("B/Health.luau", "local H = {}\nH.Properties = { max = 'a', mana = 3 }\nreturn H"));
        Assert.Equal("max: any", offered.Single(found => found.Name == "max").Text);
        Assert.Equal("mana: number", offered.Single(found => found.Name == "mana").Text);
        Assert.Contains(offered, found => found.Name == "Damage");
    }

    #endregion

    #region Written form

    private static string Kinds(string line, ref int state)
    {
        var tokens = new List<CodeToken>();
        state = LuauLexer.Instance.Tokenize(line, state, tokens);
        Assert.Equal(line.Length, tokens.Sum(token => token.Length));
        string text = line;
        return string.Join(" ", tokens.Where(token => token.Kind is not (CodeTokenKind.Plain or CodeTokenKind.Punctuation)).Select(token => $"{text.Substring(token.Start, token.Length)}:{token.Kind}"));
    }

    [Theory]
    [InlineData("local x = 0x1F + 1e-3 -- hi", "local:Keyword x:Identifier =:Operator 0x1F:Number +:Operator 1e-3:Number -- hi:Comment")]
    [InlineData("if self.name then self:Fire() end", "if:ControlKeyword self:Keyword name:Identifier then:ControlKeyword self:Keyword Fire:Method end:ControlKeyword")]
    [InlineData("type Id = number", "type:Keyword Id:Identifier =:Operator number:Identifier")]
    [InlineData("print(type(1), a..2)", "print:Method type:Method 1:Number a:Identifier 2:Number")]
    [InlineData("--!strict", "--!strict:Preprocessor")]
    [InlineData(@"`a {b .. `c`} \n`", @"`a :String b:Identifier `c`:String  :String \n:StringEscape `:String")]
    public void Lexer_TellsWordsApart(string line, string kinds)
    {
        int state = 0;
        string found = Kinds(line, ref state);
        Assert.Equal(kinds, found);
        Assert.Equal(0, state);
    }

    [Fact]
    public void Lexer_CarriesLongTextOverLines()
    {
        int state = 0;
        Assert.Equal("--[==[ a:Comment", Kinds("--[==[ a", ref state));
        Assert.Equal("]] local:Comment", Kinds("]] local", ref state));
        Assert.Equal("]==]:Comment end:ControlKeyword", Kinds("]==] end", ref state));
        Assert.Equal("[[x:String", Kinds("[[x", ref state));
        Assert.Equal("]]:String", Kinds("]]", ref state));
        Assert.Equal("\"a:String \\:StringEscape", Kinds("\"a\\", ref state));
        Assert.Equal("b\":String", Kinds("b\"", ref state));
        Assert.Equal(0, state);
    }

    [Theory]
    [InlineData("if a then", true)]
    [InlineData("for i = 1, 3 do -- each", true)]
    [InlineData("function Player:Update(dt)", true)]
    [InlineData("local function add(a: number): number", true)]
    [InlineData("button.Clicked:Connect(function()", true)]
    [InlineData("local t = {", true)]
    [InlineData("else", true)]
    [InlineData("local x = if a then 1 else", false)]
    [InlineData("local f = function() return 1 end", false)]
    [InlineData("print('then')", false)]
    [InlineData("self:Fire()", false)]
    public void NewLine_IsIndentedInsideABlock(string line, bool indents) => Assert.Equal(indents, new LuauLanguage("a.luau").IndentsNextLine(line));

    [Theory]
    [InlineData("function a()\n\tif b then\n\t\tc()\n\t\tend", "\t")]
    [InlineData("function a()\n\tif b then\n\t\tc()\n\t\telse", "\t")]
    [InlineData("function a()\n\tlocal d = if b then 1 else 2\n\tend", "")]
    [InlineData("  repeat\n\t\tlocal f = function() end\n\t\tuntil", "  ")]
    public async Task ClosingWord_MovesOutToWhatItCloses(string text, string indent)
    {
        using CodeLanguageSession session = Edit(text);
        CodeTextEdit edit = Assert.Single(await session.FormatOnTypeAsync(text.Length, text[^1], Cancel));
        Assert.Equal(indent, edit.NewText);
        string moved = text.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.NewText);
        Assert.Equal(indent + text.Split('\n')[^1].Trim(), moved.Split('\n')[^1]);
    }

    [Fact]
    public void Blocks_Fold()
    {
        string[] lines = "function a()\n\tif b then\n\t\tc(if d then 1 else 2)\n\telseif e then\n\t\trepeat\n\t\tuntil f\n\tend\nend".Split('\n');
        Assert.Equal([(0, 7), (1, 6), (4, 5)], new LuauLanguage("a.luau").ComputeFolds(lines, Cancel).Select(fold => (fold.StartLine, fold.EndLine)));
    }

    #endregion

    private const string Listed = "local Person = {}\nPerson.Properties = {\n\tplace = Float3.new(1, 2, 3),\n\tspeed = -90,\n}\nfunction Person:Start()\n\tself.tint = Color.Red\n\t";

    private static string?[] TypesOf(CodeCompletionList? list, params string[] names)
        => [.. names.Select(name => list!.Items.FirstOrDefault(item => item.Label == name)?.Detail)];

    [Fact]
    public async Task Properties_HaveTheirTypes_BeforeTheyAreSaved()
    {
        string listed = Listed.Replace("\tspeed", "\tobj = GameObject,\n\tall = { GameObject },\n\tnumbers = { 1 },\n\tkey = KeyCode.Space,\n\tother = Nothing.Known,\n\tspeed", StringComparison.Ordinal);
        (CodeLanguageSession session, _, CodeCompletionList? list) = await Complete("self.|", listed, "\nend\nreturn Person");
        session.Dispose();
        Assert.Equal(["GameObject", "{GameObject}", "any", "KeyCode", "Float3", "number", "Color", "any"], TypesOf(list, "obj", "all", "numbers", "key", "place", "speed", "tint", "other"));

        // A type of the script's own by the same name is another one.
        (session, _, list) = await Complete("self.|", "type Color = { red: number }\n" + listed, "\nend\nreturn Person");
        session.Dispose();
        Assert.Equal(["GameObject", "any"], TypesOf(list, "obj", "tint"));
    }

    [Fact]
    public async Task SavingAnOpenScript_RefreshesWhatIsKnownOfIt()
    {
        // Only running the script says what this one is.
        const string Helped = "\tobj = pick(),\n";
        string text = "local function pick() return GameObject end\n" + Listed + "\nend\nreturn Person";
        WriteScript("Person.luau", text);
        Assets.ImportFile("Person.luau");
        string path = AssetAbsolutePath("Person.luau");
        ScriptEditorWindow.OpenFor(path);
        CodeEditor editor = ScriptEditorWindow.EditorFor(path)!;
        try
        {
            Assert.Equal([null, "number"], TypesOf(await Members(), "obj", "speed"));
            int speed = text.IndexOf("\tspeed", StringComparison.Ordinal);
            editor.ApplyEdits([new CodeTextEdit(speed, "\tspeed = -90,\n".Length, Helped)]);
            Assert.Equal(["any", null], TypesOf(await Members(), "obj", "speed"));
            ScriptEditorWindow.SaveAll();
            Assert.False(editor.IsDirty);
            Assert.Equal(["GameObject", null], TypesOf(await Members(), "obj", "speed"));
        }
        finally
        {
            ScriptEditorWindow.SaveAll(); // The window outlives the test, and others look for unsaved work
            editor.Language = new CodeLanguage();
        }

        // What self has, without leaving anything written.
        async Task<CodeCompletionList?> Members()
        {
            int at = editor.Text.IndexOf("\n\t\nend", StringComparison.Ordinal) + 2;
            editor.ApplyEdits([new CodeTextEdit(at, 0, "self.")]);
            CodeCompletionList? list = await editor.Session!.GetCompletionsAsync(at + 5, CodeCompletionTrigger.Invoke, Cancel);
            editor.ApplyEdits([new CodeTextEdit(at, 5, "")]);
            return list;
        }
    }

    [Fact]
    public void Window_OpensEditsAndSavesScripts()
    {
        WriteScript("Spin.luau", "return 1\r\n");
        WriteScript("Tabs.luau", "if a then\n\tb()\nend");
        WriteScript("Spaces.luau", "if a then\n  b()\nend");
        Assets.ImportFile("Spin.luau");
        string path = AssetAbsolutePath("Spin.luau");
        ScriptEditorWindow.OpenFor(path);
        CodeEditor editor = ScriptEditorWindow.EditorFor(path)!;
        try
        {
            Assert.IsType<LuauLanguage>(editor.Language);
            Assert.False(editor.IsReadOnly);
            ScriptEditorWindow.OpenFor(AssetAbsolutePath("Tabs.luau"));
            ScriptEditorWindow.OpenFor(AssetAbsolutePath("Spaces.luau"));
            Assert.False(ScriptEditorWindow.EditorFor(AssetAbsolutePath("Tabs.luau"))!.Options.InsertSpaces);
            Assert.True(ScriptEditorWindow.EditorFor(AssetAbsolutePath("Spaces.luau"))!.Options.InsertSpaces);
            editor.ApplyEdits([new CodeTextEdit(7, 1, "2")]);
            Assert.True(editor.IsDirty);
            ScriptEditorWindow.SaveAll();
            Assert.Equal("return 2\r\n", File.ReadAllText(path));

            // As a reload leaves it until the package is there again.
            editor.Language = new CodeLanguage();
            ScriptEditorWindow.RefreshLanguages();
            Assert.IsType<LuauLanguage>(editor.Language);
        }
        finally { editor.Language = new CodeLanguage(); }
    }

    #region Mistakes

    private async Task<string[]> Mistakes(string text)
    {
        using CodeLanguageSession session = Edit(text);
        return [.. (await session.GetDiagnosticsAsync(Cancel)).Select(found => $"{found.Severity} [{text.Substring(found.Start, found.Length)}] {found.Message}")];
    }

    [Fact]
    public async Task Mistakes_AreMarkedWhereTheyAre()
    {
        Assert.Empty(await Mistakes(Before + "self:Fire(count, self.speed)" + After));
        Assert.Equal(["Warning [self.Transfrom] Player has no Transfrom. Did you mean Transform?"], await Mistakes(Before + "print('é😀', self.Transfrom)" + After));
        Assert.StartsWith("Error [", (await Mistakes(Before + "local = self.Transfrom" + After))[0]);
        Assert.DoesNotContain(await Mistakes(Before + "local = self.Transfrom" + After), mistake => mistake.Contains("Transfrom."));
    }

    [Fact]
    public async Task Mistakes_FollowTheTextAndOtherOpenScripts()
    {
        using CodeLanguageSession words = Edit("local Words = {}\nfunction Words.hi() end\nreturn Words", "Lib/Words.luau");
        WriteScript("Lib/Words.luau", "return {}");
        Assets.ImportFile("Lib/Words.luau");

        var document = new CodeDocument("local Words = require('Lib/Words')\nWords.hi()\nInptu.x()");
        using CodeLanguageSession session = ScriptLanguages.For(AssetAbsolutePath("Main.luau"))!.CreateSession(document)!;
        document.Changed += session.OnTextChanged;
        Assert.Equal("There is nothing called Inptu", Assert.Single(await session.GetDiagnosticsAsync(Cancel)).Message);
        document.Replace(new TextRange(new TextPosition(2, 0), new TextPosition(2, 9)), "Words.ho()");
        Assert.Contains("ho", Assert.Single(await session.GetDiagnosticsAsync(Cancel)).Message);
        document.Replace(new TextRange(new TextPosition(2, 7), new TextPosition(2, 8)), "i");
        Assert.Empty(await session.GetDiagnosticsAsync(Cancel));
    }

    #endregion

    #region Completion and types

    [Theory]
    [InlineData("self.|", "Transform speed Fire last", "GetHashcode __add")]
    [InlineData("if self.Tr|", "Transform", "")]
    [InlineData("self:|", "GetComponent Fire", "Transform speed")]
    [InlineData("self.Transform:Ro|", "Rotate", "Position")]
    [InlineData("self:GetComponent(PointLight).|", "Intensity", "")]
    [InlineData("local a = Float3.|", "new UnitY Distance", "X __call")]
    [InlineData("print(KeyCode.|", "Space", "")]
    [InlineData("print(|", "count dt self Input math Float3", "Float3__class LuauSelf")]
    [InlineData("local a: F|", "Float3 number", "Float3__class LuauClass add")]
    [InlineData("-- self.|", "", "Transform")]
    public async Task Completion_ListsWhatFits(string line, string some, string none)
    {
        (CodeLanguageSession session, _, CodeCompletionList? list) = await Complete(line);
        using (session)
        {
            string[] names = [.. list?.Items.Select(item => item.Label) ?? []];
            Assert.All(some.Split(' ', StringSplitOptions.RemoveEmptyEntries), name => Assert.Contains(name, names));
            Assert.All(none.Split(' ', StringSplitOptions.RemoveEmptyEntries), name => Assert.DoesNotContain(name, names));
        }
    }

    [Theory]
    [InlineData("local co|")]
    [InlineData("for co|")]
    [InlineData("local f = function(a, co|")]
    public async Task Completion_LeavesNewNamesAlone(string line)
    {
        (CodeLanguageSession session, _, CodeCompletionList? list) = await Complete(line);
        using (session) Assert.Null(list);
    }

    private static string Commit(CodeLanguageSession session, string text, CodeCompletionList list, string name, int caret)
    {
        CodeCompletionCommit? commit = session.ResolveCompletion(list, list.Items.Single(item => item.Label == name), caret, '\0');
        if (commit == null) return text.Remove(list.SpanStart, caret - list.SpanStart).Insert(list.SpanStart, name);
        CodeTextEdit edit = Assert.Single(commit.Edits);
        return text.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.NewText);
    }

    [Theory]
    [InlineData("self.Fi|", "Fire", "self:Fire")]
    [InlineData("self.Transform.Ro|", "Rotate", "self.Transform:Rotate")]
    [InlineData("self.Tr|", "Transform", "self.Transform")]
    [InlineData("Float3.Di|", "Distance", "Float3.Distance")]
    public async Task Completion_PutsAColonBeforeMethods(string line, string pick, string becomes)
    {
        (CodeLanguageSession session, string text, CodeCompletionList? list) = await Complete(line);
        using (session) Assert.Equal(Before + becomes + After, Commit(session, text, list!, pick, Before.Length + line.Length - 1));
    }

    [Fact]
    public async Task Completion_OffersWhatTheEngineCalls()
    {
        const string Start = "local Player = {}\nfunction Player:Start() end\n", End = "\nreturn Player";
        (CodeLanguageSession session, string text, CodeCompletionList? list) = await Complete("function Player:Up|", Start, End);
        using (session)
        {
            Assert.DoesNotContain(list!.Items, item => item.Label == "Start");
            Assert.Equal(Start + "function Player:Update(dt)" + End, Commit(session, text, list, "Update", text.Length - End.Length));
        }
    }

    [Theory]
    [InlineData("self.Transform", "Transform", "Transform: Transform")]
    [InlineData("self.Transform:Rotate(Float3.UnitY)", "Rotate", "Rotate(eulerAngles: Float3, relativeToSelf: boolean?)\nRotate(axis: Float3, angle: number, relativeToSelf: boolean?)")]
    [InlineData("local found = self:GetComponent(Rigidbody3D)", "found", "found: Rigidbody3D?")]
    [InlineData("local body = self:GetComponent(Rigidbody3D)", "GetComponent", "GetComponent(type: class T): T?")]
    [InlineData("self:Fire(1, 2)", "Fire", "Fire(direction, power)")]
    [InlineData("print(KeyCode.Space)", "KeyCode", "enum KeyCode")]
    [InlineData("print(self.speed)", "speed", "speed: number")]
    [InlineData("print(dt)", "dt", "dt: number")]
    public async Task Hover_ShowsTypes(string line, string word, string shown)
    {
        string text = Before + line + After;
        int start = Before.Length + line.LastIndexOf(word, StringComparison.Ordinal);
        using CodeLanguageSession session = Edit(text);
        CodeQuickInfo? info = await session.GetQuickInfoAsync(start + 1, Cancel);
        Assert.Equal(shown, Shown(info));
        Assert.Equal((start, word.Length), (info!.SpanStart, info.SpanLength));
    }

    [Fact]
    public async Task Hover_ShowsNothingWhereThereIsNoType()
    {
        using CodeLanguageSession session = Edit("-- self\nlocal a = 'self'\nreturn a");
        Assert.Null(await session.GetQuickInfoAsync(4, Cancel));
        Assert.Null(await session.GetQuickInfoAsync(20, Cancel));
    }

    [Fact]
    public async Task EngineTypes_HaveTheirOwnColours()
    {
        const string Text = "local Color = 1\nprint(Input, KeyCode.Space, Float3.new(), Color, self.Transform)";
        using CodeLanguageSession session = Edit(Text);
        Assert.Equal(["Input:Class", "KeyCode:Enum", "Float3:Struct"],
            (await session.GetClassificationsAsync(0, Text.Length, Cancel)).Select(span => $"{Text.Substring(span.Start, span.Length)}:{span.Kind}"));
    }

    #endregion
}
