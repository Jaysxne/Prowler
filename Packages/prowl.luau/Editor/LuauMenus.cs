// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;
using System.Text.RegularExpressions;

using Prowl.Editor.Core;
using Prowl.Editor.Core.Tasks;
using Prowl.Editor.Importers;
using Prowl.Editor.Projects;
using Prowl.Editor.Theming;
using Prowl.Editor.Utils;

namespace Prowl.Editor;

internal static partial class LuauMenus
{
    [MenuItem("Assets/Create/Luau Script", priority: 1010, Icon = EditorIcons.FileCode)]
    private static void CreateScript() => CreateAssetTask.Begin(AssetCreateMenu.GetCurrentFolder(), "NewLuauScript", LuauImporter.Extension, WriteScript);

    internal static bool WriteScript(string path, string name)
    {
        using Stream stream = typeof(LuauMenus).Assembly.GetManifestResourceStream("NewScript.luau")!;
        using var reader = new StreamReader(stream);
        File.WriteAllText(path, reader.ReadToEnd().Replace("NAME", Identifier(name)));
        return true;
    }

    // A file's name as a Luau variable.
    private static string Identifier(string name)
    {
        string identifier = NotInNames().Replace(name, "");
        return identifier.Length == 0 || char.IsAsciiDigit(identifier[0]) ? "Script" + identifier : identifier;
    }

    [GeneratedRegex("[^A-Za-z0-9_]")]
    private static partial Regex NotInNames();

    [AssetDoubleClickHandler(LuauImporter.Extension)]
    private static bool Open(string relativePath, Guid guid)
    {
        if (Project.Current is not { } project) return false;
        string path = project.GetAbsolutePath(relativePath);

        // The built in editor knows only C# and shaders.
        if (ScriptEditors.Selected == ScriptEditors.BuiltIn) ExternalTools.OpenWithSystem(path);
        else ScriptEditors.Open(path);
        return true;
    }
}
