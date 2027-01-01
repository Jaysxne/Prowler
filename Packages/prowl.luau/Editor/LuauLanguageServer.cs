// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

using Prowl.Ember;
using Prowl.Runtime;
using Prowl.Runtime.Luau;

namespace Prowl.Editor.Luau;

/// <summary>
/// Tells the Luau Language Server, which Visual Studio Code's Luau extension runs, about the engine: writes the types scripts
/// can use and a plugin that gives scripts theirs into the project's Library, and points the project's settings to them.
/// </summary>
internal static class LuauLanguageServer
{
    private const string TypesPath = "Library/Luau/prowler.d.luau";
    private const string PluginPath = "Library/Luau/prowler.plugin.luau";
    private const string SettingsPath = ".vscode/settings.json";

    // Each is only added where the settings don't have it, within an object or a list when it goes in one.
    private static readonly (string Name, string? Key, string Value)[] s_settings =
    [
        ("luau-lsp.platform.type", null, "\"standard\""),
        ("luau-lsp.fflags.enableNewSolver", null, "true"),
        ("luau-lsp.types.definitionFiles", "@prowler", $"\"{TypesPath}\""),
        ("luau-lsp.plugins.enabled", null, "true"),
        ("luau-lsp.plugins.fileSystem.enabled", null, "true"), // To look for the scripts others require
        ("luau-lsp.plugins.paths", "", $"\"{PluginPath}\""),
    ];

    [ReloadIgnore] private static readonly Lock s_writing = new();
    [ReloadIgnore] private static (string Project, int Build) s_writtenFor;

    /// <summary>Writes what has changed since the last time. Takes a while when C# has, and can run on any thread.</summary>
    public static void Update(string project)
    {
        lock (s_writing)
        {
            (string, int) now = (project, LuauTypes.LoadedAssemblies());
            if (s_writtenFor == now && File.Exists(Path.Combine(project, TypesPath))) return;
            s_writtenFor = now;
            try { Write(project); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Debug.LogWarning($"Visual Studio Code can't be told about the engine's types for Luau. {ex.Message}");
            }
        }
    }

    internal static void Write(string project)
    {
        var definitions = new LuauDefinitions(isPortable: true);
        WriteChanged(Path.Combine(project, TypesPath), definitions.Text);
        WriteChanged(Path.Combine(project, PluginPath), Plugin(definitions));

        string settings = Path.Combine(project, SettingsPath);
        WriteChanged(settings, AddSettings(File.Exists(settings) ? File.ReadAllText(settings) : ""));
    }

    private static string Plugin(LuauDefinitions definitions)
    {
        using Stream stream = typeof(LuauLanguageServer).Assembly.GetManifestResourceStream("LanguageServerPlugin.luau")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd()
            .Replace("--[[callbacks]]", string.Join(", ", definitions.Callbacks.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split(':')).Select(pair => $"{pair[0]} = \"{pair[1]}\"")), StringComparison.Ordinal)
            .Replace("--[[members]]", Set(LuauDefinitions.SelfMembers), StringComparison.Ordinal)
            .Replace("--[[types]]", Set(definitions.TypeNames), StringComparison.Ordinal)
            .ReplaceLineEndings("\n");
    }

    private static string Set(IEnumerable<string> names) => string.Join(", ", names.Order(StringComparer.Ordinal).Select(name => $"{name} = true"));

    // The extension asks to be reloaded whenever one of these is written.
    private static void WriteChanged(string path, string text)
    {
        if (File.Exists(path) && File.ReadAllText(path) == text) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>Settings with the ones Prowler needs, and everything they had as it was, comments included.</summary>
    internal static string AddSettings(string settings)
    {
        if (string.IsNullOrWhiteSpace(settings)) settings = "{\n}\n";
        foreach ((string name, string? key, string value) in s_settings) settings = AddSetting(settings, name, key, value);
        return settings;
    }

    private static string AddSetting(string settings, string name, string? key, string value)
    {
        byte[] text = Encoding.UTF8.GetBytes(settings);
        var reader = new Utf8JsonReader(text, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        reader.Read();
        if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException($"{SettingsPath} isn't an object.");

        int root = (int)reader.BytesConsumed;
        bool isEmpty = true, isFound = false;
        int inside = -1; // Where the setting's own object or list starts, when it is one that lacks the value
        bool isInsideEmpty = true;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            isEmpty = false;
            bool isThis = reader.ValueTextEquals(name);
            reader.Read();
            if (!isThis) { reader.Skip(); continue; }

            isFound = true;
            inside = -1;
            if (reader.TokenType != (key == "" ? JsonTokenType.StartArray : JsonTokenType.StartObject) || key == null) { reader.Skip(); continue; }
            inside = (int)reader.BytesConsumed;
            isInsideEmpty = true;
            bool has = false;
            while (reader.Read() && reader.TokenType is not (JsonTokenType.EndArray or JsonTokenType.EndObject))
            {
                isInsideEmpty = false;
                has |= key == "" ? reader.TokenType == JsonTokenType.String && reader.ValueTextEquals(PluginPath) : reader.ValueTextEquals(key);
                if (key != "") reader.Read();
                reader.Skip();
            }
            if (has) inside = -1;
        }
        if (isFound && inside < 0) return settings;

        string entry = string.IsNullOrEmpty(key) ? value : $"\"{key}\": {value}";
        string added = isFound
            ? entry + (isInsideEmpty ? "" : ", ")
            : $"\n    \"{name}\": {(key switch { null => value, "" => $"[{entry}]", _ => $"{{ {entry} }}" })}{(isEmpty ? "" : ",")}";
        int at = isFound ? inside : root;
        return Encoding.UTF8.GetString(text, 0, at) + added + Encoding.UTF8.GetString(text, at, text.Length - at);
    }
}
