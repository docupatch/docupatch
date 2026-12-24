using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands;

/// <summary>
/// Handles document-level operations:
/// - Set/get document metadata (title, author, subject, keywords)
/// - Set/remove document background color
/// - Set/remove watermarks (text or image)
/// 
/// These properties are stored outside the main document.xml:
/// - Metadata: docProps/core.xml
/// - Background: w:background in document.xml
/// - Watermarks: VML shapes in headers
/// </summary>
public class DocumentCommands : ICommandHandler
{
    private readonly ILogger<DocumentCommands> _logger;
    private readonly ImageCommands _images;

    // Namespace for Dublin Core metadata
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Cp = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
    private static readonly XNamespace DcTerms = "http://purl.org/dc/terms/";

    // VML namespace for watermarks
    private static readonly XNamespace V = "urn:schemas-microsoft-com:vml";
    private static readonly XNamespace O = "urn:schemas-microsoft-com:office:office";

    public DocumentCommands(ILogger<DocumentCommands> logger, ImageCommands images)
    {
        _logger = logger;
        _images = images;
    }

    public void Execute(Command command, CommandContext context, CommandResult result)
    {
        var commandType = command.GetCommandType();

        switch (commandType)
        {
            case CommandType.SetMetadata:
                SetMetadata(command, context, result);
                break;
            case CommandType.SetThemeFonts:
                SetThemeFonts(command, context, result);
                break;
            case CommandType.SetThemeColors:
                SetThemeColors(command, context, result);
                break;
            case CommandType.SetBackground:
                SetBackground(command, context, result);
                break;
            case CommandType.SetWatermark:
                SetWatermark(command, context, result);
                break;
            case CommandType.RemoveWatermark:
                RemoveWatermark(context, result);
                break;
            case CommandType.RemoveContentControls:
                RemoveContentControls(context, result);
                break;
            default:
                throw new InvalidCommandException($"DocumentCommands cannot handle: {commandType}");
        }
    }

    #region Theme fonts

    /// <summary>
    /// Sets the theme's heading (major) and body (minor) Latin fonts, as Word's Design > Fonts does: Word 16
    /// changes only the a:latin typefaces of the theme's font scheme, and every style or default that refers to
    /// the theme fonts follows (measured via COM). The panose code describes the old font, so it is removed
    /// rather than left wrong. The result names styles that set a font by name, which do not follow.
    /// </summary>
    private void SetThemeFonts(Command command, CommandContext context, CommandResult result)
    {
        const string hint = "Use an object such as {\"set_theme_fonts\": {\"heading\": \"Georgia\", \"body\": \"Verdana\"}}";
        if (command.SetThemeFonts is not System.Text.Json.JsonElement json || json.ValueKind != System.Text.Json.JsonValueKind.Object)
            throw new InvalidCommandException("set_theme_fonts requires an object with heading and/or body", hint);
        CommandHelpers.RequireKnownKeys(json, "set_theme_fonts", "heading", "body");

        var fonts = new List<(bool Heading, string Name)>();
        foreach (var property in json.EnumerateObject())
        {
            var name = property.Value.ValueKind == System.Text.Json.JsonValueKind.String ? property.Value.GetString()!.Trim() : "";
            if (name.Length == 0)
                throw new InvalidCommandException($"set_theme_fonts {property.Name} must be a font name", hint);
            RunBuilder.ValidateText(name, $"set_theme_fonts {property.Name}");
            fonts.Add((property.Name == "heading", name));
        }
        if (fonts.Count == 0)
            throw new InvalidCommandException("set_theme_fonts requires heading and/or body", hint);

        var theme = context.Structure.Theme
            ?? throw new InvalidCommandException("Document has no theme, so it has no theme fonts to change",
                "Set fonts on styles with edit_style (for example {\"edit_style\": \"Normal\", \"font\": \"Verdana\"}).");

        var changes = new List<string>();
        foreach (var (heading, name) in fonts)
        {
            var latin = ThemeFonts.Latin(theme, heading)
                ?? throw new InvalidCommandException($"The document theme has no {(heading ? "heading" : "body")} font",
                    "The theme's font scheme is incomplete; set fonts on styles with edit_style instead.");
            var old = latin.Attribute("typeface")?.Value;
            latin.SetAttributeValue("typeface", name);
            if (old != name)
                latin.Attribute("panose")?.Remove();
            changes.Add($"{(heading ? "heading" : "body")} {old ?? "(none)"} → {name}");
        }
        context.Structure.DirtyParts.Add("theme");

        result.Details = $"Theme fonts: {string.Join(", ", changes)}" + DescribeFixedFontStyles(context.Structure.Styles);
        _logger.LogDebug("Set theme fonts: {Changes}", string.Join(", ", changes));
    }

    // set_theme_colors keys: the scheme slot names, plus the Text/Background names Word's Create New Theme
    // Colors dialog gives the first four.
    private static readonly Dictionary<string, string> ThemeColorKeys = new(StringComparer.Ordinal)
    {
        ["text1"] = "dark1", ["background1"] = "light1", ["text2"] = "dark2", ["background2"] = "light2",
    };

    /// <summary>
    /// Sets theme scheme colors, as Word's Design > Colors does (measured in Word 16: the a:clrScheme entry
    /// becomes a:srgbClr, and every cached hex value that refers to the theme is recomputed so other readers
    /// show the new colors).
    /// </summary>
    private void SetThemeColors(Command command, CommandContext context, CommandResult result)
    {
        var validKeys = ThemeColors.SchemeSlots.Keys.Concat(ThemeColorKeys.Keys).ToArray();
        var hint = "Use an object such as {\"set_theme_colors\": {\"accent1\": \"1F4E79\", \"hyperlink\": \"0563C1\"}}. " +
            $"Keys: {string.Join(", ", validKeys)}";
        if (command.SetThemeColors is not System.Text.Json.JsonElement json || json.ValueKind != System.Text.Json.JsonValueKind.Object)
            throw new InvalidCommandException("set_theme_colors requires an object of theme colors", hint);
        CommandHelpers.RequireKnownKeys(json, "set_theme_colors", validKeys);

        var requested = new List<(string Key, string Slot, string Hex)>();
        foreach (var property in json.EnumerateObject())
        {
            var key = ThemeColorKeys.GetValueOrDefault(property.Name, property.Name);
            if (requested.Any(r => r.Key == key))
                throw new InvalidCommandException($"set_theme_colors sets {key} twice ('{property.Name}' is another name for it)", hint);
            var text = property.Value.ValueKind == System.Text.Json.JsonValueKind.String ? property.Value.GetString()! : "";
            var hex = CommandHelpers.NormalizeColor(text);
            if (hex == "auto")
                throw new InvalidCommandException($"set_theme_colors {property.Name} must be a hex color such as '1F4E79'", hint);
            requested.Add((key, ThemeColors.SchemeSlots[key], hex));
        }
        if (requested.Count == 0)
            throw new InvalidCommandException("set_theme_colors requires at least one color", hint);

        var scheme = ThemeColors.Scheme(context.Structure.Theme)
            ?? throw new InvalidCommandException("Document has no theme, so it has no theme colors to change",
                "Set colors on styles with edit_style (for example {\"edit_style\": \"Heading1\", \"color\": \"1F4E79\"}).");

        var changes = new List<string>();
        foreach (var (key, slotName, hex) in requested)
        {
            var slot = scheme.Element(Namespaces.A + slotName)
                ?? throw new InvalidCommandException($"The document theme has no {key} color",
                    "The theme's color scheme is incomplete; set colors on styles with edit_style instead.");
            var old = ThemeColors.SlotHex(slot);
            slot.ReplaceNodes(new XElement(Namespaces.A + "srgbClr", new XAttribute("val", hex)));
            changes.Add($"{key} {old ?? "(none)"} → {hex}");
        }
        context.Structure.DirtyParts.Add("theme");
        var refreshed = ThemeColors.RefreshCachedColors(context.Structure);

        result.Details = $"Theme colors: {string.Join(", ", changes)}" +
            (refreshed > 0 ? $". Updated {refreshed} stored color value(s) that use the theme, so previews show the new colors" : "");
        _logger.LogDebug("Set theme colors: {Changes}; refreshed {Count}", string.Join(", ", changes), refreshed);
    }

    /// <summary>Note naming the document defaults and styles that set a Latin font by name and so ignore the theme.</summary>
    private static string DescribeFixedFontStyles(XDocument? styles)
    {
        if (styles?.Root == null)
            return "";
        var fixedFonts = new List<string>();
        var defaults = styles.Root.Element(Namespaces.W + "docDefaults")?.Element(Namespaces.W + "rPrDefault")?
            .Element(Namespaces.W + "rPr")?.Element(Namespaces.W + "rFonts");
        if (ThemeFonts.SetsFixedFont(defaults))
            fixedFonts.Add($"document defaults ({ThemeFonts.Describe(defaults, null)})");
        foreach (var style in styles.Root.Elements(Namespaces.W + "style")
                     .Where(s => s.Attribute(Namespaces.W + "type")?.Value is "paragraph" or "character"))
        {
            var rFonts = style.Element(Namespaces.W + "rPr")?.Element(Namespaces.W + "rFonts");
            if (ThemeFonts.SetsFixedFont(rFonts))
                fixedFonts.Add($"{style.Attribute(Namespaces.W + "styleId")?.Value} ({ThemeFonts.Describe(rFonts, null)})");
        }
        if (fixedFonts.Count == 0)
            return "";
        var shown = string.Join(", ", fixedFonts.Take(10)) + (fixedFonts.Count > 10 ? $", and {fixedFonts.Count - 10} more" : "");
        return $". Not following the theme because they set a font by name: {shown}. " +
            "To make one follow, point it at the theme font it should use: {\"edit_style\": \"STYLE\", \"font\": \"+Headings\"} " +
            "(or \"+Body\"); linked \"... Char\" styles follow along";
    }

    #endregion

    #region Metadata

    /// <summary>
    /// Sets document metadata properties in docProps/core.xml.
    /// </summary>
    private void SetMetadata(Command command, CommandContext context, CommandResult result)
    {
        if (command.SetMetadata is not System.Text.Json.JsonElement json)
        {
            throw new InvalidCommandException("set_metadata requires an object with properties");
        }

        if (json.ValueKind != System.Text.Json.JsonValueKind.Object)
            throw new InvalidCommandException("set_metadata requires an object with properties");
        var validKeys = new HashSet<string>(StringComparer.Ordinal)
            { "title", "author", "subject", "keywords", "description", "category" };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in json.EnumerateObject())
        {
            if (!validKeys.Contains(property.Name) || !seen.Add(property.Name))
                throw new InvalidCommandException($"Unknown or duplicate metadata key '{property.Name}'",
                    "Valid keys: title, author, subject, keywords, description, category");
            if (property.Value.ValueKind is not (System.Text.Json.JsonValueKind.String or System.Text.Json.JsonValueKind.Null))
                throw new InvalidCommandException($"Metadata '{property.Name}' must be a string or null to remove it");
            if (property.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                RunBuilder.ValidateText(property.Value.GetString(), $"Metadata '{property.Name}'");
        }
        if (seen.Count == 0) throw new InvalidCommandException("set_metadata requires at least one property");

        var coreProps = context.Structure.CoreProperties;
        if (coreProps == null)
        {
            // Create core.xml if it doesn't exist
            coreProps = CreateCoreProperties();
            context.Structure.CoreProperties = coreProps;
        }

        var root = coreProps.Root!;
        var changes = new List<string>();

        // Title
        if (json.TryGetProperty("title", out var title))
        {
            SetMetadataElement(root, Dc + "title", title.GetString());
            changes.Add("title");
        }

        // Author (dc:creator)
        if (json.TryGetProperty("author", out var author))
        {
            SetMetadataElement(root, Dc + "creator", author.GetString());
            changes.Add("author");
        }

        // Subject
        if (json.TryGetProperty("subject", out var subject))
        {
            SetMetadataElement(root, Dc + "subject", subject.GetString());
            changes.Add("subject");
        }

        // Keywords
        if (json.TryGetProperty("keywords", out var keywords))
        {
            SetMetadataElement(root, Cp + "keywords", keywords.GetString());
            changes.Add("keywords");
        }

        // Description (dc:description)
        if (json.TryGetProperty("description", out var description))
        {
            SetMetadataElement(root, Dc + "description", description.GetString());
            changes.Add("description");
        }

        // Category
        if (json.TryGetProperty("category", out var category))
        {
            SetMetadataElement(root, Cp + "category", category.GetString());
            changes.Add("category");
        }

        context.Writer.MarkDirty(context.Structure, "core");
        result.Details = $"Set metadata: {string.Join(", ", changes)}";
        _logger.LogInformation("Set document metadata: {Changes}", string.Join(", ", changes));
    }

    /// <summary>
    /// Creates a new core.xml document with required namespaces.
    /// </summary>
    private static XDocument CreateCoreProperties()
    {
        return new XDocument(
            new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(Cp + "coreProperties",
                new XAttribute(XNamespace.Xmlns + "cp", Cp),
                new XAttribute(XNamespace.Xmlns + "dc", Dc),
                new XAttribute(XNamespace.Xmlns + "dcterms", DcTerms),
                new XAttribute(XNamespace.Xmlns + "dcmitype", "http://purl.org/dc/dcmitype/"),
                new XAttribute(XNamespace.Xmlns + "xsi", "http://www.w3.org/2001/XMLSchema-instance")));
    }

    /// <summary>
    /// Sets or creates a metadata element.
    /// </summary>
    private static void SetMetadataElement(XElement root, XName name, string? value)
    {
        var element = root.Element(name);
        if (string.IsNullOrEmpty(value))
        {
            element?.Remove();
        }
        else if (element != null)
        {
            element.Value = value;
        }
        else
        {
            root.Add(new XElement(name, value));
        }
    }

    #endregion

    #region Background

    /// <summary>
    /// Sets or removes the document background color.
    /// </summary>
    private void SetBackground(Command command, CommandContext context, CommandResult result)
    {
        if (command.SetBackground is not System.Text.Json.JsonElement backgroundValue ||
            (backgroundValue.ValueKind != System.Text.Json.JsonValueKind.False &&
             (backgroundValue.ValueKind != System.Text.Json.JsonValueKind.String ||
              !System.Text.RegularExpressions.Regex.IsMatch(backgroundValue.GetString()!, "^#?[0-9a-fA-F]{6}$"))))
            throw new InvalidCommandException("set_background requires a six-digit hex color or false to remove it");
        var body = context.Reader.GetBody(context.Structure);
        var document = body.Parent!; // w:document element

        if (command.SetBackground is System.Text.Json.JsonElement json)
        {
            // Check for false to remove
            if (json.ValueKind == System.Text.Json.JsonValueKind.False)
            {
                document.Element(Namespaces.W + "background")?.Remove();
                SetDisplayBackgroundShape(context, false);
                result.Details = "Removed document background";
                _logger.LogInformation("Removed document background");
            }
            else if (json.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                var color = json.GetString()!;
                if (color.StartsWith("#"))
                    color = color[1..];

                var background = document.Element(Namespaces.W + "background");
                if (background == null)
                {
                    background = new XElement(Namespaces.W + "background");
                    // Background must be first child of document
                    document.AddFirst(background);
                }

                background.SetAttributeValue(Namespaces.W + "color", color);
                SetDisplayBackgroundShape(context, true);
                result.Details = $"Set document background to #{color}";
                _logger.LogInformation("Set document background: {Color}", color);
            }
        }

        context.Writer.MarkDirty(context.Structure, "document");
    }

    /// <summary>
    /// Word only renders w:background in print layout when settings.xml contains
    /// w:displayBackgroundShape, so it is added with a background and removed with it.
    /// </summary>
    private static void SetDisplayBackgroundShape(CommandContext context, bool display)
    {
        var settings = context.Structure.Settings;
        if (settings?.Root == null)
        {
            if (!display) return;
            settings = new XDocument(
                new XDeclaration("1.0", "UTF-8", "yes"),
                new XElement(Namespaces.W + "settings",
                    new XAttribute(XNamespace.Xmlns + "w", Namespaces.W)));
            context.Structure.Settings = settings;
        }

        var root = settings.Root!;
        var existing = root.Element(Namespaces.W + "displayBackgroundShape");
        if (display)
        {
            if (existing != null && existing.Attribute(Namespaces.W + "val") == null) return;
            OoxmlOrder.Set(root, new XElement(Namespaces.W + "displayBackgroundShape"), OoxmlOrder.Settings);
        }
        else
        {
            if (existing == null) return;
            existing.Remove();
        }
        context.Writer.MarkDirty(context.Structure, "settings");
    }

    #endregion

    #region Watermark

    /// <summary>
    /// Sets a text or image watermark in document headers.
    /// </summary>
    private void SetWatermark(Command command, CommandContext context, CommandResult result)
    {
        if (command.Opacity.HasValue && (!double.IsFinite(command.Opacity.Value) || command.Opacity < 0 || command.Opacity > 1))
            throw new InvalidCommandException("Watermark opacity must be between 0 and 1");
        if (command.SetWatermark is not System.Text.Json.JsonElement json)
        {
            throw new InvalidCommandException("set_watermark requires a string or object");
        }

        // Determine if text or image watermark
        string? text = null;
        string? imagePath = null;

        if (json.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            text = json.GetString();
        }
        else if (json.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            var keys = json.EnumerateObject().Select(p => p.Name).ToList();
            if (keys.Count != 1 || keys[0] is not ("image" or "text") ||
                json.EnumerateObject().First().Value.ValueKind != System.Text.Json.JsonValueKind.String)
                throw new InvalidCommandException("set_watermark requires exactly one string property: text or image");
            if (json.TryGetProperty("image", out var imageEl))
            {
                imagePath = imageEl.GetString();
            }
            else if (json.TryGetProperty("text", out var textEl))
            {
                text = textEl.GetString();
            }
        }

        if (!string.IsNullOrEmpty(text))
        {
            RunBuilder.ValidateText(text, "Watermark text");
            CreateTextWatermark(command, context, text);
            result.Details = $"Set text watermark: \"{text}\"";
        }
        else if (!string.IsNullOrEmpty(imagePath))
        {
            CreateImageWatermark(command, context, imagePath);
            result.Details = $"Set image watermark: {imagePath}";
        }
        else
        {
            throw new InvalidCommandException("set_watermark requires text or image property");
        }

        _logger.LogInformation("Set watermark: text={Text}, image={Image}", text, imagePath);
    }

    /// <summary>
    /// Creates a text watermark using VML in headers.
    /// </summary>
    private void CreateTextWatermark(Command command, CommandContext context, string text)
    {
        // Get watermark properties
        var color = "#C0C0C0";
        var diagonal = true;
        var opacity = 0.5;
        var font = command.Font ?? "Calibri";

        if (command.Color != null)
            color = command.Color;
        if (!System.Text.RegularExpressions.Regex.IsMatch(color, "^#?[0-9a-fA-F]{6}$"))
            throw new InvalidCommandException("Watermark color requires a six-digit hex color");
        if (command.Diagonal.HasValue)
            diagonal = command.Diagonal.Value;
        if (command.Opacity.HasValue)
            opacity = command.Opacity.Value;

        // Color for VML (without #)
        var vmlColor = color.StartsWith("#") ? color[1..] : color;

        // Calculate rotation
        var rotation = diagonal ? 315 : 0;

        // Create the watermark VML shape
        var watermarkShape = CreateTextWatermarkShape(text, vmlColor, rotation, opacity, font);

        // Add to default header of all sections
        AddWatermarkToHeaders(context, _ => new XElement(watermarkShape));
    }

    /// <summary>
    /// Creates a VML shape for text watermark.
    /// </summary>
    private static XElement CreateTextWatermarkShape(string text, string color, int rotation, double opacity, string font)
    {
        // Word uses a specific format for watermarks
        var fillOpacity = opacity.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

        return new XElement(Namespaces.W + "pict",
            new XElement(V + "shapetype",
                new XAttribute("id", "_x0000_t136"),
                new XAttribute("coordsize", "21600,21600"),
                new XAttribute(O + "spt", "136"),
                new XAttribute("path", "m0,0l21600,0m0,21600l21600,21600e"),
                new XElement(V + "path", new XAttribute("textpathok", "t")),
                new XElement(V + "textpath", new XAttribute("on", "t"), new XAttribute("fitshape", "t"))),
            new XElement(V + "shape",
                new XAttribute("id", "PowerPlusWaterMarkObject"),
                new XAttribute(O + "spid", "_x0000_s2049"),
                new XAttribute("type", "#_x0000_t136"),
                new XAttribute("style", $"position:absolute;margin-left:0;margin-top:0;width:527.85pt;height:131.95pt;rotation:{rotation};z-index:-251658752;mso-position-horizontal:center;mso-position-horizontal-relative:margin;mso-position-vertical:center;mso-position-vertical-relative:margin"),
                new XAttribute(O + "allowincell", "f"),
                new XAttribute("fillcolor", $"#{color}"),
                new XAttribute("stroked", "f"),
                new XElement(V + "fill",
                    new XAttribute("opacity", fillOpacity)),
                new XElement(V + "textpath",
                    new XAttribute("style", $"font-family:\"{font}\";font-size:1pt"),
                    new XAttribute("string", text))));
    }

    /// <summary>
    /// Creates an image watermark.
    /// </summary>
    private void CreateImageWatermark(Command command, CommandContext context, string imagePath)
    {
        var (data, extension) = _images.GetImageData(new Command { File = imagePath });
        var textWidthEmu = ImageCommands.TextWidthEmu(context, null);
        var (width, height) = _images.CalculateSize(command, data, textWidthEmu);
        if (width <= 0 || height <= 0) throw new InvalidCommandException("Watermark dimensions must be positive");
        AddWatermarkToHeaders(context, part =>
        {
            var rId = context.Writer.AddImage(context.Structure, part, data, extension!);
            var drawing = _images.BuildFloatingImage(rId, width, height, context.IdRegistry.GenerateDocPrId(),
                context.IdRegistry.GeneratePicId(), new Command { Wrap = "behind", Alt = command.Alt ?? Path.GetFileName(imagePath) }, textWidthEmu);
            var anchor = drawing.Element(Namespaces.Wp + "anchor")!;
            anchor.Element(Namespaces.Wp + "docPr")!.SetAttributeValue("name", "WordPictureWatermark");
            foreach (var axis in new[] { "positionH", "positionV" })
            {
                var position = anchor.Element(Namespaces.Wp + axis)!;
                position.SetAttributeValue("relativeFrom", "margin");
                position.ReplaceNodes(new XElement(Namespaces.Wp + "align", "center"));
            }
            drawing.Descendants(Namespaces.A + "blip").Single().Add(new XElement(Namespaces.A + "alphaModFix",
                new XAttribute("amt", (int)Math.Round((command.Opacity ?? 0.5) * 100000))));
            return drawing;
        });
    }

    /// <summary>
    /// Adds watermark to all default headers.
    /// </summary>
    private void AddWatermarkToHeaders(CommandContext context, Func<string, XElement> createShape)
    {
        // Each header's first paragraph hosts the watermark; the executor collected exactly these paragraphs
        // as targets before the command ran. Capture them first so removing an old watermark cannot delete
        // a host (earlier DocuPatch versions put the watermark in its own first paragraph) and shift the
        // new watermark into a protected paragraph.
        var hosts = context.Structure.HeaderFooterParts.Values
            .Where(part => part.PartType == "header")
            .Select(part => part.Content.Root?.Elements(Namespaces.W + "p").FirstOrDefault())
            .OfType<XElement>()
            .ToHashSet();

        // First, remove any existing watermarks
        RemoveExistingWatermarks(context, replacing: true, keep: hosts);

        // Every header a section displays gets the watermark, as in Word: the default header, the first-page
        // header when the section has a different first page (titlePg), and the even-page header when the
        // document has different odd and even pages. A displayed header type with no part of its own or
        // inherited from an earlier section ("Link to Previous") would show a blank header, so it is created.
        var evenAndOdd = context.Structure.Settings?.Root?.Element(Namespaces.W + "evenAndOddHeaders") is { } evenSetting &&
                         StyleDefaults.IsOn(evenSetting.Attribute(Namespaces.W + "val")?.Value);
        var headers = new HashSet<string>(StringComparer.Ordinal);
        var inherited = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var sectPr in SectionBreaks.AllSectionProperties(context.Reader.GetBody(context.Structure)))
        {
            var titlePage = sectPr.Element(Namespaces.W + "titlePg") is { } titlePg &&
                            StyleDefaults.IsOn(titlePg.Attribute(Namespaces.W + "val")?.Value);
            var displayed = new List<string> { "default" };
            if (titlePage) displayed.Add("first");
            if (evenAndOdd) displayed.Add("even");

            foreach (var reference in sectPr.Elements(Namespaces.W + "headerReference").ToList())
            {
                var referenceId = reference.Attribute(Namespaces.R + "id")?.Value
                    ?? throw new DocumentCorruptionException("Header reference is missing r:id");
                inherited[reference.Attribute(Namespaces.W + "type")?.Value ?? "default"] = referenceId;
                headers.Add(referenceId);
            }
            foreach (var type in displayed)
            {
                if (inherited.TryGetValue(type, out var headerRId))
                {
                    headers.Add(headerRId);
                    continue;
                }

                // Create a header of this type for the section
                var (rId, _) = context.Writer.CreateHeaderPart(context.Structure, type);
                sectPr.AddFirst(new XElement(Namespaces.W + "headerReference",
                    new XAttribute(Namespaces.W + "type", type),
                    new XAttribute(Namespaces.R + "id", rId)));
                inherited[type] = rId;
                headers.Add(rId);
            }
        }
        foreach (var headerRId in headers)
        {
            var hfPart = context.Structure.HeaderFooterParts.Values
                .FirstOrDefault(p => p.RId == headerRId)
                ?? throw new DocumentCorruptionException($"Missing header part {headerRId}");
            var headerDoc2 = hfPart.Content;

            // Add watermark to header
            var headerRoot = headerDoc2.Root;
            if (headerRoot == null) throw new DocumentCorruptionException($"Missing header root {headerRId}");

            // Like Word, anchor the watermark in the header's first paragraph so it adds no blank line.
            // The executor collects this paragraph as a target for set_watermark.
            var watermarkRun = new XElement(Namespaces.W + "r", createShape($"header:{headerRId}"));
            var hostParagraph = headerRoot.Elements(Namespaces.W + "p").FirstOrDefault(hosts.Contains)
                ?? headerRoot.Elements(Namespaces.W + "p").FirstOrDefault();
            if (hostParagraph != null)
            {
                var pPr = hostParagraph.Element(Namespaces.W + "pPr");
                if (pPr != null) pPr.AddAfterSelf(watermarkRun);
                else hostParagraph.AddFirst(watermarkRun);
            }
            else
            {
                var (paraId, textId) = context.IdRegistry.GenerateParaIds();
                var watermarkPara = new XElement(Namespaces.W + "p",
                    new XAttribute(Namespaces.W14 + "paraId", paraId),
                    new XAttribute(Namespaces.W14 + "textId", textId),
                    watermarkRun);
                headerRoot.AddFirst(watermarkPara);
                context.Structure.AllElements[paraId] = ($"header:{headerRId}", watermarkPara);
            }

            context.Writer.MarkDirty(context.Structure, $"header:{headerRId}");
        }

        context.Writer.MarkDirty(context.Structure, "document");
    }

    /// <summary>
    /// Removes any existing watermarks from headers.
    /// </summary>
    private void RemoveExistingWatermarks(CommandContext context, bool replacing = false,
        IReadOnlySet<XElement>? keep = null)
    {
        foreach (var hfPart in context.Structure.HeaderFooterParts.Values)
        {
            if (hfPart.PartType != "header")
                continue;
                
            var watermarks = hfPart.Content.Descendants()
                .Where(IsWatermarkShape)
                .ToList();

            foreach (var watermark in watermarks)
            {
                var paragraph = watermark.Ancestors(Namespaces.W + "p").FirstOrDefault();
                var relationships = watermark.DescendantsAndSelf().Attributes()
                    .Where(a => a.Name.Namespace == Namespaces.R).Select(a => a.Value).Distinct().ToList();
                var pict = watermark.Parent;
                watermark.Remove();
                if (pict?.Name == Namespaces.W + "r" && pict.Elements().All(e => e.Name == Namespaces.W + "rPr")) pict.Remove();
                if (pict?.Name == Namespaces.W + "pict" && pict.Elements().All(e => e.Name == V + "shapetype"))
                {
                    var run = pict.Parent;
                    pict.Remove();
                    if (run?.Name == Namespaces.W + "r" && run.Elements().All(e => e.Name == Namespaces.W + "rPr")) run.Remove();
                }
                // Drop paragraphs made empty by this removal, without dropping paragraph
                // properties or leaving a header with no block content after removal.
                if (paragraph != null && paragraph.Parent == hfPart.Content.Root && !paragraph.Elements().Any() &&
                    keep?.Contains(paragraph) != true &&
                    (replacing || hfPart.Content.Root!.Elements().Count() > 1))
                {
                    var paragraphId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value;
                    paragraph.Remove();
                    if (paragraphId != null)
                    {
                        context.Structure.AllElements.Remove(paragraphId);
                        context.Session.DeletedIds.Add(paragraphId);
                    }
                }
                foreach (var id in relationships)
                    context.Writer.DeleteRelationshipIfUnused(context.Structure, $"header:{hfPart.RId}", id);
                context.Writer.MarkDirty(context.Structure, $"header:{hfPart.RId}");
            }
        }
    }

    internal static bool IsWatermarkShape(XElement element) =>
        (element.Name.Namespace == V && (element.Name.LocalName is "shape" or "rect") &&
            element.Attribute("id")?.Value.Contains("watermark", StringComparison.OrdinalIgnoreCase) == true) ||
        (element.Name == Namespaces.W + "drawing" && element.Descendants(Namespaces.Wp + "docPr")
            .Any(e => e.Attribute("name")?.Value.StartsWith("WordPictureWatermark", StringComparison.OrdinalIgnoreCase) == true));

    /// <summary>
    /// Removes all watermarks from the document.
    /// </summary>
    private void RemoveWatermark(CommandContext context, CommandResult result)
    {
        RemoveExistingWatermarks(context);

        // Mark all headers as dirty
        foreach (var hfPart in context.Structure.HeaderFooterParts.Values)
        {
            if (hfPart.PartType == "header")
                context.Writer.MarkDirty(context.Structure, $"header:{hfPart.RId}");
        }

        result.Details = "Removed watermark";
        _logger.LogInformation("Removed watermark from document");
    }

    #endregion

    #region Content Controls

    /// <summary>
    /// Removes all content controls (w:sdt) from the document while preserving their content.
    /// Content controls are "unwrapped" - the sdtContent children replace the sdt element.
    /// </summary>
    private void RemoveContentControls(CommandContext context, CommandResult result)
    {
        int totalRemoved = 0;

        // Every content part: body, headers, footers, comments, footnotes, and endnotes.
        foreach (var (part, content) in context.Structure.ContentParts().ToList())
        {
            int removed = RemoveContentControlsFromElement(content.Root);
            if (removed > 0)
            {
                totalRemoved += removed;
                context.Writer.MarkDirty(context.Structure, part);
            }
        }

        result.Details = $"Removed {totalRemoved} content control(s)";
        _logger.LogInformation("Removed {Count} content controls from document", totalRemoved);
    }

    /// <summary>
    /// Recursively removes all w:sdt elements from an XML tree, replacing them with their content.
    /// </summary>
    private int RemoveContentControlsFromElement(XElement? root)
    {
        if (root == null) return 0;

        int count = 0;
        
        // Find all sdt elements (need to process bottom-up to handle nested SDTs)
        // Using ToList() to avoid modifying collection during iteration
        var sdts = root.Descendants(Namespaces.W + "sdt").ToList();
        
        // Process in reverse order to handle nested SDTs correctly (inner first)
        for (int i = sdts.Count - 1; i >= 0; i--)
        {
            var sdt = sdts[i];
            var sdtContent = sdt.Element(Namespaces.W + "sdtContent");
            
            if (sdtContent != null)
            {
                // Get all children of sdtContent
                var children = sdtContent.Elements().ToList();
                
                // Insert children before the sdt element
                foreach (var child in children)
                {
                    child.Remove();
                    sdt.AddBeforeSelf(child);
                }
            }
            
            // Remove the sdt element (now empty or content-less)
            sdt.Remove();
            count++;
        }
        
        return count;
    }

    #endregion
}
