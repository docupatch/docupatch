using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Commands.List;
using DocuPatch.Engine;
using DocuPatch.Models;

namespace DocuPatch.Tests;

/// <summary>The copy command: exact duplicates of paragraphs, tables, and blocks with fresh identities.</summary>
public class CopyCommandTests
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace W14 = Namespaces.W14;

    /// <summary>
    /// An appendix: heading, a paragraph with bold text, a numbered list, a shaded table with a merged
    /// row, and a closing paragraph. Returns the fixture with the appendix after an intro paragraph.
    /// </summary>
    private static EditFixture Appendix()
    {
        var fixture = new EditFixture();
        fixture.Edit(
            new { p = "Intro", after = "last" },
            new { h1 = "Appendix A-1", after = "PREV" },
            new { p = "Inspect **Pump 1** carefully", after = "PREV" },
            new { numbered = new[] { "Check Pump 1", "Test Pump 1" }, after = "PREV" },
            new { table = new[] { new[] { "Item", "Value" }, new[] { "Pump 1", "OK" }, new[] { "Notes", "" } }, after = "PREV" });
        var rows = fixture.RowIds();
        fixture.Edit(
            new { edit_cell = $"{rows[0]}[0]", shading = "#D9D9D9", borders = "double" },
            new { merge_cells = rows[2], start = 0, count = 2 },
            new { p = "End of A-1", after = rows[0] });
        return fixture;
    }

    private static XDocument Document(EditFixture fixture) => fixture.Read("word/document.xml");

    private static List<XElement> BodyBlocks(EditFixture fixture) =>
        Document(fixture).Root!.Element(W + "body")!.Elements().Where(e => e.Name != W + "sectPr").ToList();

    /// <summary>The element's XML with paragraph/row identity removed, for comparing a copy with its original.</summary>
    private static string WithoutIds(XElement element)
    {
        var clone = new XElement(element);
        foreach (var node in clone.DescendantsAndSelf())
        {
            node.Attribute(W14 + "paraId")?.Remove();
            node.Attribute(W14 + "textId")?.Remove();
        }
        return clone.ToString(SaveOptions.DisableFormatting);
    }

    private static void AssertUniqueParaIds(EditFixture fixture)
    {
        var ids = Document(fixture).Descendants().Select(e => e.Attribute(W14 + "paraId")?.Value).OfType<string>().ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    private static Dictionary<string, string> DisplayNumbers(EditFixture fixture)
    {
        var structure = new DocumentStructure
        {
            Document = Document(fixture),
            Styles = fixture.Read("word/styles.xml"),
            Numbering = fixture.Read("word/numbering.xml"),
            FilePath = fixture.Path
        };
        var byId = new ListNumberCalculator(structure).GetAllListNumbers();
        return structure.Document.Descendants(W + "p")
            .Where(p => byId.ContainsKey(p.Attribute(W14 + "paraId")!.Value))
            .GroupBy(p => p.Value)
            .ToDictionary(g => g.Key, g => string.Join(",", g.Select(p => byId[p.Attribute(W14 + "paraId")!.Value].DisplayNumber)));
    }

    [Fact]
    public void Paragraph_CopyKeepsFormattingAndGetsNewIds()
    {
        using var fixture = Appendix();
        var sourceId = fixture.ParagraphId("Inspect Pump 1 carefully");
        var before = WithoutIds(fixture.Paragraph("Inspect Pump 1 carefully"));

        var result = fixture.Edit(new { copy = sourceId, after = fixture.ParagraphId("Intro") });

        var copies = Document(fixture).Descendants(W + "p").Where(p => p.Value == "Inspect Pump 1 carefully").ToList();
        Assert.Equal(2, copies.Count);
        Assert.All(copies, p => Assert.Equal(before, WithoutIds(p)));
        Assert.NotEqual(copies[0].Attribute(W14 + "paraId")!.Value, copies[1].Attribute(W14 + "paraId")!.Value);
        Assert.Contains(copies[0].Attribute(W14 + "paraId")!.Value, result);
        Assert.Equal(sourceId, copies[1].Attribute(W14 + "paraId")!.Value); // the original is untouched
        AssertUniqueParaIds(fixture);
    }

    [Fact]
    public void Block_CopiesAreExactDuplicatesWithPerCopyText()
    {
        using var fixture = Appendix();
        var blocks = BodyBlocks(fixture);
        var first = blocks.FindIndex(b => b.Value == "Appendix A-1");
        var last = blocks.FindIndex(b => b.Value == "End of A-1");
        var original = blocks.Skip(first).Take(last - first + 1).Select(WithoutIds).ToList();

        fixture.Edit(new
        {
            copy = fixture.ParagraphId("Appendix A-1"),
            through = fixture.ParagraphId("End of A-1"),
            after = fixture.ParagraphId("End of A-1"),
            replacements = new[]
            {
                new Dictionary<string, string> { ["A-1"] = "A-2", ["Pump 1"] = "Pump 2" },
                new Dictionary<string, string> { ["A-1"] = "A-3", ["Pump 1"] = "Pump 3" }
            }
        });

        var after = BodyBlocks(fixture);
        var size = original.Count;
        for (var copy = 1; copy <= 2; copy++)
        {
            var expected = original.Select(xml => xml.Replace("A-1", $"A-{copy + 1}").Replace("Pump 1", $"Pump {copy + 1}")).ToList();
            var actual = after.Skip(first + copy * size).Take(size).Select(WithoutIds).ToList();
            // Numbered items get their own list instance (numId) in each copy; everything else is identical.
            var (e, a) = (StripNumIds(expected), StripNumIds(actual));
            for (var i = 0; i < e.Count; i++)
                if (e[i] != a[i])
                {
                    var at = Enumerable.Range(0, Math.Min(e[i].Length, a[i].Length)).FirstOrDefault(k => e[i][k] != a[i][k]);
                    Assert.Fail($"copy {copy} element {i} differs at {at}:\nexpected …{e[i][Math.Max(0, at - 200)..Math.Min(e[i].Length, at + 200)]}\nactual   …{a[i][Math.Max(0, at - 200)..Math.Min(a[i].Length, at + 200)]}");
                }
        }
        Assert.Equal(original, after.Skip(first).Take(size).Select(WithoutIds).ToList());
        AssertUniqueParaIds(fixture);

        // The document still opens for editing: no duplicate or missing IDs.
        fixture.Edit(new { edit = fixture.ParagraphId("End of A-3"), text = "End of A-3." });
        Assert.Contains("Pump 3", fixture.Explore());
    }

    private static List<string> StripNumIds(List<string> xml) =>
        xml.Select(x => System.Text.RegularExpressions.Regex.Replace(x, "<numId [^>]*/>", "<numId/>")).ToList();

    [Fact]
    public void Lists_StartingInTheBlock_RestartInEachCopy_OthersContinue()
    {
        using var fixture = Appendix();
        fixture.Edit(new { copy = fixture.ParagraphId("Appendix A-1"), through = fixture.ParagraphId("End of A-1"), after = "last", count = 2 });

        var numbers = DisplayNumbers(fixture);
        Assert.Equal("1.,1.,1.", numbers["Check Pump 1"]);
        Assert.Equal("2.,2.,2.", numbers["Test Pump 1"]);
    }

    [Fact]
    public void Lists_ContinueLists_KeepsCounting()
    {
        using var fixture = Appendix();
        fixture.Edit(new
        {
            copy = fixture.ParagraphId("Check Pump 1"), through = fixture.ParagraphId("Test Pump 1"),
            after = fixture.ParagraphId("Test Pump 1"), continue_lists = true
        });

        Assert.Equal("1.,3.", DisplayNumbers(fixture)["Check Pump 1"]);
    }

    [Fact]
    public void Lists_BegunBeforeTheBlock_ContinueInTheCopy()
    {
        using var fixture = Appendix();
        fixture.Edit(new { copy = fixture.ParagraphId("Test Pump 1"), after = fixture.ParagraphId("Test Pump 1") });

        Assert.Equal("2.,3.", DisplayNumbers(fixture)["Test Pump 1"]);
    }

    /// <summary>Intro, numbered Alpha/Beta/Gamma, Outro.</summary>
    private static EditFixture AlphaList()
    {
        var fixture = new EditFixture();
        fixture.Edit(
            new { p = "Intro", after = "last" },
            new { numbered = new[] { "Alpha", "Beta", "Gamma" }, after = "PREV" },
            new { p = "Outro", after = "PREV" });
        return fixture;
    }

    [Theory]
    [InlineData("before-alpha", "1.,4.", "2.,5.", "3.,6.")]   // next to its list: joins it, as a paste does
    [InlineData("after-beta", "1.", "2.", "3.,4.")]          // copy of Alpha placed after Beta joins: 1,2,3,4
    [InlineData("before-intro", "1.,1.", "2.,2.", "3.,3.")]  // away from the list: restarts, original unchanged
    public void Lists_OriginalNumbersNeverChangeUnexpectedly(string scenario, string alpha, string beta, string gamma)
    {
        using var fixture = AlphaList();
        object command = scenario switch
        {
            "before-alpha" => new { copy = fixture.ParagraphId("Alpha"), through = fixture.ParagraphId("Gamma"), before = fixture.ParagraphId("Alpha") },
            "after-beta" => new { copy = fixture.ParagraphId("Alpha"), after = fixture.ParagraphId("Beta"), replacements = new[] { new Dictionary<string, string> { ["Alpha"] = "Gamma" } } },
            "before-intro" => new { copy = fixture.ParagraphId("Alpha"), through = fixture.ParagraphId("Gamma"), before = fixture.ParagraphId("Intro") },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        fixture.Edit(command);

        var numbers = DisplayNumbers(fixture);
        Assert.Equal(alpha, numbers["Alpha"]);
        Assert.Equal(beta, numbers["Beta"]);
        Assert.Equal(gamma, numbers["Gamma"]);
    }

    [Fact]
    public void Lists_SectionCopiedRightAfterItsLastItem_Restarts()
    {
        using var fixture = new EditFixture();
        fixture.Edit(
            new { h2 = "Pump 1", after = "last" },
            new { numbered = new[] { "Inspect Pump 1", "Test Pump 1", "Sign Pump 1" }, after = "PREV" });

        fixture.Edit(new
        {
            copy = fixture.ParagraphId("Pump 1"), through = fixture.ParagraphId("Sign Pump 1"), after = fixture.ParagraphId("Sign Pump 1"),
            replacements = new[] { new Dictionary<string, string> { ["Pump 1"] = "Pump 2" }, new Dictionary<string, string> { ["Pump 1"] = "Pump 3" } }
        });

        var numbers = DisplayNumbers(fixture);
        foreach (var pump in new[] { 1, 2, 3 })
        {
            Assert.Equal("1.", numbers[$"Inspect Pump {pump}"]);
            Assert.Equal("3.", numbers[$"Sign Pump {pump}"]);
        }
    }

    [Fact]
    public void Lists_RestartedCopyBeforeLaterItems_LeavesThoseItemsNumbered()
    {
        using var fixture = AlphaList();
        // Copy Alpha alone to before Intro: Beta and Gamma, which continue Alpha's list, keep 2 and 3.
        fixture.Edit(new { copy = fixture.ParagraphId("Alpha"), before = fixture.ParagraphId("Intro") });

        var numbers = DisplayNumbers(fixture);
        Assert.Equal("1.,1.", numbers["Alpha"]);
        Assert.Equal("2.", numbers["Beta"]);
        Assert.Equal("3.", numbers["Gamma"]);
    }

    [Fact]
    public void Prev_AfterABlockEndingInAContentControlWithATextBox_StaysAtBlockLevel()
    {
        using var fixture = AlphaList();
        var outro = fixture.ParagraphId("Outro");
        fixture.Rewrite("word/document.xml", document =>
        {
            var paragraph = document.Descendants(W + "p").Single(p => p.Attribute(W14 + "paraId")?.Value == outro);
            XNamespace v = "urn:schemas-microsoft-com:vml";
            paragraph.Add(new XElement(W + "r", new XElement(W + "pict", new XElement(v + "shape", new XAttribute("id", "_x0000_s1030"),
                new XElement(v + "textbox", new XElement(W + "txbxContent",
                    new XElement(W + "p", new XAttribute(W14 + "paraId", "1A2B3C4D"), new XAttribute(W14 + "textId", "1A2B3C4E"),
                        new XElement(W + "r", new XElement(W + "t", "BoxText")))))))));
            var sdt = new XElement(W + "sdt", new XElement(W + "sdtPr", new XElement(W + "id", new XAttribute(W + "val", "123"))),
                new XElement(W + "sdtContent"));
            paragraph.AddBeforeSelf(sdt);
            paragraph.Remove();
            sdt.Element(W + "sdtContent")!.Add(paragraph);
        });

        fixture.Edit(
            new { copy = fixture.ParagraphId("Gamma"), through = outro, after = outro },
            new { p = "AfterCopy", after = "PREV" });

        var after = Document(fixture).Descendants(W + "p").Single(p => p.Value == "AfterCopy");
        Assert.Equal(W + "body", after.Parent!.Name);
        var shapeIds = Document(fixture).Descendants().Where(e => e.Name.LocalName == "shape").Select(e => e.Attribute("id")!.Value).ToList();
        Assert.Equal(2, shapeIds.Distinct().Count());
    }

    [Fact]
    public void CommentStartingBeforeTheBlock_CoversTheCopiedText()
    {
        using var fixture = AlphaList();
        var outro = fixture.ParagraphId("Outro");
        fixture.Edit(new { add_comment = outro, text = "Spans", author = "Reviewer" });
        fixture.Rewrite("word/document.xml", document =>
        {
            var start = document.Descendants(W + "commentRangeStart").Single();
            start.Remove();
            document.Descendants(W + "p").Single(p => p.Value == "Gamma").AddFirst(start);
        });

        fixture.Edit(new { copy = outro, after = outro });

        var copyParagraph = Document(fixture).Descendants(W + "p").Last(p => p.Value == "Outro");
        var copiedId = copyParagraph.Descendants(W + "commentReference").Single().Attribute(W + "id")!.Value;
        Assert.Contains(Document(fixture).Descendants(W + "commentRangeStart"), e => e.Attribute(W + "id")!.Value == copiedId);
    }

    [Fact]
    public void Cell_EndingInAMarker_StillNeedsItsFinalParagraph()
    {
        using var fixture = Appendix();
        var cell = Document(fixture).Descendants(W + "tc").First();
        var last = cell.Elements(W + "p").Last().Attribute(W14 + "paraId")!.Value;
        fixture.Rewrite("word/document.xml", document =>
        {
            var tc = document.Descendants(W + "tc").First();
            tc.Add(new XElement(W + "bookmarkStart", new XAttribute(W + "id", "77"), new XAttribute(W + "name", "cellmark")),
                new XElement(W + "bookmarkEnd", new XAttribute(W + "id", "77")));
        });

        fixture.EditFails("final paragraph", new { copy = fixture.RowIds()[0], after = last });
    }

    [Fact]
    public void Table_IsCopiedByItsFirstRow_AndOtherRowsAreRefused()
    {
        using var fixture = Appendix();
        var rows = fixture.RowIds();
        fixture.Edit(new { copy = rows[0], before = fixture.ParagraphId("Intro") });

        var tables = Document(fixture).Descendants(W + "tbl").ToList();
        Assert.Equal(2, tables.Count);
        Assert.Equal(WithoutIds(tables[1]), WithoutIds(tables[0]));

        fixture.EditFails("copy takes a whole table", new { copy = rows[1], after = "last" });
    }

    [Fact]
    public void Count_PlacesCopiesInOrder_AndPrevFollowsTheLastCopy()
    {
        using var fixture = Appendix();
        fixture.Edit(
            new { copy = fixture.ParagraphId("Intro"), after = fixture.ParagraphId("Intro"), replacements = new[] { new Dictionary<string, string> { ["Intro"] = "Second" }, new Dictionary<string, string> { ["Intro"] = "Third" } } },
            new { p = "Fourth", after = "PREV" });

        var texts = BodyBlocks(fixture).Select(b => b.Value).Where(t => t.Length > 0).Take(4).ToList();
        Assert.Equal(["Intro", "Second", "Third", "Fourth"], texts);
    }

    [Fact]
    public void RepeatedCopies_ToOneDestination_KeepCommandOrder()
    {
        using var fixture = Appendix();
        var intro = fixture.ParagraphId("Intro");
        var end = fixture.ParagraphId("End of A-1");
        fixture.Edit(
            new { copy = end, after = intro },
            new { copy = intro, after = intro });

        var texts = BodyBlocks(fixture).Select(b => b.Value).Where(t => t.Length > 0).Take(3).ToList();
        Assert.Equal(["Intro", "End of A-1", "Intro"], texts);
    }

    [Fact]
    public void DestinationInsideTheCopiedTable_CopiesTheOriginalOnly()
    {
        using var fixture = Appendix();
        var cell = Document(fixture).Descendants(W + "tbl").First().Descendants(W + "p").Last(p => p.Value == "OK");
        fixture.Edit(new { copy = fixture.RowIds()[0], before = cell.Attribute(W14 + "paraId")!.Value, count = 2 });

        var outer = Document(fixture).Descendants(W + "tbl").First();
        var nested = outer.Descendants(W + "tbl").ToList();
        Assert.Equal(2, nested.Count);
        Assert.All(nested, table => Assert.Empty(table.Descendants(W + "tbl")));
        AssertUniqueParaIds(fixture);
    }

    [Fact]
    public void CommentsAndFootnotes_AreCopied_BookmarksStay()
    {
        using var fixture = Appendix();
        var id = fixture.ParagraphId("End of A-1");
        fixture.Edit(
            new { add_comment = id, text = "Check this", author = "Reviewer" },
            new { add_footnote = id, text = "Source note" },
            new { add_bookmark = id, bookmark_name = "end_a1" });

        var result = fixture.Edit(new { copy = id, after = id });

        var comments = fixture.Read("word/comments.xml").Root!.Elements(W + "comment").ToList();
        Assert.Equal(2, comments.Count);
        Assert.Equal(comments[0].Value, comments[1].Value);
        var footnotes = fixture.Read("word/footnotes.xml").Root!.Elements(W + "footnote")
            .Where(f => f.Value.Contains("Source note")).ToList();
        Assert.Equal(2, footnotes.Count);

        var paragraphs = Document(fixture).Descendants(W + "p").Where(p => p.Descendants(W + "commentReference").Any()).ToList();
        Assert.Equal(2, paragraphs.Count);
        string Ref(XElement p, string name) => p.Descendants(W + name).Single().Attribute(W + "id")!.Value;
        Assert.NotEqual(Ref(paragraphs[0], "commentReference"), Ref(paragraphs[1], "commentReference"));
        Assert.NotEqual(Ref(paragraphs[0], "footnoteReference"), Ref(paragraphs[1], "footnoteReference"));
        Assert.Equal(Ref(paragraphs[1], "commentReference"), Ref(paragraphs[1], "commentRangeStart"));
        Assert.Single(Document(fixture).Descendants(W + "bookmarkStart"), b => b.Attribute(W + "name")?.Value == "end_a1");
        Assert.Contains("bookmarks stay with the original", result);

        // Deleting the copy's comment leaves the original's.
        fixture.Edit(new { delete_comment = paragraphs[1].Attribute(W14 + "paraId")!.Value });
        Assert.Single(fixture.Read("word/comments.xml").Root!.Elements(W + "comment"));
    }

    [Fact]
    public void CommentInsideACopiedFootnote_IsCopiedToo()
    {
        using var fixture = Appendix();
        var end = fixture.ParagraphId("End of A-1");
        var intro = fixture.ParagraphId("Intro");
        fixture.Edit(new { add_footnote = end, text = "Source note" }, new { add_comment = intro, text = "On the note", author = "Reviewer" });
        // Move the comment's anchor from Intro into the footnote's text.
        string? commentId = null;
        fixture.Rewrite("word/document.xml", document =>
        {
            var markers = document.Descendants().Where(e => e.Name == W + "commentRangeStart" || e.Name == W + "commentRangeEnd").ToList();
            commentId = markers[0].Attribute(W + "id")!.Value;
            markers.Remove();
            document.Descendants(W + "commentReference").Single().Parent!.Remove();
        });
        fixture.Rewrite("word/footnotes.xml", notes =>
            notes.Descendants(W + "p").Last().Add(new XElement(W + "r", new XElement(W + "commentReference", new XAttribute(W + "id", commentId!)))));

        fixture.Edit(new { copy = end, after = end });

        Assert.Equal(2, fixture.Read("word/comments.xml").Root!.Elements(W + "comment").Count());
        var references = fixture.Read("word/footnotes.xml").Descendants(W + "commentReference").Select(r => r.Attribute(W + "id")!.Value).ToList();
        Assert.Equal(2, references.Count);
        Assert.Equal(2, references.Distinct().Count());
    }

    [Fact]
    public void NumberedHeadings_FromTheirStyle_KeepCounting()
    {
        using var fixture = Appendix();
        // Number Heading 1 through its style with the appendix's own list, and give the heading the
        // style's numId directly too, as some documents do.
        var listNumId = Document(fixture).Descendants(W + "numId").First().Attribute(W + "val")!.Value;
        var headingId = fixture.ParagraphId("Appendix A-1");
        string? headingStyle = null;
        fixture.Rewrite("word/document.xml", document =>
        {
            var heading = document.Descendants(W + "p").Single(p => p.Attribute(W14 + "paraId")?.Value == headingId);
            headingStyle = heading.Element(W + "pPr")!.Element(W + "pStyle")!.Attribute(W + "val")!.Value;
            heading.Element(W + "pPr")!.Element(W + "pStyle")!.AddAfterSelf(
                new XElement(W + "numPr", new XElement(W + "numId", new XAttribute(W + "val", listNumId))));
        });
        fixture.Rewrite("word/styles.xml", styles =>
        {
            var style = styles.Root!.Elements(W + "style").Single(st => st.Attribute(W + "styleId")?.Value == headingStyle);
            var pPr = style.Element(W + "pPr") ?? new XElement(W + "pPr");
            if (pPr.Parent == null) style.Add(pPr);
            pPr.AddFirst(new XElement(W + "numPr", new XElement(W + "numId", new XAttribute(W + "val", listNumId))));
        });

        fixture.Edit(new { copy = headingId, after = "last", count = 2 });

        var numbers = DisplayNumbers(fixture)["Appendix A-1"].Split(',');
        Assert.Equal(3, numbers.Length);
        Assert.Equal(3, numbers.Distinct().Count());
    }

    [Fact]
    public void CommentMetadata_IsCopiedWithNewDurableIds()
    {
        using var fixture = Appendix();
        var id = fixture.ParagraphId("End of A-1");
        fixture.Edit(new { add_comment = id, text = "Parent", author = "Reviewer" });
        AddCommentMetadata(fixture);

        fixture.Edit(new { copy = id, after = id });

        var commentIds = fixture.Read("word/commentsIds.xml").Root!.Elements(Namespaces.W16cid + "commentId").ToList();
        Assert.Equal(2, commentIds.Count);
        Assert.NotEqual(commentIds[0].Attribute(Namespaces.W16cid + "durableId")!.Value, commentIds[1].Attribute(Namespaces.W16cid + "durableId")!.Value);
        var commentParagraphs = fixture.Read("word/comments.xml").Descendants(W + "p").Select(p => p.Attribute(W14 + "paraId")!.Value).ToHashSet();
        Assert.All(commentIds, entry => Assert.Contains(entry.Attribute(Namespaces.W16cid + "paraId")!.Value, commentParagraphs));
        Assert.Equal(2, fixture.Read("word/commentsExtended.xml").Root!.Elements(Namespaces.W15 + "commentEx").Count());
    }

    /// <summary>Adds commentsExtended and commentsIds parts for the document's one comment, as Word writes them.</summary>
    private static void AddCommentMetadata(EditFixture fixture)
    {
        var commentParaId = fixture.Read("word/comments.xml").Descendants(W + "p").Last().Attribute(W14 + "paraId")!.Value;
        var extended = new XDocument(new XElement(Namespaces.W15 + "commentsEx",
            new XAttribute(XNamespace.Xmlns + "w15", Namespaces.W15),
            new XElement(Namespaces.W15 + "commentEx", new XAttribute(Namespaces.W15 + "paraId", commentParaId), new XAttribute(Namespaces.W15 + "done", "0"))));
        var ids = new XDocument(new XElement(Namespaces.W16cid + "commentsIds",
            new XAttribute(XNamespace.Xmlns + "w16cid", Namespaces.W16cid),
            new XElement(Namespaces.W16cid + "commentId", new XAttribute(Namespaces.W16cid + "paraId", commentParaId), new XAttribute(Namespaces.W16cid + "durableId", "1A2B3C4D"))));
        using (var archive = System.IO.Compression.ZipFile.Open(fixture.Path, System.IO.Compression.ZipArchiveMode.Update))
        {
            foreach (var (name, xml) in new[] { ("word/commentsExtended.xml", extended), ("word/commentsIds.xml", ids) })
                using (var stream = archive.CreateEntry(name).Open())
                    xml.Save(stream);
        }
        fixture.Rewrite("[Content_Types].xml", types =>
        {
            XNamespace ct = "http://schemas.openxmlformats.org/package/2006/content-types";
            types.Root!.Add(
                new XElement(ct + "Override", new XAttribute("PartName", "/word/commentsExtended.xml"),
                    new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.wordprocessingml.commentsExtended+xml")),
                new XElement(ct + "Override", new XAttribute("PartName", "/word/commentsIds.xml"),
                    new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.wordprocessingml.commentsIds+xml")));
        });
        fixture.Rewrite("word/_rels/document.xml.rels", rels =>
        {
            XNamespace r = "http://schemas.openxmlformats.org/package/2006/relationships";
            rels.Root!.Add(
                new XElement(r + "Relationship", new XAttribute("Id", "rIdCx1"), new XAttribute("Type", Namespaces.RelationshipTypes.CommentsExtended), new XAttribute("Target", "commentsExtended.xml")),
                new XElement(r + "Relationship", new XAttribute("Id", "rIdCx2"), new XAttribute("Type", Namespaces.RelationshipTypes.CommentsIds), new XAttribute("Target", "commentsIds.xml")));
        });
    }

    [Fact]
    public void Pictures_AndContentControls_GetTheirOwnIds()
    {
        using var fixture = Appendix();
        var image = Path.Combine(Path.GetDirectoryName(fixture.Path)!, "pixel.png");
        File.WriteAllBytes(image, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j3ioAAAAASUVORK5CYII="));
        var id = fixture.ParagraphId("End of A-1");
        fixture.Edit(new { add_image = id, file = image }, new { add_checkbox = id, label = "Done" });

        fixture.Edit(new { copy = id, after = id, count = 2 });

        var document = Document(fixture);
        var docPrIds = document.Descendants(Namespaces.Wp + "docPr").Select(d => d.Attribute("id")!.Value).ToList();
        Assert.Equal(3, docPrIds.Count);
        Assert.Equal(3, docPrIds.Distinct().Count());
        var sdtIds = document.Descendants(W + "sdtPr").Select(s => s.Element(W + "id")!.Attribute(W + "val")!.Value).ToList();
        Assert.Equal(3, sdtIds.Count);
        Assert.Equal(3, sdtIds.Distinct().Count());
        var embeds = document.Descendants(Namespaces.A + "blip").Select(b => b.Attribute(Namespaces.R + "embed")!.Value).Distinct();
        Assert.Single(embeds); // the copies share the picture, as after a paste
    }

    [Fact]
    public void Captions_AreRenumbered()
    {
        using var fixture = Appendix();
        var rows = fixture.RowIds();
        fixture.Edit(new { add_caption = rows[0], label = "Table", text = "Readings", position = "above" });
        var caption = Document(fixture).Descendants(W + "p").Single(p => p.Value.Contains("Readings"));
        var captionId = caption.Attribute(W14 + "paraId")!.Value;

        fixture.Edit(new { copy = captionId, through = rows[0], after = "last", count = 2 });

        var captions = Document(fixture).Descendants(W + "p").Where(p => p.Value.Contains("Readings"))
            .Select(p => string.Concat(p.Descendants(W + "t").Select(t => t.Value)).Replace("\u00a0", " ")).ToList();
        Assert.Equal(["Table 1: Readings", "Table 2: Readings", "Table 3: Readings"], captions);
    }

    [Theory]
    [InlineData("through-before-copy")]
    [InlineData("different-containers")]
    [InlineData("missing-replacement")]
    [InlineData("no-destination")]
    [InlineData("cell-without-final-paragraph")]
    public void InvalidCopies_AreRefusedAndChangeNothing(string scenario)
    {
        using var fixture = Appendix();
        var rows = fixture.RowIds();
        var cellParagraph = Document(fixture).Descendants(W + "tbl").First().Descendants(W + "p").First().Attribute(W14 + "paraId")!.Value;
        var lastCellParagraph = Document(fixture).Descendants(W + "tc").First().Elements(W + "p").Last().Attribute(W14 + "paraId")!.Value;
        var (command, message) = scenario switch
        {
            "through-before-copy" => ((object)new { copy = fixture.ParagraphId("End of A-1"), through = fixture.ParagraphId("Intro"), after = "last" }, "comes before"),
            "different-containers" => (new { copy = fixture.ParagraphId("Intro"), through = cellParagraph, after = "last" }, "not in the same place"),
            "missing-replacement" => (new { copy = fixture.ParagraphId("Intro"), after = "last", replacements = new[] { new Dictionary<string, string> { ["Nope"] = "x" } } }, "was not found"),
            "no-destination" => (new { copy = fixture.ParagraphId("Intro") }, "requires 'after' or 'before'"),
            "cell-without-final-paragraph" => (new { copy = rows[0], after = lastCellParagraph }, "final paragraph"),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        fixture.EditFails(message, command);
    }

    [Fact]
    public void SectionBreaks_AreRefused()
    {
        using var fixture = Appendix();
        fixture.Edit(new { add_section_break = fixture.ParagraphId("Intro"), type = "nextPage" });
        fixture.EditFails("section break", new { copy = fixture.ParagraphId("Intro"), through = fixture.ParagraphId("End of A-1"), after = "last" });
    }

    [Fact]
    public void PreserveLayout_RefusesCopy()
    {
        using var fixture = Appendix();
        var before = File.ReadAllBytes(fixture.Path);
        using var services = Program.BuildDirectServices();
        var response = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<DirectRunner>(services)
            .Execute(JsonSerializer.Serialize(new
            {
                tool = "edit",
                @params = new { source = fixture.Path, preserveLayout = true, commands = new object[] { new { copy = fixture.ParagraphId("Intro"), after = "last" } } }
            }));
        Assert.False(response.Ok);
        Assert.Contains("copy", response.ErrorInfo?.Message ?? response.Result);
        Assert.Equal(before, File.ReadAllBytes(fixture.Path));
    }

    [Fact]
    public void UnsupportedObjects_AreRefused()
    {
        using var fixture = Appendix();
        var id = fixture.ParagraphId("Intro");
        fixture.Rewrite("word/_rels/document.xml.rels", rels =>
        {
            XNamespace r = "http://schemas.openxmlformats.org/package/2006/relationships";
            rels.Root!.Add(new XElement(r + "Relationship", new XAttribute("Id", "rIdChart9"),
                new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/chart"),
                new XAttribute("Target", "charts/chart9.xml")));
        });
        fixture.Rewrite("word/document.xml", document =>
        {
            var paragraph = document.Descendants(W + "p").Single(p => p.Attribute(W14 + "paraId")?.Value == id);
            paragraph.Add(new XElement(W + "r", new XElement(W + "object", new XAttribute(Namespaces.R + "id", "rIdChart9"))));
        });
        fixture.EditFails("type 'chart'", new { copy = id, after = "last" });
    }

    [Theory]
    [InlineData("""{"copy":"11111111","after":"22222222","count":2,"replacements":[{"a":"b"}]}""", "cannot be combined")]
    [InlineData("""{"copy":"11111111","after":"22222222","to":"last"}""", "'to' is not valid for 'copy'")]
    [InlineData("""{"copy":"11111111","after":"22222222","before":"33333333"}""", "more than one position")]
    public void Validator_RejectsBadOptions(string json, string expected)
    {
        var validator = new CommandValidator(Microsoft.Extensions.Logging.Abstractions.NullLogger<CommandValidator>.Instance);
        using var document = JsonDocument.Parse(json);
        var exception = Assert.Throws<DocuPatch.Exceptions.InvalidCommandException>(() => validator.ValidateCommand(document.RootElement, 0));
        Assert.Contains(expected, exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public void Count_OutOfRange_IsRefused(int count)
    {
        using var fixture = Appendix();
        fixture.EditFails("count must be between 1 and 100", new { copy = fixture.ParagraphId("Intro"), after = "last", count });
    }
}

