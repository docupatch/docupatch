using System.Xml.Linq;

namespace DocuPatch.Engine;

/// <summary>
/// WordprocessingML schema child-element sequences (ECMA-376 transitional) and helpers that
/// insert children in schema order. Word rejects or ignores out-of-order property children,
/// so every handler that adds a property element should go through these helpers instead
/// of <c>Add</c>/<c>AddFirst</c>. Children outside the w: namespace (w14, mc, ...) are left
/// where they are and treated as belonging to the preceding known element.
/// </summary>
public static class OoxmlOrder
{
    /// <summary>CT_PPr: CT_PPrBase followed by rPr, sectPr, pPrChange.</summary>
    public static readonly string[] ParagraphProperties =
    [
        "pStyle", "keepNext", "keepLines", "pageBreakBefore", "framePr", "widowControl", "numPr",
        "suppressLineNumbers", "pBdr", "shd", "tabs", "suppressAutoHyphens", "kinsoku", "wordWrap",
        "overflowPunct", "topLinePunct", "autoSpaceDE", "autoSpaceDN", "bidi", "adjustRightInd",
        "snapToGrid", "spacing", "ind", "contextualSpacing", "mirrorIndents", "suppressOverlap", "jc",
        "textDirection", "textAlignment", "textboxTightWrap", "outlineLvl", "divId", "cnfStyle",
        "rPr", "sectPr", "pPrChange"
    ];

    /// <summary>CT_RPr / CT_ParaRPr: revision marks (paragraph mark only), EG_RPrBase, rPrChange.</summary>
    public static readonly string[] RunProperties =
    [
        "ins", "del", "moveFrom", "moveTo",
        "rStyle", "rFonts", "b", "bCs", "i", "iCs", "caps", "smallCaps", "strike", "dstrike", "outline",
        "shadow", "emboss", "imprint", "noProof", "snapToGrid", "vanish", "webHidden", "color", "spacing",
        "w", "kern", "position", "sz", "szCs", "highlight", "u", "effect", "bdr", "shd", "fitText",
        "vertAlign", "rtl", "cs", "em", "lang", "eastAsianLayout", "specVanish", "oMath",
        "rPrChange"
    ];

    /// <summary>CT_SectPr. headerReference and footerReference share a slot and may interleave.</summary>
    public static readonly string[] SectionProperties =
    [
        "headerReference|footerReference", "footnotePr", "endnotePr", "type", "pgSz", "pgMar", "paperSrc",
        "pgBorders", "lnNumType", "pgNumType", "cols", "formProt", "vAlign", "noEndnote", "titlePg",
        "textDirection", "bidi", "rtlGutter", "docGrid", "printerSettings", "sectPrChange"
    ];

    /// <summary>CT_TblPr.</summary>
    public static readonly string[] TableProperties =
    [
        "tblStyle", "tblpPr", "tblOverlap", "bidiVisual", "tblStyleRowBandSize", "tblStyleColBandSize",
        "tblW", "jc", "tblCellSpacing", "tblInd", "tblBorders", "shd", "tblLayout", "tblCellMar", "tblLook",
        "tblCaption", "tblDescription", "tblPrChange"
    ];

    /// <summary>CT_TrPr (the schema allows any order; this is Word's canonical order).</summary>
    public static readonly string[] RowProperties =
    [
        "cnfStyle", "divId", "gridBefore", "gridAfter", "wBefore", "wAfter", "cantSplit", "trHeight",
        "tblHeader", "tblCellSpacing", "jc", "hidden", "ins", "del", "trPrChange"
    ];

    /// <summary>CT_TcPr.</summary>
    public static readonly string[] CellProperties =
    [
        "cnfStyle", "tcW", "gridSpan", "hMerge", "vMerge", "tcBorders", "shd", "noWrap", "tcMar",
        "textDirection", "tcFitText", "vAlign", "hideMark", "headers", "cellIns", "cellDel", "cellMerge",
        "tcPrChange"
    ];

    /// <summary>CT_Style.</summary>
    public static readonly string[] Style =
    [
        "name", "aliases", "basedOn", "next", "link", "autoRedefine", "hidden", "uiPriority", "semiHidden",
        "unhideWhenUsed", "qFormat", "locked", "personal", "personalCompose", "personalReply", "rsid",
        "pPr", "rPr", "tblPr", "trPr", "tcPr", "tblStylePr"
    ];

    /// <summary>CT_Lvl.</summary>
    public static readonly string[] NumberingLevel =
    [
        "start", "numFmt", "lvlRestart", "pStyle", "isLgl", "suff", "lvlText", "lvlPicBulletId", "legacy",
        "lvlJc", "pPr", "rPr"
    ];

    /// <summary>CT_Numbering: all abstractNum elements precede all num elements.</summary>
    public static readonly string[] Numbering = ["numPicBullet", "abstractNum", "num", "numIdMacAtCleanup"];

    /// <summary>CT_Settings.</summary>
    public static readonly string[] Settings =
    [
        "writeProtection", "view", "zoom", "removePersonalInformation", "removeDateAndTime",
        "doNotDisplayPageBoundaries", "displayBackgroundShape", "printPostScriptOverText",
        "printFractionalCharacterWidth", "printFormsData", "embedTrueTypeFonts", "embedSystemFonts",
        "saveSubsetFonts", "saveFormsData", "mirrorMargins", "alignBordersAndEdges",
        "bordersDoNotSurroundHeader", "bordersDoNotSurroundFooter", "gutterAtTop", "hideSpellingErrors",
        "hideGrammaticalErrors", "activeWritingStyle", "proofState", "formsDesign", "attachedTemplate",
        "linkStyles", "stylePaneFormatFilter", "stylePaneSortMethod", "documentType", "mailMerge",
        "revisionView", "trackRevisions", "doNotTrackMoves", "doNotTrackFormatting", "documentProtection",
        "autoFormatOverride", "styleLockTheme", "styleLockQFSet", "defaultTabStop", "autoHyphenation",
        "consecutiveHyphenLimit", "hyphenationZone", "doNotHyphenateCaps", "showEnvelope", "summaryLength",
        "clickAndTypeStyle", "defaultTableStyle", "evenAndOddHeaders", "bookFoldRevPrinting",
        "bookFoldPrinting", "bookFoldPrintingSheets", "drawingGridHorizontalSpacing",
        "drawingGridVerticalSpacing", "displayHorizontalDrawingGridEvery", "displayVerticalDrawingGridEvery",
        "doNotUseMarginsForDrawingGridOrigin", "drawingGridHorizontalOrigin", "drawingGridVerticalOrigin",
        "doNotShadeFormData", "noPunctuationKerning", "characterSpacingControl", "printTwoOnOne",
        "strictFirstAndLastChars", "noLineBreaksAfter", "noLineBreaksBefore", "savePreviewPicture",
        "doNotValidateAgainstSchema", "saveInvalidXml", "ignoreMixedContent", "alwaysShowPlaceholderText",
        "doNotDemarcateInvalidXml", "saveXmlDataOnly", "useXSLTWhenSaving", "saveThroughXslt", "showXMLTags",
        "alwaysMergeEmptyNamespace", "updateFields", "hdrShapeDefaults", "footnotePr", "endnotePr", "compat",
        "docVars", "rsids", "mathPr", "attachedSchema", "themeFontLang", "clrSchemeMapping",
        "doNotIncludeSubdocsInStats", "doNotAutoCompressPictures", "forceUpgrade", "captions",
        "readModeInkLockDown", "smartTagType", "schemaLibrary", "shapeDefaults", "doNotEmbedSmartTags",
        "decimalSymbol", "listSeparator"
    ];

    /// <summary>
    /// Returns the existing w:<paramref name="localName"/> child, or creates an empty one in schema order.
    /// </summary>
    public static XElement GetOrAdd(XElement parent, string localName, IReadOnlyList<string> order)
    {
        var existing = parent.Element(Namespaces.W + localName);
        if (existing != null) return existing;
        var created = new XElement(Namespaces.W + localName);
        Insert(parent, created, order);
        return created;
    }

    /// <summary>
    /// Replaces any existing child with the same name, or inserts <paramref name="child"/> in schema order.
    /// Returns <paramref name="child"/>.
    /// </summary>
    public static XElement Set(XElement parent, XElement child, IReadOnlyList<string> order)
    {
        var existing = parent.Element(child.Name);
        if (existing != null)
        {
            existing.ReplaceWith(child);
            return child;
        }
        Insert(parent, child, order);
        return child;
    }

    /// <summary>
    /// Inserts <paramref name="child"/> before the first sibling that must follow it, without replacing
    /// existing elements of the same name (use for repeatable elements such as headerReference).
    /// Unknown element names are appended at the end.
    /// </summary>
    public static void Insert(XElement parent, XElement child, IReadOnlyList<string> order)
    {
        var index = IndexOf(child.Name, order);
        if (index < 0)
        {
            parent.Add(child);
            return;
        }

        var following = parent.Elements().FirstOrDefault(e => IndexOf(e.Name, order) > index);
        if (following != null) following.AddBeforeSelf(child);
        else parent.Add(child);
    }

    /// <summary>
    /// Stable-sorts known children into schema order. Unknown children keep their position relative
    /// to the known element that precedes them; text and comment nodes are preserved in place order.
    /// </summary>
    public static void Sort(XElement parent, IReadOnlyList<string> order)
    {
        var children = parent.Elements().ToList();
        if (children.Count < 2) return;

        var lastIndex = -1;
        var keyed = new List<(XElement Element, int Key)>(children.Count);
        foreach (var child in children)
        {
            var index = IndexOf(child.Name, order);
            if (index >= 0) lastIndex = index;
            keyed.Add((child, index >= 0 ? index : lastIndex));
        }

        var sorted = keyed.OrderBy(k => k.Key).Select(k => k.Element).ToList();
        if (sorted.SequenceEqual(children)) return;

        foreach (var child in children) child.Remove();
        parent.Add(sorted);
    }

    /// <summary>Schema position of a w: element name, or -1 when the name is not in the sequence.</summary>
    public static int IndexOf(XName name, IReadOnlyList<string> order)
    {
        if (name.Namespace != Namespaces.W) return -1;
        for (var i = 0; i < order.Count; i++)
        {
            var slot = order[i];
            if (slot == name.LocalName) return i;
            if (slot.Contains('|') && slot.Split('|').Contains(name.LocalName)) return i;
        }
        return -1;
    }
}
