using DocuPatch.Exceptions;
using DocuPatch.Models;
using System.Text;
using System.Text.RegularExpressions;

namespace DocuPatch.Parsing;

/// <summary>
/// Parses minimal markdown into Run objects.
/// Supports: **bold** / __bold__, *italic* / _italic_ (underscores inside a word stay literal),
/// ~~strike~~, [text](url "optional title"), {PAGE}-style field markers,
/// [TAB] / [TAB:left|center|right] tab markers, and backslash escapes for Markdown punctuation.
/// </summary>
/// <remarks>
/// Emphasis markers only apply when they are properly paired: an opening marker must be followed
/// by a non-space character, a closing marker must be preceded by one, and every opener needs a
/// matching closer. Unpaired markers (for example "Terms apply*" or "5 * 3") stay literal text.
/// A backslash before one of <c>* _ ~ [ ] \ { } | `</c> produces that character literally; any
/// other backslash is kept as-is (so "C:\temp" is unchanged).
/// </remarks>
public static class MarkdownParser
{
    // CommonMark inline link tail after "[text]": "(" destination [title] ")". The destination is
    // <...> (may contain spaces) or a run of non-space characters with balanced parentheses, e.g.
    // https://en.wikipedia.org/wiki/Foo_(bar); the optional title is "...", '...', or (...).
    private static readonly Regex LinkTailRegex = new(
        @"\G\(\s*(?:<(?<dest>[^<>\n]*)>|(?<dest>(?:[^\s()\\]|\\.|\((?:[^\s()\\]|\\.)*\))+))?" +
        @"(?:\s+(?:""(?<title>(?:[^""\\]|\\.)*)""|'(?<title>(?:[^'\\]|\\.)*)'|\((?<title>(?:[^()\\]|\\.)*)\)))?\s*\)",
        RegexOptions.Compiled);

    // Only the exact [TAB] and [TAB:...] forms are tab markers; "[Table 3]" is ordinary text.
    private static readonly Regex TabRegex =
        new(@"\G\[TAB(?::([^\]]*))?\]", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex FieldRegex = new(@"\G\{([^{}\\]*)\}", RegexOptions.Compiled);

    /// <summary>
    /// Characters that a preceding backslash turns into literal text: DocuPatch's own markup. A backslash
    /// is not itself escapable, so paths such as \\server\share and C:\temp are kept verbatim.
    /// </summary>
    public const string EscapableCharacters = "*_~[]{}|`";

    private static readonly string[] TabAlignments = ["left", "center", "right"];

    private enum TokenKind { Text, Delimiter, Link, Tab, Field }

    private sealed class Token
    {
        public TokenKind Kind { get; init; }
        public string Text { get; init; } = "";
        public string? Url { get; init; }
        public string? Title { get; init; }
        public string? TabType { get; init; }
        public bool CanOpen { get; init; }
        public bool CanClose { get; init; }
        public bool Active { get; set; }
        public bool Opens { get; set; }

        /// <summary>Identifies the run of identical delimiter characters this marker was cut from.</summary>
        public int RunId { get; init; }
    }

    /// <summary>
    /// Parses markdown text into a list of Runs.
    /// </summary>
    public static List<Run> Parse(string text)
    {
        var tokens = Tokenize(text);
        MatchDelimiters(tokens);
        return BuildRuns(tokens);
    }

    /// <summary>Removes backslash escapes for Markdown punctuation, leaving other backslashes intact.</summary>
    public static string Unescape(string text)
    {
        if (!text.Contains('\\')) return text;
        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length && EscapableCharacters.Contains(text[i + 1]))
                i++;
            builder.Append(text[i]);
        }
        return builder.ToString();
    }

    /// <summary>True when <paramref name="character"/> occurs in <paramref name="text"/> without a backslash escape.</summary>
    public static bool ContainsUnescaped(string text, char character)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length && EscapableCharacters.Contains(text[i + 1]))
            {
                i++;
                continue;
            }
            if (text[i] == character) return true;
        }
        return false;
    }

    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var buffer = new StringBuilder();

        void FlushText()
        {
            if (buffer.Length == 0) return;
            tokens.Add(new Token { Kind = TokenKind.Text, Text = buffer.ToString() });
            buffer.Clear();
        }

        var i = 0;
        int runStart = 0, runEnd = 0, runId = 0;
        while (i < text.Length)
        {
            var c = text[i];

            if (c == '\\' && i + 1 < text.Length && EscapableCharacters.Contains(text[i + 1]))
            {
                buffer.Append(text[i + 1]);
                i += 2;
                continue;
            }

            var marker = c switch
            {
                '*' => i + 1 < text.Length && text[i + 1] == '*' ? "**" : "*",
                '_' => i + 1 < text.Length && text[i + 1] == '_' ? "__" : "_",
                '~' when i + 1 < text.Length && text[i + 1] == '~' => "~~",
                _ => null
            };
            if (marker != null)
            {
                // CommonMark decides what a marker may do from the characters around its whole
                // delimiter run, not around the marker alone: in "****1234" or "Name: ________" the
                // markers of one run are not each other's content.
                if (i >= runEnd)
                {
                    runStart = i;
                    runEnd = i;
                    while (runEnd < text.Length && text[runEnd] == c) runEnd++;
                    runId++;
                }
                var before = runStart > 0 ? text[runStart - 1] : (char?)null;
                var after = runEnd < text.Length ? text[runEnd] : (char?)null;
                var canOpen = after.HasValue && !char.IsWhiteSpace(after.Value);
                var canClose = before.HasValue && !char.IsWhiteSpace(before.Value);
                if (c == '_')
                {
                    // CommonMark: underscores inside a word (snake_case, 2_000_000) are never emphasis.
                    var leftFlanking = canOpen && (!IsPunctuation(after!.Value) || before == null ||
                                                   char.IsWhiteSpace(before.Value) || IsPunctuation(before.Value));
                    var rightFlanking = canClose && (!IsPunctuation(before!.Value) || after == null ||
                                                     char.IsWhiteSpace(after.Value) || IsPunctuation(after.Value));
                    canOpen = leftFlanking && (!rightFlanking || IsPunctuation(before!.Value));
                    canClose = rightFlanking && (!leftFlanking || IsPunctuation(after!.Value));
                }
                FlushText();
                tokens.Add(new Token
                {
                    Kind = TokenKind.Delimiter,
                    Text = marker,
                    CanOpen = canOpen,
                    CanClose = canClose,
                    RunId = runId
                });
                i += marker.Length;
                continue;
            }

            if (c == '[')
            {
                if (TryParseLink(text, i, out var linkLength, out var linkText, out var url, out var title))
                {
                    FlushText();
                    tokens.Add(new Token
                    {
                        Kind = TokenKind.Link,
                        Text = linkText,
                        Url = url,
                        Title = title
                    });
                    i += linkLength;
                    continue;
                }

                var tab = TabRegex.Match(text, i);
                if (tab.Success)
                {
                    FlushText();
                    tokens.Add(new Token { Kind = TokenKind.Tab, TabType = ParseTabType(tab) });
                    i += tab.Length;
                    continue;
                }
            }

            if (c == '{')
            {
                var field = FieldRegex.Match(text, i);
                if (field.Success)
                {
                    FlushText();
                    tokens.Add(new Token { Kind = TokenKind.Field, Text = field.Value });
                    i += field.Length;
                    continue;
                }
            }

            buffer.Append(c);
            i++;
        }

        FlushText();
        return tokens;
    }

    private static bool IsPunctuation(char c) => char.IsPunctuation(c) || char.IsSymbol(c);

    /// <summary>
    /// Parses a CommonMark inline link at <paramref name="start"/> ('['). The link text may contain
    /// escaped brackets and balanced nested brackets; the title (if any) becomes the link's ScreenTip.
    /// </summary>
    private static bool TryParseLink(string text, int start, out int length, out string linkText, out string url, out string? title)
    {
        length = 0; linkText = url = ""; title = null;
        var depth = 0;
        var close = -1;
        for (var i = start + 1; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length && EscapableCharacters.Contains(text[i + 1])) { i++; continue; }
            if (text[i] == '[') depth++;
            else if (text[i] == ']' && depth-- == 0) { close = i; break; }
        }
        if (close <= start + 1)
            return false;
        var tail = LinkTailRegex.Match(text, close + 1);
        if (!tail.Success || tail.Groups["dest"].Value.Length == 0)
            return false;
        linkText = Unescape(text[(start + 1)..close]);
        url = tail.Groups["dest"].Value;
        title = tail.Groups["title"].Success ? UnescapeAll(tail.Groups["title"].Value) : null;
        length = tail.Index + tail.Length - start;
        return true;
    }

    /// <summary>CommonMark backslash escapes of any ASCII punctuation (used for link titles).</summary>
    private static string UnescapeAll(string text) =>
        Regex.Replace(text, @"\\([!-/:-@\[-`{-~])", "$1");

    private static string ParseTabType(Match tab)
    {
        if (!tab.Groups[1].Success)
            return "tab";

        var alignment = tab.Groups[1].Value.Trim();
        var canonical = TabAlignments.FirstOrDefault(a => a.Equals(alignment, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidCommandException(
                $"Invalid tab marker '{tab.Value}'. Valid markers: [TAB], [TAB:left], [TAB:center], [TAB:right]",
                "To write the bracketed text literally, escape the bracket: \\[TAB:...]");
        return $"ptab:{canonical}";
    }

    /// <summary>
    /// Pairs emphasis markers per kind. A marker closes the most recent unmatched opener of the
    /// same kind when it can close; otherwise it becomes an opener when it can open. Markers left
    /// unpaired are rendered as literal text.
    /// </summary>
    private static void MatchDelimiters(List<Token> tokens)
    {
        var openers = new Dictionary<string, Stack<Token>>(StringComparer.Ordinal);
        foreach (var token in tokens.Where(t => t.Kind == TokenKind.Delimiter))
        {
            if (!openers.TryGetValue(token.Text, out var stack))
                openers[token.Text] = stack = new Stack<Token>();

            // A marker never closes one from its own run: that would be emphasis around nothing, and
            // the markers ("x****y") would vanish from the text.
            if (token.CanClose && stack.Count > 0 && stack.Peek().RunId != token.RunId)
            {
                var opener = stack.Pop();
                opener.Active = true;
                opener.Opens = true;
                token.Active = true;
                token.Opens = false;
            }
            else if (token.CanOpen)
            {
                stack.Push(token);
            }
        }
    }

    private static List<Run> BuildRuns(List<Token> tokens)
    {
        var runs = new List<Run>();
        var current = new StringBuilder();
        int bold = 0, italic = 0, strike = 0;

        void FlushRun()
        {
            if (current.Length == 0) return;
            // Unescaped {MARKER} text always becomes its own field token, so marker-like text in a
            // plain run can only come from escaped braces and must stay literal.
            runs.Add(new Run
            {
                Text = current.ToString(),
                Bold = bold > 0,
                Italic = italic > 0,
                Strike = strike > 0,
                NoFieldExpansion = true
            });
            current.Clear();
        }

        foreach (var token in tokens)
        {
            switch (token.Kind)
            {
                case TokenKind.Text:
                    current.Append(token.Text);
                    break;

                case TokenKind.Delimiter when !token.Active:
                    current.Append(token.Text);
                    break;

                case TokenKind.Delimiter:
                    FlushRun();
                    var delta = token.Opens ? 1 : -1;
                    if (token.Text is "**" or "__") bold += delta;
                    else if (token.Text is "*" or "_") italic += delta;
                    else strike += delta;
                    break;

                case TokenKind.Link:
                    FlushRun();
                    runs.Add(new Run
                    {
                        Text = token.Text,
                        Hyperlink = token.Url,
                        HyperlinkTooltip = token.Title,
                        Bold = bold > 0,
                        Italic = italic > 0,
                        Strike = strike > 0
                    });
                    break;

                case TokenKind.Tab:
                    FlushRun();
                    runs.Add(new Run
                    {
                        Text = "",
                        TabType = token.TabType,
                        Bold = bold > 0,
                        Italic = italic > 0,
                        Strike = strike > 0
                    });
                    break;

                case TokenKind.Field:
                    FlushRun();
                    // Keep the marker text; run construction expands supported field codes.
                    runs.Add(new Run
                    {
                        Text = token.Text,
                        Bold = bold > 0,
                        Italic = italic > 0,
                        Strike = strike > 0
                    });
                    break;
            }
        }

        FlushRun();
        return runs;
    }
}
