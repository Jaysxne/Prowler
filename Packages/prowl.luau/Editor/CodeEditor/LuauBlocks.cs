// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.OrigamiUI;

namespace Prowl.Editor.Luau;

/// <summary>Finds which lines open and close each other in a script, from its words alone.</summary>
internal static class LuauBlocks
{
    private readonly record struct Block(string Word, int Line);

    /// <summary>The first and last line of every block that is longer than one, inner ones before the ones they are in.</summary>
    public static List<(int Start, int End)> Find(IReadOnlyList<string> lines)
    {
        var found = new List<(int, int)>();
        Read(lines, lines.Count, (open, line) => { if (line > open) found.Add((open, line)); });
        return found;
    }

    /// <summary>The line that opens the block a line closes or carries on by what it starts with, or -1.</summary>
    public static int OpenerOf(IReadOnlyList<string> lines, int line)
    {
        List<Block> open = Read(lines, line, null);
        string word = lines[line].Trim();
        return word switch
        {
            "end" => open.FindLastIndex(block => block.Word != "repeat") is var at and >= 0 ? open[at].Line : -1,
            "else" or "elseif" => open.FindLastIndex(block => block.Word == "if") is var at and >= 0 ? open[at].Line : -1,
            "until" => open.FindLastIndex(block => block.Word == "repeat") is var at and >= 0 ? open[at].Line : -1,
            _ => -1,
        };
    }

    // The blocks still open before a line.
    private static List<Block> Read(IReadOnlyList<string> lines, int end, Action<int, int>? onClosed)
    {
        var open = new List<Block>();
        var tokens = new List<CodeToken>();
        int state = 0;
        string before = ""; // The word or sign before the one being read
        bool inValue = false; // Whether the last if was a value, which has no end
        for (int line = 0; line < end; line++)
        {
            tokens.Clear();
            state = LuauLexer.Instance.Tokenize(lines[line], state, tokens);
            foreach (CodeToken token in tokens)
            {
                if (token.Kind is CodeTokenKind.Plain or CodeTokenKind.Comment or CodeTokenKind.Preprocessor) continue;
                string text = lines[line].Substring(token.Start, token.Length);
                if (token.Kind is CodeTokenKind.Keyword or CodeTokenKind.ControlKeyword)
                {
                    switch (text)
                    {
                        case "if":
                            inValue = before is "=" or "(" or "," or "{" or "[" or "return" or "and" or "or" or "not" or "in" or "+" or "-" or "*" or "/" or "<" or ">" or "." || (inValue && before is "else" or "then");
                            if (!inValue) open.Add(new Block(text, line));
                            break;
                        case "function" or "do" or "repeat":
                            open.Add(new Block(text, line));
                            inValue = false;
                            break;
                        case "local" or "return" or "for" or "while":
                            inValue = false;
                            break;
                        case "end" or "until":
                            inValue = false;
                            if (open.Count == 0) break;
                            onClosed?.Invoke(open[^1].Line, line);
                            open.RemoveAt(open.Count - 1);
                            break;
                    }
                }
                before = token.Kind is CodeTokenKind.String or CodeTokenKind.Number ? "" : text;
            }
        }
        return open;
    }
}
