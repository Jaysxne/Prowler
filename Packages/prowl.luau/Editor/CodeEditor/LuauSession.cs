// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Editor.Projects;
using Prowl.OrigamiUI;
using Prowl.Runtime;
using Prowl.Runtime.Luau;

namespace Prowl.Editor.Luau;

/// <summary>What the type checker knows, for one open script.</summary>
internal sealed partial class LuauSession : CodeLanguageSession
{
    // A name is added after any of these. Not by = or {, which follow names that are new.
    private const string CommitCharacters = ".:(),[]";

    private sealed record Choice(LuauSuggestion Suggestion, bool IsCallback);

    /// <summary>Its path in the project, as the checker names it.</summary>
    public string Path { get; }

    /// <summary>What is written in it now.</summary>
    public string Text { get; private set; }

    public LuauSession(string path, string text)
    {
        Path = Project.Current?.GetAssetPath(path) ?? path;
        Text = text;
        LuauWorkspace.Open(this);
    }

    public override void Dispose()
    {
        LuauWorkspace.Close(this);
        base.Dispose();
    }

    public override void OnTextReset(string text) => Text = text;

    public override void OnTextChanged(TextChange change)
        => Text = string.Concat(Text.AsSpan(0, change.StartOffset), change.NewText, Text.AsSpan(Math.Min(Text.Length, change.StartOffset + change.OldText.Length)));

    public override async Task<IReadOnlyList<CodeDiagnostic>> GetDiagnosticsAsync(CancellationToken ct)
    {
        string text = Text;
        List<LuauDiagnostic> found = await LuauWorkspace.Ask(checker => checker.Check(Path), ct).ConfigureAwait(false);
        return [.. found.Where(mistake => mistake.Path == Path).Select(mistake =>
        {
            int start = OffsetOf(text, mistake.Line - 1, mistake.Column - 1), end = OffsetOf(text, mistake.EndLine - 1, mistake.EndColumn - 1);
            if (end <= start) (start, end) = start < text.Length && text[start] != '\n' ? (start, start + 1) : (Math.Max(0, start - 1), start);
            return new CodeDiagnostic
            {
                Start = start,
                Length = end - start,
                Severity = mistake.IsSyntax ? CodeDiagnosticSeverity.Error : CodeDiagnosticSeverity.Warning, // It runs all the same
                Message = mistake.Message,
            };
        })];
    }

    #region Completion

    public override async Task<CodeCompletionList?> GetCompletionsAsync(int offset, CodeCompletionTrigger trigger, CancellationToken ct)
    {
        string text = Text;
        int start = offset;
        while (start > 0 && IsWord(text[start - 1])) start--;
        int lineStart = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1;
        string before = text[lineStart..start];
        if (before.EndsWith("..", StringComparison.Ordinal) && trigger.Character == '.') return null; // Joins text
        if (NewName().IsMatch(before)) return null;

        (int line, int column) = PositionOf(text, offset);
        bool isCallback = ScriptFunction().Match(before) is { Success: true } function && function.Groups[1].Value == ReturnedName().Match(text).Groups[1].Value;
        List<LuauSuggestion> found = await LuauWorkspace.Ask(checker => checker.Complete(Path, line, column), ct).ConfigureAwait(false);

        var items = new List<CodeCompletionItem>();
        if (isCallback)
        {
            // What the engine calls, less what the script has already.
            HashSet<string> has = [.. WrittenFunction().Matches(text).Select(match => match.Groups[1].Value)];
            foreach (string callback in LuauProblems.Definitions().Callbacks.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = callback.Split(':', 2);
                if (has.Contains(parts[0])) continue;
                string takes = parts[1].Length == 0 ? "" : parts[1] == "number" ? "dt" : "other";
                var suggestion = new LuauSuggestion(parts[0], LuauSuggestionKind.Function, "", $"{parts[0]}({takes}{(takes.Length == 0 ? "" : ": " + parts[1])})", IsMethod: true);
                items.Add(new CodeCompletionItem
                {
                    Label = parts[0], Detail = "called by the engine", Kind = CodeSymbolKind.Event, InsertText = $"{parts[0]}({takes})", CommitCharacters = "", Preselect = parts[0] == "Update",
                    Data = new Choice(suggestion, IsCallback: true),
                });
            }
            return items.Count == 0 ? null : new CodeCompletionList { Items = items, SpanStart = start };
        }

        // Once for them all, as asking goes over every assembly there is.
        IReadOnlyDictionary<string, Type> types = LuauTypes.All();
        foreach (LuauSuggestion suggestion in found.Where(suggestion => IsWorthShowing(suggestion, types)))
            items.Add(new CodeCompletionItem
            {
                Label = suggestion.Name,
                Detail = suggestion.Gives.Length == 0 ? null : suggestion.Gives,
                Kind = KindOf(suggestion, types),
                CommitCharacters = suggestion.Kind is LuauSuggestionKind.Keyword or LuauSuggestionKind.Text ? "" : CommitCharacters,
                Data = new Choice(suggestion, IsCallback: false),
            });
        return new CodeCompletionList { Items = items, SpanStart = start };
    }

    // Scripts can use every type of the libraries under the engine too, which are thousands and hardly ever wanted. Luau also
    // has type functions, with the names of operators.
    private static bool IsWorthShowing(LuauSuggestion suggestion, IReadOnlyDictionary<string, Type> types) => suggestion.Kind switch
    {
        LuauSuggestionKind.Local => suggestion.Gives != "any" || !types.ContainsKey(suggestion.Name),
        LuauSuggestionKind.Type => !char.IsAsciiLetterLower(suggestion.Name[0]) || suggestion.Name is "any" or "boolean" or "buffer" or "nil" or "number" or "string" or "thread" or "unknown",
        _ => true,
    };

    public override CodeCompletionCommit? ResolveCompletion(CodeCompletionList list, CodeCompletionItem item, int caretOffset, char commitChar)
    {
        if (item.Data is not Choice choice) return null;
        string text = Text;
        int start = list.SpanStart, end = caretOffset;
        while (end < text.Length && IsWord(text[end])) end++;
        if (choice.IsCallback)
            return Replace(start, end, end < text.Length && text[end] == '(' ? item.Label : item.InsertText!);

        // What is called on an object needs a colon, which is easily missed coming from C#.
        bool hasDot = start > 1 && text[start - 1] == '.' && text[start - 2] != '.';
        return choice.Suggestion.IsMethod && hasDot ? Replace(start - 1, end, ":" + item.Label) : null;

        static CodeCompletionCommit Replace(int from, int to, string with)
            => new() { Edits = [new CodeTextEdit(from, to - from, with)], CaretOffset = from + with.Length };
    }

    public override Task<CodeQuickInfo?> GetCompletionDescriptionAsync(CodeCompletionItem item, CancellationToken ct)
        => Task.FromResult(item.Data is Choice { Suggestion.Kind: not (LuauSuggestionKind.Keyword or LuauSuggestionKind.Text) } choice
            ? new CodeQuickInfo { Signature = Coloured(choice.Suggestion) } : null);

    #endregion

    public override async Task<CodeQuickInfo?> GetQuickInfoAsync(int offset, CancellationToken ct)
    {
        string text = Text;
        int start = offset, end = offset;
        while (start > 0 && IsWord(text[start - 1])) start--;
        while (end < text.Length && IsWord(text[end])) end++;
        if (start == end) return null;
        (int line, int column) = PositionOf(text, start);
        LuauSuggestion? found = await LuauWorkspace.Ask(checker => checker.Describe(Path, line, column), ct).ConfigureAwait(false);
        return found == null || found.Name != text[start..end] ? null : new CodeQuickInfo { SpanStart = start, SpanLength = end - start, Signature = Coloured(found) };
    }

    // The names of types, which the lexer can't tell from others.
    public override Task<IReadOnlyList<CodeClassifiedSpan>> GetClassificationsAsync(int start, int length, CancellationToken ct)
    {
        string text = Text;
        return Task.Run<IReadOnlyList<CodeClassifiedSpan>>(() =>
        {
            IReadOnlyDictionary<string, Type> types = LuauTypes.All();
            HashSet<string> own = [.. OwnName().Matches(text).Select(match => match.Groups[1].Value)];
            var spans = new List<CodeClassifiedSpan>();
            var tokens = new List<CodeToken>();
            int state = 0, at = 0;
            foreach (string line in text.Split('\n'))
            {
                ct.ThrowIfCancellationRequested();
                if (at > start + length) break;
                tokens.Clear();
                state = LuauLexer.Instance.Tokenize(line, state, tokens);
                foreach (CodeToken token in tokens)
                {
                    if (at + token.End < start || token.Kind is not (CodeTokenKind.Identifier or CodeTokenKind.Method)) continue;
                    if (token.Start > 0 && line[token.Start - 1] == '.') continue;
                    if (token.Start > 0 && line[token.Start - 1] == ':' && token.Kind == CodeTokenKind.Method) continue;
                    string name = line.Substring(token.Start, token.Length);
                    if (!own.Contains(name) && types.TryGetValue(name, out Type? type)) spans.Add(new CodeClassifiedSpan(at + token.Start, token.Length, TokenKindOf(type)));
                }
                at += line.Length + 1;
            }
            return spans;
        }, ct);
    }

    public override Task<IReadOnlyList<CodeTextEdit>> FormatOnTypeAsync(int offset, char typed, CancellationToken ct)
    {
        string[] lines = Text.Split('\n');
        (int line, _) = PositionOf(Text, offset);
        IReadOnlyList<CodeTextEdit> edits = [];
        if (lines[line].Trim() is "end" or "else" or "elseif" or "until" && LuauBlocks.OpenerOf(lines, line) is var opener and >= 0)
        {
            string indent = Indent(lines[line]), wanted = Indent(lines[opener]);
            if (indent != wanted) edits = [new CodeTextEdit(lines.Take(line).Sum(before => before.Length + 1), indent.Length, wanted)];
        }
        return Task.FromResult(edits);

        static string Indent(string line) => line[..(line.Length - line.TrimStart().Length)];
    }

    #region Showing types

    private static List<CodeTaggedText> Coloured(LuauSuggestion suggestion)
    {
        var parts = new List<CodeTaggedText>();
        string text = suggestion.Text;
        IReadOnlyDictionary<string, Type> types = LuauTypes.All();
        if (suggestion.Kind is LuauSuggestionKind.Class or LuauSuggestionKind.Type && types.TryGetValue(suggestion.Name, out Type? named))
            return [new(named.IsEnum ? "enum " : named.IsValueType ? "struct " : named.IsInterface ? "interface " : "class ", CodeTokenKind.Keyword), new(text, TokenKindOf(named))];

        var tokens = new List<CodeToken>();
        foreach (string line in text.Split('\n'))
        {
            if (parts.Count > 0) parts.Add(new CodeTaggedText("\n"));
            tokens.Clear();
            LuauLexer.Instance.Tokenize(line, 0, tokens);
            foreach (CodeToken token in tokens)
            {
                string word = line.Substring(token.Start, token.Length);
                bool isType = token.Start > 0 && token.Kind is CodeTokenKind.Identifier or CodeTokenKind.Method;
                CodeTokenKind kind = isType && types.TryGetValue(word, out Type? type) ? TokenKindOf(type)
                    : isType && word is "number" or "string" or "boolean" or "any" or "thread" or "buffer" ? CodeTokenKind.Keyword : token.Kind;
                parts.Add(new CodeTaggedText(word, kind));
            }
        }
        return parts;
    }

    private static CodeTokenKind TokenKindOf(Type type)
        => type.IsEnum ? CodeTokenKind.Enum : type.IsValueType ? CodeTokenKind.Struct : type.IsInterface ? CodeTokenKind.Interface : CodeTokenKind.Class;

    private static CodeSymbolKind KindOf(LuauSuggestion suggestion, IReadOnlyDictionary<string, Type> types) => suggestion.Kind switch
    {
        LuauSuggestionKind.Function => CodeSymbolKind.Method,
        LuauSuggestionKind.Event => CodeSymbolKind.Event,
        LuauSuggestionKind.Class or LuauSuggestionKind.Type => !types.TryGetValue(suggestion.Name, out Type? type) ? CodeSymbolKind.Class
            : type.IsEnum ? CodeSymbolKind.Enum : type.IsValueType ? CodeSymbolKind.Struct : type.IsInterface ? CodeSymbolKind.Interface : CodeSymbolKind.Class,
        LuauSuggestionKind.Local => CodeSymbolKind.Local,
        LuauSuggestionKind.Keyword => CodeSymbolKind.Keyword,
        LuauSuggestionKind.Text => CodeSymbolKind.Text,
        _ => types.TryGetValue(suggestion.Gives, out Type? given) && given.IsEnum && Enum.IsDefined(given, suggestion.Name) ? CodeSymbolKind.EnumMember : CodeSymbolKind.Property,
    };

    #endregion

    #region Places

    private static bool IsWord(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    // Luau counts columns in bytes of UTF-8, and lines from 0.
    private static (int Line, int Column) PositionOf(string text, int offset)
    {
        int start = offset == 0 ? 0 : text.LastIndexOf('\n', offset - 1) + 1;
        return (text.AsSpan(0, start).Count('\n'), Encoding.UTF8.GetByteCount(text.AsSpan(start, offset - start)));
    }

    private static int OffsetOf(string text, int line, int column)
    {
        int at = 0;
        for (; line > 0; line--)
        {
            int end = text.IndexOf('\n', at);
            if (end < 0) return text.Length;
            at = end + 1;
        }
        while (column > 0 && at < text.Length && text[at] != '\n')
        {
            Rune.DecodeFromUtf16(text.AsSpan(at), out Rune rune, out int length);
            column -= rune.Utf8SequenceLength;
            at += length;
        }
        return at;
    }

    // Where a name is being made up, so there is nothing to suggest.
    [GeneratedRegex(@"(\blocal\s+(\w+\s*,\s*)*|\blocal\s+function\s+|\bfor\s+(\w+\s*,\s*)*|^\s*(export\s+)?type\s+|\bfunction\b[^()]*\((\s*\w+(\s*:\s*[\w.?]+)?\s*,)*\s*)$")]
    private static partial Regex NewName();

    [GeneratedRegex(@"^\s*function\s+(\w+)[:.]$")]
    private static partial Regex ScriptFunction();

    [GeneratedRegex(@"^return\s+(\w+)", RegexOptions.Multiline | RegexOptions.RightToLeft)]
    private static partial Regex ReturnedName();

    [GeneratedRegex(@"\bfunction\s+\w+[:.](\w+)\s*\(")]
    private static partial Regex WrittenFunction();

    [GeneratedRegex(@"\blocal\s+(?:function\s+)?(\w+)")]
    private static partial Regex OwnName();

    #endregion
}
