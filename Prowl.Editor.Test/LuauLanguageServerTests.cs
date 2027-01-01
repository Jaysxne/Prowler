// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Text.Json;
using System.Text.Json.Nodes;

using Prowl.Editor.Luau;
using Prowl.Editor.Projects;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>What Prowler writes into a project for Visual Studio Code's Luau extension.</summary>
public class LuauLanguageServerTests : EditorTestHarness
{
    private static JsonObject Parse(string settings)
        => JsonNode.Parse(settings, null, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject();

    private static void AssertHasAll(JsonObject settings)
    {
        Assert.Equal("standard", (string?)settings["luau-lsp.platform.type"]);
        Assert.True((bool)settings["luau-lsp.fflags.enableNewSolver"]!);
        Assert.Equal("Library/Luau/prowler.d.luau", (string?)settings["luau-lsp.types.definitionFiles"]!["@prowler"]);
        Assert.True((bool)settings["luau-lsp.plugins.enabled"]!);
        Assert.Contains("Library/Luau/prowler.plugin.luau", settings["luau-lsp.plugins.paths"]!.AsArray().Select(path => (string?)path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{ \"luau-lsp.types.definitionFiles\": {}, \"luau-lsp.plugins.paths\": [] }")]
    public void Settings_AreAdded(string before)
    {
        string after = LuauLanguageServer.AddSettings(before);
        AssertHasAll(Parse(after));
        Assert.Equal(after, LuauLanguageServer.AddSettings(after));
    }

    [Fact]
    public void Settings_KeepWhatTheyHad()
    {
        const string Before = """
            // Mine { not an object
            {
                "editor.tabSize": 3, // é
                "luau-lsp.types.definitionFiles": { "@mine": "mine.d.luau", },
                "luau-lsp.plugins.paths": ["mine.luau"],
                "other": { "luau-lsp.platform.type": "x" },
            }
            """;
        string after = LuauLanguageServer.AddSettings(Before);
        JsonObject settings = Parse(after);
        AssertHasAll(settings);
        Assert.Equal("mine.d.luau", (string?)settings["luau-lsp.types.definitionFiles"]!["@mine"]);
        Assert.Equal(2, settings["luau-lsp.plugins.paths"]!.AsArray().Count);
        Assert.Contains("// Mine { not an object\n", after.ReplaceLineEndings("\n"));
        Assert.Contains("\"editor.tabSize\": 3, // é", after);
        Assert.Equal(after, LuauLanguageServer.AddSettings(after));
    }

    [Fact]
    public void Settings_ThatSaySomethingElse_Win()
    {
        JsonObject settings = Parse(LuauLanguageServer.AddSettings("""{ "luau-lsp.platform.type": "roblox", "luau-lsp.plugins.enabled": false, "luau-lsp.types.definitionFiles": { "@prowler": "mine.d.luau" } }"""));
        Assert.Equal("roblox", (string?)settings["luau-lsp.platform.type"]);
        Assert.False((bool)settings["luau-lsp.plugins.enabled"]!);
        Assert.Equal("mine.d.luau", (string?)settings["luau-lsp.types.definitionFiles"]!["@prowler"]);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{ \"a\": ")]
    public void Settings_ThatCannotBeRead_AreLeftAlone(string settings) => Assert.ThrowsAny<JsonException>(() => LuauLanguageServer.AddSettings(settings));

    [Fact]
    public void Project_GetsTypesAndPlugin()
    {
        string project = Project.Current!.RootPath;
        LuauLanguageServer.Write(project);
        AssertHasAll(Parse(File.ReadAllText(Path.Combine(project, ".vscode", "settings.json"))));

        string types = File.ReadAllText(Path.Combine(project, "Library", "Luau", "prowler.d.luau"));
        Assert.Contains("\ndeclare Float3: { ", types);
        Assert.Contains("\ndeclare extern type LuauSelf extends LuauScript with\n", types);
        Assert.DoesNotContain("__class", types);

        // The extension refuses the whole file if one function has a dozen overloads or so.
        Assert.Contains("new: (...any) -> Float3", types);
        Assert.Contains("Max: (...any) -> any", types);

        string plugin = File.ReadAllText(Path.Combine(project, "Library", "Luau", "prowler.plugin.luau"));
        Assert.DoesNotContain("--[[", plugin);
        Assert.Contains("Update = \"number\"", plugin);
        Assert.Contains("Transform = true", plugin);
    }
}
