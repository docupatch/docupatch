using System.Xml.Linq;
using DocuPatch.Commands.Style;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands.List;

/// <summary>
/// Keeps the two sides of Word's paragraph-style numbering relationship in sync:
/// styles.xml/w:style/w:pPr/w:numPr and numbering.xml/w:abstractNum/w:lvl/w:pStyle.
/// </summary>
public static class StyleNumberingLinker
{
    public static (int NumId, int AbstractNumId, int Level) ApplyStyleNumbering(
        CommandContext context,
        XElement style,
        string styleId,
        object numberingValue,
        ILogger logger)
    {
        var spec = ListHelpers.ParseStyleNumbering(numberingValue)
            ?? throw new InvalidCommandException("numbering must be false or a numbering object");

        if (spec.IsDisabled)
        {
            DisableStyleNumbering(context, style, styleId);
            logger.LogDebug("Disabled numbering for paragraph style {StyleId}", styleId);
            return (0, 0, 0);
        }

        var numbering = context.Structure.Numbering;
        if (numbering?.Root == null)
            throw new InvalidCommandException(
                "Document has no numbering definitions",
                "Create a definition with create_abstract_num before linking the style.");

        int numId;
        int abstractNumId;

        if (spec.NumId.HasValue)
        {
            numId = spec.NumId.Value;
            var num = FindNum(numbering, numId)
                ?? throw new InvalidCommandException($"numId {numId} not found");
            abstractNumId = GetAbstractNumId(num, numId);
        }
        else
        {
            abstractNumId = spec.AbstractNumId!.Value;
            numId = ListHelpers.GetOrCreateNumIdForAbstractNum(
                context, abstractNumId, context.IdRegistry, logger);
        }

        LinkStyleToLevel(context, style, styleId, numId, abstractNumId, spec.Level);
        logger.LogDebug(
            "Linked paragraph style {StyleId} to numId {NumId}, abstractNumId {AbstractNumId}, level {Level}",
            styleId, numId, abstractNumId, spec.Level);
        return (numId, abstractNumId, spec.Level);
    }

    public static void SetLevelStyle(
        CommandContext context,
        int abstractNumId,
        int level,
        object levelStyle,
        ILogger logger)
    {
        ListHelpers.ValidateIndentLevel(level);
        var numbering = context.Structure.Numbering;
        if (numbering?.Root == null)
            throw new InvalidCommandException("Document has no numbering definitions");

        var lvl = ListHelpers.GetListLevel(numbering, abstractNumId, level)
            ?? throw new InvalidCommandException($"Level {level} not found in abstractNum {abstractNumId}");

        var styleId = ListHelpers.ParseLevelStyle(levelStyle, out var unlink);
        if (unlink)
        {
            UnlinkLevelStyle(context, abstractNumId, level, lvl);
            logger.LogDebug("Removed paragraph-style link from abstractNum {AbstractNumId}, level {Level}",
                abstractNumId, level);
            return;
        }

        var style = FindParagraphStyle(context, styleId!);
        var numId = ListHelpers.GetOrCreateNumIdForAbstractNum(
            context, abstractNumId, context.IdRegistry, logger);
        LinkStyleToLevel(context, style, styleId!, numId, abstractNumId, level);
    }

    public static void LinkLevelStyles(
        CommandContext context,
        int abstractNumId,
        int numId,
        IEnumerable<LevelFormatSpec> levelFormats)
    {
        foreach (var levelFormat in levelFormats.Where(format => !string.IsNullOrWhiteSpace(format.Style)))
        {
            var style = FindParagraphStyle(context, levelFormat.Style!);
            LinkStyleToLevel(
                context, style, levelFormat.Style!, numId, abstractNumId, levelFormat.Level);
        }
    }

    public static void ClearStyleNumbering(CommandContext context, XElement style, string styleId)
    {
        RemoveLevelAssociations(context.Structure.Numbering, styleId);
        var pPr = style.Element(Namespaces.W + "pPr");
        pPr?.Element(Namespaces.W + "numPr")?.Remove();
        if (pPr != null && !pPr.HasElements)
            pPr.Remove();

        context.Structure.DirtyParts.Add("styles");
        if (context.Structure.Numbering != null)
            context.Structure.DirtyParts.Add("numbering");
    }

    private static void DisableStyleNumbering(CommandContext context, XElement style, string styleId)
    {
        RemoveLevelAssociations(context.Structure.Numbering, styleId);
        SetDirectStyleNumbering(style, 0, null);
        context.Structure.DirtyParts.Add("styles");
        if (context.Structure.Numbering != null)
            context.Structure.DirtyParts.Add("numbering");
    }

    private static void LinkStyleToLevel(
        CommandContext context,
        XElement style,
        string styleId,
        int numId,
        int abstractNumId,
        int level)
    {
        styleId = style.Attribute(Namespaces.W + "styleId")!.Value;
        ListHelpers.ValidateIndentLevel(level, "numbering level");
        var numbering = context.Structure.Numbering!;
        var lvl = ListHelpers.GetListLevel(numbering, abstractNumId, level)
            ?? throw new InvalidCommandException($"Level {level} not found in abstractNum {abstractNumId}");

        var displacedStyleId = lvl.Element(Namespaces.W + "pStyle")?
            .Attribute(Namespaces.W + "val")?.Value;
        if (!string.IsNullOrEmpty(displacedStyleId)
            && !displacedStyleId.Equals(styleId, StringComparison.OrdinalIgnoreCase))
        {
            DisableDirectStyleLinkIfMatches(context, displacedStyleId, abstractNumId, level);
        }

        RemoveLevelAssociations(numbering, styleId);
        SetLevelStyleElement(lvl, styleId);
        SetDirectStyleNumbering(style, numId, level);

        context.Structure.DirtyParts.Add("styles");
        context.Structure.DirtyParts.Add("numbering");
    }

    private static void UnlinkLevelStyle(
        CommandContext context,
        int abstractNumId,
        int level,
        XElement lvl)
    {
        var styleId = lvl.Element(Namespaces.W + "pStyle")?
            .Attribute(Namespaces.W + "val")?.Value;
        lvl.Element(Namespaces.W + "pStyle")?.Remove();
        context.Structure.DirtyParts.Add("numbering");

        if (!string.IsNullOrEmpty(styleId))
        {
            DisableDirectStyleLinkIfMatches(context, styleId, abstractNumId, level);
        }
    }

    private static XElement FindParagraphStyle(CommandContext context, string styleId)
    {
        var styles = context.Structure.Styles
            ?? throw new InvalidCommandException("Document has no styles part");
        var style = StyleHelpers.FindStyleByIdOrName(styles, styleId)
            ?? throw new InvalidCommandException($"Paragraph style '{styleId}' not found");
        var type = style.Attribute(Namespaces.W + "type")?.Value;
        if (type != null && type != "paragraph")
            throw new InvalidCommandException($"Style '{styleId}' is a {type} style, not a paragraph style");
        return style;
    }

    private static void DisableDirectStyleLinkIfMatches(
        CommandContext context,
        string styleId,
        int abstractNumId,
        int level)
    {
        if (context.Structure.Styles == null || context.Structure.Numbering == null)
            return;

        var style = StyleHelpers.FindStyleById(context.Structure.Styles, styleId);
        var effectiveLink = ListHelpers.GetStyleNumberingInfo(context.Structure.Styles, styleId);
        if (style == null || !effectiveLink.HasValue)
            return;

        var num = FindNum(context.Structure.Numbering, effectiveLink.Value.numId);
        if (num == null
            || GetAbstractNumId(num, effectiveLink.Value.numId) != abstractNumId
            || effectiveLink.Value.level != level)
            return;

        SetDirectStyleNumbering(style, 0, null);
        context.Structure.DirtyParts.Add("styles");
    }

    private static bool RemoveLevelAssociations(XDocument? numbering, string styleId)
    {
        if (numbering?.Root == null)
            return false;

        var links = numbering.Root
            .Elements(Namespaces.W + "abstractNum")
            .Elements(Namespaces.W + "lvl")
            .Elements(Namespaces.W + "pStyle")
            .Where(link => string.Equals(
                link.Attribute(Namespaces.W + "val")?.Value,
                styleId,
                StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var link in links)
            link.Remove();
        return links.Count > 0;
    }

    private static void SetLevelStyleElement(XElement lvl, string styleId)
    {
        var pStyle = lvl.Element(Namespaces.W + "pStyle");
        if (pStyle != null)
        {
            pStyle.SetAttributeValue(Namespaces.W + "val", styleId);
            return;
        }

        OoxmlOrder.Insert(lvl, new XElement(Namespaces.W + "pStyle", new XAttribute(Namespaces.W + "val", styleId)),
            OoxmlOrder.NumberingLevel);
    }

    private static void SetDirectStyleNumbering(XElement style, int numId, int? level)
    {
        var pPr = OoxmlOrder.GetOrAdd(style, "pPr", OoxmlOrder.Style);
        var numPr = OoxmlOrder.GetOrAdd(pPr, "numPr", OoxmlOrder.ParagraphProperties);

        numPr.RemoveNodes();
        if (level.HasValue)
        {
            numPr.Add(new XElement(Namespaces.W + "ilvl", new XAttribute(Namespaces.W + "val", level.Value)));
        }
        numPr.Add(new XElement(Namespaces.W + "numId", new XAttribute(Namespaces.W + "val", numId)));
    }

    private static XElement? FindNum(XDocument numbering, int numId) =>
        numbering.Root?.Elements(Namespaces.W + "num")
            .FirstOrDefault(num => num.Attribute(Namespaces.W + "numId")?.Value == numId.ToString());

    private static int GetAbstractNumId(XElement num, int numId)
    {
        var value = num.Element(Namespaces.W + "abstractNumId")?
            .Attribute(Namespaces.W + "val")?.Value;
        if (!int.TryParse(value, out var abstractNumId))
            throw new InvalidCommandException($"numId {numId} has an invalid abstractNumId reference");
        return abstractNumId;
    }
}
