using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using DocuPatch.Parsing;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands.List;

/// <summary>
/// Shared helper methods and models for list operations.
/// </summary>
public static class ListHelpers
{
    private const int DefaultOutlineIndentStep = 720; // 0.50in

    private static readonly HashSet<string> SupportedNumberFormats = new(StringComparer.Ordinal)
    {
        "decimal", "lowerLetter", "upperLetter", "lowerRoman", "upperRoman", "bullet"
    };

    private static readonly HashSet<string> SupportedAlignments = new(StringComparer.OrdinalIgnoreCase)
    {
        "left", "center", "right"
    };

    private static readonly HashSet<string> SupportedLevelFollows = new(StringComparer.OrdinalIgnoreCase)
    {
        "tab", "space", "nothing"
    };

    private static readonly string[] DefaultNumberFormats =
    {
        "decimal", "lowerLetter", "lowerRoman", "decimal", "lowerLetter", "lowerRoman", "decimal", "lowerLetter", "lowerRoman"
    };

    // Word's Numbering button writes "%1.", "%2.", ... at every level.
    private static readonly string[] DefaultNumberSuffixes = { ".", ".", ".", ".", ".", ".", ".", ".", "." };

    /// <summary>Style ID Word applies to a Normal paragraph when its Bullets or Numbering button is pressed.</summary>
    public const string ListParagraphStyleId = "ListParagraph";

    /// <summary>
    /// Alignment and hanging indent Word's Numbering button gives a level: roman numerals are right-aligned
    /// with a 0.125in hanging indent, every other format is left-aligned with 0.25in.
    /// </summary>
    private static (string Alignment, int Hanging) DefaultNumberedLevelGeometry(string format) =>
        format is "lowerRoman" or "upperRoman" ? ("right", 180) : ("left", 360);

    public static void ValidateIndentLevel(int level, string optionName = "indent_level")
    {
        if (level is < 0 or > 8)
        {
            throw new InvalidCommandException($"Invalid {optionName} '{level}'. Valid values are 0-8.");
        }
    }

    public static void ValidateNumberFormat(string? format, bool allowBullet = false, string optionName = "number_format")
    {
        if (string.IsNullOrEmpty(format))
            return;

        if (!SupportedNumberFormats.Contains(format) || (!allowBullet && format == "bullet"))
        {
            var validFormats = allowBullet
                ? SupportedNumberFormats
                : SupportedNumberFormats.Where(value => value != "bullet");
            throw new InvalidCommandException(
                $"Invalid {optionName} '{format}'. Valid values: {string.Join(", ", validFormats)}");
        }
    }

    /// <summary>number_format makes a level numbered and bullet_char makes it a bullet level: never both.</summary>
    public static void RejectNumberFormatWithBulletChar(Command command)
    {
        if (command.NumberFormat != null && command.BulletChar != null)
        {
            throw new InvalidCommandException(
                "number_format and bullet_char cannot be combined: number_format makes the level numbered, bullet_char makes it a bullet level");
        }
    }

    #region Size Parsing

    /// <summary>
    /// Parses a size string (e.g., "0.5in", "720", "1cm") to twips with the shared length syntax
    /// (WordUnits.ParseTwips): in, cm, mm, pt, px, or a whole number of twips.
    /// </summary>
    public static int ParseSizeToTwips(string size) => WordUnits.ParseTwips(size, "size", allowNegative: true);

    #endregion

    #region Level Format Parsing

    public static List<LevelFormatSpec> ParseLevelFormats(object? levelFormats)
    {
        if (levelFormats == null)
            return new List<LevelFormatSpec>();

        if (levelFormats is JsonElement jsonElement)
        {
            if (jsonElement.ValueKind != JsonValueKind.Array)
                throw new InvalidCommandException("level_formats must be an array");

            var result = new List<LevelFormatSpec>();
            var seenLevels = new HashSet<int>();
            var seenStyles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in jsonElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new InvalidCommandException("Each level_formats entry must be an object");

                if (!item.TryGetProperty("level", out var levelProp) || !levelProp.TryGetInt32(out var level))
                    throw new InvalidCommandException("Each level_formats entry requires an integer level from 0-8");

                ValidateIndentLevel(level, "level_formats level");
                if (!seenLevels.Add(level))
                    throw new InvalidCommandException($"Duplicate level_formats entry for level {level}");

                var spec = new LevelFormatSpec { Level = level };

                if (item.TryGetProperty("format", out var formatProp))
                    spec.Format = CommandHelpers.JsonString(formatProp, "level_formats format");
                if (item.TryGetProperty("text", out var textProp))
                    spec.Text = CommandHelpers.JsonString(textProp, "level_formats text");
                if (item.TryGetProperty("suffix", out var suffixProp))
                    spec.Suffix = CommandHelpers.JsonString(suffixProp, "level_formats suffix");
                if (item.TryGetProperty("follow", out var followProp))
                    spec.Follow = CommandHelpers.JsonString(followProp, "level_formats follow");
                if (item.TryGetProperty("start", out var startProp))
                    spec.Start = CommandHelpers.JsonInt(startProp, "level_formats start");
                if (item.TryGetProperty("font", out var fontProp))
                    spec.Font = CommandHelpers.JsonString(fontProp, "level_formats font");
                if (item.TryGetProperty("indent", out var indentProp))
                    spec.Indent = indentProp.GetString();
                if (item.TryGetProperty("hanging", out var hangingProp))
                    spec.Hanging = hangingProp.GetString();
                if (item.TryGetProperty("alignment", out var alignmentProp))
                    spec.Alignment = CommandHelpers.JsonString(alignmentProp, "level_formats alignment");
                if (item.TryGetProperty("style", out var styleProp))
                {
                    if (styleProp.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(styleProp.GetString()))
                        throw new InvalidCommandException("level_formats style must be a non-empty paragraph style ID");
                    spec.Style = styleProp.GetString();
                    if (!seenStyles.Add(spec.Style!))
                        throw new InvalidCommandException(
                            $"Paragraph style '{spec.Style}' cannot be linked to more than one numbering level");
                }

                ValidateNumberFormat(spec.Format, allowBullet: true, "level_formats format");
                if (!string.IsNullOrEmpty(spec.Alignment) && !SupportedAlignments.Contains(spec.Alignment))
                {
                    throw new InvalidCommandException(
                        $"Invalid level_formats alignment '{spec.Alignment}'. Valid values: left, center, right");
                }
                ValidateLevelSuffixAndFollow(spec);

                result.Add(spec);
            }

            return result;
        }

        throw new InvalidCommandException("level_formats must be an array");
    }

    public static StyleNumberingSpec? ParseStyleNumbering(object? numbering)
    {
        if (numbering == null)
            return null;

        if (numbering is JsonElement jsonElement)
        {
            if (jsonElement.ValueKind == JsonValueKind.False)
                return StyleNumberingSpec.Disabled;

            if (jsonElement.ValueKind != JsonValueKind.Object)
                throw new InvalidCommandException(
                    "numbering must be false or an object with num_id or abstract_num_id and an optional level");

            var allowedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "num_id", "abstract_num_id", "level"
            };
            foreach (var property in jsonElement.EnumerateObject())
            {
                if (!allowedKeys.Contains(property.Name))
                    throw new InvalidCommandException($"Unknown numbering option '{property.Name}'");
            }

            int? numId = null;
            int? abstractNumId = null;
            var level = 0;

            if (TryGetJsonProperty(jsonElement, "num_id", out var numIdProperty))
            {
                if (!numIdProperty.TryGetInt32(out var parsedNumId) || parsedNumId <= 0)
                    throw new InvalidCommandException("numbering num_id must be a positive integer");
                numId = parsedNumId;
            }

            if (TryGetJsonProperty(jsonElement, "abstract_num_id", out var abstractNumIdProperty))
            {
                if (!abstractNumIdProperty.TryGetInt32(out var parsedAbstractNumId) || parsedAbstractNumId < 0)
                    throw new InvalidCommandException("numbering abstract_num_id must be a non-negative integer");
                abstractNumId = parsedAbstractNumId;
            }

            if (numId.HasValue == abstractNumId.HasValue)
                throw new InvalidCommandException("numbering requires exactly one of num_id or abstract_num_id");

            if (TryGetJsonProperty(jsonElement, "level", out var levelProperty))
            {
                if (!levelProperty.TryGetInt32(out level))
                    throw new InvalidCommandException("numbering level must be an integer from 0-8");
                ValidateIndentLevel(level, "numbering level");
            }

            return new StyleNumberingSpec(numId, abstractNumId, level, false);
        }

        if (numbering is bool enabled && !enabled)
            return StyleNumberingSpec.Disabled;

        throw new InvalidCommandException(
            "numbering must be false or an object with num_id or abstract_num_id and an optional level");
    }

    public static void ValidateLevelStyle(object? levelStyle)
    {
        if (levelStyle is JsonElement jsonElement)
        {
            if (jsonElement.ValueKind == JsonValueKind.False)
                return;
            if (jsonElement.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(jsonElement.GetString()))
                return;
        }
        else if (levelStyle is string styleId && !string.IsNullOrWhiteSpace(styleId))
        {
            return;
        }
        else if (levelStyle is bool enabled && !enabled)
        {
            return;
        }

        throw new InvalidCommandException("level_style must be a non-empty paragraph style ID or false");
    }

    public static string? ParseLevelStyle(object? levelStyle, out bool unlink)
    {
        ValidateLevelStyle(levelStyle);
        unlink = levelStyle is bool booleanValue && !booleanValue
            || levelStyle is JsonElement element && element.ValueKind == JsonValueKind.False;
        if (unlink)
            return null;

        return levelStyle is string stringValue
            ? stringValue
            : ((JsonElement)levelStyle!).GetString();
    }

    private static bool TryGetJsonProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    #endregion

    #region Numbering Part Management

    public static XDocument EnsureNumberingPart(CommandContext context, IdRegistry idRegistry, Microsoft.Extensions.Logging.ILogger logger)
    {
        if (context.Structure.Numbering != null)
            return context.Structure.Numbering;

        // Create new numbering.xml
        var numbering = new XDocument(
            new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(Namespaces.W + "numbering",
                new XAttribute(XNamespace.Xmlns + "w", Namespaces.W),
                new XAttribute(XNamespace.Xmlns + "w14", Namespaces.W14)));

        context.Structure.Numbering = numbering;
        context.Structure.DirtyParts.Add("numbering");

        // Add relationship for numbering.xml
        if (!context.Structure.PendingRelationships.ContainsKey("document"))
        {
            context.Structure.PendingRelationships["document"] = new List<(string, string, string)>();
        }
        var rId = idRegistry.GenerateRId("document");
        context.Structure.PendingRelationships["document"].Add((rId, Namespaces.RelationshipTypes.Numbering, "numbering.xml"));
        logger.LogDebug("Created numbering relationship: {rId} -> numbering.xml", rId);

        return numbering;
    }

    /// <summary>Adds an abstractNum after the existing ones and before every w:num (CT_Numbering order).</summary>
    public static void InsertAbstractNum(XDocument numbering, XElement abstractNum) =>
        OoxmlOrder.Insert(numbering.Root!, abstractNum, OoxmlOrder.Numbering);

    /// <summary>Adds a w:num after the existing ones and before w:numIdMacAtCleanup (CT_Numbering order).</summary>
    public static void InsertNum(XDocument numbering, XElement num) =>
        OoxmlOrder.Insert(numbering.Root!, num, OoxmlOrder.Numbering);

    #endregion

    #region AbstractNum Creation

    private static readonly (string Char, string Font)[] DefaultBulletDefs =
    {
        ("\uF0B7", "Symbol"),
        ("o", "Courier New"),
        ("\uF0A7", "Wingdings"),
        ("\uF0B7", "Symbol"),
        ("o", "Courier New"),
        ("\uF0A7", "Wingdings"),
        ("\uF0B7", "Symbol"),
        ("o", "Courier New"),
        ("\uF0A7", "Wingdings"),
    };

    public static XElement CreateBulletAbstractNum(int abstractNumId, string? customBullet = null)
    {
        var abstractNum = new XElement(Namespaces.W + "abstractNum",
            new XAttribute(Namespaces.W + "abstractNumId", abstractNumId),
            new XElement(Namespaces.W + "multiLevelType", new XAttribute(Namespaces.W + "val", "hybridMultilevel")));

        for (int i = 0; i < 9; i++)
        {
            var indent = (i + 1) * 720;
            var hanging = 360;

            var bullet = (i == 0 && !string.IsNullOrEmpty(customBullet))
                ? customBullet
                : DefaultBulletDefs[i].Char;
            var font = DefaultBulletDefs[i].Font;

            abstractNum.Add(new XElement(Namespaces.W + "lvl",
                new XAttribute(Namespaces.W + "ilvl", i),
                new XElement(Namespaces.W + "start", new XAttribute(Namespaces.W + "val", "1")),
                new XElement(Namespaces.W + "numFmt", new XAttribute(Namespaces.W + "val", "bullet")),
                new XElement(Namespaces.W + "lvlText", new XAttribute(Namespaces.W + "val", bullet)),
                new XElement(Namespaces.W + "lvlJc", new XAttribute(Namespaces.W + "val", "left")),
                new XElement(Namespaces.W + "pPr",
                    new XElement(Namespaces.W + "ind",
                        new XAttribute(Namespaces.W + "left", indent),
                        new XAttribute(Namespaces.W + "hanging", hanging))),
                new XElement(Namespaces.W + "rPr",
                    new XElement(Namespaces.W + "rFonts",
                        new XAttribute(Namespaces.W + "ascii", font),
                        new XAttribute(Namespaces.W + "hAnsi", font),
                        new XAttribute(Namespaces.W + "hint", "default")))));
        }

        return abstractNum;
    }

    public static XElement CreateNumberedAbstractNum(int abstractNumId, string? customFormat = null)
    {
        var abstractNum = new XElement(Namespaces.W + "abstractNum",
            new XAttribute(Namespaces.W + "abstractNumId", abstractNumId),
            new XElement(Namespaces.W + "multiLevelType", new XAttribute(Namespaces.W + "val", "hybridMultilevel")));

        ValidateNumberFormat(customFormat);

        for (int i = 0; i < 9; i++)
        {
            var indent = (i + 1) * 720;
            var format = !string.IsNullOrEmpty(customFormat) ? customFormat : DefaultNumberFormats[i];
            var (alignment, hanging) = DefaultNumberedLevelGeometry(format);

            abstractNum.Add(new XElement(Namespaces.W + "lvl",
                new XAttribute(Namespaces.W + "ilvl", i),
                new XElement(Namespaces.W + "start", new XAttribute(Namespaces.W + "val", "1")),
                new XElement(Namespaces.W + "numFmt", new XAttribute(Namespaces.W + "val", format)),
                new XElement(Namespaces.W + "lvlText", new XAttribute(Namespaces.W + "val", $"%{i + 1}{DefaultNumberSuffixes[i]}")),
                new XElement(Namespaces.W + "lvlJc", new XAttribute(Namespaces.W + "val", alignment)),
                new XElement(Namespaces.W + "pPr",
                    new XElement(Namespaces.W + "ind",
                        new XAttribute(Namespaces.W + "left", indent),
                        new XAttribute(Namespaces.W + "hanging", hanging)))));
        }

        return abstractNum;
    }

    public static XElement CreateCustomMultiLevelAbstractNum(int abstractNumId, List<LevelFormatSpec> levelFormats, bool legal,
        string? defaultFormat = null, int? defaultIndent = null, int? defaultHanging = null)
    {
        ValidateNumberFormat(defaultFormat);
        ValidateLevelFormats(levelFormats);

        var multiLevelType = levelFormats.Any(format =>
            string.Equals(format.Format, "bullet", StringComparison.OrdinalIgnoreCase))
            ? "hybridMultilevel"
            : "multilevel";
        var abstractNum = new XElement(Namespaces.W + "abstractNum",
            new XAttribute(Namespaces.W + "abstractNumId", abstractNumId),
            new XElement(Namespaces.W + "multiLevelType", new XAttribute(Namespaces.W + "val", multiLevelType)));

        var customLevels = levelFormats.ToDictionary(lf => lf.Level);

        for (int i = 0; i < 9; i++)
        {
            int indent, hanging;
            string alignment = "left";

            if (customLevels.TryGetValue(i, out var customLevel))
            {
                indent = customLevel.Indent != null
                    ? ParseSizeToTwips(customLevel.Indent)
                    : (defaultIndent.HasValue
                        ? defaultIndent.Value + (i * 720)
                        : GetDefaultLevelIndent(i, customLevel));
                hanging = customLevel.Hanging != null
                    ? ParseSizeToTwips(customLevel.Hanging)
                    : (defaultHanging ?? GetDefaultLevelHanging(customLevel));

                if (!string.IsNullOrEmpty(customLevel.Alignment))
                    alignment = customLevel.Alignment.ToLowerInvariant();
            }
            else
            {
                indent = defaultIndent.HasValue
                    ? defaultIndent.Value + (i * 720)
                    : (i + 1) * 720;
                hanging = defaultHanging ?? 360;
            }

            string format;
            string levelText;
            int startVal = 1;
            string? fontName = null;

            if (customLevels.TryGetValue(i, out customLevel))
            {
                format = customLevel.Format ?? (legal ? "decimal" : defaultFormat ?? DefaultNumberFormats[i]);
                startVal = customLevel.Start ?? 1;
                fontName = customLevel.Font;

                if (!string.IsNullOrEmpty(customLevel.Text))
                {
                    levelText = customLevel.Text;
                }
                else if (format == "bullet")
                {
                    levelText = "\uF0B7";
                    fontName ??= "Symbol";
                }
                else if (legal && i > 0)
                {
                    // Like the legal levels that are not customised ("%1.%2."), the level ends in a
                    // period unless the entry gives another suffix.
                    var suffix = customLevel.Suffix ?? ".";
                    levelText = string.Join(".", Enumerable.Range(1, i + 1).Select(n => $"%{n}"))
                        + (suffix == "none" ? "" : suffix);
                }
                else
                {
                    var suffix = customLevel.Suffix ?? DefaultNumberSuffixes[i];
                    if (suffix == "none") suffix = "";
                    levelText = $"%{i + 1}{suffix}";
                }
            }
            else if (legal)
            {
                format = "decimal";
                levelText = i == 0 ? "%1." : string.Join(".", Enumerable.Range(1, i + 1).Select(n => $"%{n}")) + ".";
            }
            else
            {
                format = defaultFormat ?? DefaultNumberFormats[i];
                levelText = $"%{i + 1}{DefaultNumberSuffixes[i]}";
            }

            if (!customLevels.ContainsKey(i))
            {
                var geometry = DefaultNumberedLevelGeometry(format);
                alignment = geometry.Alignment;
                hanging = defaultHanging ?? geometry.Hanging;
            }

            var lvl = new XElement(Namespaces.W + "lvl",
                new XAttribute(Namespaces.W + "ilvl", i),
                new XElement(Namespaces.W + "start", new XAttribute(Namespaces.W + "val", startVal)),
                new XElement(Namespaces.W + "numFmt", new XAttribute(Namespaces.W + "val", format)),
                new XElement(Namespaces.W + "lvlText", new XAttribute(Namespaces.W + "val", levelText)),
                new XElement(Namespaces.W + "lvlJc", new XAttribute(Namespaces.W + "val", alignment)),
                new XElement(Namespaces.W + "pPr",
                    new XElement(Namespaces.W + "ind",
                        new XAttribute(Namespaces.W + "left", indent),
                        new XAttribute(Namespaces.W + "hanging", hanging))));

            if (!string.IsNullOrEmpty(customLevel?.Style))
            {
                OoxmlOrder.Set(lvl,
                    new XElement(Namespaces.W + "pStyle", new XAttribute(Namespaces.W + "val", customLevel.Style)),
                    OoxmlOrder.NumberingLevel);
            }

            if (legal && i > 0)
            {
                OoxmlOrder.Set(lvl, new XElement(Namespaces.W + "isLgl"), OoxmlOrder.NumberingLevel);
            }

            var follow = customLevel?.Follow;
            if (string.IsNullOrEmpty(follow) && !string.IsNullOrEmpty(customLevel?.Style))
                follow = "tab";
            if (!string.IsNullOrEmpty(follow))
                SetLevelFollow(lvl, follow, indent);

            if (!string.IsNullOrEmpty(fontName) || format == "bullet")
            {
                var font = fontName ?? "Symbol";
                OoxmlOrder.Set(lvl, new XElement(Namespaces.W + "rPr",
                    new XElement(Namespaces.W + "rFonts",
                        new XAttribute(Namespaces.W + "ascii", font),
                        new XAttribute(Namespaces.W + "hAnsi", font),
                        new XAttribute(Namespaces.W + "hint", "default"))), OoxmlOrder.NumberingLevel);
            }

            abstractNum.Add(lvl);
        }

        return abstractNum;
    }

    private static int GetDefaultLevelIndent(int level, LevelFormatSpec format)
    {
        return !string.IsNullOrEmpty(format.Style)
            ? (level + 1) * DefaultOutlineIndentStep
            : (level + 1) * 720;
    }

    private static int GetDefaultLevelHanging(LevelFormatSpec format)
    {
        return !string.IsNullOrEmpty(format.Style) ? DefaultOutlineIndentStep : 360;
    }

    public static XElement CreateCustomBulletAbstractNum(int abstractNumId, string? customBullet,
        List<LevelFormatSpec> levelFormats, int? defaultIndent, int? defaultHanging)
    {
        ValidateLevelFormats(levelFormats);

        var abstractNum = new XElement(Namespaces.W + "abstractNum",
            new XAttribute(Namespaces.W + "abstractNumId", abstractNumId),
            new XElement(Namespaces.W + "multiLevelType", new XAttribute(Namespaces.W + "val",
                levelFormats.Any(format => !string.IsNullOrEmpty(format.Style)) ? "multilevel" : "hybridMultilevel")));

        var customLevels = levelFormats.ToDictionary(lf => lf.Level);
        var bulletDefs = DefaultBulletDefs;

        var validAlignments = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "left", "center", "right" };

        for (int i = 0; i < 9; i++)
        {
            int indent, hanging;
            string alignment = "left";
            string bullet;
            string? font;

            if (customLevels.TryGetValue(i, out var customLevel))
            {
                indent = customLevel.Indent != null
                    ? ParseSizeToTwips(customLevel.Indent)
                    : (defaultIndent.HasValue
                        ? defaultIndent.Value + (i * 720)
                        : GetDefaultLevelIndent(i, customLevel));
                hanging = customLevel.Hanging != null
                    ? ParseSizeToTwips(customLevel.Hanging)
                    : (defaultHanging ?? GetDefaultLevelHanging(customLevel));

                if (!string.IsNullOrEmpty(customLevel.Alignment) && validAlignments.Contains(customLevel.Alignment))
                    alignment = customLevel.Alignment.ToLowerInvariant();

                bullet = customLevel.Text ?? (i == 0 && !string.IsNullOrEmpty(customBullet) ? customBullet : bulletDefs[i].Char);
                font = customLevel.Font ?? BulletFontFor(bullet, bulletDefs[i].Font);
            }
            else
            {
                indent = defaultIndent.HasValue
                    ? defaultIndent.Value + (i * 720)
                    : (i + 1) * 720;
                hanging = defaultHanging ?? 360;
                bullet = (i == 0 && !string.IsNullOrEmpty(customBullet)) ? customBullet : bulletDefs[i].Char;
                font = bulletDefs[i].Font;
            }

            var lvl = new XElement(Namespaces.W + "lvl",
                new XAttribute(Namespaces.W + "ilvl", i),
                new XElement(Namespaces.W + "start", new XAttribute(Namespaces.W + "val", "1")),
                new XElement(Namespaces.W + "numFmt", new XAttribute(Namespaces.W + "val", "bullet")),
                new XElement(Namespaces.W + "lvlText", new XAttribute(Namespaces.W + "val", bullet)),
                new XElement(Namespaces.W + "lvlJc", new XAttribute(Namespaces.W + "val", alignment)),
                new XElement(Namespaces.W + "pPr",
                    new XElement(Namespaces.W + "ind",
                        new XAttribute(Namespaces.W + "left", indent),
                        new XAttribute(Namespaces.W + "hanging", hanging))));
            if (font != null)
                SetLevelFont(lvl, font);

            if (!string.IsNullOrEmpty(customLevel?.Style))
            {
                OoxmlOrder.Set(lvl,
                    new XElement(Namespaces.W + "pStyle", new XAttribute(Namespaces.W + "val", customLevel.Style)),
                    OoxmlOrder.NumberingLevel);
            }

            var follow = customLevel?.Follow;
            if (string.IsNullOrEmpty(follow) && !string.IsNullOrEmpty(customLevel?.Style))
                follow = "tab";
            if (!string.IsNullOrEmpty(follow))
                SetLevelFollow(lvl, follow, indent);

            abstractNum.Add(lvl);
        }

        return abstractNum;
    }

    #endregion

    #region NumId Management

    public static int CreateNumInstance(XDocument numbering, int abstractNumId, CommandContext context,
        int? startOverride = null, int startOverrideLevel = 0)
    {
        ValidateIndentLevel(startOverrideLevel, "start override level");

        var numId = context.IdRegistry.GenerateNumId();
        var overrides = startOverride.HasValue
            ? new[] { CreateStartOverride(startOverrideLevel, startOverride.Value) }
            : Array.Empty<XElement>();

        InsertNum(numbering, CreateNumElement(numId, abstractNumId, overrides));
        context.Structure.DirtyParts.Add("numbering");

        return numId;
    }

    /// <summary>
    /// Creates the list instance for a new bullet list. Like Word, each list gets its own definition, so
    /// changing one list's indents never moves another; an unused default bullet definition is reused.
    /// </summary>
    public static int CreateBulletListNum(CommandContext context, string? customBullet,
        Microsoft.Extensions.Logging.ILogger logger)
    {
        var numbering = EnsureNumberingPart(context, context.IdRegistry, logger);

        var existingAbstract = string.IsNullOrEmpty(customBullet)
            ? FindUnusedDefaultBulletAbstractNum(numbering)
            : null;
        int abstractNumId;
        if (existingAbstract != null)
        {
            abstractNumId = int.Parse(existingAbstract.Attribute(Namespaces.W + "abstractNumId")!.Value);
        }
        else
        {
            abstractNumId = context.IdRegistry.GenerateAbstractNumId();
            InsertAbstractNum(numbering, CreateBulletAbstractNum(abstractNumId, customBullet));
            context.Structure.DirtyParts.Add("numbering");
        }

        return CreateNumInstance(numbering, abstractNumId, context);
    }

    /// <summary>
    /// Creates the list instance for a new, independent numbered list. Word shares counters between all
    /// instances of one abstractNum unless an instance restarts them, so a new list only reuses the default
    /// definition when no other instance uses it; otherwise it gets its own definition and starts at 1
    /// (or <paramref name="startNumber"/>) regardless of where other lists sit in the document.
    /// </summary>
    public static int CreateNumberedListNum(CommandContext context, int? startNumber, int startLevel,
        string? numberFormat, Microsoft.Extensions.Logging.ILogger logger)
    {
        var numbering = EnsureNumberingPart(context, context.IdRegistry, logger);

        var reusable = string.IsNullOrEmpty(numberFormat) ? FindUnusedDefaultNumberedAbstractNum(numbering) : null;
        int abstractNumId;
        if (reusable != null)
        {
            abstractNumId = int.Parse(reusable.Attribute(Namespaces.W + "abstractNumId")!.Value);
        }
        else
        {
            abstractNumId = context.IdRegistry.GenerateAbstractNumId();
            InsertAbstractNum(numbering, CreateNumberedAbstractNum(abstractNumId, numberFormat));
            context.Structure.DirtyParts.Add("numbering");
        }

        return CreateNumInstance(numbering, abstractNumId, context, startNumber, startLevel);
    }

    /// <summary>Creates a new bullet definition with custom levels or indents, and its list instance.</summary>
    public static int CreateCustomBulletListNum(CommandContext context, string? customBullet,
        List<LevelFormatSpec> levelFormats, int? defaultIndent, int? defaultHanging,
        Microsoft.Extensions.Logging.ILogger logger)
    {
        var numbering = EnsureNumberingPart(context, context.IdRegistry, logger);
        var abstractNumId = context.IdRegistry.GenerateAbstractNumId();
        InsertAbstractNum(numbering, CreateCustomBulletAbstractNum(abstractNumId, customBullet, levelFormats, defaultIndent, defaultHanging));
        context.Structure.DirtyParts.Add("numbering");
        var numId = CreateNumInstance(numbering, abstractNumId, context);
        StyleNumberingLinker.LinkLevelStyles(context, abstractNumId, numId, levelFormats);
        return numId;
    }

    /// <summary>Creates a new numbered definition with custom levels or indents, and its list instance.</summary>
    public static int CreateCustomNumberedListNum(CommandContext context, List<LevelFormatSpec> levelFormats,
        bool legal, int? startNumber, int startLevel, string? defaultFormat, int? defaultIndent, int? defaultHanging,
        Microsoft.Extensions.Logging.ILogger logger)
    {
        var numbering = EnsureNumberingPart(context, context.IdRegistry, logger);
        var abstractNumId = context.IdRegistry.GenerateAbstractNumId();
        InsertAbstractNum(numbering, CreateCustomMultiLevelAbstractNum(abstractNumId, levelFormats, legal, defaultFormat, defaultIndent, defaultHanging));
        context.Structure.DirtyParts.Add("numbering");
        var numId = CreateNumInstance(numbering, abstractNumId, context, startNumber, startLevel);
        StyleNumberingLinker.LinkLevelStyles(context, abstractNumId, numId, levelFormats);
        return numId;
    }

    public static XElement CreateNumElement(int numId, int abstractNumId, IEnumerable<XElement>? lvlOverrides = null) =>
        new(Namespaces.W + "num",
            new XAttribute(Namespaces.W + "numId", numId),
            new XElement(Namespaces.W + "abstractNumId",
                new XAttribute(Namespaces.W + "val", abstractNumId)),
            lvlOverrides ?? Enumerable.Empty<XElement>());

    public static XElement CreateStartOverride(int level, int start) =>
        new(Namespaces.W + "lvlOverride",
            new XAttribute(Namespaces.W + "ilvl", level),
            new XElement(Namespaces.W + "startOverride",
                new XAttribute(Namespaces.W + "val", start)));

    /// <summary>
    /// Sets the start a list instance overrides for <paramref name="level"/>: its lvlOverride's startOverride
    /// and, when the lvlOverride redefines the level with its own w:lvl/w:start (which Word numbers from), that
    /// start too. Returns false when the instance does not override the level's start.
    /// </summary>
    public static bool SetStartOverride(XElement num, int level, int start)
    {
        var lvlOverride = num.Elements(Namespaces.W + "lvlOverride")
            .FirstOrDefault(o => o.Attribute(Namespaces.W + "ilvl")?.Value == level.ToString());
        var startOverride = lvlOverride?.Element(Namespaces.W + "startOverride");
        var overrideStart = lvlOverride?.Element(Namespaces.W + "lvl")?.Element(Namespaces.W + "start");
        startOverride?.SetAttributeValue(Namespaces.W + "val", start);
        overrideStart?.SetAttributeValue(Namespaces.W + "val", start);
        return startOverride != null || overrideStart != null;
    }

    /// <summary>
    /// Note naming the other list instances of <paramref name="abstractNumId"/> whose own start for
    /// <paramref name="level"/> outranks the definition's, so a changed definition start does not show there.
    /// </summary>
    public static string DescribeOtherStartOverrides(XDocument numbering, int abstractNumId, int level, int? exceptNumId)
    {
        var overriding = numbering.Root!.Elements(Namespaces.W + "num")
            .Where(num => GetNumAbstractNumId(num) == abstractNumId
                && num.Attribute(Namespaces.W + "numId")?.Value != exceptNumId?.ToString()
                && num.Elements(Namespaces.W + "lvlOverride").Any(o => o.Attribute(Namespaces.W + "ilvl")?.Value == level.ToString()
                    && (o.Element(Namespaces.W + "startOverride") != null || o.Element(Namespaces.W + "lvl")?.Element(Namespaces.W + "start") != null)))
            .Select(num => num.Attribute(Namespaces.W + "numId")?.Value)
            .ToList();
        return overriding.Count == 0
            ? ""
            : $"\nNote: list instance(s) numId {string.Join(", ", overriding)} override the start of level {level} " +
              "(startOverride), so those lists keep their own start; use edit_list_level on one of their items to change it.";
    }

    /// <summary>
    /// startOverride elements for every level of <paramref name="abstractNum"/>, using each level's own
    /// start value. A w:num carrying these restarts the definition's shared counters on first use,
    /// which is how Word separates list instances that share one abstractNum.
    /// </summary>
    public static List<XElement> CreateRestartOverrides(XElement? abstractNum)
    {
        var overrides = new List<XElement>();
        for (var level = 0; level < 9; level++)
        {
            var lvl = abstractNum?.Elements(Namespaces.W + "lvl")
                .FirstOrDefault(l => l.Attribute(Namespaces.W + "ilvl")?.Value == level.ToString());
            if (lvl == null)
                continue;
            // CT_Lvl/start defaults to 0 when omitted.
            var start = int.TryParse(lvl.Element(Namespaces.W + "start")?.Attribute(Namespaces.W + "val")?.Value,
                out var value) ? value : 0;
            overrides.Add(CreateStartOverride(level, start));
        }
        if (overrides.Count == 0)
            overrides.Add(CreateStartOverride(0, 1));
        return overrides;
    }

    public static XElement? FindAbstractNum(XDocument numbering, int abstractNumId) =>
        numbering.Root?.Elements(Namespaces.W + "abstractNum")
            .FirstOrDefault(an => an.Attribute(Namespaces.W + "abstractNumId")?.Value == abstractNumId.ToString());

    public static XElement? FindNum(XDocument numbering, int numId) =>
        numbering.Root?.Elements(Namespaces.W + "num")
            .FirstOrDefault(n => n.Attribute(Namespaces.W + "numId")?.Value == numId.ToString());

    public static int? GetNumAbstractNumId(XElement num) =>
        int.TryParse(num.Element(Namespaces.W + "abstractNumId")?.Attribute(Namespaces.W + "val")?.Value, out var id)
            ? id
            : null;

    /// <summary>True when any w:num references the abstractNum.</summary>
    public static bool IsAbstractNumReferenced(XDocument numbering, int abstractNumId) =>
        numbering.Root?.Elements(Namespaces.W + "num").Any(n => GetNumAbstractNumId(n) == abstractNumId) == true;

    /// <summary>
    /// Returns the definition's main list instance: an existing w:num without level overrides, or a new
    /// plain one. Instances carrying startOverride are never reused, because joining them would inherit
    /// their restart. Used to link styles and single paragraphs to a definition's shared sequence.
    /// </summary>
    public static int GetOrCreateNumIdForAbstractNum(CommandContext context, int abstractNumId, IdRegistry idRegistry, Microsoft.Extensions.Logging.ILogger logger)
    {
        var numbering = EnsureNumberingPart(context, idRegistry, logger);

        if (FindAbstractNum(numbering, abstractNumId) == null)
            throw new InvalidCommandException($"abstractNumId {abstractNumId} not found");

        var existingNum = numbering.Root!.Elements(Namespaces.W + "num")
            .FirstOrDefault(n => GetNumAbstractNumId(n) == abstractNumId
                && !n.Elements(Namespaces.W + "lvlOverride").Any()
                && int.TryParse(n.Attribute(Namespaces.W + "numId")?.Value, out _));

        if (existingNum != null)
        {
            return int.Parse(existingNum.Attribute(Namespaces.W + "numId")!.Value);
        }

        var newNumId = idRegistry.GenerateNumId();
        InsertNum(numbering, CreateNumElement(newNumId, abstractNumId));
        context.Structure.DirtyParts.Add("numbering");

        return newNumId;
    }

    /// <summary>
    /// Plans (and, when <paramref name="apply"/> is true, creates) the list instances that keep each source
    /// list separate after it is moved onto <paramref name="targetAbstractNumId"/>. Instances already on the
    /// target map to themselves. A source instance with level overrides gets its own new instance carrying
    /// copies of those overrides. Source instances without overrides that share a definition formed one
    /// continuous Word sequence, so they share one new instance that restarts every level on first use.
    /// Returns source numId → target numId; in a dry run new instances are reported as 0.
    /// </summary>
    public static Dictionary<int, int> MapNumsOntoAbstractNum(CommandContext context, XDocument numbering,
        int targetAbstractNumId, IEnumerable<int> sourceNumIds, bool apply)
    {
        var targetAbstractNum = FindAbstractNum(numbering, targetAbstractNumId)
            ?? throw new InvalidCommandException($"abstractNumId {targetAbstractNumId} not found");
        var map = new Dictionary<int, int>();
        var groupInstances = new Dictionary<int, int>();

        foreach (var sourceNumId in sourceNumIds.Distinct().OrderBy(id => id))
        {
            var sourceNum = FindNum(numbering, sourceNumId);
            var sourceAbstractId = sourceNum == null ? null : GetNumAbstractNumId(sourceNum);
            if (sourceAbstractId == targetAbstractNumId)
            {
                map[sourceNumId] = sourceNumId;
                continue;
            }

            var overrides = sourceNum?.Elements(Namespaces.W + "lvlOverride").ToList() ?? new List<XElement>();
            if (overrides.Count == 0 && sourceAbstractId.HasValue
                && groupInstances.TryGetValue(sourceAbstractId.Value, out var shared))
            {
                map[sourceNumId] = shared;
                continue;
            }

            var newNumId = 0;
            if (apply)
            {
                newNumId = context.IdRegistry.GenerateNumId();
                var newOverrides = overrides.Count > 0
                    ? overrides.Select(o => new XElement(o))
                    : CreateRestartOverrides(targetAbstractNum);
                InsertNum(numbering, CreateNumElement(newNumId, targetAbstractNumId, newOverrides));
                context.Structure.DirtyParts.Add("numbering");
            }

            if (overrides.Count == 0 && sourceAbstractId.HasValue)
                groupInstances[sourceAbstractId.Value] = newNumId;
            map[sourceNumId] = newNumId;
        }

        return map;
    }

    /// <summary>
    /// The counters of every paragraph numbered by a list instance of <paramref name="abstractNumId"/>, taken
    /// before a command moves other lists onto that definition (see <see cref="RestoreSequences"/>).
    /// </summary>
    public static Dictionary<string, CalculatedListNumber> SnapshotSequences(DocumentStructure structure, int abstractNumId)
    {
        var numIds = structure.Numbering?.Root?.Elements(Namespaces.W + "num")
            .Where(num => GetNumAbstractNumId(num) == abstractNumId)
            .Select(num => int.TryParse(num.Attribute(Namespaces.W + "numId")?.Value, out var id) ? id : -1)
            .ToHashSet() ?? new HashSet<int>();
        return new ListNumberCalculator(structure).GetAllListNumbers()
            .Where(entry => numIds.Contains(entry.Value.NumId))
            .ToDictionary(entry => entry.Key, entry => entry.Value);
    }

    /// <summary>
    /// Word keeps one set of counters per abstractNum, so lists moved onto a definition share its counters
    /// with the lists that were already there: one of those that follows a moved list would continue the
    /// numbers of the moved list. For each paragraph in <paramref name="before"/> whose counters changed,
    /// this restores them. When the paragraph is the first use of its list instance, the start of that
    /// instance is overridden; otherwise the paragraph gets a new instance that restarts at its old
    /// counters, and the rest of its list continues from there (as with Restart Numbering in Word).
    /// Returns how many sequences were restored.
    /// </summary>
    public static int RestoreSequences(CommandContext context, XDocument numbering,
        IReadOnlyDictionary<string, CalculatedListNumber> before)
    {
        var restored = new HashSet<string>(StringComparer.Ordinal);
        // Each pass repairs the first changed paragraph in document order, so there are at most as many
        // passes as paragraphs.
        while (restored.Count < before.Count)
        {
            var after = new ListNumberCalculator(context.Structure).GetAllListNumbers();
            if (FindFirstChangedSequence(context.Structure, before, after) is not { } changed
                || !restored.Add(changed.ParaId))
                break;

            var was = before[changed.ParaId];
            var starts = Enumerable.Range(0, was.Level + 1)
                .Where(level => level < was.Counters.Count && was.Counters[level].HasValue)
                .ToDictionary(level => level, level => was.Counters[level]!.Value);
            var num = FindNum(numbering, changed.NumId);
            if (num == null || GetNumAbstractNumId(num) is not { } abstractNumId)
                break;

            if (changed.FirstUseOfInstance)
            {
                SetStartOverrides(num, starts);
            }
            else
            {
                var newNumId = context.IdRegistry.GenerateNumId();
                var newNum = CreateNumElement(newNumId, abstractNumId,
                    num.Elements(Namespaces.W + "lvlOverride").Select(o => new XElement(o)));
                SetStartOverrides(newNum, starts);
                InsertNum(numbering, newNum);

                context.Unprotect(changed.Paragraph);
                var pPr = changed.Paragraph.Element(Namespaces.W + "pPr");
                if (pPr == null)
                    changed.Paragraph.AddFirst(pPr = new XElement(Namespaces.W + "pPr"));
                var numPr = OoxmlOrder.GetOrAdd(pPr, "numPr", OoxmlOrder.ParagraphProperties);
                var numIdElement = numPr.Element(Namespaces.W + "numId");
                if (numIdElement == null)
                    numPr.Add(numIdElement = new XElement(Namespaces.W + "numId"));
                numIdElement.SetAttributeValue(Namespaces.W + "val", newNumId);
                context.Structure.DirtyParts.Add(changed.Part);
            }
            context.Structure.DirtyParts.Add("numbering");
        }
        return restored.Count;
    }

    private readonly record struct ChangedSequence(string Part, XElement Paragraph, string ParaId, int NumId, bool FirstUseOfInstance);

    private static ChangedSequence? FindFirstChangedSequence(DocumentStructure structure,
        IReadOnlyDictionary<string, CalculatedListNumber> before,
        IReadOnlyDictionary<string, CalculatedListNumber> after)
    {
        static IEnumerable<XElement> Paragraphs(XDocument content) =>
            content.Root?.Descendants(Namespaces.W + "p")
                .Where(paragraph => !paragraph.Ancestors(Namespaces.Mc + "Fallback").Any())
            ?? Enumerable.Empty<XElement>();

        static string? Id(XElement paragraph) => paragraph.Attribute(Namespaces.W14 + "paraId")?.Value;

        foreach (var (part, content) in structure.ContentParts())
        {
            var used = new HashSet<int>();
            foreach (var paragraph in Paragraphs(content))
            {
                if (Id(paragraph) is not { } id || !after.TryGetValue(id, out var now))
                    continue;
                var firstUseInStory = used.Add(now.NumId);
                if (!before.TryGetValue(id, out var was) || was.Level != now.Level
                    || Enumerable.Range(0, was.Level + 1).All(level => was.Counters[level] == now.Counters[level]))
                    continue;

                // The instance itself can only be given a new start when nothing else restarts with it:
                // no earlier item in this story and no item in another story (each story counts on its own).
                var usedInOtherStory = structure.ContentParts()
                    .Where(other => other.Part != part)
                    .SelectMany(other => Paragraphs(other.Content))
                    .Any(other => Id(other) is { } otherId && after.TryGetValue(otherId, out var otherNumber)
                        && otherNumber.NumId == now.NumId);
                return new ChangedSequence(part, paragraph, id, now.NumId, firstUseInStory && !usedInOtherStory);
            }
        }
        return null;
    }

    /// <summary>
    /// Makes <paramref name="num"/> start the given levels at the given values on first use, keeping any
    /// level formatting its lvlOverrides carry.
    /// </summary>
    private static void SetStartOverrides(XElement num, IReadOnlyDictionary<int, int> starts)
    {
        foreach (var (level, start) in starts.OrderBy(entry => entry.Key))
        {
            var lvlOverride = num.Elements(Namespaces.W + "lvlOverride")
                .FirstOrDefault(o => o.Attribute(Namespaces.W + "ilvl")?.Value == level.ToString());
            if (lvlOverride == null)
            {
                var following = num.Elements(Namespaces.W + "lvlOverride").FirstOrDefault(o =>
                    int.TryParse(o.Attribute(Namespaces.W + "ilvl")?.Value, out var other) && other > level);
                if (following != null) following.AddBeforeSelf(CreateStartOverride(level, start));
                else num.Add(CreateStartOverride(level, start));
                continue;
            }

            if (lvlOverride.Element(Namespaces.W + "startOverride") == null)
                lvlOverride.AddFirst(new XElement(Namespaces.W + "startOverride"));
            // Sets the startOverride and, when the override redefines the level, the w:start Word counts from.
            SetStartOverride(num, level, start);
        }
    }

    /// <summary>Every w:numPr/w:numId in content parts (including tracked previous properties) and styles.</summary>
    public static IEnumerable<(string Part, XElement NumIdElement)> EnumerateNumIdReferences(DocumentStructure structure)
    {
        foreach (var (part, content) in structure.ContentParts())
        {
            foreach (var numId in content.Descendants(Namespaces.W + "numId")
                         .Where(e => e.Parent?.Name == Namespaces.W + "numPr"))
                yield return (part, numId);
        }

        if (structure.Styles != null)
        {
            foreach (var numId in structure.Styles.Descendants(Namespaces.W + "numId")
                         .Where(e => e.Parent?.Name == Namespaces.W + "numPr"))
                yield return ("styles", numId);
        }
    }

    /// <summary>
    /// Rewrites numId references (paragraphs in every part, tracked previous properties, and styles)
    /// according to <paramref name="map"/>, marking each modified part dirty. Returns counts per part.
    /// </summary>
    public static Dictionary<string, int> RewriteNumIdReferences(DocumentStructure structure, IReadOnlyDictionary<int, int> map)
    {
        var counts = new Dictionary<string, int>();
        foreach (var (part, numIdElement) in EnumerateNumIdReferences(structure).ToList())
        {
            if (!int.TryParse(numIdElement.Attribute(Namespaces.W + "val")?.Value, out var numId)
                || !map.TryGetValue(numId, out var newNumId) || newNumId == numId)
                continue;

            numIdElement.SetAttributeValue(Namespaces.W + "val", newNumId);
            counts[part] = counts.GetValueOrDefault(part) + 1;
            structure.DirtyParts.Add(part);
        }
        return counts;
    }

    #endregion

    #region AbstractNum Detection

    public static bool IsBulletAbstractNum(XElement abstractNum)
    {
        var lvl0 = abstractNum.Elements(Namespaces.W + "lvl")
            .FirstOrDefault(l => l.Attribute(Namespaces.W + "ilvl")?.Value == "0");
        var numFmt = lvl0?.Element(Namespaces.W + "numFmt")?.Attribute(Namespaces.W + "val")?.Value;
        return numFmt == "bullet";
    }

    public static bool IsNumberedAbstractNum(XElement abstractNum)
    {
        var lvl0 = abstractNum.Elements(Namespaces.W + "lvl")
            .FirstOrDefault(l => l.Attribute(Namespaces.W + "ilvl")?.Value == "0");
        var numFmt = lvl0?.Element(Namespaces.W + "numFmt")?.Attribute(Namespaces.W + "val")?.Value;
        return numFmt == "decimal";
    }

    public static bool IsReusableDefaultNumberedAbstractNum(XElement abstractNum)
    {
        for (var level = 0; level < 9; level++)
        {
            var lvl = abstractNum.Elements(Namespaces.W + "lvl")
                .FirstOrDefault(element => element.Attribute(Namespaces.W + "ilvl")?.Value == level.ToString());
            if (lvl == null)
                return false;

            var (alignment, hanging) = DefaultNumberedLevelGeometry(DefaultNumberFormats[level]);
            if (lvl.Element(Namespaces.W + "start")?.Attribute(Namespaces.W + "val")?.Value != "1"
                || lvl.Element(Namespaces.W + "numFmt")?.Attribute(Namespaces.W + "val")?.Value != DefaultNumberFormats[level]
                || lvl.Element(Namespaces.W + "lvlText")?.Attribute(Namespaces.W + "val")?.Value != $"%{level + 1}{DefaultNumberSuffixes[level]}"
                || lvl.Element(Namespaces.W + "lvlJc")?.Attribute(Namespaces.W + "val")?.Value != alignment)
            {
                return false;
            }

            var indent = lvl.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "ind");
            if (indent?.Attribute(Namespaces.W + "left")?.Value != ((level + 1) * 720).ToString()
                || indent.Attribute(Namespaces.W + "hanging")?.Value != hanging.ToString())
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>True when every level matches the definition <see cref="CreateBulletAbstractNum"/> writes.</summary>
    public static bool IsReusableDefaultBulletAbstractNum(XElement abstractNum)
    {
        for (var level = 0; level < 9; level++)
        {
            var lvl = abstractNum.Elements(Namespaces.W + "lvl")
                .FirstOrDefault(element => element.Attribute(Namespaces.W + "ilvl")?.Value == level.ToString());
            var indent = lvl?.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "ind");
            if (lvl == null
                || lvl.Element(Namespaces.W + "numFmt")?.Attribute(Namespaces.W + "val")?.Value != "bullet"
                || lvl.Element(Namespaces.W + "lvlText")?.Attribute(Namespaces.W + "val")?.Value != DefaultBulletDefs[level].Char
                || lvl.Element(Namespaces.W + "pStyle") != null
                || indent?.Attribute(Namespaces.W + "left")?.Value != ((level + 1) * 720).ToString()
                || indent.Attribute(Namespaces.W + "hanging")?.Value != "360")
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A default bullet definition that no list instance uses yet.</summary>
    public static XElement? FindUnusedDefaultBulletAbstractNum(XDocument numbering) =>
        numbering.Root!.Elements(Namespaces.W + "abstractNum")
            .FirstOrDefault(abstractNum => IsReusableDefaultBulletAbstractNum(abstractNum)
                && int.TryParse(abstractNum.Attribute(Namespaces.W + "abstractNumId")?.Value, out var id)
                && !IsAbstractNumReferenced(numbering, id));

    /// <summary>
    /// Finds a default numbered definition that no list instance uses yet. Word continues numbering
    /// across every w:num that shares an abstractNum without a startOverride, so a new, independent
    /// list must not join a definition that another list already uses; it gets its own definition.
    /// </summary>
    public static XElement? FindUnusedDefaultNumberedAbstractNum(XDocument numbering) =>
        numbering.Root!.Elements(Namespaces.W + "abstractNum")
            .FirstOrDefault(abstractNum => IsReusableDefaultNumberedAbstractNum(abstractNum)
                && int.TryParse(abstractNum.Attribute(Namespaces.W + "abstractNumId")?.Value, out var id)
                && !IsAbstractNumReferenced(numbering, id));

    private static void ValidateLevelFormats(IEnumerable<LevelFormatSpec> levelFormats)
    {
        var seenLevels = new HashSet<int>();
        var seenStyles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var levelFormat in levelFormats)
        {
            ValidateIndentLevel(levelFormat.Level, "level_formats level");
            if (!seenLevels.Add(levelFormat.Level))
                throw new InvalidCommandException($"Duplicate level_formats entry for level {levelFormat.Level}");

            ValidateNumberFormat(levelFormat.Format, allowBullet: true, "level_formats format");
            if (!string.IsNullOrEmpty(levelFormat.Alignment) && !SupportedAlignments.Contains(levelFormat.Alignment))
            {
                throw new InvalidCommandException(
                    $"Invalid level_formats alignment '{levelFormat.Alignment}'. Valid values: left, center, right");
            }
            ValidateLevelSuffixAndFollow(levelFormat);
            if (!string.IsNullOrEmpty(levelFormat.Style) && !seenStyles.Add(levelFormat.Style))
            {
                throw new InvalidCommandException(
                    $"Paragraph style '{levelFormat.Style}' cannot be linked to more than one numbering level");
            }
        }
    }

    /// <summary>
    /// Sets a level's number format. A level that changes between bullet and number also gets the text and
    /// font that kind of level has in Word's own definitions, otherwise it would keep rendering the old kind:
    /// a bullet level turned numbered gets "%n." and loses its bullet font (Symbol renders digits as Greek
    /// letters); a numbered level turned bullet gets the level's default bullet glyph and font.
    /// </summary>
    public static void SetLevelNumberFormat(XElement lvl, string format)
    {
        var wasBullet = IsBulletLevel(lvl);
        SetLevelValue(lvl, "numFmt", format);
        var level = int.TryParse(lvl.Attribute(Namespaces.W + "ilvl")?.Value, out var ilvl) ? Math.Clamp(ilvl, 0, 8) : 0;
        if (wasBullet && format != "bullet")
        {
            SetLevelValue(lvl, "lvlText", $"%{level + 1}{DefaultNumberSuffixes[level]}");
            RemoveLevelFont(lvl);
        }
        else if (!wasBullet && format == "bullet")
        {
            SetLevelValue(lvl, "lvlText", DefaultBulletDefs[level].Char);
            SetLevelFont(lvl, DefaultBulletDefs[level].Font);
        }
    }

    /// <summary>
    /// Sets a level's bullet character. A numbered level becomes a bullet level, with the bullet font
    /// DocuPatch's bullet definitions give that glyph (or the level's default bullet font).
    /// </summary>
    public static void SetLevelBulletChar(XElement lvl, string bulletChar)
    {
        var wasBullet = IsBulletLevel(lvl);
        SetLevelValue(lvl, "numFmt", "bullet");
        SetLevelValue(lvl, "lvlText", bulletChar);
        if (!wasBullet)
        {
            var level = int.TryParse(lvl.Attribute(Namespaces.W + "ilvl")?.Value, out var ilvl) ? Math.Clamp(ilvl, 0, 8) : 0;
            var font = DefaultBulletDefs.FirstOrDefault(def => def.Char == bulletChar).Font
                ?? BulletFontFor(bulletChar, DefaultBulletDefs[level].Font);
            if (font != null) SetLevelFont(lvl, font);
            else RemoveLevelFont(lvl);
        }
        else
        {
            DropPictographFontForText(lvl, bulletChar);
        }
    }

    /// <summary>
    /// The font for a bullet level showing <paramref name="text"/>, given the font the level would
    /// otherwise use. Wingdings draws a pictograph for every ordinary character ("-" is a mailbox, "*" an
    /// envelope), so text that is not one of its private-use glyph codes (U+F000-U+F0FF) gets no font and
    /// shows in the paragraph font as written. Returns null for "no font".
    /// </summary>
    private static string? BulletFontFor(string text, string levelFont) =>
        IsPictographFont(levelFont) && !text.Any(IsSymbolFontCode) ? null : levelFont;

    private static bool IsPictographFont(string? font) =>
        font != null && (font.StartsWith("Wingdings", StringComparison.OrdinalIgnoreCase)
                         || font.Equals("Webdings", StringComparison.OrdinalIgnoreCase));

    private static bool IsSymbolFontCode(char c) => c is >= '\uF000' and <= '\uF0FF';

    /// <summary>Removes a bullet level's pictograph font when its new text is ordinary characters.</summary>
    private static void DropPictographFontForText(XElement lvl, string text)
    {
        if (IsBulletLevel(lvl) && IsPictographFont(LevelTextDisplay.LevelFont(lvl)) && !text.Any(IsSymbolFontCode))
            RemoveLevelFont(lvl);
    }

    /// <summary>
    /// Gives level <paramref name="level"/> of a new bullet list the glyph (and font) of its level 0, for a list
    /// whose items start on that level. Word's Bullets button applies its bullet to the level the item is on
    /// (measured in Word 16: Bullets on a level-1 item under a numbered item gives a new list whose level 1 is
    /// the Symbol "•"), so the first items show "•" (or the requested bullet_char) rather than the deeper
    /// levels' "o" or "▪". Only the starting level changes; deeper items keep the usual glyph sequence.
    /// </summary>
    public static void UseLevelZeroBulletOnStartingLevel(XDocument? numbering, int numId, int level)
    {
        if (level == 0 || numbering == null
            || FindNum(numbering, numId) is not { } num || GetNumAbstractNumId(num) is not int abstractNumId
            || FindAbstractNum(numbering, abstractNumId) is not { } abstractNum
            || FindLevelElement(abstractNum, 0) is not { } first || !IsBulletLevel(first)
            || FindLevelElement(abstractNum, level) is not { } target || !IsBulletLevel(target))
            return;

        SetLevelValue(target, "lvlText", first.Element(Namespaces.W + "lvlText")?.Attribute(Namespaces.W + "val")?.Value ?? "");
        target.Element(Namespaces.W + "rPr")?.Element(Namespaces.W + "rFonts")?.Remove();
        if (first.Element(Namespaces.W + "rPr")?.Element(Namespaces.W + "rFonts") is { } fonts)
            OoxmlOrder.GetOrAdd(target, "rPr", OoxmlOrder.NumberingLevel).AddFirst(new XElement(fonts));
    }

    private static bool IsBulletLevel(XElement lvl) =>
        lvl.Element(Namespaces.W + "numFmt")?.Attribute(Namespaces.W + "val")?.Value == "bullet";

    private static void SetLevelFont(XElement lvl, string font)
    {
        var rPr = OoxmlOrder.GetOrAdd(lvl, "rPr", OoxmlOrder.NumberingLevel);
        var rFonts = OoxmlOrder.GetOrAdd(rPr, "rFonts", OoxmlOrder.RunProperties);
        rFonts.SetAttributeValue(Namespaces.W + "ascii", font);
        rFonts.SetAttributeValue(Namespaces.W + "hAnsi", font);
        rFonts.SetAttributeValue(Namespaces.W + "hint", "default");
    }

    private static void RemoveLevelFont(XElement lvl)
    {
        var rPr = lvl.Element(Namespaces.W + "rPr");
        if (rPr == null)
            return;
        rPr.Element(Namespaces.W + "rFonts")?.Remove();
        if (!rPr.HasElements && !rPr.HasAttributes)
            rPr.Remove();
    }

    /// <summary>Sets a level's w:start, creating it in schema order when the level has none.</summary>
    public static void SetLevelStart(XElement lvl, int start) => SetLevelValue(lvl, "start", start.ToString());

    public static List<string> ApplyLevelFormatChanges(XElement lvl, LevelFormatSpec format)
    {
        var changes = new List<string>();

        if (format.Start.HasValue)
        {
            SetLevelValue(lvl, "start", format.Start.Value.ToString());
            changes.Add($"level {format.Level} start={format.Start.Value}");
        }

        if (!string.IsNullOrEmpty(format.Format))
        {
            SetLevelNumberFormat(lvl, format.Format);
            changes.Add($"level {format.Level} format={format.Format}");
        }

        if (format.Text != null)
        {
            SetLevelValue(lvl, "lvlText", format.Text);
            if (string.IsNullOrEmpty(format.Font))
                DropPictographFontForText(lvl, format.Text);
            changes.Add($"level {format.Level} text={LevelTextDisplay.Describe(format.Text, string.IsNullOrEmpty(format.Font) ? LevelTextDisplay.LevelFont(lvl) : format.Font)}");
        }
        else if (format.Suffix != null)
        {
            var lvlText = lvl.Element(Namespaces.W + "lvlText");
            var current = lvlText?.Attribute(Namespaces.W + "val")?.Value ?? $"%{format.Level + 1}";
            var suffix = format.Suffix.Equals("none", StringComparison.OrdinalIgnoreCase)
                ? ""
                : format.Suffix;
            SetLevelValue(lvl, "lvlText", ReplaceLevelTextSuffix(current, suffix, format.Level));
            changes.Add($"level {format.Level} suffix={format.Suffix}");
        }

        if (!string.IsNullOrEmpty(format.Alignment))
        {
            SetLevelValue(lvl, "lvlJc", format.Alignment.ToLowerInvariant());
            changes.Add($"level {format.Level} alignment={format.Alignment}");
        }

        if (format.Indent != null || format.Hanging != null)
        {
            var ind = GetOrAddLevelIndent(lvl);
            if (format.Indent != null)
            {
                SetLevelLeftIndent(ind, ParseSizeToTwips(format.Indent));
                changes.Add($"level {format.Level} indent={format.Indent}");
            }
            if (format.Hanging != null)
            {
                ind.Attribute(Namespaces.W + "firstLine")?.Remove();
                ind.SetAttributeValue(Namespaces.W + "hanging", ParseSizeToTwips(format.Hanging));
                changes.Add($"level {format.Level} hanging={format.Hanging}");
            }
        }

        if (format.Follow != null)
        {
            SetLevelFollow(lvl, format.Follow, GetLevelLeftIndent(lvl));
            changes.Add($"level {format.Level} follow={format.Follow}");
        }
        else if (format.Indent != null
            && string.Equals(
                lvl.Element(Namespaces.W + "suff")?.Attribute(Namespaces.W + "val")?.Value,
                "tab",
                StringComparison.OrdinalIgnoreCase))
        {
            SetNumberingTabStop(lvl, GetLevelLeftIndent(lvl));
        }

        if (!string.IsNullOrEmpty(format.Font))
        {
            var rPr = OoxmlOrder.GetOrAdd(lvl, "rPr", OoxmlOrder.NumberingLevel);
            var rFonts = OoxmlOrder.GetOrAdd(rPr, "rFonts", OoxmlOrder.RunProperties);
            rFonts.SetAttributeValue(Namespaces.W + "ascii", format.Font);
            rFonts.SetAttributeValue(Namespaces.W + "hAnsi", format.Font);
            changes.Add($"level {format.Level} font={format.Font}");
        }

        return changes;
    }

    private static void ValidateLevelSuffixAndFollow(LevelFormatSpec format)
    {
        if (!string.IsNullOrEmpty(format.Follow) && !SupportedLevelFollows.Contains(format.Follow))
        {
            throw new InvalidCommandException(
                $"Invalid level_formats follow '{format.Follow}'. Valid values: tab, space, nothing");
        }

        if (format.Text != null && format.Suffix != null)
        {
            throw new InvalidCommandException(
                "level_formats text and suffix cannot be combined; include punctuation in text, " +
                "and use follow to choose tab, space, or nothing after the number");
        }

        if (format.Suffix != null && SupportedLevelFollows.Contains(format.Suffix))
        {
            throw new InvalidCommandException(
                $"level_formats suffix controls punctuation; use follow '{format.Suffix}' " +
                "to control what Word places after the number");
        }
    }

    private static void SetLevelFollow(XElement lvl, string follow, int? tabPosition)
    {
        var suff = OoxmlOrder.GetOrAdd(lvl, "suff", OoxmlOrder.NumberingLevel);
        suff.SetAttributeValue(Namespaces.W + "val", follow.ToLowerInvariant());

        if (follow.Equals("tab", StringComparison.OrdinalIgnoreCase))
            SetNumberingTabStop(lvl, tabPosition);
        else
            RemoveNumberingTabStop(lvl);
    }

    private static int? GetLevelLeftIndent(XElement lvl)
    {
        var value = lvl.Element(Namespaces.W + "pPr")?
            .Element(Namespaces.W + "ind")?
            .Attribute(Namespaces.W + "left")?.Value;
        return int.TryParse(value, out var indent) ? indent : null;
    }

    private static void SetNumberingTabStop(XElement lvl, int? position)
    {
        if (!position.HasValue)
            return;

        var pPr = OoxmlOrder.GetOrAdd(lvl, "pPr", OoxmlOrder.NumberingLevel);
        var tabs = OoxmlOrder.GetOrAdd(pPr, "tabs", OoxmlOrder.ParagraphProperties);

        var tab = tabs.Elements(Namespaces.W + "tab")
            .FirstOrDefault(element => element.Attribute(Namespaces.W + "val")?.Value == "num");
        if (tab == null)
        {
            tab = new XElement(Namespaces.W + "tab", new XAttribute(Namespaces.W + "val", "num"));
            tabs.Add(tab);
        }
        tab.SetAttributeValue(Namespaces.W + "pos", position.Value);
    }

    private static void RemoveNumberingTabStop(XElement lvl)
    {
        var tabs = lvl.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "tabs");
        if (tabs == null)
            return;

        tabs.Elements(Namespaces.W + "tab")
            .Where(element => element.Attribute(Namespaces.W + "val")?.Value == "num")
            .Remove();
        if (!tabs.HasElements)
            tabs.Remove();
    }

    private static void SetLevelValue(XElement lvl, string localName, string value)
    {
        var element = OoxmlOrder.GetOrAdd(lvl, localName, OoxmlOrder.NumberingLevel);
        element.SetAttributeValue(Namespaces.W + "val", value);
    }

    /// <summary>A level's left indent (w:start, or its alias w:left), or null when the level sets none.</summary>
    public static int? ReadLevelLeftIndent(XElement lvl)
    {
        var ind = lvl.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "ind");
        var value = ind?.Attribute(Namespaces.W + "start")?.Value ?? ind?.Attribute(Namespaces.W + "left")?.Value;
        return int.TryParse(value, out var twips) ? twips : null;
    }

    /// <summary>
    /// Sets an indent's left value, keeping the start/left alias pair consistent. On a numbering level, a
    /// numbering tab stop (w:tab w:val="num") that marked the old text position moves with it, as do the
    /// tab stops of levels whose number is followed by a tab (an explicit or omitted w:suff), so the text
    /// after the number stays aligned.
    /// </summary>
    public static void SetLevelLeftIndent(XElement ind, int twips)
    {
        var oldLeft = int.TryParse(ind.Attribute(Namespaces.W + "start")?.Value ?? ind.Attribute(Namespaces.W + "left")?.Value,
            out var parsed) ? parsed : (int?)null;
        if (ind.Attribute(Namespaces.W + "start") != null)
            ind.SetAttributeValue(Namespaces.W + "start", twips);
        ind.SetAttributeValue(Namespaces.W + "left", twips);

        if (ind.Parent?.Parent is not { } lvl || lvl.Name != Namespaces.W + "lvl")
            return;
        var numTab = ind.Parent.Element(Namespaces.W + "tabs")?.Elements(Namespaces.W + "tab")
            .FirstOrDefault(tab => tab.Attribute(Namespaces.W + "val")?.Value == "num");
        if (numTab == null)
            return;
        // An omitted w:suff means tab (CT_Lvl default), and Word omits it for tab, so only an explicit
        // space or nothing leaves the number without a tab.
        var suff = lvl.Element(Namespaces.W + "suff")?.Attribute(Namespaces.W + "val")?.Value;
        var followsWithTab = suff == null || string.Equals(suff, "tab", StringComparison.OrdinalIgnoreCase);
        var tabAtOldLeft = oldLeft.HasValue && numTab.Attribute(Namespaces.W + "pos")?.Value == oldLeft.Value.ToString();
        if (followsWithTab || tabAtOldLeft)
            numTab.SetAttributeValue(Namespaces.W + "pos", twips);
    }

    /// <summary>
    /// Moves every level a command did not set by the same amount as the nearest shallower level it did set,
    /// the way Word's Increase/Decrease Indent shifts all levels of a list together, so nested items stay to
    /// the right of their parents. <paramref name="leftDeltas"/> maps each level the command set (or pins,
    /// with 0) to how far its left indent moved. Returns the levels that moved.
    /// </summary>
    public static List<int> ShiftUnsetLevels(XElement abstractNum, IReadOnlyDictionary<int, int> leftDeltas)
    {
        var shifted = new List<int>();
        foreach (var lvl in abstractNum.Elements(Namespaces.W + "lvl"))
        {
            if (!int.TryParse(lvl.Attribute(Namespaces.W + "ilvl")?.Value, out var level) || leftDeltas.ContainsKey(level))
                continue;

            var anchors = leftDeltas.Keys.Where(set => set < level).ToList();
            var delta = anchors.Count == 0 ? 0 : leftDeltas[anchors.Max()];
            if (delta == 0 || ReadLevelLeftIndent(lvl) is not { } left)
                continue;

            SetLevelLeftIndent(GetOrAddLevelIndent(lvl), left + delta);
            if (string.Equals(lvl.Element(Namespaces.W + "suff")?.Attribute(Namespaces.W + "val")?.Value, "tab",
                    StringComparison.OrdinalIgnoreCase))
                SetNumberingTabStop(lvl, left + delta);
            shifted.Add(level);
        }

        return shifted;
    }

    /// <summary>
    /// Left indents, before an edit, of the levels whose left indent <paramref name="command"/> sets: its
    /// list_indent on <paramref name="targetLevel"/> and each level_formats entry with an indent.
    /// </summary>
    public static Dictionary<int, int?> CaptureIndentedLevelLefts(XElement abstractNum, Command command, int targetLevel)
    {
        var levels = ParseLevelFormats(command.LevelFormats)
            .Where(format => format.Indent != null)
            .Select(format => format.Level)
            .ToList();
        if (command.ListIndent != null)
            levels.Add(targetLevel);
        return levels.Distinct().ToDictionary(level => level,
            level => FindLevelElement(abstractNum, level) is { } lvl ? ReadLevelLeftIndent(lvl) : null);
    }

    /// <summary>
    /// After an edit set the left indents of the levels in <paramref name="leftsBefore"/>, moves the
    /// levels it did not set along with them (see <see cref="ShiftUnsetLevels"/>).
    /// </summary>
    public static List<int> KeepLevelHierarchy(XElement abstractNum, IReadOnlyDictionary<int, int?> leftsBefore)
    {
        if (leftsBefore.Count == 0)
            return new List<int>();
        var deltas = leftsBefore.ToDictionary(pair => pair.Key, pair =>
            pair.Value is { } before && FindLevelElement(abstractNum, pair.Key) is { } lvl
                && ReadLevelLeftIndent(lvl) is { } after
                ? after - before
                : 0);
        return ShiftUnsetLevels(abstractNum, deltas);
    }

    private static XElement? FindLevelElement(XElement abstractNum, int level) =>
        abstractNum.Elements(Namespaces.W + "lvl")
            .FirstOrDefault(l => l.Attribute(Namespaces.W + "ilvl")?.Value == level.ToString());

    /// <summary>Result-detail suffix naming the levels <see cref="ShiftUnsetLevels"/> moved.</summary>
    public static string DescribeShiftedLevels(IReadOnlyCollection<int> levels) =>
        levels.Count == 0
            ? ""
            : $" (deeper level{(levels.Count == 1 ? "" : "s")} {string.Join(", ", levels.OrderBy(l => l))} moved by the same amount to keep the hierarchy)";

    /// <summary>Returns the level's w:pPr/w:ind, creating both in schema order when missing.</summary>
    public static XElement GetOrAddLevelIndent(XElement lvl)
    {
        var pPr = OoxmlOrder.GetOrAdd(lvl, "pPr", OoxmlOrder.NumberingLevel);
        return OoxmlOrder.GetOrAdd(pPr, "ind", OoxmlOrder.ParagraphProperties);
    }

    /// <summary>
    /// Replaces the punctuation after the last number placeholder of a level text ("%1." → "%1)").
    /// Only the text that follows the last placeholder is replaced ("Article %1:" → "Article %1."). When the
    /// number is wrapped in brackets such as "(%1)", the closing bracket is not a plain suffix, so the change
    /// is rejected instead of producing an unbalanced "(%1.".
    /// </summary>
    public static string ReplaceLevelTextSuffix(string levelText, string suffix, int level)
    {
        var placeholders = System.Text.RegularExpressions.Regex.Matches(levelText, "%[1-9]");
        if (placeholders.Count == 0)
        {
            throw new InvalidCommandException(
                $"level_formats suffix cannot be applied to level {level}: its text '{levelText}' has no number placeholder",
                "Set the full pattern with level_formats text instead.");
        }

        var last = placeholders[^1];
        var prefix = levelText[..placeholders[0].Index];
        var trailing = levelText[(last.Index + last.Length)..];
        if (trailing.Length > 0 && prefix.IndexOfAny(['(', '[', '{', '<']) >= 0)
        {
            throw new InvalidCommandException(
                $"level_formats suffix cannot be applied to level {level}: its text '{levelText}' wraps the number " +
                "in brackets, so the trailing characters are not a plain suffix",
                "Set the full pattern with level_formats text instead (for example \"(%1).\").");
        }

        return levelText[..(last.Index + last.Length)] + suffix;
    }

    /// <summary>Sets w:numPr on a paragraph's w:pPr in schema order, replacing any existing numPr in place.</summary>
    public static XElement SetParagraphNumbering(XElement paragraph, int numId, int level)
    {
        var pPr = GetOrAddParagraphProperties(paragraph);
        return OoxmlOrder.Set(pPr, new XElement(Namespaces.W + "numPr",
            new XElement(Namespaces.W + "ilvl", new XAttribute(Namespaces.W + "val", level)),
            new XElement(Namespaces.W + "numId", new XAttribute(Namespaces.W + "val", numId))),
            OoxmlOrder.ParagraphProperties);
    }

    /// <summary>Returns the paragraph's w:pPr, creating it as the first child when missing.</summary>
    public static XElement GetOrAddParagraphProperties(XElement paragraph)
    {
        var pPr = paragraph.Element(Namespaces.W + "pPr");
        if (pPr != null)
            return pPr;
        pPr = new XElement(Namespaces.W + "pPr");
        paragraph.AddFirst(pPr);
        return pPr;
    }

    /// <summary>
    /// Paragraphs (in every content part) that use <paramref name="abstractNumId"/> at <paramref name="level"/>
    /// and carry a direct w:ind attribute that takes precedence over the numbering level's indent, so a level
    /// change will not move them. <paramref name="attributes"/> selects which ind attributes matter.
    /// </summary>
    public static List<string> FindDirectIndentOverrides(DocumentStructure structure, int abstractNumId, int level,
        params string[] attributes)
    {
        var overrides = new List<string>();
        var numbering = structure.Numbering;
        if (numbering?.Root == null)
            return overrides;

        // Built once per call: commands invoke this per level, and documents can have many indented paragraphs.
        var resolve = ListNumberCalculator.CreateParagraphNumberingResolver(structure.Styles);
        var numIdsOnAbstract = numbering.Root.Elements(Namespaces.W + "num")
            .Where(num => GetNumAbstractNumId(num) == abstractNumId)
            .Select(num => int.TryParse(num.Attribute(Namespaces.W + "numId")?.Value, out var id) ? id : -1)
            .ToHashSet();

        foreach (var (_, content) in structure.ContentParts())
        {
            foreach (var paragraph in content.Descendants(Namespaces.W + "p"))
            {
                var ind = paragraph.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "ind");
                if (ind == null || !attributes.Any(a => ind.Attribute(Namespaces.W + a) != null))
                    continue;

                if (resolve(paragraph) is not { } resolved || resolved.Level != level ||
                    !numIdsOnAbstract.Contains(resolved.NumId))
                    continue;

                overrides.Add(paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? "(no id)");
            }
        }

        return overrides;
    }

    /// <summary>Formats the warning appended to indent-changing commands for paragraphs that will not move.</summary>
    public static string FormatDirectIndentWarning(IReadOnlyCollection<string> paragraphIds, string what)
    {
        if (paragraphIds.Count == 0)
            return "";
        var sample = string.Join(", ", paragraphIds.Take(10)) + (paragraphIds.Count > 10 ? ", ..." : "");
        return $"\nWarning: {paragraphIds.Count} paragraph(s) on {what} have a direct paragraph indent (w:ind) that " +
            $"overrides the list level, so they will not move: {sample}. " +
            "Clear it with clear_direct_formatting or set the paragraph indent directly.";
    }

    public static XElement? GetListLevel(XDocument numbering, int abstractNumId, int level)
    {
        var abstractNum = numbering.Root!.Elements(Namespaces.W + "abstractNum")
            .FirstOrDefault(an => an.Attribute(Namespaces.W + "abstractNumId")?.Value == abstractNumId.ToString());

        return abstractNum?.Elements(Namespaces.W + "lvl")
            .FirstOrDefault(l => l.Attribute(Namespaces.W + "ilvl")?.Value == level.ToString());
    }

    #endregion

    #region Paragraph Validation

    /// <summary>
    /// Validates that a paragraph is in a list and throws an informative error if not.
    /// </summary>
    public static void RequireListParagraph(XElement paragraph, string paraId, CommandContext context, string commandName)
    {
        var pPr = paragraph.Element(Namespaces.W + "pPr");
        var numPr = pPr?.Element(Namespaces.W + "numPr");

        if (numPr != null)
            return;

        var styleName = pPr?.Element(Namespaces.W + "pStyle")?.Attribute(Namespaces.W + "val")?.Value;
        if (!string.IsNullOrEmpty(styleName))
        {
            var styleNumInfo = GetStyleNumberingInfo(context, styleName);
            if (styleNumInfo.HasValue)
            {
                throw new InvalidCommandException(
                    $"Paragraph {paraId} uses heading/outline numbering (via style '{styleName}', numId={styleNumInfo.Value.numId}, level={styleNumInfo.Value.level}). " +
                    $"The {commandName} command only works with bullet/numbered lists. " +
                    $"To modify heading indentation, use edit_style or edit the numbering definition directly.");
            }
        }

        throw new InvalidCommandException(
            $"Paragraph {paraId} is not in a list. " +
            $"Use set_list to add list formatting, or bullet/numbered to create new list items.");
    }

    /// <summary>
    /// The list a paragraph style supplies (its numId and level), when that level is of the requested kind
    /// (bullet or numbered). New items in such a style join it, as applying the style does in Word, instead
    /// of getting a private list whose direct numPr would override the style's own indent.
    /// </summary>
    public static (int NumId, int Level)? GetStyleListOfKind(CommandContext context, string? styleId, bool numbered)
    {
        if (string.IsNullOrEmpty(styleId) || context.Structure.Numbering is not { } numbering)
            return null;
        if (GetStyleNumberingInfo(context, styleId) is not { } info)
            return null;
        return IsBulletListLevel(numbering, info.numId, info.level) is bool bullet && bullet != numbered
            ? (info.numId, info.level)
            : null;
    }

    /// <summary>Whether level <paramref name="level"/> of list <paramref name="numId"/> is a bullet; null when
    /// the list or level is not defined.</summary>
    public static bool? IsBulletListLevel(XDocument? numbering, int numId, int level)
    {
        if (numbering == null)
            return null;
        var abstractNum = FindNum(numbering, numId) is { } num && GetNumAbstractNumId(num) is int abstractId
            ? FindAbstractNum(numbering, abstractId)
            : null;
        return abstractNum != null && FindLevelElement(abstractNum, level) is { } lvl ? IsBulletLevel(lvl) : null;
    }

    public static (int numId, int level)? GetStyleNumberingInfo(CommandContext context, string styleName)
    {
        return GetStyleNumberingInfo(context.Structure.Styles, styleName);
    }

    public static (int numId, int level)? GetStyleNumberingInfo(XDocument? styles, string styleName)
    {
        if (styles?.Root == null)
            return null;

        var styleMap = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var style in styles.Root.Elements(Namespaces.W + "style"))
        {
            var styleId = style.Attribute(Namespaces.W + "styleId")?.Value;
            if (!string.IsNullOrEmpty(styleId))
                styleMap[styleId] = style;
        }

        int? numId = null;
        int? level = null;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var currentStyleName = styleName;

        while (!string.IsNullOrEmpty(currentStyleName) && visited.Add(currentStyleName))
        {
            if (!styleMap.TryGetValue(currentStyleName, out var style))
                break;

            var numPr = style.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "numPr");
            if (numPr != null)
            {
                if (!numId.HasValue)
                {
                    var numIdText = numPr.Element(Namespaces.W + "numId")?
                        .Attribute(Namespaces.W + "val")?.Value;
                    if (int.TryParse(numIdText, out var parsedNumId))
                    {
                        if (parsedNumId == 0)
                            return null;
                        numId = parsedNumId;
                    }
                }

                if (!level.HasValue)
                {
                    var levelText = numPr.Element(Namespaces.W + "ilvl")?
                        .Attribute(Namespaces.W + "val")?.Value;
                    if (int.TryParse(levelText, out var parsedLevel))
                        level = parsedLevel;
                }
            }

            if (numId.HasValue && level.HasValue)
                break;

            currentStyleName = style.Element(Namespaces.W + "basedOn")?
                .Attribute(Namespaces.W + "val")?.Value;
        }

        if (numId.HasValue)
            return (numId.Value, level ?? 0);

        return null;
    }

    #endregion

    #region Run Building

    public static XElement BuildRun(Run run, Command? command = null)
    {
        var r = new XElement(Namespaces.W + "r");

        var rPr = new XElement(Namespaces.W + "rPr");
        bool hasProps = false;

        bool isBold = run.Bold || (command?.Bold == true);
        bool isItalic = run.Italic || (command?.Italic == true);
        bool isStrike = run.Strike || (command?.Strike == true);
        string? underlineStyle = !string.IsNullOrEmpty(command?.Underline) ? command.Underline : run.UnderlineStyle;
        bool isUnderline = (run.Underline || !string.IsNullOrEmpty(command?.Underline))
                          && !string.Equals(underlineStyle, "none", StringComparison.OrdinalIgnoreCase);
        string? color = !string.IsNullOrEmpty(command?.Color) ? command.Color : run.Color;
        string? highlight = !string.IsNullOrEmpty(command?.Highlight) ? command.Highlight : run.Highlight;
        string? font = !string.IsNullOrEmpty(command?.Font) ? command.Font : run.Font;
        int? size = command?.FontSize.HasValue == true ? (int)(command.FontSize!.Value * 2) : run.Size;
        bool isSuperscript = run.Superscript || (command?.Superscript == true);
        bool isSubscript = run.Subscript || (command?.Subscript == true);

        if (isBold) { rPr.Add(new XElement(Namespaces.W + "b")); hasProps = true; }
        if (isItalic) { rPr.Add(new XElement(Namespaces.W + "i")); hasProps = true; }
        if (isStrike) { rPr.Add(new XElement(Namespaces.W + "strike")); hasProps = true; }
        if (isUnderline)
        {
            rPr.Add(new XElement(Namespaces.W + "u",
                new XAttribute(Namespaces.W + "val", underlineStyle ?? "single")));
            hasProps = true;
        }
        if (!string.IsNullOrEmpty(color))
        {
            var colorElement = new XElement(Namespaces.W + "color", new XAttribute(Namespaces.W + "val", color.TrimStart('#')));
            ThemeColors.ApplyToColorElement(colorElement, !string.IsNullOrEmpty(command?.Color) ? command : null);
            rPr.Add(colorElement);
            hasProps = true;
        }
        if (!string.IsNullOrEmpty(highlight))
        {
            rPr.Add(new XElement(Namespaces.W + "highlight",
                new XAttribute(Namespaces.W + "val", highlight)));
            hasProps = true;
        }
        if (!string.IsNullOrEmpty(font))
        {
            var rFonts = new XElement(Namespaces.W + "rFonts");
            if (!ThemeFonts.TryApplyThemeFont(rFonts, font))
            {
                rFonts.SetAttributeValue(Namespaces.W + "ascii", font);
                rFonts.SetAttributeValue(Namespaces.W + "hAnsi", font);
            }
            rPr.Add(rFonts);
            hasProps = true;
        }
        if (size.HasValue)
        {
            rPr.Add(new XElement(Namespaces.W + "sz",
                new XAttribute(Namespaces.W + "val", size.Value.ToString())));
            rPr.Add(new XElement(Namespaces.W + "szCs",
                new XAttribute(Namespaces.W + "val", size.Value.ToString())));
            hasProps = true;
        }
        if (isSuperscript)
        {
            rPr.Add(new XElement(Namespaces.W + "vertAlign",
                new XAttribute(Namespaces.W + "val", "superscript")));
            hasProps = true;
        }
        else if (isSubscript)
        {
            rPr.Add(new XElement(Namespaces.W + "vertAlign",
                new XAttribute(Namespaces.W + "val", "subscript")));
            hasProps = true;
        }

        if (hasProps)
            r.Add(rPr);

        r.Add(new XElement(Namespaces.W + "t",
            new XAttribute(XNamespace.Xml + "space", "preserve"),
            run.Text));

        return r;
    }

    public static void AddRunsToElement(XElement element, Run run, Command? command = null)
    {
        if (RunBuilder.ContainsFieldMarkers(run.Text))
        {
            foreach (var expandedRun in RunBuilder.BuildWithFieldExpansion(run))
            {
                element.Add(expandedRun);
            }
        }
        else
        {
            element.Add(BuildRun(run, command));
        }
    }

    #endregion

    #region Template Management

    public static void RemoveTemplatePlaceholder(CommandContext context, Microsoft.Extensions.Logging.ILogger logger)
    {
        var placeholderId = context.Structure.TemplatePlaceholderId;
        if (context.RemoveTemplatePlaceholder())
            logger.LogDebug("Removed template placeholder {Id}", placeholderId);
    }

    #endregion

    #region Style Indent

    /// <summary>The paragraph style with ID, or else display name, <paramref name="styleName"/>.</summary>
    private static XElement? FindParagraphStyle(XDocument? styles, string? styleName)
    {
        if (string.IsNullOrEmpty(styleName) || styles?.Root == null)
            return null;

        var paragraphStyles = styles.Root.Elements(Namespaces.W + "style")
            .Where(s => s.Attribute(Namespaces.W + "type")?.Value == "paragraph")
            .ToList();

        return paragraphStyles.FirstOrDefault(s => string.Equals(
                s.Attribute(Namespaces.W + "styleId")?.Value, styleName, StringComparison.OrdinalIgnoreCase))
            ?? paragraphStyles.FirstOrDefault(s => string.Equals(
                s.Element(Namespaces.W + "name")?.Attribute(Namespaces.W + "val")?.Value, styleName,
                StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True when <paramref name="styleName"/> is the List Paragraph style (by ID or display name).</summary>
    public static bool IsListParagraphStyle(XDocument? styles, string? styleName)
    {
        if (string.IsNullOrEmpty(styleName))
            return false;
        if (string.Equals(styleName, ListParagraphStyleId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(styleName, "List Paragraph", StringComparison.OrdinalIgnoreCase))
            return true;
        var style = FindParagraphStyle(styles, styleName);
        return string.Equals(style?.Element(Namespaces.W + "name")?.Attribute(Namespaces.W + "val")?.Value,
            "List Paragraph", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when Word would put List Paragraph on a paragraph it bullets or numbers: Word swaps it in for
    /// the default (Normal) paragraph style and keeps every other style.
    /// </summary>
    public static bool TakesListParagraphStyle(CommandContext context, string? currentStyleId) =>
        string.IsNullOrEmpty(currentStyleId)
        || string.Equals(currentStyleId, StyleDefaults.GetDefaultParagraphStyleId(context.Structure.Styles),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Style ID of List Paragraph, adding Word's definition (0.5in left indent, contextual spacing) when the
    /// document lacks it. Null when the document has no styles part.
    /// </summary>
    public static string? EnsureListParagraphStyle(CommandContext context)
    {
        var styles = context.Structure.Styles;
        if (styles?.Root == null)
            return null;

        var existing = styles.Root.Elements(Namespaces.W + "style")
            .FirstOrDefault(s => s.Attribute(Namespaces.W + "type")?.Value == "paragraph"
                && IsListParagraphStyle(styles, s.Attribute(Namespaces.W + "styleId")?.Value));
        if (existing != null)
            return existing.Attribute(Namespaces.W + "styleId")!.Value;

        styles.Root.Add(new XElement(Namespaces.W + "style",
            new XAttribute(Namespaces.W + "type", "paragraph"),
            new XAttribute(Namespaces.W + "styleId", ListParagraphStyleId),
            new XElement(Namespaces.W + "name", new XAttribute(Namespaces.W + "val", "List Paragraph")),
            new XElement(Namespaces.W + "basedOn",
                new XAttribute(Namespaces.W + "val", StyleDefaults.GetDefaultParagraphStyleId(styles))),
            new XElement(Namespaces.W + "uiPriority", new XAttribute(Namespaces.W + "val", 34)),
            new XElement(Namespaces.W + "qFormat"),
            new XElement(Namespaces.W + "pPr",
                new XElement(Namespaces.W + "ind", new XAttribute(Namespaces.W + "left", 720)),
                new XElement(Namespaces.W + "contextualSpacing"))));
        context.Structure.DirtyParts.Add("styles");
        return ListParagraphStyleId;
    }

    /// <summary>
    /// Indent Word measures a new list from when it bullets or numbers a paragraph in
    /// <paramref name="styleName"/>; level 0 then sits 0.5in to its right. Word puts List Paragraph on a
    /// Normal paragraph as part of numbering it, so List Paragraph's own indent never counts, only the
    /// indent of the style it is based on.
    /// </summary>
    public static int GetListBaseIndent(CommandContext context, string? styleName) =>
        GetListBaseIndents(context.Structure.Styles, styleName)[0];

    /// <summary>
    /// Every base indent Word's Bullets and Numbering buttons can measure a list from for a paragraph in
    /// <paramref name="styleName"/>, preferred first. For List Paragraph there are two (measured in Word 16):
    /// a Normal paragraph that Word turns into List Paragraph while numbering it starts from the base style
    /// (level 0 at 0.5in), and a paragraph that already had List Paragraph starts from List Paragraph's own
    /// indent (level 0 at 1.0in). Both are what Word writes, so checks must accept either.
    /// </summary>
    public static IReadOnlyList<int> GetListBaseIndents(XDocument? styles, string? styleName)
    {
        if (!IsListParagraphStyle(styles, styleName))
            return new[] { GetStyleLeftIndent(styles, styleName) };

        var basedOn = FindParagraphStyle(styles, styleName)?
            .Element(Namespaces.W + "basedOn")?.Attribute(Namespaces.W + "val")?.Value;
        return new[] { GetStyleLeftIndent(styles, basedOn), GetStyleLeftIndent(styles, styleName) }
            .Distinct().ToList();
    }

    /// <summary>
    /// Left indent Word gives level <paramref name="level"/> of a new list measured from
    /// <paramref name="baseIndent"/>: 0.5in for level 0 and another 0.5in for each deeper level.
    /// </summary>
    public static int WordLevelIndent(int baseIndent, int level) => baseIndent + (level + 1) * 720;

    /// <summary>
    /// Removes a paragraph's direct left, hanging and first-line indents, as Word does when it bullets a
    /// paragraph or changes its list level, so the list level positions it. Returns the removed left indent,
    /// and whether anything was removed.
    /// </summary>
    public static (bool Removed, int? Left) ClearDirectListIndent(XElement paragraph)
    {
        var ind = paragraph.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "ind");
        if (ind == null)
            return (false, null);

        var leftValue = ind.Attribute(Namespaces.W + "start")?.Value ?? ind.Attribute(Namespaces.W + "left")?.Value;
        var left = int.TryParse(leftValue, out var twips) ? twips : (int?)null;
        var removed = false;
        foreach (var name in new[] { "start", "left", "hanging", "firstLine", "startChars", "leftChars", "hangingChars", "firstLineChars" })
        {
            if (ind.Attribute(Namespaces.W + name) is { } attribute)
            {
                attribute.Remove();
                removed = true;
            }
        }

        if (!ind.HasAttributes)
            ind.Remove();
        return (removed, left);
    }

    /// <summary>
    /// Left indent (twips) a paragraph style contributes, following the basedOn chain. The walk is
    /// iterative with a visited set because input documents can contain basedOn cycles.
    /// </summary>
    public static int GetStyleLeftIndent(CommandContext context, string? styleName) =>
        GetStyleLeftIndent(context.Structure.Styles, styleName);

    /// <inheritdoc cref="GetStyleLeftIndent(CommandContext, string?)"/>
    public static int GetStyleLeftIndent(XDocument? styles, string? styleName)
    {
        var style = FindParagraphStyle(styles, styleName);
        if (style == null)
            return 0;

        var paragraphStyles = styles!.Root!.Elements(Namespaces.W + "style")
            .Where(s => s.Attribute(Namespaces.W + "type")?.Value == "paragraph")
            .ToList();

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (style != null && visited.Add(style.Attribute(Namespaces.W + "styleId")?.Value ?? ""))
        {
            var ind = style.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "ind");
            var left = ind?.Attribute(Namespaces.W + "start")?.Value ?? ind?.Attribute(Namespaces.W + "left")?.Value;
            if (left != null && int.TryParse(left, out var leftIndent))
                return leftIndent;

            var basedOn = style.Element(Namespaces.W + "basedOn")?.Attribute(Namespaces.W + "val")?.Value;
            if (string.IsNullOrEmpty(basedOn))
                break;
            style = paragraphStyles.FirstOrDefault(s => string.Equals(
                s.Attribute(Namespaces.W + "styleId")?.Value, basedOn, StringComparison.OrdinalIgnoreCase));
        }

        return 0;
    }

    #endregion
}

#region Models

public class LevelFormatSpec
{
    public int Level { get; set; }
    public string? Format { get; set; }
    public string? Text { get; set; }
    public string? Suffix { get; set; }
    public string? Follow { get; set; }
    public int? Start { get; set; }
    public string? Font { get; set; }
    public string? Indent { get; set; }
    public string? Hanging { get; set; }
    public string? Alignment { get; set; }
    public string? Style { get; set; }
}

public sealed record StyleNumberingSpec(int? NumId, int? AbstractNumId, int Level, bool IsDisabled)
{
    public static StyleNumberingSpec Disabled { get; } = new(null, null, 0, true);
}

public class ListFilter
{
    public string? Style { get; set; }
    public int? CurrentIndent { get; set; }
    public string? Type { get; set; }
    public int? AbstractNumId { get; set; }
    /// <summary>The list level edit_lists_where edits (and matches current_indent/type on); default 0.</summary>
    public int? Level { get; set; }
}

public class ListLevelMatch
{
    public int AbstractNumId { get; set; }
    public int Level { get; set; }
    public int CurrentIndent { get; set; }
    public string? Style { get; set; }
    public bool IsBullet { get; set; }
}

#endregion
