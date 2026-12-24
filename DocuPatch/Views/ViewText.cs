using System.Globalization;
using System.Text;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Models;

namespace DocuPatch.Views;

internal enum PieceKind
{
    /// <summary>Visible text with run formatting.</summary>
    Text,
    /// <summary>Hyperlink (w:hyperlink element or HYPERLINK field) with its full visible text.</summary>
    Link,
    /// <summary>Non-text marker such as [IMAGE …], [FIELD:PAGE], {REF:…}, or [footnote:1].</summary>
    Marker,
    /// <summary>A text box anchored in the paragraph; <see cref="TextPiece.Element"/> is its w:txbxContent.</summary>
    TextBox
}

internal sealed record TextPiece(PieceKind Kind, string Text, bool Bold = false, bool Italic = false, bool Strike = false,
    string? Target = null, XElement? Element = null);

/// <summary>
/// Shared paragraph text extraction for every explore view, so that all views agree on what a
/// paragraph says:
/// - w:t text; w:tab as a tab; w:ptab as a tab (or [TAB:alignment] where markers are wanted)
/// - w:br and w:cr as "\n" (page and column breaks as [PAGE BREAK]/[COLUMN BREAK] markers in rich text)
/// - w:noBreakHyphen as "-", w:sym as its character; w:softHyphen (invisible) is omitted
/// - w:delText, w:instrText, field instructions, and mc:Fallback copies are never text
/// - field results are visible text; text boxes belong to their own paragraphs, not the anchor's
/// - equations as [EQUATION: linear form] (see <see cref="MathText"/>), w:pgNum as [FIELD:PAGE],
///   ruby (phonetic guide) as its base text followed by [ruby:guide]
/// Edits address only w:t content, and line breaks, tabs, fields, and objects are edit boundaries,
/// so text copied across one of those positions will not match a find string.
/// </summary>
internal static class ViewText
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace Mc = Namespaces.Mc;
    private static readonly XNamespace M = Namespaces.M;
    private static readonly XNamespace A = Namespaces.A;
    private static readonly XNamespace Wp = Namespaces.Wp;
    private static readonly XNamespace V = "urn:schemas-microsoft-com:vml";

    /// <summary>Shown for a line break where output must stay on one line.</summary>
    public const string LineBreakSymbol = "⏎";

    /// <summary>Fields shown only as [FIELD:NAME]: their results change with layout or time.</summary>
    private static readonly HashSet<string> MarkerOnlyFields = new(StringComparer.Ordinal)
    {
        "PAGE", "NUMPAGES", "SECTIONPAGES", "DATE", "TIME"
    };

    private enum TokenKind
    {
        Text, Tab, PositionalTab, Break, Instruction, FieldBegin, FieldSeparate, FieldEnd, Object, Note, LinkStart, LinkEnd,
        /// <summary>Pre-rendered marker shown in every view, including plain text: [EQUATION: …], [ruby:…], [FIELD:PAGE] for w:pgNum.</summary>
        Marker
    }

    private readonly record struct Token(TokenKind Kind, string Text = "", XElement? Run = null, XElement? Element = null);

    private sealed class FieldState
    {
        public StringBuilder Instruction { get; } = new();
        public StringBuilder Result { get; } = new();
        public bool InResult { get; set; }
        public bool Closed { get; init; }
        public bool Capturing { get; init; }
        public bool MarkerEmitted { get; set; }
        /// <summary>Text boxes met while capturing the result; emitted after the field so their paragraphs stay visible.</summary>
        public List<TextPiece> TextBoxes { get; } = new();
    }

    #region Plain text

    /// <summary>Visible text of a paragraph (see class remarks). Line breaks are "\n".</summary>
    public static string GetPlainText(XElement paragraph, bool positionalTabMarkers = false)
    {
        var tokens = Tokenize(paragraph);
        var text = new StringBuilder();
        var fields = new List<bool>();
        foreach (var token in tokens)
        {
            switch (token.Kind)
            {
                case TokenKind.FieldBegin:
                    fields.Add(false);
                    break;
                case TokenKind.FieldSeparate:
                    if (fields.Count > 0) fields[^1] = true;
                    break;
                case TokenKind.FieldEnd:
                    if (fields.Count > 0) fields.RemoveAt(fields.Count - 1);
                    break;
                case TokenKind.Text or TokenKind.Tab or TokenKind.PositionalTab or TokenKind.Break or TokenKind.Marker:
                    if (fields.All(inResult => inResult)) text.Append(PlainTokenText(token, positionalTabMarkers));
                    break;
            }
        }
        return text.ToString();
    }

    /// <summary>Plain text of every paragraph in a container (cell, text box, header), joined by <paramref name="separator"/>.</summary>
    public static string GetContainerText(XElement container, string separator = " ")
    {
        var parts = new List<string>();
        foreach (var block in ViewBlocks.Blocks(container))
        {
            if (block.Name == W + "p")
            {
                parts.Add(GetPlainText(block));
            }
            else
            {
                foreach (var row in ViewBlocks.Rows(block))
                foreach (var cell in ViewBlocks.Cells(row))
                    parts.Add(GetContainerText(cell, separator));
            }
        }
        return string.Join(separator, parts.Where(part => part.Length > 0));
    }

    /// <summary>Text of a single run (field structure is not interpreted; instructions are excluded).</summary>
    public static string GetRunText(XElement run, bool positionalTabMarkers = true)
    {
        var tokens = new List<Token>();
        TokenizeRun(run, run, tokens);
        var text = new StringBuilder();
        foreach (var token in tokens)
        {
            if (token.Kind is TokenKind.Text or TokenKind.Tab or TokenKind.PositionalTab or TokenKind.Break or TokenKind.Marker)
                text.Append(PlainTokenText(token, positionalTabMarkers));
        }
        return text.ToString();
    }

    /// <summary>Replaces line breaks for output that must stay on one line.</summary>
    public static string SingleLine(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", LineBreakSymbol);

    private static string PlainTokenText(Token token, bool positionalTabMarkers) => token.Kind switch
    {
        TokenKind.Tab => "\t",
        TokenKind.PositionalTab => positionalTabMarkers && token.Text.Length > 0 ? $"[TAB:{token.Text}]" : "\t",
        TokenKind.Break => "\n",
        _ => token.Text
    };

    #endregion

    #region Rich pieces

    /// <summary>
    /// Paragraph content as formatted pieces, in one linear pass with a field stack. Fields that
    /// begin and end in the paragraph are shown once: HYPERLINK fields as links, PAGE/NUMPAGES/
    /// SECTIONPAGES/DATE/TIME as [FIELD:NAME], other fields as {NAME:result} (or [FIELD:NAME]
    /// without a result). Fields that span paragraphs (such as TOC) show [FIELD:NAME] and their
    /// result text is rendered normally.
    /// </summary>
    public static List<TextPiece> GetPieces(XElement paragraph, DocumentStructure? structure)
    {
        var tokens = Tokenize(paragraph);
        var closed = FindClosedFields(tokens);
        var pieces = new List<TextPiece>();
        var fields = new List<FieldState>();
        XElement? link = null;
        var linkText = new StringBuilder();
        var linkExtras = new List<TextPiece>();

        bool Visible() => fields.All(field => field.InResult);
        FieldState? Capture() => fields.FirstOrDefault(field => field.Capturing);

        void EmitText(string text, XElement? run)
        {
            if (text.Length == 0 || !Visible()) return;
            if (Capture() is { } capture) { capture.Result.Append(text); return; }
            if (link != null) { linkText.Append(text); return; }
            var properties = run?.Element(W + "rPr");
            pieces.Add(new TextPiece(PieceKind.Text, text,
                IsOn(properties?.Element(W + "b")), IsOn(properties?.Element(W + "i")), IsOn(properties?.Element(W + "strike"))));
        }

        void EmitPiece(TextPiece piece)
        {
            if (!Visible()) return;
            if (Capture() is { } capture)
            {
                if (piece.Kind == PieceKind.TextBox) capture.TextBoxes.Add(piece);
                else capture.Result.Append(piece.Text);
                return;
            }
            if (link != null) { linkExtras.Add(piece); return; }
            pieces.Add(piece);
        }

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            switch (token.Kind)
            {
                case TokenKind.Text:
                    EmitText(token.Text, token.Run);
                    break;
                case TokenKind.Tab:
                    EmitText("\t", token.Run);
                    break;
                case TokenKind.PositionalTab:
                    EmitText(token.Text.Length > 0 ? $"[TAB:{token.Text}]" : "\t", token.Run);
                    break;
                case TokenKind.Break:
                    if (token.Text == "page") EmitPiece(new TextPiece(PieceKind.Marker, "[PAGE BREAK]"));
                    else if (token.Text == "column") EmitPiece(new TextPiece(PieceKind.Marker, "[COLUMN BREAK]"));
                    else EmitText("\n", token.Run);
                    break;
                case TokenKind.Note:
                    EmitPiece(new TextPiece(PieceKind.Marker, $"[{token.Text}]"));
                    break;
                case TokenKind.Marker:
                    EmitPiece(new TextPiece(PieceKind.Marker, token.Text));
                    break;
                case TokenKind.Object:
                    var (marker, textBoxes) = DescribeObject(token.Element!, compact: false);
                    EmitPiece(new TextPiece(PieceKind.Marker, marker));
                    foreach (var textBox in textBoxes)
                        EmitPiece(new TextPiece(PieceKind.TextBox, "", Element: textBox));
                    break;
                case TokenKind.LinkStart:
                    if (link == null && Capture() == null && Visible())
                    {
                        link = token.Element;
                        linkText.Clear();
                        linkExtras.Clear();
                    }
                    break;
                case TokenKind.LinkEnd:
                    if (link != null && token.Element == link)
                    {
                        // Image-only or empty links are kept (the links view lists them); markdown skips empty text.
                        pieces.Add(new TextPiece(PieceKind.Link, linkText.ToString(),
                            Target: structure?.ResolveHyperlinkTarget(link), Element: link));
                        pieces.AddRange(linkExtras);
                        link = null;
                    }
                    break;
                case TokenKind.Instruction:
                    if (fields.Count > 0) fields[^1].Instruction.Append(token.Text);
                    break;
                case TokenKind.FieldBegin:
                    var isClosed = closed.Contains(i);
                    fields.Add(new FieldState { Closed = isClosed, Capturing = isClosed && Capture() == null });
                    break;
                case TokenKind.FieldSeparate:
                    if (fields.Count == 0) break;
                    var current = fields[^1];
                    current.InResult = true;
                    if (!current.Closed && Capture() == null)
                    {
                        current.MarkerEmitted = true;
                        EmitPiece(new TextPiece(PieceKind.Marker, $"[FIELD:{FieldName(current.Instruction.ToString())}]"));
                    }
                    break;
                case TokenKind.FieldEnd:
                    if (fields.Count == 0) break; // The field began in an earlier paragraph.
                    var ended = fields[^1];
                    fields.RemoveAt(fields.Count - 1);
                    if (!ended.Capturing || !Visible()) break;
                    var rendered = RenderField(ended);
                    if (link != null)
                    {
                        // Inside a hyperlink element (e.g. a TOC entry), a field contributes its plain result.
                        linkText.Append(ended.Result.Length > 0 ? ended.Result.ToString() : rendered.Text);
                        linkExtras.AddRange(ended.TextBoxes);
                    }
                    else
                    {
                        pieces.Add(rendered);
                        pieces.AddRange(ended.TextBoxes);
                    }
                    break;
            }
        }

        // Fields still open at the paragraph end continue in a later paragraph.
        foreach (var open in fields.Where(field => !field.MarkerEmitted && !field.Capturing))
        {
            var name = FieldName(open.Instruction.ToString());
            if (name.Length > 0) pieces.Add(new TextPiece(PieceKind.Marker, $"[FIELD:{name}]"));
        }

        if (link != null)
        {
            pieces.Add(new TextPiece(PieceKind.Link, linkText.ToString(),
                Target: structure?.ResolveHyperlinkTarget(link), Element: link));
            pieces.AddRange(linkExtras);
        }

        return pieces;
    }

    /// <summary>Markdown rendering of pieces: adjacent same-format text merged, links as [text](url).</summary>
    public static string ToMarkdown(IEnumerable<TextPiece> pieces)
    {
        var output = new StringBuilder();
        TextPiece? pending = null;

        void Flush()
        {
            if (pending == null) return;
            if (pending.Bold) output.Append("**");
            if (pending.Italic) output.Append('*');
            if (pending.Strike) output.Append("~~");
            output.Append(pending.Text);
            if (pending.Strike) output.Append("~~");
            if (pending.Italic) output.Append('*');
            if (pending.Bold) output.Append("**");
            pending = null;
        }

        foreach (var piece in pieces)
        {
            switch (piece.Kind)
            {
                case PieceKind.Text:
                    if (pending != null && pending.Bold == piece.Bold && pending.Italic == piece.Italic && pending.Strike == piece.Strike)
                    {
                        pending = pending with { Text = pending.Text + piece.Text };
                    }
                    else
                    {
                        Flush();
                        pending = piece;
                    }
                    break;
                case PieceKind.Link:
                    if (piece.Text.Length == 0) break;
                    Flush();
                    output.Append(piece.Target != null ? $"[{piece.Text}]({piece.Target})" : $"[{piece.Text}]");
                    break;
                case PieceKind.Marker:
                    Flush();
                    output.Append(piece.Text);
                    break;
            }
        }
        Flush();
        return output.ToString();
    }

    private static TextPiece RenderField(FieldState field)
    {
        var instruction = CollapseWhitespace(field.Instruction.ToString());
        var name = FieldName(instruction);
        var result = field.Result.ToString();
        var label = name.Length > 0 ? name : "FIELD";

        if (name == "HYPERLINK" && result.Length > 0)
            return new TextPiece(PieceKind.Link, result, Target: ParseHyperlinkInstruction(instruction));
        if (MarkerOnlyFields.Contains(name) || string.IsNullOrWhiteSpace(result))
            return new TextPiece(PieceKind.Marker, name.Length > 0 ? $"[FIELD:{name}]" : "[FIELD]");
        return new TextPiece(PieceKind.Marker, $"{{{label}:{result}}}");
    }

    private static HashSet<int> FindClosedFields(List<Token> tokens)
    {
        var closed = new HashSet<int>();
        var open = new Stack<int>();
        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Kind == TokenKind.FieldBegin) open.Push(i);
            else if (tokens[i].Kind == TokenKind.FieldEnd && open.Count > 0) closed.Add(open.Pop());
        }
        return closed;
    }

    #endregion

    #region Fields

    /// <summary>Field type name: the first word of the instruction, uppercased ("REF", "HYPERLINK").</summary>
    public static string FieldName(string instruction)
    {
        var trimmed = instruction.Trim();
        var end = 0;
        while (end < trimmed.Length && !char.IsWhiteSpace(trimmed[end]) && trimmed[end] != '\\' && trimmed[end] != '"') end++;
        return trimmed[..end].ToUpperInvariant();
    }

    /// <summary>
    /// Link target of a HYPERLINK field instruction: the URL, "#anchor" for \l, or both.
    /// Returns null when the instruction has neither.
    /// </summary>
    public static string? ParseHyperlinkInstruction(string instruction)
    {
        var arguments = SplitFieldArguments(instruction).Skip(1).ToList();
        string? url = null, anchor = null;
        for (var i = 0; i < arguments.Count; i++)
        {
            var (value, isSwitch) = arguments[i];
            if (isSwitch)
            {
                // \l takes the bookmark; \o, \t take a value we do not show; \m and \n take none.
                if ((value.Equals("\\l", StringComparison.OrdinalIgnoreCase) ||
                     value.Equals("\\o", StringComparison.OrdinalIgnoreCase) ||
                     value.Equals("\\t", StringComparison.OrdinalIgnoreCase)) && i + 1 < arguments.Count)
                {
                    if (value.Equals("\\l", StringComparison.OrdinalIgnoreCase)) anchor = arguments[i + 1].Value;
                    i++;
                }
                continue;
            }
            url ??= value;
        }

        if (url == null) return anchor == null ? null : $"#{anchor}";
        return anchor == null ? url : $"{url}#{anchor}";
    }

    private static IEnumerable<(string Value, bool IsSwitch)> SplitFieldArguments(string instruction)
    {
        var i = 0;
        while (i < instruction.Length)
        {
            if (char.IsWhiteSpace(instruction[i])) { i++; continue; }
            var token = new StringBuilder();
            if (instruction[i] == '"')
            {
                i++;
                while (i < instruction.Length && instruction[i] != '"')
                {
                    if (instruction[i] == '\\' && i + 1 < instruction.Length) i++;
                    token.Append(instruction[i++]);
                }
                i++;
                yield return (token.ToString(), false);
                continue;
            }
            while (i < instruction.Length && !char.IsWhiteSpace(instruction[i])) token.Append(instruction[i++]);
            var value = token.ToString();
            yield return (value, value.StartsWith('\\'));
        }
    }

    private static string CollapseWhitespace(string text) =>
        string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    #endregion

    #region Objects

    /// <summary>
    /// Object markers (images, text boxes, shapes) owned by a paragraph, in order. Compact markers
    /// are [IMG w×h], [FLOAT w×h], [TEXTBOX], [SHAPE]; full markers are [IMAGE w×h], [FLOAT-IMAGE w×h],
    /// [TEXT BOX], [SHAPE], [CHART], [OBJECT].
    /// </summary>
    public static List<string> GetObjectMarkers(XElement paragraph, bool compact)
    {
        return Tokenize(paragraph)
            .Where(token => token.Kind == TokenKind.Object)
            .Select(token => DescribeObject(token.Element!, compact).Marker)
            .ToList();
    }

    /// <summary>Number of pictures owned by a paragraph (excluding text-box paragraphs and mc:Fallback copies).</summary>
    public static int CountImages(XElement paragraph) =>
        Tokenize(paragraph).Count(token => token.Kind == TokenKind.Object && IsImage(token.Element!));

    private static bool IsImage(XElement element) =>
        element.Name == W + "drawing" ? element.Descendants(A + "blip").Any() && !element.Descendants(W + "txbxContent").Any()
        : element.Name == W + "pict" && element.Descendants(V + "imagedata").Any() && !element.Descendants(W + "txbxContent").Any();

    private static (string Marker, List<XElement> TextBoxes) DescribeObject(XElement element, bool compact)
    {
        // Outermost text boxes of this object, never the mc:Fallback duplicate.
        var textBoxes = element.Descendants(W + "txbxContent")
            .Where(content => !content.Ancestors().TakeWhile(a => a != element)
                .Any(a => a.Name == W + "txbxContent" || a.Name == Mc + "Fallback"))
            .ToList();
        if (textBoxes.Count > 0) return (compact ? "[TEXTBOX]" : "[TEXT BOX]", textBoxes);

        if (element.Name == W + "drawing")
        {
            if (element.Descendants(A + "blip").Any()) return (ImageMarker(element, compact), textBoxes);
            var graphicUri = element.Descendants(A + "graphicData").FirstOrDefault()?.Attribute("uri")?.Value;
            if (graphicUri?.Contains("chart", StringComparison.OrdinalIgnoreCase) == true) return ("[CHART]", textBoxes);
            return ("[SHAPE]", textBoxes);
        }

        if (element.Name == W + "pict")
            return (element.Descendants(V + "imagedata").Any() ? (compact ? "[IMG]" : "[IMAGE]") : "[SHAPE]", textBoxes);

        return ("[OBJECT]", textBoxes);
    }

    /// <summary>Image marker like [IMAGE 2.5"×1.5"] / [FLOAT-IMAGE] (or [IMG …] / [FLOAT …] when compact).</summary>
    public static string ImageMarker(XElement drawing, bool compact)
    {
        var inline = drawing.Element(Wp + "inline");
        var anchor = drawing.Element(Wp + "anchor");
        var container = inline ?? anchor;
        var label = anchor != null ? (compact ? "FLOAT" : "FLOAT-IMAGE") : (compact ? "IMG" : "IMAGE");

        var extent = container?.Element(Wp + "extent");
        if (long.TryParse(extent?.Attribute("cx")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cx) &&
            long.TryParse(extent?.Attribute("cy")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cy))
        {
            var width = (cx / (double)WordUnits.EmusPerInch).ToString("F1", CultureInfo.InvariantCulture);
            var height = (cy / (double)WordUnits.EmusPerInch).ToString("F1", CultureInfo.InvariantCulture);
            return $"[{label} {width}\"×{height}\"]";
        }
        return $"[{label}]";
    }

    #endregion

    #region Tokenizer

    private static List<Token> Tokenize(XElement paragraph)
    {
        var tokens = new List<Token>();
        TokenizeContent(paragraph, tokens);
        return tokens;
    }

    private static void TokenizeContent(XElement container, List<Token> tokens)
    {
        foreach (var child in container.Elements())
        {
            var name = child.Name;
            if (name == W + "r")
            {
                TokenizeRun(child, child, tokens);
            }
            else if (name == W + "hyperlink")
            {
                tokens.Add(new Token(TokenKind.LinkStart, Element: child));
                TokenizeContent(child, tokens);
                tokens.Add(new Token(TokenKind.LinkEnd, Element: child));
            }
            else if (name == W + "fldSimple")
            {
                tokens.Add(new Token(TokenKind.FieldBegin));
                tokens.Add(new Token(TokenKind.Instruction, child.Attribute(W + "instr")?.Value ?? ""));
                tokens.Add(new Token(TokenKind.FieldSeparate));
                TokenizeContent(child, tokens);
                tokens.Add(new Token(TokenKind.FieldEnd));
            }
            else if (name == W + "sdt")
            {
                if (child.Element(W + "sdtContent") is { } content) TokenizeContent(content, tokens);
            }
            else if (name == W + "smartTag" || name == W + "customXml" || name == W + "ins" || name == W + "moveTo" ||
                     name == W + "dir" || name == W + "bdo" || name == W + "sdtContent")
            {
                TokenizeContent(child, tokens);
            }
            else if (name == Mc + "AlternateContent")
            {
                if (child.Element(Mc + "Choice") is { } choice) TokenizeContent(choice, tokens);
            }
            else if (name == M + "oMath" || name == M + "oMathPara")
            {
                // Equations are not editable text (find/replace and text edits skip them), so they show as a marker.
                tokens.Add(new Token(TokenKind.Marker, EquationMarker(child)));
            }
            // pPr, deletions, bookmarks, comment ranges, proofing marks and the like carry no text.
        }
    }

    private static void TokenizeRun(XElement container, XElement run, List<Token> tokens)
    {
        foreach (var child in container.Elements())
        {
            if (child.Name == Mc + "AlternateContent")
            {
                if (child.Element(Mc + "Choice") is { } choice) TokenizeRun(choice, run, tokens);
                continue;
            }
            if (child.Name.Namespace != W) continue;

            switch (child.Name.LocalName)
            {
                case "t":
                    tokens.Add(new Token(TokenKind.Text, child.Value, run));
                    break;
                case "tab":
                    tokens.Add(new Token(TokenKind.Tab, Run: run));
                    break;
                case "ptab":
                    tokens.Add(new Token(TokenKind.PositionalTab, child.Attribute(W + "alignment")?.Value ?? "", run));
                    break;
                case "br":
                    var breakType = child.Attribute(W + "type")?.Value;
                    tokens.Add(new Token(TokenKind.Break, breakType is "page" or "column" ? breakType : "line", run));
                    break;
                case "cr":
                    tokens.Add(new Token(TokenKind.Break, "line", run));
                    break;
                case "noBreakHyphen":
                    tokens.Add(new Token(TokenKind.Text, "-", run));
                    break;
                case "sym":
                    var symbol = SymbolText(child);
                    if (symbol.Length > 0) tokens.Add(new Token(TokenKind.Text, symbol, run));
                    break;
                case "instrText":
                    tokens.Add(new Token(TokenKind.Instruction, child.Value));
                    break;
                case "fldChar":
                    var kind = child.Attribute(W + "fldCharType")?.Value switch
                    {
                        "begin" => TokenKind.FieldBegin,
                        "separate" => TokenKind.FieldSeparate,
                        "end" => TokenKind.FieldEnd,
                        _ => (TokenKind?)null
                    };
                    if (kind != null) tokens.Add(new Token(kind.Value));
                    break;
                case "drawing" or "pict" or "object":
                    tokens.Add(new Token(TokenKind.Object, Run: run, Element: child));
                    break;
                case "footnoteReference" or "endnoteReference" or "commentReference":
                    tokens.Add(new Token(TokenKind.Note,
                        $"{child.Name.LocalName.Replace("Reference", "")}:{child.Attribute(W + "id")?.Value}"));
                    break;
                case "pgNum":
                    // Legacy page-number element: Word shows the current page number, like a PAGE field.
                    tokens.Add(new Token(TokenKind.Marker, "[FIELD:PAGE]", run));
                    break;
                case "ruby":
                    // Phonetic guide: the base text is ordinary text; the guide (w:rt) follows as a marker.
                    if (child.Element(W + "rubyBase") is { } rubyBase) TokenizeContent(rubyBase, tokens);
                    var guide = child.Element(W + "rt") is { } rt ? GetContainerRunsText(rt) : "";
                    if (guide.Length > 0) tokens.Add(new Token(TokenKind.Marker, $"[ruby:{guide}]", run));
                    break;
                // softHyphen is invisible; delText/delInstrText are deleted text; the rest carry no text.
            }
        }
    }

    /// <summary>Marker for an m:oMath/m:oMathPara element, e.g. [EQUATION: a^2+b^2=c^2].</summary>
    public static string EquationMarker(XElement math)
    {
        var text = MathText.Linearize(math);
        return text.Length > 0 ? $"[EQUATION: {text}]" : "[EQUATION]";
    }

    /// <summary>Plain text of the runs in a run container such as w:rt (no field interpretation).</summary>
    private static string GetContainerRunsText(XElement container)
    {
        var tokens = new List<Token>();
        TokenizeContent(container, tokens);
        return string.Concat(tokens.Where(token => token.Kind is TokenKind.Text or TokenKind.Tab or TokenKind.PositionalTab or TokenKind.Break)
            .Select(token => PlainTokenText(token, positionalTabMarkers: false)));
    }

    private static string SymbolText(XElement sym)
    {
        var code = sym.Attribute(W + "char")?.Value;
        if (!int.TryParse(code, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)) return "";
        if (value is < 0x20 or > 0x10FFFF || value is >= 0xD800 and <= 0xDFFF) return "";
        return char.ConvertFromUtf32(value);
    }

    private static bool IsOn(XElement? toggle) =>
        toggle != null && StyleDefaults.IsOn(toggle.Attribute(W + "val")?.Value);

    #endregion
}
