using System.Globalization;
using System.Xml.Linq;

namespace DocuPatch.Engine;

/// <summary>
/// Writes the save bookkeeping in docProps/core.xml the way Word does: the last-modified time and the
/// revision (save) count. DocuPatch does not know the user's Office name, so cp:lastModifiedBy is not touched.
/// </summary>
internal static class CorePropertyStamp
{
    internal static readonly XNamespace Cp = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
    internal static readonly XNamespace DcTerms = "http://purl.org/dc/terms/";
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    /// <summary>Records a save at <paramref name="utcNow"/>: dcterms:modified is set and cp:revision counts up by one.</summary>
    public static void StampSave(XElement core, DateTime utcNow)
    {
        SetDate(core, DcTerms + "modified", utcNow);
        SetValue(core, Cp + "revision", NextRevision(core).ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>The revision number the next save records: the current one plus one, or 1 when it is missing or unreadable.</summary>
    public static int NextRevision(XElement core) =>
        int.TryParse(core.Element(Cp + "revision")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n < int.MaxValue
            ? n + 1
            : 1;

    /// <summary>Sets a W3CDTF date property (dcterms:created or dcterms:modified) to a UTC time.</summary>
    public static void SetDate(XElement core, XName name, DateTime utc)
    {
        var element = SetValue(core, name, utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        if (core.GetNamespaceOfPrefix("xsi") == null)
            core.Add(new XAttribute(XNamespace.Xmlns + "xsi", Xsi));
        if (core.GetNamespaceOfPrefix("dcterms") == null)
            core.Add(new XAttribute(XNamespace.Xmlns + "dcterms", DcTerms));
        element.SetAttributeValue(Xsi + "type", "dcterms:W3CDTF");
    }

    public static XElement SetValue(XElement core, XName name, string value)
    {
        var element = core.Element(name);
        if (element == null)
        {
            element = new XElement(name);
            core.Add(element);
        }
        element.Value = value;
        return element;
    }
}
