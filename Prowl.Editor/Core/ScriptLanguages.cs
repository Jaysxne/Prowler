// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

using Prowl.OrigamiUI;
using Prowl.Runtime;

namespace Prowl.Editor.Core;

/// <summary>
/// Registers a static method that makes the <see cref="CodeLanguage"/> the built in script editor shows a file in, given the
/// file's path. Put on a method by a package that adds a scripting language.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class ScriptLanguageAttribute(params string[] extensions) : Attribute
{
    /// <summary>The files it is for, such as ".luau".</summary>
    public string[] Extensions { get; } = extensions;
}

/// <summary>The languages packages add to the built in script editor.</summary>
public static class ScriptLanguages
{
    private static readonly Dictionary<string, Func<string, CodeLanguage>> s_languages = [with(StringComparer.OrdinalIgnoreCase)];

    /// <summary>The language registered for a file, made for it, or null when none is.</summary>
    public static CodeLanguage? For(string path) => s_languages.GetValueOrDefault(Path.GetExtension(path))?.Invoke(path);

    internal static void Clear() => s_languages.Clear();

    internal static void Scan(MethodInfo method)
    {
        if (method.GetCustomAttribute<ScriptLanguageAttribute>() is not { } attr) return;
        try
        {
            var create = method.CreateDelegate<Func<string, CodeLanguage>>();
            foreach (string extension in attr.Extensions) s_languages[extension] = create;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"ScriptLanguages: {method.DeclaringType?.Name}.{method.Name} must be 'CodeLanguage Create(string path)': {ex.Message}");
        }
    }
}
