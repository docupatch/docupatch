using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Engine.Revisions;

namespace DocuPatch.Tests;

public class RevisionResolverTests
{
    private static readonly XNamespace W = Namespaces.W;
    private const string A = "w:id='1' w:author='Ann' w:date='2026-01-01T00:00:00Z'";
    private const string B = "w:id='2' w:author='Bob' w:date='2026-01-01T00:00:00Z'";

    private static XElement Body(string xml) => XElement.Parse($"<w:body xmlns:w='{W.NamespaceName}'>{xml}</w:body>");
    private static string R(string text) => $"<w:r><w:t>{text}</w:t></w:r>";
    private static string D(string text) => $"<w:r><w:delText>{text}</w:delText></w:r>";
    private static string[] Text(XElement body) =>
        body.Descendants(W + "p").Select(p => string.Concat(p.Descendants(W + "t").Select(t => t.Value))).ToArray();

    private static string[] Run(string xml, bool accept, Func<XElement, bool>? select = null)
    {
        var body = Body(xml);
        RevisionResolver.Resolve(body, accept, select);
        if (select == null)
        {
            Assert.Empty(RevisionResolver.Changes(body));
            Assert.Empty(body.Descendants(W + "delText"));
        }
        return Text(body);
    }

    [Theory]
    [InlineData(true, "a new z")]
    [InlineData(false, "a old z")]
    public void InlineChanges(bool accept, string expected) =>
        Assert.Equal([expected], Run($"<w:p>{R("a ")}<w:del {A}>{D("old")}</w:del><w:ins {A}>{R("new")}</w:ins>{R(" z")}</w:p>", accept));

    [Theory]
    [InlineData(true, "keep")]
    [InlineData(false, "")]
    public void DeletionInsideAnotherAuthorsInsertion(bool accept, string expected) =>
        Assert.Equal([expected], Run($"<w:p><w:ins {A}>{R("keep")}<w:del {B}>{D("gone")}</w:del></w:ins></w:p>", accept));

    [Fact]
    public void FilterRejectsOnlyOneAuthor()
    {
        var body = Body($"<w:p><w:ins {A}>{R("keep")}<w:del {B}>{D("gone")}</w:del></w:ins></w:p>");
        RevisionResolver.Resolve(body, accept: false, e => e.Attribute(W + "author")?.Value == "Bob");
        Assert.Equal(["keepgone"], Text(body));
        Assert.Equal("Ann", Assert.Single(RevisionResolver.Changes(body)).Attribute(W + "author")!.Value);
    }

    [Fact]
    public void InsertedParagraph()
    {
        var xml = $"<w:p>{R("one")}</w:p><w:p><w:pPr><w:rPr><w:ins {A}/></w:rPr></w:pPr><w:ins {A}>{R("new")}</w:ins></w:p><w:p>{R("two")}</w:p>";
        Assert.Equal(["one", "new", "two"], Run(xml, true));
        Assert.Equal(["one", "two"], Run(xml, false));
    }

    [Fact]
    public void DeletedMarkJoinsNextParagraphAndKeepsItsProperties()
    {
        var body = Body($"<w:p><w:pPr><w:jc w:val='left'/><w:rPr><w:del {A}/></w:rPr></w:pPr>{R("a")}</w:p><w:p><w:pPr><w:jc w:val='center'/></w:pPr>{R("b")}</w:p>");
        RevisionResolver.Resolve(body, true);
        Assert.Equal(["ab"], Text(body));
        Assert.Equal("center", body.Descendants(W + "jc").Single().Attribute(W + "val")!.Value);
    }

    [Fact]
    public void ParagraphInsertedBeforeTableAndAtCellEnd()
    {
        var added = $"<w:p><w:pPr><w:rPr><w:ins {A}/></w:rPr></w:pPr><w:ins {A}>{R("new")}</w:ins></w:p>";
        var table = $"<w:tbl><w:tr><w:tc><w:p>{R("c")}</w:p>{added}</w:tc></w:tr></w:tbl>";
        Assert.Equal(["x", "c", "y"], Run($"<w:p>{R("x")}</w:p>{added}{table}<w:p>{R("y")}</w:p>", false));
    }

    [Fact]
    public void RowsAndWholeTable()
    {
        string Row(string mark, string text) => $"<w:tr><w:trPr>{mark}</w:trPr><w:tc><w:p>{R(text)}</w:p></w:tc></w:tr>";
        var xml = $"<w:tbl>{Row("", "a")}{Row($"<w:ins {A}/>", "b")}{Row($"<w:del {A}/>", "c")}</w:tbl><w:p/>";
        Assert.Equal(["a", "b", ""], Run(xml, true));
        Assert.Equal(["a", "c", ""], Run(xml, false));

        var body = Body($"<w:p/><w:tbl>{Row($"<w:ins {A}/>", "b")}</w:tbl><w:p/>");
        RevisionResolver.Resolve(body, false);
        Assert.Empty(body.Descendants(W + "tbl"));
    }

    [Fact]
    public void PropertyChangeRestoresOldValuesAndKeepsUnrecordedOnes()
    {
        var xml = $"<w:p><w:pPr><w:jc w:val='right'/><w:rPr><w:b/></w:rPr><w:sectPr/><w:pPrChange {A}><w:pPr><w:pStyle w:val='Old'/></w:pPr></w:pPrChange></w:pPr>" +
                  $"<w:r><w:rPr><w:b/><w:rPrChange {A}><w:rPr/></w:rPrChange></w:rPr><w:t>x</w:t></w:r></w:p>";
        var body = Body(xml);
        RevisionResolver.Resolve(body, false);
        Assert.Equal(["pStyle", "rPr", "sectPr"], body.Descendants(W + "pPr").Single().Elements().Select(e => e.Name.LocalName));
        Assert.Null(body.Descendants(W + "r").Single().Element(W + "rPr"));

        body = Body(xml);
        RevisionResolver.Resolve(body, true);
        Assert.Equal("right", body.Descendants(W + "jc").Single().Attribute(W + "val")!.Value);
        Assert.NotNull(body.Descendants(W + "r").Single().Element(W + "rPr")!.Element(W + "b"));
    }

    [Fact]
    public void MovesLeaveNoRangeMarkers()
    {
        var xml = $"<w:p><w:moveFromRangeStart w:id='5' w:name='m'/><w:moveFrom {A}>{R("x")}</w:moveFrom><w:moveFromRangeEnd w:id='5'/>{R("1")}</w:p>" +
                  $"<w:p>{R("2")}<w:moveToRangeStart w:id='6' w:name='m'/><w:moveTo {A}>{R("x")}</w:moveTo><w:moveToRangeEnd w:id='6'/></w:p>";
        Assert.Equal(["1", "2x"], Run(xml, true));
        Assert.Equal(["x1", "2"], Run(xml, false));
        var body = Body(xml);
        RevisionResolver.Resolve(body, true);
        Assert.DoesNotContain(body.Descendants(), e => e.Name.LocalName.Contains("Range"));
    }

    [Fact]
    public void RejectedLinkLeavesNoEmptyHyperlinkAndDeletedFieldCodeIsRestored()
    {
        var body = Body($"<w:p><w:hyperlink w:anchor='q'><w:ins {A}>{R("link")}</w:ins></w:hyperlink><w:del {A}><w:r><w:delInstrText>PAGE</w:delInstrText></w:r></w:del></w:p>");
        RevisionResolver.Resolve(body, false);
        Assert.Empty(body.Descendants(W + "hyperlink"));
        Assert.Equal("PAGE", body.Descendants(W + "instrText").Single().Value);
    }
}
