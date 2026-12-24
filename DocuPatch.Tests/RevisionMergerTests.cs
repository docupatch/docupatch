using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Engine.Revisions;
using DocuPatch.Exceptions;

namespace DocuPatch.Tests;

public class RevisionMergerTests
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace W14 = Namespaces.W14;
    private const string Ann = "w:author='Ann' w:date='2026-01-01T00:00:00Z'";

    private static XElement Body(string xml) => XElement.Parse($"<w:body xmlns:w='{W.NamespaceName}' xmlns:w14='{W14.NamespaceName}'>{xml}</w:body>");
    private static string P(int id, string inner) => $"<w:p w14:paraId='{id:X8}'>{inner}</w:p>";
    private static string R(string text, string props = "") => $"<w:r>{(props == "" ? "" : $"<w:rPr>{props}</w:rPr>")}<w:t xml:space='preserve'>{text}</w:t></w:r>";

    private static XElement Merge(XElement original, Action<XElement> edit)
    {
        var before = new XElement(original);
        RevisionResolver.Resolve(before, accept: true);
        var after = new XElement(before);
        edit(after);
        var id = 0x70000000;
        var merger = new RevisionMerger("Claude", new DateTime(2026, 12, 24, 0, 0, 0, DateTimeKind.Utc), 1000, () => (id++).ToString("X8"));
        var merged = merger.Merge(original, before, after);
        Assert.Null(RevisionCheck.Verify(original, after, merged, merger.IsRecorded));
        var ids = merged.Descendants().Where(RevisionResolver.IsChange).Select(e => e.Attribute(W + "id")!.Value).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.DoesNotContain(merged.Descendants(W + "ins"), e => e.Descendants(W + "ins").Any());
        return merged;
    }

    private static XElement Para(XElement body, int id) => body.Descendants(W + "p").Single(p => p.Attribute(W14 + "paraId")?.Value == id.ToString("X8"));
    private static string Joined(IEnumerable<XElement> e) => string.Join("|", e.Select(x => x.Value));

    [Fact]
    public void ReplacingAWordTracksOnlyThatWord()
    {
        var merged = Merge(Body(P(1, R("due within thirty days of receipt")) + P(2, R("other"))),
            b => Para(b, 1).Descendants(W + "t").Single().Value = "due within sixty days of receipt");
        Assert.Equal("thirty", Joined(merged.Descendants(W + "del")));
        Assert.Equal("sixty", Joined(merged.Descendants(W + "ins")));
    }

    [Fact]
    public void OtherPeoplesChangesStayInTheEditedParagraph()
    {
        var original = Body(P(1, R("The ") + $"<w:del w:id='1' {Ann}><w:r><w:delText>big </w:delText></w:r></w:del><w:ins w:id='2' {Ann}>{R("small red ")}</w:ins>" + R("house is old")));
        var merged = Merge(original, b =>
        {
            foreach (var t in Para(b, 1).Descendants(W + "t")) t.Value = t.Value.Replace("red", "blue").Replace("old", "new");
        });
        var ann = merged.Descendants().Where(e => e.Attribute(W + "author")?.Value == "Ann").ToList();
        Assert.Contains(ann, e => e.Value == "big ");
        // Her inserted word that we delete is nested in her insertion, not removed.
        Assert.Contains(ann, e => e.Name == W + "ins" && e.Elements(W + "del").Any(d => d.Value == "red"));
    }

    [Fact]
    public void UntouchedContentIsByteForByteTheSame()
    {
        var original = Body(P(1, $"<w:ins w:id='2' {Ann}>{R("a")}</w:ins><w:proofErr w:type='spellStart'/>{R("b")}") + P(2, R("x")));
        var merged = Merge(original, b => Para(b, 2).Descendants(W + "t").Single().Value = "y");
        Assert.Equal(Para(original, 1).ToString(), Para(merged, 1).ToString());
    }

    [Fact]
    public void FormattingIsAPropertyChangeNotAReplacement()
    {
        var merged = Merge(Body(P(1, R("one ") + R("two"))), b =>
        {
            Para(b, 1).Elements(W + "r").Last().AddFirst(new XElement(W + "rPr", new XElement(W + "b")));
            Para(b, 1).AddFirst(new XElement(W + "pPr", new XElement(W + "jc", new XAttribute(W + "val", "center"))));
        });
        Assert.Empty(merged.Descendants(W + "ins"));
        Assert.Single(merged.Descendants(W + "rPrChange"));
        Assert.Single(merged.Descendants(W + "pPrChange"));
    }

    [Fact]
    public void AddedLinkIsWrittenTheWayWordDoes()
    {
        var merged = Merge(Body(P(1, R("see "))), b => Para(b, 1).Add(new XElement(W + "hyperlink", new XAttribute(W + "anchor", "x"),
            new XElement(W + "r", new XElement(W + "t", "here")))));
        Assert.Equal(W + "hyperlink", merged.Descendants(W + "ins").Single().Parent!.Name);
    }

    [Fact]
    public void FieldIsReplacedWhole()
    {
        string Field(string code) => $"<w:r><w:fldChar w:fldCharType='begin'/></w:r><w:r><w:instrText>{code}</w:instrText></w:r><w:r><w:fldChar w:fldCharType='separate'/></w:r>{R("1")}<w:r><w:fldChar w:fldCharType='end'/></w:r>";
        var merged = Merge(Body(P(1, R("Page ") + Field("PAGE"))), b => Para(b, 1).Descendants(W + "instrText").Single().Value = "NUMPAGES");
        Assert.Equal(3, merged.Descendants(W + "del").SelectMany(d => d.Descendants(W + "fldChar")).Count());
        Assert.Equal(3, merged.Descendants(W + "ins").SelectMany(d => d.Descendants(W + "fldChar")).Count());
    }

    [Fact]
    public void SimpleFieldIsTrackedInItsLongFormOnlyWhenItChanges()
    {
        var original = Body(P(1, R("Figure ") + $"<w:fldSimple w:instr=' SEQ Figure '>{R("1")}</w:fldSimple>" + R(" old")) + P(2, ""));
        var merged = Merge(original, b => Para(b, 1).Descendants(W + "t").Last().Value = " new");
        Assert.Single(merged.Descendants(W + "fldSimple"));
        merged = Merge(original, b => Para(b, 1).Remove());
        Assert.Empty(merged.Descendants(W + "fldSimple"));
        Assert.Equal(" SEQ Figure ", merged.Descendants(W + "delInstrText").Single().Value);
        Assert.All(merged.Descendants(W + "fldChar"), f => Assert.Equal(W + "del", f.Parent!.Parent!.Name));
    }

    [Fact]
    public void AddedContentControlLeavesNothingBehindWhenRejected()
    {
        var merged = Merge(Body(P(1, R("agree "))), b => Para(b, 1).Add(new XElement(W + "sdt", new XElement(W + "sdtPr"),
            new XElement(W + "sdtContent", new XElement(W + "r", new XElement(W + "t", "x"))))));
        Assert.Single(merged.Descendants(W + "customXmlInsRangeStart"));
    }

    [Theory]
    [InlineData(1, 4)]
    [InlineData(4, 1)]
    public void MovingAParagraphPastATableLeavesTheTableUnmarked(int moved, int target)
    {
        var table = $"<w:tbl><w:tblPr/><w:tblGrid><w:gridCol/><w:gridCol/></w:tblGrid><w:tr><w:tc>{P(2, R("a"))}</w:tc><w:tc>{P(3, R("b"))}</w:tc></w:tr></w:tbl>";
        var merged = Merge(Body(P(1, R("one")) + table + P(4, R("four")) + P(5, R("end"))), b =>
        {
            var paragraph = Para(b, moved);
            paragraph.Remove();
            if (target == 4) Para(b, 4).AddAfterSelf(paragraph); else Para(b, 1).AddBeforeSelf(paragraph);
        });
        Assert.Empty(merged.Descendants(W + "tbl").Single().Descendants().Where(e => e.Name.LocalName is "ins" or "del"));
    }

    [Fact]
    public void PlainParagraphInsertedBeforeAListItemRecordsTheItemsFormatting()
    {
        const string item = "<w:pPr><w:numPr><w:ilvl w:val='0'/><w:numId w:val='1'/></w:numPr></w:pPr>";
        var merged = Merge(Body(P(1, item + R("one")) + P(2, item + R("two")) + P(3, R("end"))), b =>
        {
            Para(b, 1).AddAfterSelf(new XElement(W + "p", new XAttribute(W14 + "paraId", 7.ToString("X8")), new XElement(W + "r", new XElement(W + "t", "new"))));
            Para(b, 2).AddAfterSelf(new XElement(W + "p", new XAttribute(W14 + "paraId", 8.ToString("X8")), new XElement(W + "r", new XElement(W + "t", "new"))));
        });
        var record = Assert.Single(merged.Descendants(W + "pPrChange"));
        Assert.Equal("00000007", record.Parent!.Parent!.Attribute(W14 + "paraId")!.Value);
        Assert.Equal("1", record.Descendants(W + "numId").Single().Attribute(W + "val")!.Value);
        Assert.Same(record, record.Parent.Elements().Last());
    }

    [Fact]
    public void ChangeInsideATextBoxIsRefused()
    {
        var original = Body(P(1, $"<w:r><w:pict><w:txbxContent>{P(9, R("box"))}</w:txbxContent></w:pict></w:r>"));
        var ex = Assert.Throws<DocuPatchException>(() => Merge(original, b => Para(b, 9).Descendants(W + "t").Single().Value = "new"));
        Assert.Equal("CHANGE_NOT_TRACKABLE", ex.ErrorCode);
    }

    [Fact]
    public void MarkersOfDeletedTextStayAndNewCommentMarkersAreNotTracked()
    {
        var merged = Merge(Body(P(1, $"<w:bookmarkStart w:id='1' w:name='b'/>{R("gone")}<w:bookmarkEnd w:id='1'/>{R(" stays")}")), b =>
        {
            Para(b, 1).Elements().Take(3).Remove();
            Para(b, 1).Add(new XElement(W + "r", new XElement(W + "commentReference", new XAttribute(W + "id", 7))));
        });
        Assert.Single(merged.Descendants(W + "bookmarkStart"));
        Assert.Empty(merged.Descendants(W + "ins"));
    }

    [Fact]
    public void SecondFormattingChangeOnPendingOneIsRefused()
    {
        var original = Body(P(1, $"<w:r><w:rPr><w:b/><w:rPrChange w:id='1' {Ann}><w:rPr/></w:rPrChange></w:rPr><w:t>x</w:t></w:r>"));
        var ex = Assert.Throws<DocuPatchException>(() => Merge(original, b => b.Descendants(W + "rPr").First().Add(new XElement(W + "i"))));
        Assert.Equal("PENDING_CHANGE_CONFLICT", ex.ErrorCode);
    }

    [Fact]
    public void RandomEditsAlwaysAcceptAndRejectCleanly()
    {
        var saved = 0;
        Parallel.For(0, 1500, new ParallelOptions { MaxDegreeOfParallelism = 4 }, seed =>
        {
            var random = new Random(seed);
            var next = 1;
            string Word() => new[] { "alpha", "beta", "gamma", "delta", "the", "a", "10%" }[random.Next(7)];
            string Text() => string.Join(" ", Enumerable.Range(0, random.Next(1, 7)).Select(_ => Word())) + " ";
            int rev = 1;
            string Inline() => string.Concat(Enumerable.Range(0, random.Next(0, 5)).Select(_ => random.Next(8) switch
            {
                0 => $"<w:ins w:id='{rev++}' {Ann}>{R(Text())}</w:ins>",
                1 => $"<w:del w:id='{rev++}' {Ann}><w:r><w:delText xml:space='preserve'>{Text()}</w:delText></w:r></w:del>",
                2 => $"<w:hyperlink w:anchor='x'>{R(Text())}</w:hyperlink>",
                3 => R(Text(), "<w:b/>"),
                _ => R(Text())
            }));
            string Mark() => random.Next(10) == 0 ? $"<w:pPr><w:rPr><w:ins w:id='{rev++}' {Ann}/></w:rPr></w:pPr>" : "";
            string Para1() => P(next++, Mark() + Inline());
            string Table() => $"<w:tbl><w:tblPr/><w:tblGrid><w:gridCol/><w:gridCol/></w:tblGrid>{string.Concat(Enumerable.Range(0, random.Next(1, 4)).Select(_ => $"<w:tr w14:paraId='{next++:X8}'><w:tc>{P(next++, Inline())}</w:tc><w:tc>{P(next++, Inline())}</w:tc></w:tr>"))}</w:tbl>";
            var original = Body(string.Concat(Enumerable.Range(0, random.Next(2, 7)).Select(_ => random.Next(5) == 0 ? Table() + Para1() : Para1())) + P(next++, "") + "<w:sectPr/>");
            try
            {
                Merge(original, b =>
                {
                    for (var n = random.Next(1, 5); n > 0; n--)
                    {
                        var paragraphs = b.Descendants(W + "p").ToList();
                        var p = paragraphs[random.Next(paragraphs.Count)];
                        var texts = p.Descendants(W + "t").ToList();
                        var rows = b.Descendants(W + "tr").ToList();
                        switch (random.Next(8))
                        {
                            case 0 when texts.Count > 0: texts[random.Next(texts.Count)].Value = Text(); break;
                            case 1 when texts.Count > 0: texts[random.Next(texts.Count)].Parent!.Remove(); break;
                            case 2: p.Add(XElement.Parse(R(Text()).Replace("<w:r>", $"<w:r xmlns:w='{W.NamespaceName}'>"))); break;
                            case 3: p.AddAfterSelf(new XElement(W + "p", new XAttribute(W14 + "paraId", (next++).ToString("X8")), new XElement(W + "r", new XElement(W + "t", Text())))); break;
                            case 4 when p.Parent == b && b.Elements(W + "p").Count() > 2 && p.ElementsAfterSelf().First().Name == W + "p": p.Remove(); break;
                            case 5 when rows.Count > 0:
                                var row = rows[random.Next(rows.Count)];
                                var copy = new XElement(row);
                                foreach (var e in copy.DescendantsAndSelf().Where(e => e.Attribute(W14 + "paraId") != null)) e.SetAttributeValue(W14 + "paraId", (next++).ToString("X8"));
                                row.AddAfterSelf(copy); break;
                            case 6 when rows.Count > 0:
                                var gone = rows[random.Next(rows.Count)];
                                if (gone.Parent!.Elements(W + "tr").Count() > 1) gone.Remove(); break;
                            case 7 when p.Elements(W + "r").FirstOrDefault() is { } run:
                                run.Element(W + "rPr")?.Remove(); run.AddFirst(new XElement(W + "rPr", new XElement(W + "i"))); break;
                        }
                    }
                });
                Interlocked.Increment(ref saved);
            }
            catch (Exception e) { throw new Exception($"seed {seed}: {e.Message}", e); }
        });
        Assert.Equal(1500, saved);
    }
}
