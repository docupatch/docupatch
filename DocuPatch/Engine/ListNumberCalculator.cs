using System.Text;
using System.Xml.Linq;
using DocuPatch.Models;

namespace DocuPatch.Engine;

/// <summary>
/// Calculates actual list item numbers by simulating Word's numbering engine.
/// Word keeps one set of level counters per abstractNum: every w:num that references the same
/// abstractNum continues that sequence, unless the num carries w:lvlOverride/w:startOverride, which
/// restarts the overridden levels the first time that num is used. Levels restart after a higher
/// level is used (or as w:lvlRestart directs), and w:isLgl renders referenced levels as decimals.
/// Each story (body, each header/footer, footnotes, endnotes, comments) is numbered independently,
/// visiting every paragraph in document order, including content controls and nested tables.
/// Supports both direct paragraph numbering and style-linked numbering (e.g., numbered headings).
/// </summary>
public class ListNumberCalculator
{
    private const int LevelCount = 9;

    private readonly DocumentStructure _structure;

    // Cache of abstractNum info for quick lookup
    private readonly Dictionary<int, AbstractNumInfo> _abstractNums = new();

    // Cache of numId -> instance info (abstractNum reference and level overrides)
    private readonly Dictionary<int, NumInfo> _nums = new();

    // Cache of style -> (numId, ilvl) for style-linked numbering
    private readonly Dictionary<string, StyleNumbering> _styleNumbering = new(StringComparer.Ordinal);
    private string? _defaultStyleId;

    // Per-story state: counters per abstractNum and the instances already used.
    private readonly Dictionary<int, int?[]> _counters = new();
    private readonly HashSet<int> _usedNums = new();

    // Calculated numbers for each paraId
    private readonly Dictionary<string, CalculatedListNumber> _calculatedNumbers = new();

    // Track if calculation has been performed
    private bool _isCalculated = false;

    public ListNumberCalculator(DocumentStructure structure)
    {
        _structure = structure;
        ParseNumberingDefinitions();
    }

    /// <summary>
    /// Gets the calculated list number for a paragraph, or null if not a list item.
    /// </summary>
    public CalculatedListNumber? GetListNumber(string paraId)
    {
        EnsureCalculated();
        return _calculatedNumbers.TryGetValue(paraId, out var num) ? num : null;
    }

    /// <summary>
    /// Gets all calculated list numbers.
    /// </summary>
    public IReadOnlyDictionary<string, CalculatedListNumber> GetAllListNumbers()
    {
        EnsureCalculated();
        return _calculatedNumbers;
    }

    /// <summary>
    /// Resolves the numbering a paragraph renders with: (numId, level), or null when it is not numbered.
    /// The paragraph's own numPr wins per element; a missing numId or ilvl is inherited from the
    /// paragraph style chain (the document default paragraph style when there is no pStyle). A numId of 0,
    /// on the paragraph or earlier in the style chain, removes numbering.
    /// </summary>
    public static (int NumId, int Level)? ResolveParagraphNumbering(XElement paragraph, XDocument? styles) =>
        ResolveParagraphNumbering(paragraph,
            () => StyleDefaults.GetDefaultParagraphStyleId(styles),
            styleId => ResolveStyleNumbering(styleId, styles));

    /// <summary>
    /// <see cref="ResolveParagraphNumbering(XElement, XDocument?)"/> with the default style and per-style
    /// numbering cached, for callers that resolve many paragraphs against unchanged styles.
    /// </summary>
    public static Func<XElement, (int NumId, int Level)?> CreateParagraphNumberingResolver(XDocument? styles)
    {
        string? defaultStyleId = null;
        var styleCache = new Dictionary<string, StyleNumbering>(StringComparer.OrdinalIgnoreCase);
        return paragraph => ResolveParagraphNumbering(paragraph,
            () => defaultStyleId ??= StyleDefaults.GetDefaultParagraphStyleId(styles),
            styleId => styleCache.TryGetValue(styleId, out var cached)
                ? cached
                : styleCache[styleId] = ResolveStyleNumbering(styleId, styles));
    }

    private static (int NumId, int Level)? ResolveParagraphNumbering(XElement paragraph,
        Func<string> defaultStyleId, Func<string, StyleNumbering> styleNumbering)
    {
        var pPr = paragraph.Element(Namespaces.W + "pPr");
        var numPr = pPr?.Element(Namespaces.W + "numPr");
        var direct = ReadNumPr(numPr);
        if (direct.NumId == 0)
            return null;

        StyleNumbering inherited = default;
        if (!direct.NumId.HasValue || !direct.Level.HasValue)
        {
            var styleId = pPr?.Element(Namespaces.W + "pStyle")?.Attribute(Namespaces.W + "val")?.Value
                ?? defaultStyleId();
            inherited = styleNumbering(styleId);
        }

        var numId = direct.NumId ?? inherited.NumId;
        if (!numId.HasValue || numId.Value <= 0)
            return null;

        var level = direct.Level ?? inherited.Level ?? 0;
        return (numId.Value, Math.Clamp(level, 0, LevelCount - 1));
    }

    private static StyleNumbering ResolveStyleNumbering(string? styleId, XDocument? styles)
    {
        int? numId = null;
        int? level = null;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var styleElements = styles?.Root?.Elements(Namespaces.W + "style").ToList();

        while (styleId != null && styleElements != null && visited.Add(styleId))
        {
            var style = styleElements.FirstOrDefault(s => string.Equals(
                s.Attribute(Namespaces.W + "styleId")?.Value, styleId, StringComparison.OrdinalIgnoreCase));
            if (style == null)
                break;

            var styleNumPr = ReadNumPr(style.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "numPr"));
            if (!numId.HasValue && styleNumPr.NumId.HasValue)
            {
                // numId 0 is Word's explicit "no numbering" directive and stops inheritance.
                if (styleNumPr.NumId.Value == 0)
                    return new StyleNumbering(null, null);
                numId = styleNumPr.NumId;
            }

            // The most derived ilvl wins.
            level ??= styleNumPr.Level;
            if (numId.HasValue && level.HasValue)
                break;

            styleId = style.Element(Namespaces.W + "basedOn")?.Attribute(Namespaces.W + "val")?.Value;
        }

        return new StyleNumbering(numId, level);
    }

    private static (int? NumId, int? Level) ReadNumPr(XElement? numPr)
    {
        if (numPr == null)
            return (null, null);
        int? numId = int.TryParse(numPr.Element(Namespaces.W + "numId")?.Attribute(Namespaces.W + "val")?.Value,
            out var parsedNumId) ? parsedNumId : null;
        int? level = int.TryParse(numPr.Element(Namespaces.W + "ilvl")?.Attribute(Namespaces.W + "val")?.Value,
            out var parsedLevel) ? parsedLevel : null;
        return (numId, level);
    }

    private void EnsureCalculated()
    {
        if (!_isCalculated)
        {
            CalculateAllNumbers();
            _isCalculated = true;
        }
    }

    /// <summary>
    /// Parses numbering.xml to build lookup tables.
    /// </summary>
    private void ParseNumberingDefinitions()
    {
        var root = _structure.Numbering?.Root;
        if (root == null) return;

        foreach (var abstractNum in root.Elements(Namespaces.W + "abstractNum"))
        {
            var idStr = abstractNum.Attribute(Namespaces.W + "abstractNumId")?.Value;
            if (idStr == null || !int.TryParse(idStr, out var id)) continue;

            var info = new AbstractNumInfo
            {
                AbstractNumId = id,
                NumStyleLink = abstractNum.Element(Namespaces.W + "numStyleLink")?.Attribute(Namespaces.W + "val")?.Value
            };

            foreach (var lvl in abstractNum.Elements(Namespaces.W + "lvl"))
            {
                var level = ParseLevel(lvl);
                if (level != null)
                    info.Levels[level.Level] = level;
            }

            _abstractNums[id] = info;
        }

        foreach (var num in root.Elements(Namespaces.W + "num"))
        {
            if (!int.TryParse(num.Attribute(Namespaces.W + "numId")?.Value, out var numId)
                || !int.TryParse(num.Element(Namespaces.W + "abstractNumId")?.Attribute(Namespaces.W + "val")?.Value,
                    out var abstractNumId))
                continue;

            var info = new NumInfo { AbstractNumId = abstractNumId };
            foreach (var lvlOverride in num.Elements(Namespaces.W + "lvlOverride"))
            {
                if (!int.TryParse(lvlOverride.Attribute(Namespaces.W + "ilvl")?.Value, out var ilvl)
                    || ilvl is < 0 or >= LevelCount)
                    continue;

                if (int.TryParse(lvlOverride.Element(Namespaces.W + "startOverride")?.Attribute(Namespaces.W + "val")?.Value,
                        out var start))
                {
                    info.StartOverrides[ilvl] = start;
                }

                if (lvlOverride.Element(Namespaces.W + "lvl") is { } overrideLevel && ParseLevel(overrideLevel, ilvl) is { } parsed)
                    info.LevelOverrides[ilvl] = parsed;
            }

            _nums[numId] = info;
        }
    }

    private static LevelInfo? ParseLevel(XElement lvl, int? forcedLevel = null)
    {
        var level = forcedLevel;
        if (level == null)
        {
            if (!int.TryParse(lvl.Attribute(Namespaces.W + "ilvl")?.Value, out var parsedLevel)
                || parsedLevel is < 0 or >= LevelCount)
                return null;
            level = parsedLevel;
        }

        var startStr = lvl.Element(Namespaces.W + "start")?.Attribute(Namespaces.W + "val")?.Value;
        var restartStr = lvl.Element(Namespaces.W + "lvlRestart")?.Attribute(Namespaces.W + "val")?.Value;
        return new LevelInfo
        {
            Level = level.Value,
            NumFormat = lvl.Element(Namespaces.W + "numFmt")?.Attribute(Namespaces.W + "val")?.Value ?? "decimal",
            LevelText = lvl.Element(Namespaces.W + "lvlText") is { } lvlText
                ? lvlText.Attribute(Namespaces.W + "val")?.Value ?? ""
                : null,
            Start = startStr != null && int.TryParse(startStr, out var s) ? s : 1,
            HasStart = startStr != null && int.TryParse(startStr, out _),
            Restart = restartStr != null && int.TryParse(restartStr, out var r) ? r : null,
            IsLegal = lvl.Element(Namespaces.W + "isLgl") is { } isLgl
                && StyleDefaults.IsOn(isLgl.Attribute(Namespaces.W + "val")?.Value)
        };
    }

    /// <summary>
    /// The definition whose counters and levels a num uses. An abstractNum that only points at a
    /// numbering style (w:numStyleLink) uses the definition behind that style's numId.
    /// </summary>
    private AbstractNumInfo? ResolveAbstractNum(int abstractNumId)
    {
        var visited = new HashSet<int>();
        while (_abstractNums.TryGetValue(abstractNumId, out var info) && visited.Add(abstractNumId))
        {
            if (info.NumStyleLink == null || info.Levels.Count > 0)
                return info;

            var linked = ResolveStyleNumbering(info.NumStyleLink, _structure.Styles);
            if (linked.NumId is not { } linkedNumId || !_nums.TryGetValue(linkedNumId, out var linkedNum))
                return info;
            abstractNumId = linkedNum.AbstractNumId;
        }

        return null;
    }

    /// <summary>
    /// Traverses each story in document order and calculates all list numbers.
    /// </summary>
    private void CalculateAllNumbers()
    {
        if (_structure.Document?.Root == null) return;

        foreach (var (_, content) in _structure.ContentParts())
        {
            if (content?.Root == null) continue;

            // Every story starts with fresh counters.
            _counters.Clear();
            _usedNums.Clear();

            foreach (var paragraph in StoryParagraphs(content.Root))
                ProcessParagraph(paragraph);
        }
    }

    /// <summary>
    /// All paragraphs of a story in document order: block-, row- and cell-level content controls,
    /// custom XML, and nested tables included. mc:Fallback holds a duplicate rendering of its mc:Choice
    /// and is skipped.
    /// </summary>
    private static IEnumerable<XElement> StoryParagraphs(XElement root)
    {
        return root.Descendants(Namespaces.W + "p")
            .Where(paragraph => !paragraph.Ancestors(Namespaces.Mc + "Fallback").Any());
    }

    private void ProcessParagraph(XElement paragraph)
    {
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value;
        if (paraId == null) return;

        var defaultStyleId = _defaultStyleId ??= StyleDefaults.GetDefaultParagraphStyleId(_structure.Styles);
        var resolved = ResolveParagraphNumbering(paragraph, () => defaultStyleId, styleId =>
        {
            if (!_styleNumbering.TryGetValue(styleId, out var cached))
            {
                cached = ResolveStyleNumbering(styleId, _structure.Styles);
                _styleNumbering[styleId] = cached;
            }
            return cached;
        });
        if (resolved is not { } numbering) return;
        var (numId, level) = numbering;

        if (!_nums.TryGetValue(numId, out var num)) return;
        var abstractInfo = ResolveAbstractNum(num.AbstractNumId);
        if (abstractInfo == null) return;

        var levelInfo = GetLevel(num, abstractInfo, level);
        if (levelInfo == null) return;

        if (!_counters.TryGetValue(abstractInfo.AbstractNumId, out var counters))
        {
            counters = new int?[LevelCount];
            _counters[abstractInfo.AbstractNumId] = counters;
        }

        // First use of an instance with startOverride restarts the overridden levels (and deeper ones).
        if (_usedNums.Add(numId) && num.StartOverrides.Count > 0)
        {
            for (var l = num.StartOverrides.Keys.Min(); l < LevelCount; l++)
                counters[l] = null;
        }

        counters[level] = counters[level] is { } current ? current + 1 : StartValue(num, abstractInfo, level);

        // Word counts a shallower level that has not been used yet as being at its start value, so a list
        // whose first item is on level 1 reads "a. 2. 3." (or "1.1. 2. 2.2." with "%1.%2."), not "a. 1. 2.".
        for (var shallower = 0; shallower < level; shallower++)
            counters[shallower] ??= StartValue(num, abstractInfo, shallower);

        // Using this level restarts deeper levels, as directed by their lvlRestart.
        for (var deeper = level + 1; deeper < LevelCount; deeper++)
        {
            if (RestartsAfter(GetLevel(num, abstractInfo, deeper), deeper, level))
                counters[deeper] = null;
        }

        var displayNumber = FormatListNumber(num, abstractInfo, level, counters);

        // A duplicated paraId keeps the first copy's number, matching AllElements (body before other parts).
        _calculatedNumbers.TryAdd(paraId, new CalculatedListNumber
        {
            ParaId = paraId,
            NumId = numId,
            Level = level,
            RawNumber = counters[level]!.Value,
            Counters = (int?[])counters.Clone(),
            DisplayNumber = displayNumber,
            IsBullet = levelInfo.NumFormat == "bullet",
            NumFormat = levelInfo.NumFormat
        });
    }

    private static LevelInfo? GetLevel(NumInfo num, AbstractNumInfo abstractInfo, int level) =>
        num.LevelOverrides.GetValueOrDefault(level) ?? abstractInfo.Levels.GetValueOrDefault(level);

    /// <summary>
    /// The value a level starts at: a w:lvl inside the num's lvlOverride defines the level completely, so its
    /// w:start wins even over a startOverride in the same lvlOverride (Word 16 numbers such a level from the
    /// w:lvl's start); otherwise the startOverride, else the definition's start.
    /// </summary>
    private static int StartValue(NumInfo num, AbstractNumInfo abstractInfo, int level) =>
        num.LevelOverrides.TryGetValue(level, out var overrideLevel) && overrideLevel.HasStart
            ? overrideLevel.Start
            : num.StartOverrides.TryGetValue(level, out var start)
                ? start
                : GetLevel(num, abstractInfo, level)?.Start ?? 1;

    /// <summary>
    /// Whether <paramref name="level"/> restarts when <paramref name="usedLevel"/> (a higher level) is used.
    /// w:lvlRestart holds a one-based level: the level restarts after any level above that one is used;
    /// 0 means never restart; a value that is not above this level is ignored.
    /// </summary>
    private static bool RestartsAfter(LevelInfo? levelInfo, int level, int usedLevel)
    {
        var restart = levelInfo?.Restart;
        if (restart == 0)
            return false;
        var threshold = restart is { } value && value <= level ? value : level;
        return usedLevel < threshold;
    }

    /// <summary>
    /// Formats the list number according to lvlText pattern.
    /// Handles patterns like "%1.", "%1.%2", "(%1)" etc.
    /// </summary>
    private string FormatListNumber(NumInfo num, AbstractNumInfo abstractInfo, int level, int?[] counters)
    {
        var levelInfo = GetLevel(num, abstractInfo, level);
        if (levelInfo == null) return "?";

        // Bullets just return the bullet character
        if (levelInfo.NumFormat == "bullet")
        {
            return string.IsNullOrEmpty(levelInfo.LevelText) ? "•" : levelInfo.LevelText;
        }

        // A level without w:lvlText falls back to "N."; an empty w:lvlText is how Word writes a level
        // that shows no number at all.
        var template = levelInfo.LevelText ?? $"%{level + 1}.";
        var result = new StringBuilder(template);

        // Replace %1, %2, etc. with actual numbers
        // %1 = level 0's counter, %2 = level 1's counter, etc.
        for (int l = 0; l <= level; l++)
        {
            var placeholder = $"%{l + 1}";
            if (template.Contains(placeholder))
            {
                var count = counters[l] ?? StartValue(num, abstractInfo, l);
                var lvlInfo = GetLevel(num, abstractInfo, l);
                var formatted = FormatNumber(
                    count,
                    levelInfo.IsLegal ? "decimal" : lvlInfo?.NumFormat ?? "decimal");
                result.Replace(placeholder, formatted);
            }
        }

        return result.ToString();
    }

    /// <summary>
    /// Formats a number according to the numFmt type.
    /// </summary>
    private static string FormatNumber(int number, string format)
    {
        return format switch
        {
            "decimal" => number.ToString(),
            "lowerLetter" => ToLetterLower(number),
            "upperLetter" => ToLetterUpper(number),
            "lowerRoman" => ToRomanLower(number),
            "upperRoman" => ToRomanUpper(number),
            "decimalZero" => number.ToString("D2"),
            "ordinal" => ToOrdinal(number),
            "cardinalText" => ToCardinalText(number),
            "ordinalText" => ToOrdinalText(number),
            "none" => "",
            _ => number.ToString()
        };
    }

    /// <summary>
    /// Word's letter numbering (ECMA-376 lowerLetter/upperLetter): after z the letter repeats, so
    /// 27 is "aa", 28 "bb", 52 "zz", 53 "aaa". It is not the spreadsheet-column sequence aa, ab, ac.
    /// </summary>
    private static string ToLetterLower(int n)
    {
        if (n <= 0) return "";
        return new string((char)('a' + (n - 1) % 26), (n - 1) / 26 + 1);
    }

    private static string ToLetterUpper(int n) => ToLetterLower(n).ToUpperInvariant();

    private static string ToRomanLower(int n) => ToRoman(n).ToLowerInvariant();

    private static string ToRomanUpper(int n) => ToRoman(n);

    private static string ToRoman(int number)
    {
        if (number <= 0 || number > 3999) return number.ToString();

        var sb = new StringBuilder();
        var values = new[] { 1000, 900, 500, 400, 100, 90, 50, 40, 10, 9, 5, 4, 1 };
        var numerals = new[] { "M", "CM", "D", "CD", "C", "XC", "L", "XL", "X", "IX", "V", "IV", "I" };

        for (int i = 0; i < values.Length; i++)
        {
            while (number >= values[i])
            {
                sb.Append(numerals[i]);
                number -= values[i];
            }
        }
        return sb.ToString();
    }

    private static string ToOrdinal(int n)
    {
        var suffix = (n % 100) switch
        {
            11 or 12 or 13 => "th",
            _ => (n % 10) switch
            {
                1 => "st",
                2 => "nd",
                3 => "rd",
                _ => "th"
            }
        };
        return $"{n}{suffix}";
    }

    private static string ToCardinalText(int n)
    {
        // Simplified - just handle common cases
        return n switch
        {
            1 => "one", 2 => "two", 3 => "three", 4 => "four", 5 => "five",
            6 => "six", 7 => "seven", 8 => "eight", 9 => "nine", 10 => "ten",
            _ => n.ToString()
        };
    }

    private static string ToOrdinalText(int n)
    {
        return n switch
        {
            1 => "first", 2 => "second", 3 => "third", 4 => "fourth", 5 => "fifth",
            6 => "sixth", 7 => "seventh", 8 => "eighth", 9 => "ninth", 10 => "tenth",
            _ => ToOrdinal(n)
        };
    }

    #region Helper Classes

    private readonly record struct StyleNumbering(int? NumId, int? Level);

    private class AbstractNumInfo
    {
        public int AbstractNumId { get; set; }
        public string? NumStyleLink { get; set; }
        public Dictionary<int, LevelInfo> Levels { get; } = new();
    }

    private class NumInfo
    {
        public int AbstractNumId { get; set; }
        public Dictionary<int, int> StartOverrides { get; } = new();
        public Dictionary<int, LevelInfo> LevelOverrides { get; } = new();
    }

    private class LevelInfo
    {
        public int Level { get; set; }
        public string NumFormat { get; set; } = "decimal";
        /// <summary>The w:lvlText value; null when the level has no w:lvlText element.</summary>
        public string? LevelText { get; set; }
        public int Start { get; set; } = 1;
        public bool HasStart { get; set; }
        public int? Restart { get; set; }
        public bool IsLegal { get; set; }
    }

    #endregion
}

/// <summary>
/// Represents a calculated list number for a paragraph.
/// </summary>
public class CalculatedListNumber
{
    /// <summary>Paragraph ID this number belongs to.</summary>
    public string ParaId { get; set; } = "";

    /// <summary>The numId from numbering definitions.</summary>
    public int NumId { get; set; }

    /// <summary>The indent level (0-8).</summary>
    public int Level { get; set; }

    /// <summary>The raw counter value (e.g., 3 for third item).</summary>
    public int RawNumber { get; set; }

    /// <summary>
    /// The definition's level counters as they stood for this paragraph (index = level; null = not yet
    /// used), from which numbers such as "2.1." are formatted.
    /// </summary>
    public IReadOnlyList<int?> Counters { get; set; } = Array.Empty<int?>();

    /// <summary>The formatted display string (e.g., "1.2.3." or "a)" or "•").</summary>
    public string DisplayNumber { get; set; } = "";

    /// <summary>True if this is a bullet list item.</summary>
    public bool IsBullet { get; set; }

    /// <summary>The number format (decimal, lowerLetter, bullet, etc.).</summary>
    public string NumFormat { get; set; } = "decimal";
}
