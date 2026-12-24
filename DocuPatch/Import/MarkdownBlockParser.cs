using System.Text.RegularExpressions;
using DocuPatch.Exceptions;

namespace DocuPatch.Import;

public enum MarkdownBlockKind
{
    Paragraph,
    Heading,
    BulletList,
    NumberedList,
    BlockQuote,
    CodeBlock,
    Table
}

public sealed record MarkdownListItem(string Text, int Level);

public sealed class MarkdownBlock
{
    public required MarkdownBlockKind Kind { get; init; }
    public string Text { get; init; } = "";
    public int Level { get; init; }
    public int? Start { get; init; }
    public IReadOnlyList<MarkdownListItem> Items { get; init; } = Array.Empty<MarkdownListItem>();
    public IReadOnlyList<IReadOnlyList<string>> Rows { get; init; } = Array.Empty<IReadOnlyList<string>>();
}

/// <summary>
/// Parses Markdown block structure for import planning. Inline formatting remains
/// in Markdown form and is rendered by the existing MarkdownParser in command handlers.
/// </summary>
public static partial class MarkdownBlockParser
{
    // A closing # sequence only counts when preceded by whitespace (CommonMark), so
    // "## Learning C#" keeps its trailing '#'.
    [GeneratedRegex(@"^\s*(#{1,6})\s+(.+?)(?:\s+#+)?\s*$")]
    private static partial Regex AtxHeadingRegex();

    [GeneratedRegex(@"^(\s*)[-+*]\s+(.+)$")]
    private static partial Regex BulletRegex();

    [GeneratedRegex(@"^(\s*)(\d+)[.)]\s+(.+)$")]
    private static partial Regex NumberedRegex();

    [GeneratedRegex(@"^\s*(?:[-+*]|\d+[.)])\s*$")]
    private static partial Regex EmptyListItemRegex();

    [GeneratedRegex(@"^\s*>\s?(.*)$")]
    private static partial Regex QuoteRegex();

    [GeneratedRegex(@"^\s*(```+|~~~+)")]
    private static partial Regex FenceRegex();

    [GeneratedRegex(@"^\s*(?:[-*_]\s*){3,}$")]
    private static partial Regex ThematicBreakRegex();

    [GeneratedRegex(@"!\[[^\]]*\]\([^)]+\)")]
    private static partial Regex ImageRegex();

    public static IReadOnlyList<MarkdownBlock> Parse(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
        var blocks = new List<MarkdownBlock>();

        for (var index = 0; index < lines.Length;)
        {
            if (string.IsNullOrWhiteSpace(lines[index]))
            {
                index++;
                continue;
            }

            var lineNumber = index + 1;
            var line = lines[index];

            // CommonMark indented code block: lines indented four or more columns (blank lines inside
            // it belong to it). It cannot interrupt a paragraph; paragraph continuation is handled below.
            if (IndentWidth(line) >= 4)
            {
                // After a list, indented content is a child block of the last item (CommonMark), not code.
                if (blocks.Count > 0 && blocks[^1].Kind is MarkdownBlockKind.BulletList or MarkdownBlockKind.NumberedList)
                    throw Unsupported(lineNumber, "Indented blocks inside list items are not supported");
                var content = new List<string>();
                while (index < lines.Length && (IndentWidth(lines[index]) >= 4 || string.IsNullOrWhiteSpace(lines[index])))
                {
                    content.Add(RemoveIndent(lines[index], 4));
                    index++;
                }
                while (content.Count > 0 && string.IsNullOrWhiteSpace(content[^1]))
                    content.RemoveAt(content.Count - 1);
                blocks.Add(new MarkdownBlock { Kind = MarkdownBlockKind.CodeBlock, Text = string.Join("\n", content) });
                continue;
            }

            if (FenceRegex().Match(line) is { Success: true } fenceMatch)
            {
                var fence = fenceMatch.Groups[1].Value;
                var content = new List<string>();
                index++;
                while (index < lines.Length && !lines[index].TrimStart().StartsWith(fence, StringComparison.Ordinal))
                {
                    content.Add(lines[index]);
                    index++;
                }

                if (index >= lines.Length)
                    throw Unsupported(lineNumber, "Unclosed fenced code block");

                index++;
                blocks.Add(new MarkdownBlock
                {
                    Kind = MarkdownBlockKind.CodeBlock,
                    Text = string.Join("\n", content)
                });
                continue;
            }

            if (AtxHeadingRegex().Match(line) is { Success: true } headingMatch)
            {
                var text = headingMatch.Groups[2].Value;
                ValidateInline(text, lineNumber);
                blocks.Add(new MarkdownBlock
                {
                    Kind = MarkdownBlockKind.Heading,
                    Level = headingMatch.Groups[1].Value.Length,
                    Text = text
                });
                index++;
                continue;
            }

            if (index + 1 < lines.Length && !IsBlockStart(line) && IsSetextUnderline(lines[index + 1], out var setextLevel))
            {
                ValidateInline(line.Trim(), lineNumber);
                blocks.Add(new MarkdownBlock
                {
                    Kind = MarkdownBlockKind.Heading,
                    Level = setextLevel,
                    Text = line.Trim()
                });
                index += 2;
                continue;
            }

            if (IsTableStart(lines, index))
            {
                var rows = new List<IReadOnlyList<string>> { SplitTableRow(line) };
                index += 2; // alignment/separator row is syntax, not content
                while (index < lines.Length && LooksLikeTableRow(lines[index]))
                {
                    rows.Add(SplitTableRow(lines[index]));
                    index++;
                }

                var columnCount = rows[0].Count;
                var badRow = rows.FindIndex(row => row.Count != columnCount);
                if (columnCount == 0 || badRow >= 0)
                    throw Unsupported(badRow > 0 ? lineNumber + badRow + 1 : lineNumber, "Markdown table rows must all have the same number of columns");

                foreach (var cell in rows.SelectMany(row => row))
                    ValidateInline(cell, lineNumber);

                blocks.Add(new MarkdownBlock { Kind = MarkdownBlockKind.Table, Rows = rows });
                continue;
            }

            if (TryParseListItem(line, out var ordered, out var item, out var start))
            {
                var items = new List<MarkdownListItem>();
                var listStart = start;
                // Each item's paragraph continues on following lines that start no other block, indented
                // or not ("lazy" continuation); hard line breaks apply as in paragraphs.
                void AddItem(MarkdownListItem listItem, int itemLine)
                {
                    var itemLines = new List<string> { lines[itemLine] };
                    var textStart = lines[itemLine].Length - listItem.Text.Length;
                    while (index < lines.Length && !string.IsNullOrWhiteSpace(lines[index]) &&
                           !TryParseListItem(lines[index], out _, out _, out _) && !StartsBlock(lines, index) &&
                           !IsSetextUnderline(lines[index], out _))
                    {
                        if (EmptyListItemRegex().IsMatch(lines[index]))
                            throw Unsupported(index + 1, "Empty list items are not supported");
                        ValidateInline(lines[index], index + 1);
                        itemLines.Add(lines[index]);
                        index++;
                    }
                    itemLines[0] = itemLines[0][textStart..];
                    items.Add(listItem with { Text = JoinParagraphLines(itemLines) });
                }
                index++;
                AddItem(item, index - 1);
                while (index < lines.Length)
                {
                    // Blank lines between items do not end the list (CommonMark "loose" lists).
                    var next = index;
                    while (next < lines.Length && string.IsNullOrWhiteSpace(lines[next])) next++;
                    if (next >= lines.Length || !TryParseListItem(lines[next], out var nextOrdered, out var nextItem, out _)) break;
                    // After a blank line, the other kind of list at the same or a lesser indent is a new list.
                    if (next > index && nextOrdered != ordered && nextItem.Level <= item.Level) break;
                    index = next;
                    if (nextOrdered != ordered)
                        throw Unsupported(index + 1, "Mixed bullet and numbered items in one contiguous list are not supported");

                    index++;
                    AddItem(nextItem, index - 1);
                }

                if (index < lines.Length
                    && !string.IsNullOrWhiteSpace(lines[index])
                    && char.IsWhiteSpace(lines[index][0]))
                {
                    throw Unsupported(index + 1, "Multi-line list items and indented child blocks are not supported");
                }

                blocks.Add(new MarkdownBlock
                {
                    Kind = ordered ? MarkdownBlockKind.NumberedList : MarkdownBlockKind.BulletList,
                    Items = AssignListLevels(items),
                    Start = ordered ? listStart : null
                });
                continue;
            }

            if (QuoteRegex().IsMatch(line))
            {
                // A quote holds paragraphs separated by blank quote lines ("> " alone); each becomes its
                // own quote paragraph. A line without '>' continues the current paragraph (lazy
                // continuation) unless it starts another block.
                var paragraphs = new List<List<string>> { new() };
                while (index < lines.Length)
                {
                    string quoteText;
                    if (QuoteRegex().Match(lines[index]) is { Success: true } quoteMatch)
                        quoteText = quoteMatch.Groups[1].Value;
                    else if (paragraphs[^1].Count > 0 && !string.IsNullOrWhiteSpace(lines[index]) && !StartsBlock(lines, index) &&
                             IndentWidth(lines[index]) < 4)
                        quoteText = lines[index];
                    else
                        break;

                    if (string.IsNullOrWhiteSpace(quoteText))
                    {
                        if (paragraphs[^1].Count > 0) paragraphs.Add(new List<string>());
                    }
                    else
                    {
                        // Deeper lines of a paragraph may be indented, but no line may start another block.
                        if (IsBlockStart(paragraphs[^1].Count == 0 ? quoteText : quoteText.TrimStart()) &&
                            (paragraphs[^1].Count == 0 || !NumberedRegex().IsMatch(quoteText) || CanInterruptParagraph(quoteText)))
                            throw Unsupported(index + 1, "Block quotes may contain only paragraphs; nested quotes, lists, headings, and code are not supported");
                        ValidateInline(quoteText, index + 1);
                        paragraphs[^1].Add(quoteText);
                    }
                    index++;
                }

                foreach (var quoteParagraph in paragraphs.Where(p => p.Count > 0))
                    blocks.Add(new MarkdownBlock
                    {
                        Kind = MarkdownBlockKind.BlockQuote,
                        Text = JoinParagraphLines(quoteParagraph)
                    });
                continue;
            }

            if (ThematicBreakRegex().IsMatch(line))
                throw Unsupported(lineNumber, "Thematic breaks are not supported; remove the rule or represent it in the DOCX template");

            if (line.TrimStart().StartsWith('<'))
                throw Unsupported(lineNumber, "Raw HTML blocks are not supported");

            var paragraphLines = new List<string>();
            while (index < lines.Length && !string.IsNullOrWhiteSpace(lines[index]) &&
                   !(paragraphLines.Count > 0 && IsSetextUnderline(lines[index], out _)) &&
                   !StartsBlock(lines, index, includeSetextHeading: paragraphLines.Count == 0))
            {
                ValidateInline(lines[index], index + 1);
                paragraphLines.Add(lines[index]);
                index++;
            }

            // An underline makes the whole paragraph above it a heading.
            if (paragraphLines.Count > 0 && index < lines.Length && IsSetextUnderline(lines[index], out var paragraphLevel))
            {
                blocks.Add(new MarkdownBlock
                {
                    Kind = MarkdownBlockKind.Heading,
                    Level = paragraphLevel,
                    Text = JoinParagraphLines(paragraphLines).Replace('\n', ' ')
                });
                index++;
                continue;
            }

            if (paragraphLines.Count == 0)
                throw Unsupported(lineNumber, $"Unsupported Markdown syntax: {line.Trim()}");

            blocks.Add(new MarkdownBlock
            {
                Kind = MarkdownBlockKind.Paragraph,
                Text = JoinParagraphLines(paragraphLines)
            });
        }

        return blocks.Select(block => block.Kind == MarkdownBlockKind.CodeBlock ? block : new MarkdownBlock
        {
            Kind = block.Kind,
            Level = block.Level,
            Start = block.Start,
            Text = UnescapeImportPunctuation(block.Text),
            Items = block.Items.Select(item => item with { Text = UnescapeImportPunctuation(item.Text) }).ToList(),
            Rows = block.Rows.Select(row => (IReadOnlyList<string>)row.Select(UnescapeImportPunctuation).ToList()).ToList()
        }).ToList();
    }

    /// <summary>
    /// Turns each item's indentation (held in <see cref="MarkdownListItem.Level"/>) into a nesting level.
    /// Nesting is relative: an item indented further than the one above it is its child, whatever the
    /// step (two spaces, four, or a tab), and an item indented less returns to the nearest level that
    /// is not deeper than it. The first item sits at level 0 unless it is indented four or more columns.
    /// </summary>
    private static List<MarkdownListItem> AssignListLevels(List<MarkdownListItem> items)
    {
        var result = new List<MarkdownListItem>(items.Count);
        if (items.Count == 0) return result;

        var baseLevel = items[0].Level / 4;
        var indents = new List<int>();
        foreach (var item in items)
        {
            var indent = item.Level;
            while (indents.Count > 0 && indent < indents[^1])
                indents.RemoveAt(indents.Count - 1);
            if (indents.Count == 0 || indent > indents[^1])
                indents.Add(indent);

            var level = baseLevel + indents.Count - 1;
            if (level > 8)
                throw new InvalidCommandException("Markdown list nesting exceeds Word's supported level 8");
            result.Add(item with { Level = level });
        }
        return result;
    }

    /// <summary>Leading indentation in columns, with tabs advancing to the next multiple of four.</summary>
    private static int IndentWidth(string line)
    {
        var width = 0;
        foreach (var character in line)
        {
            if (character == ' ') width++;
            else if (character == '\t') width += 4 - width % 4;
            else return width;
        }
        return width;
    }

    /// <summary>Removes up to <paramref name="columns"/> columns of leading indentation.</summary>
    private static string RemoveIndent(string line, int columns)
    {
        var width = 0;
        var index = 0;
        while (index < line.Length && width < columns && line[index] is ' ' or '\t')
        {
            width += line[index] == '\t' ? 4 - width % 4 : 1;
            index++;
        }
        return (width > columns ? new string(' ', width - columns) : "") + line[index..];
    }

    /// <summary>
    /// Joins a paragraph's lines (CommonMark): a line ending in two or more spaces or in a backslash
    /// ends with a hard line break ("\n", which becomes w:br); other line endings become a space.
    /// </summary>
    private static string JoinParagraphLines(IReadOnlyList<string> lines)
    {
        var text = new System.Text.StringBuilder();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].TrimStart();
            if (i == lines.Count - 1)
            {
                text.Append(line.TrimEnd());
                break;
            }
            if (line.EndsWith('\\') && EndsWithEscape(line))
                text.Append(line[..^1]).Append('\n');
            else if (line.EndsWith("  ", StringComparison.Ordinal))
                text.Append(line.TrimEnd()).Append('\n');
            else
                text.Append(line.TrimEnd()).Append(' ');
        }
        return text.ToString();
    }

    /// <summary>True when a single line starts a non-paragraph block (used for content inside a quote).</summary>
    private static bool IsBlockStart(string text) =>
        IndentWidth(text) >= 4 || FenceRegex().IsMatch(text) || AtxHeadingRegex().IsMatch(text) || QuoteRegex().IsMatch(text) ||
        BulletRegex().IsMatch(text) || NumberedRegex().IsMatch(text) || ThematicBreakRegex().IsMatch(text);

    /// <summary>A numbered line interrupts a paragraph only when it is number 1 (CommonMark), so a wrapped "1986. It was" stays text.</summary>
    private static bool CanInterruptParagraph(string line) =>
        NumberedRegex().Match(line) is { Success: true } match && match.Groups[2].Value == "1";

    private static bool StartsBlock(string[] lines, int index, bool includeSetextHeading = true)
    {
        var line = lines[index];
        return FenceRegex().IsMatch(line)
            || AtxHeadingRegex().IsMatch(line)
            || QuoteRegex().IsMatch(line)
            || BulletRegex().IsMatch(line)
            || CanInterruptParagraph(line)
            || ThematicBreakRegex().IsMatch(line)
            || IsTableStart(lines, index)
            || (includeSetextHeading && index + 1 < lines.Length && IsSetextUnderline(lines[index + 1], out _));
    }

    private static bool TryParseListItem(
        string line,
        out bool ordered,
        out MarkdownListItem item,
        out int? start)
    {
        var bullet = BulletRegex().Match(line);
        var numbered = NumberedRegex().Match(line);
        var match = bullet.Success ? bullet : numbered;
        if (!match.Success)
        {
            ordered = false;
            item = null!;
            start = null;
            return false;
        }

        ordered = numbered.Success;
        var textGroup = ordered ? 3 : 2;
        var text = match.Groups[textGroup].Value;
        ValidateInline(text, 0);
        // Level holds the item's indentation in columns until the whole list is known;
        // AssignListLevels then turns it into a nesting level.
        item = new MarkdownListItem(text, IndentWidth(match.Groups[1].Value));
        start = ordered && int.TryParse(match.Groups[2].Value, out var value) ? value : null;
        return true;
    }

    private static bool IsSetextUnderline(string line, out int level)
    {
        var trimmed = line.Trim();
        if (trimmed.Length >= 3 && trimmed.All(character => character == '='))
        {
            level = 1;
            return true;
        }

        if (trimmed.Length >= 3 && trimmed.All(character => character == '-'))
        {
            level = 2;
            return true;
        }

        level = 0;
        return false;
    }

    private static bool IsTableStart(string[] lines, int index)
    {
        if (index + 1 >= lines.Length || !LooksLikeTableRow(lines[index]))
            return false;

        var header = SplitTableRow(lines[index]);
        var separators = SplitTableRow(lines[index + 1]);
        return separators.Count == header.Count && separators.Count > 0 && separators.All(cell =>
        {
            var trimmed = cell.Trim();
            if (trimmed.StartsWith(':')) trimmed = trimmed[1..];
            if (trimmed.EndsWith(':')) trimmed = trimmed[..^1];
            // GFM: one or more hyphens per delimiter cell ("|-|", "|:-:|").
            return trimmed.Length >= 1 && trimmed.All(character => character == '-');
        });
    }

    private static bool LooksLikeTableRow(string line) => line.Contains('|');

    private static IReadOnlyList<string> SplitTableRow(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.StartsWith('|')) trimmed = trimmed[1..];
        if (trimmed.EndsWith('|') && !EndsWithEscape(trimmed[..^1])) trimmed = trimmed[..^1];

        // Escapes are kept in the cell text so inline parsing treats them exactly as in
        // paragraphs: "\|" becomes a literal pipe there, and "C:\temp" keeps its backslash.
        var cells = new List<string>();
        var current = new System.Text.StringBuilder();
        for (var index = 0; index < trimmed.Length; index++)
        {
            var character = trimmed[index];
            if (character == '\\' && index + 1 < trimmed.Length &&
                Parsing.MarkdownParser.EscapableCharacters.Contains(trimmed[index + 1]))
            {
                current.Append(character).Append(trimmed[index + 1]);
                index++;
            }
            else if (character == '|')
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
            }
            else
            {
                current.Append(character);
            }
        }

        cells.Add(current.ToString().Trim());
        return cells;
    }

    /// <summary>True when the text ends in an odd number of backslashes (escaping the next character).</summary>
    private static bool EndsWithEscape(string text)
    {
        var count = 0;
        for (var index = text.Length - 1; index >= 0 && text[index] == '\\'; index--) count++;
        return count % 2 == 1;
    }

    /// <summary>
    /// Imported Markdown follows CommonMark: a backslash before any ASCII punctuation makes it literal
    /// (e.g. "\$100", "1\.", "\#"). Escapes of DocuPatch's own markup characters are kept for the inline
    /// parser, and a double backslash is left as written.
    /// </summary>
    internal static string UnescapeImportPunctuation(string text)
    {
        if (!text.Contains('\\')) return text;
        var builder = new System.Text.StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (character == '\\' && index + 1 < text.Length)
            {
                var next = text[index + 1];
                if (next == '\\' || Parsing.MarkdownParser.EscapableCharacters.Contains(next))
                {
                    builder.Append(character).Append(next);
                    index++;
                    continue;
                }
                if (IsAsciiPunctuation(next))
                    continue;
            }
            builder.Append(character);
        }
        return builder.ToString();
    }

    private static bool IsAsciiPunctuation(char character) =>
        character is >= '!' and <= '/' or >= ':' and <= '@' or >= '[' and <= '`' or >= '{' and <= '~';

    private static void ValidateInline(string text, int lineNumber)
    {
        if (ImageRegex().IsMatch(text))
            throw Unsupported(lineNumber, "Markdown images are not supported by import_markdown yet");
        if (Parsing.MarkdownParser.ContainsUnescaped(text, '`'))
            throw Unsupported(lineNumber, "Inline code is not supported by import_markdown yet; use a fenced code block");
    }

    private static InvalidCommandException Unsupported(int lineNumber, string message)
    {
        var location = lineNumber > 0 ? $" at line {lineNumber}" : "";
        return new InvalidCommandException(
            $"{message}{location}",
            "Supported blocks are headings, paragraphs, block quotes, fenced code, bullet/numbered lists, and pipe tables. Inline bold, italic, strike, and links use DocuPatch's existing Markdown support.");
    }
}
