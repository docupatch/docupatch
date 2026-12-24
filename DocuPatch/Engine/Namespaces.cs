using System.Xml;
using System.Xml.Linq;

namespace DocuPatch.Engine;

/// <summary>
/// XML namespace constants for Word documents.
/// </summary>
public static class Namespaces
{
    public static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    public static readonly XNamespace W14 = "http://schemas.microsoft.com/office/word/2010/wordml";
    public static readonly XNamespace W15 = "http://schemas.microsoft.com/office/word/2012/wordml";
    public static readonly XNamespace W16 = "http://schemas.microsoft.com/office/word/2018/wordml";
    public static readonly XNamespace W16cid = "http://schemas.microsoft.com/office/word/2016/wordml/cid";
    public static readonly XNamespace W16cex = "http://schemas.microsoft.com/office/word/2018/wordml/cex";
    public static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    public static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    public static readonly XNamespace Wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    public static readonly XNamespace Wp14 = "http://schemas.microsoft.com/office/word/2010/wordprocessingDrawing";
    public static readonly XNamespace Pic = "http://schemas.openxmlformats.org/drawingml/2006/picture";
    public static readonly XNamespace M = "http://schemas.openxmlformats.org/officeDocument/2006/math";
    public static readonly XNamespace Mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";
    public static readonly XNamespace Wpc = "http://schemas.microsoft.com/office/word/2010/wordprocessingCanvas";
    public static readonly XNamespace Wps = "http://schemas.microsoft.com/office/word/2010/wordprocessingShape";
    public static readonly XNamespace Wpg = "http://schemas.microsoft.com/office/word/2010/wordprocessingGroup";
    public static readonly XNamespace Wpi = "http://schemas.microsoft.com/office/word/2010/wordprocessingInk";
    public static readonly XNamespace Wne = "http://schemas.microsoft.com/office/word/2006/wordml";
    public static readonly XNamespace Wml = "http://schemas.microsoft.com/office/word/2003/wordml";
    
    // Package relationship types
    public static class RelationshipTypes
    {
        public const string Document = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument";
        public const string Styles = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles";
        public const string Settings = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/settings";
        public const string Numbering = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/numbering";
        public const string Header = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/header";
        public const string Footer = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/footer";
        public const string Comments = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/comments";
        public const string Footnotes = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/footnotes";
        public const string Endnotes = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/endnotes";
        public const string Theme = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/theme";
        public const string Image = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/image";
        public const string Hyperlink = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink";
        public const string CommentsExtended = "http://schemas.microsoft.com/office/2011/relationships/commentsExtended";
        public const string CommentsIds = "http://schemas.microsoft.com/office/2016/09/relationships/commentsIds";
        public const string CommentsExtensible = "http://schemas.microsoft.com/office/2018/08/relationships/commentsExtensible";

        /// <summary>The DocumentStructure.CommentMetadata key for a comment metadata relationship type.</summary>
        public static string CommentMetadataKey(string type) => type switch
        {
            CommentsExtended => "commentsExtended",
            CommentsIds => "commentsIds",
            CommentsExtensible => "commentsExtensible",
            _ => throw new ArgumentException($"Not a comment metadata relationship type: {type}", nameof(type))
        };
    }

    // Content types
    public static class ContentTypes
    {
        public const string Document = "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml";
        public const string Header = "application/vnd.openxmlformats-officedocument.wordprocessingml.header+xml";
        public const string Footer = "application/vnd.openxmlformats-officedocument.wordprocessingml.footer+xml";
        public const string Styles = "application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml";
        public const string Settings = "application/vnd.openxmlformats-officedocument.wordprocessingml.settings+xml";
        public const string Numbering = "application/vnd.openxmlformats-officedocument.wordprocessingml.numbering+xml";
        public const string Comments = "application/vnd.openxmlformats-officedocument.wordprocessingml.comments+xml";
        public const string CommentsExtended = "application/vnd.openxmlformats-officedocument.wordprocessingml.commentsExtended+xml";
        public const string Footnotes = "application/vnd.openxmlformats-officedocument.wordprocessingml.footnotes+xml";
        public const string Endnotes = "application/vnd.openxmlformats-officedocument.wordprocessingml.endnotes+xml";
        public const string Theme = "application/vnd.openxmlformats-officedocument.theme+xml";
    }

    /// <summary>
    /// Common namespace manager for XPath queries (if needed).
    /// </summary>
    public static XmlNamespaceManager CreateNamespaceManager()
    {
        var nsm = new XmlNamespaceManager(new System.Xml.NameTable());
        nsm.AddNamespace("w", W.NamespaceName);
        nsm.AddNamespace("w14", W14.NamespaceName);
        nsm.AddNamespace("r", R.NamespaceName);
        nsm.AddNamespace("a", A.NamespaceName);
        nsm.AddNamespace("wp", Wp.NamespaceName);
        nsm.AddNamespace("pic", Pic.NamespaceName);
        return nsm;
    }
}
