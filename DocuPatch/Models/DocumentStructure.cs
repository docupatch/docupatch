using System.Xml.Linq;

namespace DocuPatch.Models;

/// <summary>
/// Parsed document structure with all parts loaded.
/// </summary>
public class DocumentStructure
{
    /// <summary>
    /// The main document.xml content.
    /// </summary>
    public XDocument Document { get; set; } = null!;

    /// <summary>
    /// Header/footer metadata with section usage information.
    /// Key is rId, value contains content and usage details.
    /// </summary>
    public Dictionary<string, HeaderFooterPart> HeaderFooterParts { get; } = new();

    /// <summary>
    /// Document sections in order. Every document has at least one section.
    /// </summary>
    public List<WordSection> Sections { get; } = new();

    /// <summary>
    /// Comments part if present.
    /// </summary>
    public XDocument? Comments { get; set; }

    /// <summary>
    /// Word 2013+ comment metadata parts, loaded as-is and saved when dirty: "commentsExtended"
    /// (w15:commentEx threading/done state), "commentsIds" (w16cid durable IDs), and "commentsExtensible"
    /// (w16cex dates). Keys double as <see cref="DirtyParts"/> and <see cref="PartPaths"/> keys.
    /// </summary>
    public Dictionary<string, XDocument> CommentMetadata { get; } = new();

    /// <summary>
    /// Footnotes part if present.
    /// </summary>
    public XDocument? Footnotes { get; set; }

    /// <summary>
    /// Endnotes part if present.
    /// </summary>
    public XDocument? Endnotes { get; set; }

    /// <summary>Editable content parts with the same keys used by lookup and saving.</summary>
    public IEnumerable<(string Part, XDocument Content)> ContentParts()
    {
        yield return ("document", Document);
        foreach (var part in HeaderFooterParts.Values)
            yield return ($"{part.PartType}:{part.RId}", part.Content);
        if (Comments != null) yield return ("comments", Comments);
        if (Footnotes != null) yield return ("footnotes", Footnotes);
        if (Endnotes != null) yield return ("endnotes", Endnotes);
    }

    public string? ResolveHyperlinkTarget(XElement hyperlink)
    {
        var anchor = hyperlink.Attribute(DocuPatch.Engine.Namespaces.W + "anchor")?.Value;
        var id = hyperlink.Attribute(DocuPatch.Engine.Namespaces.R + "id")?.Value;
        if (id == null) return anchor == null ? null : $"#{anchor}";
        var part = ContentParts().FirstOrDefault(p => ReferenceEquals(p.Content, hyperlink.Document)).Part;
        if (part == null) return null;
        var pending = PendingRelationships.GetValueOrDefault(part)?.FirstOrDefault(r => r.RId == id).Target;
        var relationships = part == "document" ? DocumentRelationships : PartRelationships.GetValueOrDefault(part);
        XNamespace ns = "http://schemas.openxmlformats.org/package/2006/relationships";
        var target = pending ?? relationships?.Root?.Elements(ns + "Relationship")
            .FirstOrDefault(r => r.Attribute("Id")?.Value == id)?.Attribute("Target")?.Value;
        return target == null || anchor == null ? target : $"{target}#{anchor}";
    }

    /// <summary>
    /// Numbering definitions if present.
    /// </summary>
    public XDocument? Numbering { get; set; }

    /// <summary>
    /// Styles part.
    /// </summary>
    public XDocument? Styles { get; set; }

    /// <summary>
    /// Settings part.
    /// </summary>
    public XDocument? Settings { get; set; }

    /// <summary>
    /// Theme part (word/theme/theme1.xml): theme fonts and colors.
    /// </summary>
    public XDocument? Theme { get; set; }

    /// <summary>
    /// Core properties (docProps/core.xml) - title, author, etc.
    /// </summary>
    public XDocument? CoreProperties { get; set; }

    /// <summary>
    /// The time (UTC, whole seconds) the next save records as the last-modified date. Set by a command that
    /// shows the save time (update_fields for SAVEDATE) so the field and core.xml agree; cleared after the save.
    /// </summary>
    public DateTime? PendingSaveTimeUtc { get; set; }

    /// <summary>The save time the next save will record, fixing it on first use.</summary>
    public DateTime SaveTimeUtc()
    {
        if (PendingSaveTimeUtc is not { } time)
        {
            var now = DateTime.UtcNow;
            time = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, DateTimeKind.Utc);
            PendingSaveTimeUtc = time;
        }
        return time;
    }

    /// <summary>
    /// App properties (docProps/app.xml) - company, template, etc.
    /// </summary>
    public XDocument? AppProperties { get; set; }

    /// <summary>
    /// Global lookup: paraId → (partName, element).
    /// </summary>
    public Dictionary<string, (string Part, XElement Element)> AllElements { get; } = new();

    /// <summary>
    /// w14:paraId values carried by more than one addressable element. The first occurrence
    /// (main document, then headers/footers, comments, footnotes, endnotes) is the one registered
    /// in <see cref="AllElements"/>. Such documents are explorable but not editable until repaired.
    /// </summary>
    public HashSet<string> DuplicateParaIds { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Track which parts have been modified.
    /// </summary>
    public HashSet<string> DirtyParts { get; } = new();

    /// <summary>
    /// Relationships marked for deletion during save.
    /// Key is part URI, value is set of rIds to delete.
    /// </summary>
    public Dictionary<string, HashSet<string>> DeletedRelationships { get; } = new();

    /// <summary>
    /// Parts (like images) marked for deletion during save.
    /// </summary>
    public HashSet<string> DeletedParts { get; } = new();

    /// <summary>
    /// Pending images to add during save.
    /// Key: image path (e.g., "word/media/image1.png"), Value: image data.
    /// </summary>
    public Dictionary<string, byte[]> PendingImages { get; } = new();

    /// <summary>
    /// Pending relationships to add during save.
    /// Key: part URI (e.g., "document"), Value: list of (rId, type, target) tuples.
    /// </summary>
    public Dictionary<string, List<(string RId, string Type, string Target)>> PendingRelationships { get; } = new();

    /// <summary>
    /// Document relationships (word/_rels/document.xml.rels).
    /// Used for resolving hyperlink targets and other relationship lookups.
    /// </summary>
    public XDocument? DocumentRelationships { get; set; }

    /// <summary>
    /// Part-level relationships (e.g., word/_rels/header1.xml.rels).
    /// Key: part URI (e.g., "header:rId7"), Value: relationships XML.
    /// Used to track existing rIds for images/hyperlinks in headers/footers.
    /// </summary>
    public Dictionary<string, XDocument> PartRelationships { get; } = new();

    /// <summary>Actual OPC part paths, including nonstandard template locations.</summary>
    public Dictionary<string, string> PartPaths { get; } = new()
    {
        ["document"] = "word/document.xml", ["styles"] = "word/styles.xml",
        ["numbering"] = "word/numbering.xml", ["settings"] = "word/settings.xml",
        ["comments"] = "word/comments.xml", ["footnotes"] = "word/footnotes.xml",
        ["endnotes"] = "word/endnotes.xml", ["core"] = "docProps/core.xml", ["app"] = "docProps/app.xml"
    };

    public string GetPartPath(string part)
    {
        if ((part.StartsWith("header:") || part.StartsWith("footer:")) &&
            HeaderFooterParts.TryGetValue(part[(part.IndexOf(':') + 1)..], out var headerFooter))
            return headerFooter.PartPath;
        return PartPaths.TryGetValue(part, out var path) ? path
            : throw new InvalidOperationException($"Unknown document part: {part}");
    }

    /// <summary>
    /// The file path this structure was loaded from.
    /// </summary>
    public string FilePath { get; set; } = "";

    /// <summary>
    /// Last modification time when loaded.
    /// </summary>
    public DateTime LastModified { get; set; }

    public DocuPatch.Engine.FileVersion? SourceVersion { get; set; }

    /// <summary>
    /// Content type of the main document part as declared in [Content_Types].xml (document,
    /// template, or their macro-enabled forms); null when the package declares none.
    /// </summary>
    public string? MainContentType { get; set; }

    /// <summary>
    /// Whether Word is configured to track subsequent revisions in this document.
    /// </summary>
    public bool TrackChangesEnabled { get; set; }

    /// <summary>
    /// Revision element names found in document content, such as ins, del, or moveFrom.
    /// </summary>
    public HashSet<string> TrackedRevisionKinds { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Parts as they are on disk, with pending changes, when the loaded content is the clean view of them
    /// (keyed like <see cref="ContentParts"/>, plus "styles" and "numbering"). Empty when nothing is pending.
    /// </summary>
    public Dictionary<string, XElement> OriginalContent { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether the source contains tracked revision markup.
    /// </summary>
    public bool HasTrackedRevisions => TrackedRevisionKinds.Count > 0;

    /// <summary>
    /// Track Changes documents are safe to explore but are never safe to edit in place.
    /// </summary>
    public bool RequiresReadOnly => TrackChangesEnabled || HasTrackedRevisions;

    /// <summary>
    /// If created from a blank template, the ID of the empty placeholder paragraph
    /// that should be replaced by the first content added. Valid only during the edit
    /// batch that created the document; the executor clears it when that batch ends or
    /// when any command targets or modifies the placeholder.
    /// </summary>
    public string? TemplatePlaceholderId { get; set; }

    /// <summary>
    /// Gets the section containing the specified element.
    /// </summary>
    public WordSection? GetSectionForElement(string paraId)
    {
        if (!AllElements.TryGetValue(paraId, out var entry))
            return null;

        // Elements in headers/footers don't belong to a body section
        if (!entry.Part.Equals("document", StringComparison.OrdinalIgnoreCase))
            return null;

        // Find which section contains this element
        return Sections.FirstOrDefault(s => s.ContainsElement(paraId));
    }

    /// <summary>
    /// Gets a section by its 1-based index.
    /// </summary>
    public WordSection? GetSection(int sectionNumber)
    {
        if (sectionNumber < 1 || sectionNumber > Sections.Count)
            return null;
        return Sections[sectionNumber - 1];
    }

    /// <summary>
    /// Gets the final section (the one with sectPr at body end).
    /// </summary>
    public WordSection? GetFinalSection()
    {
        return Sections.LastOrDefault();
    }
}

/// <summary>
/// Represents a Word document section with its properties and header/footer references.
/// Sections are created by section breaks or exist as the final section.
/// </summary>
public class WordSection
{
    /// <summary>
    /// 1-based section number.
    /// </summary>
    public int Index { get; set; }

    /// <summary>
    /// For non-final sections: the paragraph ID containing the sectPr (the section break).
    /// Null for the final section (sectPr is at body end).
    /// </summary>
    public string? EndParagraphId { get; set; }

    /// <summary>
    /// The XElement containing the sectPr for this section.
    /// </summary>
    public XElement SectPr { get; set; } = null!;

    /// <summary>
    /// Paragraph IDs that belong to this section, in document order.
    /// </summary>
    public List<string> ElementIds { get; } = new();

    /// <summary>
    /// Section break type (for non-final sections).
    /// Values: "nextPage", "continuous", "evenPage", "oddPage"
    /// </summary>
    public string? BreakType { get; set; }

    /// <summary>
    /// Page orientation: "portrait" or "landscape"
    /// </summary>
    public string Orientation { get; set; } = "portrait";

    /// <summary>
    /// Page width in twips.
    /// </summary>
    public int PageWidth { get; set; } = 12240; // 8.5 inches

    /// <summary>
    /// Page height in twips.
    /// </summary>
    public int PageHeight { get; set; } = 15840; // 11 inches

    /// <summary>
    /// Page margins in twips.
    /// </summary>
    public SectionMargins Margins { get; set; } = new();

    /// <summary>
    /// Number of columns.
    /// </summary>
    public int Columns { get; set; } = 1;

    /// <summary>
    /// Header references by type (default, first, even).
    /// Value is the relationship ID (rId).
    /// </summary>
    public Dictionary<string, string> HeaderRefs { get; } = new();

    /// <summary>
    /// Footer references by type (default, first, even).
    /// Value is the relationship ID (rId).
    /// </summary>
    public Dictionary<string, string> FooterRefs { get; } = new();

    /// <summary>
    /// Effective header references by type (default, first, even): the section's own reference,
    /// or the one inherited ("Link to Previous") from the nearest earlier section that defines it.
    /// SourceSection is the 1-based section holding the explicit reference.
    /// </summary>
    public Dictionary<string, (string RId, int SourceSection)> EffectiveHeaderRefs { get; } = new();

    /// <summary>Effective footer references by type, resolved like <see cref="EffectiveHeaderRefs"/>.</summary>
    public Dictionary<string, (string RId, int SourceSection)> EffectiveFooterRefs { get; } = new();

    /// <summary>
    /// Whether this section has "Different First Page" enabled.
    /// </summary>
    public bool HasTitlePage { get; set; }

    /// <summary>
    /// Checks if this section contains the specified element.
    /// </summary>
    public bool ContainsElement(string paraId)
    {
        return ElementIds.Contains(paraId);
    }

    /// <summary>
    /// Gets a friendly description of the section.
    /// </summary>
    public string GetDescription()
    {
        var parts = new List<string>();

        if (Orientation == "landscape")
            parts.Add("Landscape");

        if (Columns > 1)
            parts.Add($"{Columns} columns");

        if (HasTitlePage)
            parts.Add("Different first page");

        return parts.Count > 0 ? string.Join(", ", parts) : "";
    }
}

/// <summary>
/// Section margin values in twips.
/// </summary>
public class SectionMargins
{
    public int Top { get; set; } = 1440;      // 1 inch
    public int Bottom { get; set; } = 1440;
    public int Left { get; set; } = 1440;
    public int Right { get; set; } = 1440;
    public int Header { get; set; } = 720;    // 0.5 inch
    public int Footer { get; set; } = 720;
    public int Gutter { get; set; } = 0;
}

/// <summary>
/// Represents a header or footer part with usage information.
/// </summary>
public class HeaderFooterPart
{
    /// <summary>
    /// Relationship ID (e.g., "rId12").
    /// </summary>
    public string RId { get; set; } = "";

    /// <summary>
    /// Path within the package (e.g., "word/header2.xml").
    /// </summary>
    public string PartPath { get; set; } = "";

    /// <summary>
    /// The XML content.
    /// </summary>
    public XDocument Content { get; set; } = null!;

    /// <summary>
    /// Whether this is a "header" or "footer".
    /// </summary>
    public string PartType { get; set; } = "";

    /// <summary>
    /// Sections using this header/footer and how.
    /// Key: section index (1-based), Value: usage type (default, first, even)
    /// </summary>
    public Dictionary<int, string> UsedBySections { get; } = new();

    /// <summary>
    /// Sections that display this part without referencing it, by inheriting it from an earlier
    /// section ("Link to Previous"). Key: section index (1-based), Value: usage type.
    /// Only types Word displays for that section are recorded (first needs titlePg, even needs evenAndOddHeaders).
    /// </summary>
    public Dictionary<int, string> InheritedBySections { get; } = new();

    /// <summary>
    /// Gets a friendly display name like "Header (default)" or "Footer (first page)".
    /// </summary>
    public string GetDisplayName()
    {
        var usages = UsedBySections.Values.Distinct().ToList();
        var usageStr = usages.Count == 1 ? usages[0] : string.Join("/", usages);

        var typeDisplay = usageStr switch
        {
            "first" => "first page",
            "even" => "even pages",
            _ => usageStr
        };

        return $"{char.ToUpper(PartType[0])}{PartType[1..]} ({typeDisplay})";
    }

    /// <summary>
    /// Gets section context string like "all sections", "sections 1, 3", or
    /// "section 1; inherited by sections 2, 3" when later sections link to the previous one.
    /// </summary>
    public string GetSectionContext(int totalSections)
    {
        var explicitSections = UsedBySections.Keys.OrderBy(x => x).ToList();
        var inherited = InheritedBySections.Keys.Except(explicitSections).OrderBy(x => x).ToList();
        var count = explicitSections.Count + inherited.Count;

        if (count == 0)
            return "unused";

        var inheritedText = inherited.Count == 0 ? ""
            : $"inherited by {(inherited.Count == 1 ? "section" : "sections")} {string.Join(", ", inherited)}";

        if (count == totalSections)
        {
            if (totalSections == 1) return "";
            return inherited.Count == 0 ? "all sections" : $"all sections; {inheritedText}";
        }

        var explicitText = explicitSections.Count switch
        {
            0 => "",
            1 => $"section {explicitSections[0]}",
            _ => $"sections {string.Join(", ", explicitSections)}"
        };
        return inherited.Count == 0 ? explicitText : $"{explicitText}; {inheritedText}";
    }
}
