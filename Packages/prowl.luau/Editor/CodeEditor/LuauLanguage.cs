// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Prowl.Editor.Core;
using Prowl.Editor.Importers;
using Prowl.OrigamiUI;

namespace Prowl.Editor.Luau;

/// <summary>Luau in the built in script editor.</summary>
internal sealed class LuauLanguage(string path) : CodeLanguage
{
    private static readonly (char, char)[] s_pairs = [('(', ')'), ('[', ']'), ('{', '}'), ('"', '"'), ('\'', '\''), ('`', '`')];

    [ScriptLanguage(LuauImporter.Extension)]
    private static CodeLanguage Create(string path) => new LuauLanguage(path);

    public override string Name => "Luau";
    public override ICodeLexer Lexer => LuauLexer.Instance;
    public override string LineComment => "--";
    public override string BlockCommentStart => "--[[";
    public override string BlockCommentEnd => "]]";
    public override IReadOnlyList<(char Open, char Close)> AutoClosingPairs => s_pairs;

    public override bool IsCompletionTrigger(char c) => c is '.' or ':';

    // The last letters of end, else, elseif and until.
    public override bool IsFormatOnTypeTrigger(char c) => c is 'd' or 'e' or 'f' or 'l';

    public override bool IndentsNextLine(string lineBeforeCaret)
    {
        if (base.IndentsNextLine(lineBeforeCaret)) return true;
        var tokens = new List<CodeToken>();
        LuauLexer.Instance.Tokenize(lineBeforeCaret, 0, tokens);
        string[] words = [.. tokens.Where(token => token.Kind is not (CodeTokenKind.Plain or CodeTokenKind.Comment)).Select(token => lineBeforeCaret.Substring(token.Start, token.Length))];
        if (words.Length == 0) return false;
        if (words[^1] is "then" or "do" or "repeat") return true;
        if (words[^1] == "else") return words.Length == 1 || !words.Contains("if"); // And not one in a value

        // A function's first line ends with what it takes or returns.
        int function = System.Array.LastIndexOf(words, "function");
        return function >= 0 && words[^1] != "function" && !words.Skip(function).Contains("end") && words.Skip(function).Count(word => word == "(") is > 0 and var opened
            && opened == words.Skip(function).Count(word => word == ")") && !words.Skip(function).Contains("return");
    }

    public override List<CodeFoldRange> ComputeFolds(string[] lines, CancellationToken ct)
    {
        List<CodeFoldRange> folds = base.ComputeFolds(lines, ct);
        ct.ThrowIfCancellationRequested();
        folds.AddRange(LuauBlocks.Find(lines).Select(block => new CodeFoldRange(block.Start, block.End)));
        folds.Sort((a, b) => a.StartLine != b.StartLine ? a.StartLine.CompareTo(b.StartLine) : b.EndLine.CompareTo(a.EndLine));
        return folds;
    }

    public override CodeLanguageSession CreateSession(CodeDocument document) => new LuauSession(path, document.GetText("\n"));
}
