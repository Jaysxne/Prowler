// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.OrigamiUI;

namespace Prowl.Editor.Luau;

/// <summary>Splits Luau into coloured tokens a line at a time, with no compiler behind it.</summary>
/// <remarks>The low byte of a state is its mode, and the rest the number of = in the brackets to look for, or the quote.</remarks>
internal sealed class LuauLexer : ICodeLexer
{
    private const int ModeCode = 0, ModeComment = 1, ModeLongString = 2, ModeString = 3;

    public static readonly LuauLexer Instance = new();

    private static readonly HashSet<string> s_keywords =
    [
        with(StringComparer.Ordinal), "and", "false", "function", "local", "nil", "not", "or", "true", "self",
    ];

    private static readonly HashSet<string> s_control =
    [
        with(StringComparer.Ordinal), "break", "do", "else", "elseif", "end", "for", "if", "in", "repeat", "return", "then", "until", "while",
    ];

    public int Tokenize(string line, int state, List<CodeToken>? tokens)
    {
        int at = 0, detail = state >> 8;
        switch (state & 0xFF)
        {
            case ModeComment:
            case ModeLongString:
                if (!LongText(line, ref at, 0, detail, (state & 0xFF) == ModeComment, tokens)) return state;
                break;
            case ModeString:
                if (!Text(line, ref at, 0, (char)detail, tokens)) return state;
                break;
        }
        return Code(line, ref at, tokens, inText: false);
    }

    private static void Emit(List<CodeToken>? tokens, int from, int to, CodeTokenKind kind)
    {
        if (to > from) tokens?.Add(new CodeToken(from, to - from, kind));
    }

    private static char At(string line, int i) => i < line.Length ? line[i] : '\0';

    private static bool IsWord(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    // Up to the end of the line, or to the bracket that closes a value inside text.
    private static int Code(string line, ref int at, List<CodeToken>? tokens, bool inText)
    {
        int depth = 0;
        while (at < line.Length)
        {
            char c = line[at];
            int from = at;

            if (char.IsWhiteSpace(c))
            {
                while (at < line.Length && char.IsWhiteSpace(line[at])) at++;
                Emit(tokens, from, at, CodeTokenKind.Plain);
            }
            else if (c == '-' && At(line, at + 1) == '-')
            {
                at += 2;
                if (LongLevel(line, at) is var level and >= 0)
                {
                    at += level + 2;
                    if (!LongText(line, ref at, from, level, isComment: true, tokens)) return ModeComment | (level << 8);
                    continue;
                }
                Emit(tokens, from, line.Length, At(line, at) == '!' ? CodeTokenKind.Preprocessor : CodeTokenKind.Comment);
                at = line.Length;
            }
            else if (c == '[' && LongLevel(line, at) is var level and >= 0)
            {
                at += level + 2;
                if (!LongText(line, ref at, from, level, isComment: false, tokens)) return ModeLongString | (level << 8);
            }
            else if (c is '"' or '\'' or '`')
            {
                at++;
                if (!Text(line, ref at, from, c, tokens)) return ModeString | (c << 8);
            }
            else if (char.IsAsciiDigit(c) || (c == '.' && char.IsAsciiDigit(At(line, at + 1))))
            {
                Number(line, ref at);
                Emit(tokens, from, at, CodeTokenKind.Number);
            }
            else if (IsWord(c) || (c == '@' && IsWord(At(line, at + 1))))
            {
                at++;
                while (at < line.Length && IsWord(line[at])) at++;
                if (tokens != null) Emit(tokens, from, at, c == '@' ? CodeTokenKind.Preprocessor : KindOf(line, from, at));
            }
            else if (c == '.' && At(line, at + 1) == '.')
            {
                while (At(line, at) == '.') at++; // Joins text, so a digit after it starts a number of its own
                Emit(tokens, from, at, CodeTokenKind.Punctuation);
            }
            else
            {
                if (inText && c == '{') depth++;
                else if (inText && c == '}' && depth-- == 0) return ModeCode;
                at++;
                Emit(tokens, from, at, "+-*/%^#=~<>&|?".Contains(c) ? CodeTokenKind.Operator : CodeTokenKind.Punctuation);
            }
        }
        return ModeCode;
    }

    private static CodeTokenKind KindOf(string line, int from, int to)
    {
        string word = line[from..to];
        int before = from - 1;
        while (before >= 0 && line[before] == ' ') before--;
        bool isMember = before >= 0 && (line[before] == ':' || line[before] == '.') && !(before > 0 && line[before - 1] == line[before]);
        if (!isMember || word is "nil" or "true" or "false")
        {
            if (s_control.Contains(word)) return CodeTokenKind.ControlKeyword;
            if (s_keywords.Contains(word)) return CodeTokenKind.Keyword;
        }

        int after = to;
        while (At(line, after) == ' ') after++;
        char next = At(line, after);

        // Words that only mean something where a name can't follow another one.
        if (!isMember && word is "type" or "export" && (char.IsAsciiLetter(next) || next == '_') && string.IsNullOrWhiteSpace(line[..from].Replace("export", ""))) return CodeTokenKind.Keyword;
        if (!isMember && word == "continue" && next is '\0' or ';' && string.IsNullOrWhiteSpace(line[..from].Replace("then", ""))) return CodeTokenKind.ControlKeyword;
        return next is '(' or '"' or '\'' or '`' ? CodeTokenKind.Method : CodeTokenKind.Identifier;
    }

    // The number of = in an opening long bracket, or -1.
    private static int LongLevel(string line, int at)
    {
        if (At(line, at) != '[') return -1;
        int end = at + 1;
        while (At(line, end) == '=') end++;
        return At(line, end) == '[' ? end - at - 1 : -1;
    }

    private static bool LongText(string line, ref int at, int from, int level, bool isComment, List<CodeToken>? tokens)
    {
        string close = "]" + new string('=', level) + "]";
        int end = line.IndexOf(close, at, StringComparison.Ordinal);
        at = end < 0 ? line.Length : end + close.Length;
        Emit(tokens, from, at, isComment ? CodeTokenKind.Comment : CodeTokenKind.String);
        return end >= 0;
    }

    // False when the text goes on in the next line, as it does after a backslash.
    private static bool Text(string line, ref int at, int from, char quote, List<CodeToken>? tokens)
    {
        while (at < line.Length)
        {
            char c = line[at];
            if (c == '\\')
            {
                Emit(tokens, from, at, CodeTokenKind.String);
                from = at;
                if (at + 1 >= line.Length)
                {
                    Emit(tokens, from, ++at, CodeTokenKind.StringEscape);
                    return false;
                }
                at += 2;
                if (line[at - 1] == 'x') while (at < line.Length && at < from + 4 && char.IsAsciiHexDigit(line[at])) at++;
                else if (line[at - 1] == 'u' && At(line, at) == '{') at = line.IndexOf('}', at) is var end and >= 0 ? end + 1 : line.Length;
                else if (char.IsAsciiDigit(line[at - 1])) while (at < line.Length && at < from + 4 && char.IsAsciiDigit(line[at])) at++;
                Emit(tokens, from, at, CodeTokenKind.StringEscape);
                from = at;
                continue;
            }
            at++;
            if (c == quote) break;
            if (c != '{' || quote != '`') continue;

            Emit(tokens, from, at - 1, CodeTokenKind.String);
            Emit(tokens, at - 1, at, CodeTokenKind.Punctuation);
            Code(line, ref at, tokens, inText: true);
            if (at < line.Length) Emit(tokens, at, ++at, CodeTokenKind.Punctuation);
            from = at;
        }
        Emit(tokens, from, at, CodeTokenKind.String);
        return true;
    }

    private static void Number(string line, ref int at)
    {
        bool isPlain = line[at] != '0' || (char)(At(line, at + 1) | 0x20) is not ('x' or 'b');
        bool hasPoint = false;
        if (!isPlain) at += 2;
        while (at < line.Length)
        {
            char c = line[at];
            if (isPlain && c is 'e' or 'E' && At(line, at + 1) is '+' or '-') at += 2;
            else if (isPlain && c == '.' && !hasPoint && At(line, at + 1) != '.') { hasPoint = true; at++; }
            else if (IsWord(c)) at++;
            else break;
        }
    }
}
