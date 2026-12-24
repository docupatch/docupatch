using System.IO.Compression;
using System.Xml.Linq;
using DocuPatch.Commands;

namespace DocuPatch.Tests;

/// <summary>
/// Regression tests for the second round of the November 2026 table/annotation review: captions, merges,
/// annotation cleanup on deletion, comment threads, image sizing, and the built-in Table Grid style.
/// </summary>
public class TableAnnotationRound2Tests
{
    private static readonly XNamespace W = EditFixture.W;
    private static readonly XNamespace W14 = EditFixture.W14;
    private static readonly XNamespace W15 = "http://schemas.microsoft.com/office/word/2012/wordml";
    private static readonly XNamespace W16cid = "http://schemas.microsoft.com/office/word/2016/wordml/cid";
    private static readonly XNamespace W16cex = "http://schemas.microsoft.com/office/word/2018/wordml/cex";

    /// <summary>Visible text of a paragraph (field instructions excluded).</summary>
    private static string Text(XElement paragraph) => string.Concat(paragraph.Descendants(W + "t").Select(t => t.Value));

    private static XElement Body(EditFixture fixture) => fixture.Read("word/document.xml").Root!.Element(W + "body")!;

    private static List<XElement> Rows(EditFixture fixture) =>
        Body(fixture).Descendants(W + "tbl").First().Elements(W + "tr").ToList();

    private static List<List<string>> CellParagraphs(XElement row) =>
        row.Elements(W + "tc").Select(tc => tc.Elements(W + "p").Select(p => p.Value).ToList()).ToList();

    // ---- add_caption numbering and labels ----

    [Fact]
    public void AddCaption_NumbersBySequencePositionAndRenumbersLaterCaptions()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "a" } } }, new { p = "mid" }, new { table = new[] { new[] { "b" } } },
            new { p = "mid2" }, new { table = new[] { new[] { "c" } } });
        var tables = Body(fixture).Elements(W + "tbl").Select(t => t.Element(W + "tr")!.Attribute(W14 + "paraId")!.Value).ToList();

        fixture.Edit(new { add_caption = tables[2], label = "Table", text = "Third" });
        fixture.Edit(new { add_caption = tables[0], label = "table", text = "First" },
            new { add_caption = tables[1], label = "Table", text = "Second" });

        var captions = Body(fixture).Elements(W + "p").Select(Text).Where(t => t.Contains(':')).ToList();
        Assert.Equal(new[] { "table 1: First", "Table 2: Second", "Table 3: Third" }, captions);
    }

    [Fact]
    public void AddCaption_LabelWithSpaceUsesUnderscoreIdentifierLikeWord()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "a" } } });
        fixture.Edit(new { add_caption = fixture.RowIds()[0], label = "My Table", text = "Sales" });
        var caption = Body(fixture).Elements(W + "p").Single(p => p.Value.StartsWith("My Table", StringComparison.Ordinal));
        Assert.Equal("My Table 1: Sales", Text(caption));
        Assert.Equal(" SEQ My_Table \\* ARABIC ", caption.Descendants(W + "instrText").Single().Value);
        fixture.EditFails("quotes or backslashes", new { add_caption = fixture.RowIds()[0], label = "Bad\"Label" });
    }

    // ---- merges ----

    [Fact]
    public void SplitCell_RejectsVerticallyMergedCells()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "a", "b", "c" }, new[] { "1", "2", "3" }, new[] { "x", "y", "z" } } });
        var rows = fixture.RowIds();
        fixture.Edit(new { merge_cells = rows[0], start = 0, count = 2 }, new { merge_cells = rows[1], start = 0, count = 2 });
        fixture.Edit(new { merge_rows = rows[0], column = 0, count = 2 });
        fixture.EditFails("vertically merged", new { split_cell = rows[0] + "[0]" });
        fixture.EditFails("vertically merged", new { split_cell = rows[1] + "[0]" });
    }

    [Fact]
    public void MergeCells_DropsEmptyCellsLikeWord()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "", "b", "" }, new[] { "x", "", "z" } } });
        var rows = fixture.RowIds();
        fixture.Edit(new { merge_cells = rows[0], start = 0, count = 3 }, new { merge_cells = rows[1], start = 0, count = 3 });
        var table = Rows(fixture);
        Assert.Equal(new[] { "b" }, CellParagraphs(table[0]).Single());
        Assert.Equal(new[] { "x", "z" }, CellParagraphs(table[1]).Single());
    }

    [Fact]
    public void MergeCells_RemovesContentControlLeftEmpty()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "a", "b" } } });
        fixture.Rewrite("word/document.xml", doc =>
        {
            var cell = doc.Descendants(W + "tc").Last();
            cell.ReplaceWith(new XElement(W + "sdt", new XElement(W + "sdtPr"), new XElement(W + "sdtContent", new XElement(cell))));
        });
        fixture.Edit(new { merge_cells = fixture.RowIds()[0], start = 0, count = 2 });
        var row = Rows(fixture).Single();
        Assert.Empty(row.Elements(W + "sdt"));
        Assert.Equal(new[] { "a", "b" }, CellParagraphs(row).Single());
    }

    [Fact]
    public void MergeRows_RejectsPartialOverlapAndAcceptsContainedMerge()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "a", "b" }, new[] { "c", "d" }, new[] { "e", "f" }, new[] { "g", "h" } } });
        var rows = fixture.RowIds();
        fixture.Edit(new { merge_rows = rows[0], column = 0, count = 3 });
        var message = fixture.EditFails("only partly overlaps", new { merge_rows = rows[1], column = 0, count = 3 });
        Assert.Contains($"\"merge_rows\": \"{rows[0]}\", \"column\": 0, \"count\": 4", message);

        fixture.Edit(new { merge_rows = rows[0], column = 0, count = 4 });
        var merges = Rows(fixture).Select(r => r.Element(W + "tc")!.Descendants(W + "vMerge").Single().Attribute(W + "val")?.Value).ToList();
        Assert.Equal(new[] { "restart", null, null, null }, merges);
        Assert.Equal(new[] { "a", "c", "e", "g" }, CellParagraphs(Rows(fixture)[0])[0]);
    }

    [Fact]
    public void ClearCellMerge_RestoresSpannedAndVerticallyMergedCells()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "a", "b", "c" }, new[] { "1", "2", "3" } } });
        var rows = fixture.RowIds();
        fixture.Edit(new { merge_cells = rows[0], start = 0, count = 3 });
        fixture.Edit(new { clear_cell_merge = rows[0] + "[0]" });
        var first = Rows(fixture)[0];
        Assert.Equal(3, first.Elements(W + "tc").Count());
        Assert.Empty(first.Descendants(W + "gridSpan"));

        fixture.Edit(new { merge_rows = rows[0], column = 1, count = 2 });
        fixture.Edit(new { clear_cell_merge = rows[1] + "[1]" });
        Assert.Empty(Body(fixture).Descendants(W + "vMerge"));
    }

    // ---- annotations on row/column/table deletion ----

    private static void AddCrossingBookmark(EditFixture fixture, string startText, string endText)
    {
        fixture.Rewrite("word/document.xml", doc =>
        {
            var start = doc.Descendants(W + "p").Single(p => p.Value == startText);
            var end = doc.Descendants(W + "p").Single(p => p.Value == endText);
            start.AddFirst(new XElement(W + "bookmarkStart", new XAttribute(W + "id", 7), new XAttribute(W + "name", "Span")));
            end.Add(new XElement(W + "bookmarkEnd", new XAttribute(W + "id", 7)));
        });
    }

    [Fact]
    public void DeleteRow_MovesCrossingBookmarkStartToNextParagraph()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "r1" }, new[] { "r2" } } }, new { p = "After" });
        AddCrossingBookmark(fixture, "r2", "After");
        fixture.Edit(new { delete_row = fixture.RowIds()[1] });

        var after = fixture.Paragraph("After");
        Assert.Equal("Span", after.Element(W + "bookmarkStart")?.Attribute(W + "name")?.Value);
        Assert.Single(fixture.Read("word/document.xml").Descendants(W + "bookmarkEnd"));
    }

    [Fact]
    public void DeleteTable_MovesCrossingBookmarkEndToPreviousParagraph()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Before" }, new { table = new[] { new[] { "cell" } } }, new { p = "After" });
        AddCrossingBookmark(fixture, "Before", "cell");
        fixture.Edit(new { delete_table = fixture.RowIds()[0] });

        var before = fixture.Paragraph("Before");
        Assert.NotNull(before.Element(W + "bookmarkStart"));
        Assert.Equal("7", before.Elements().Last().Attribute(W + "id")?.Value);
        Assert.Equal(W + "bookmarkEnd", before.Elements().Last().Name);
    }

    [Fact]
    public void DeleteRow_DeletesCommentsAndNotesAnchoredOnlyInTheRow()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "keep" }, new[] { "gone" } } });
        var gone = fixture.ParagraphId("gone");
        var keep = fixture.ParagraphId("keep");
        fixture.Edit(new { add_comment = gone, text = "Inside" }, new { add_footnote = gone, text = "Note inside" },
            new { add_comment = keep, text = "Kept" });
        fixture.Edit(new { delete_row = fixture.RowIds()[1] });

        Assert.Equal(new[] { "Kept" }, fixture.Read("word/comments.xml").Root!.Elements(W + "comment").Select(c => c.Value));
        Assert.DoesNotContain(fixture.Read("word/footnotes.xml").Root!.Elements(W + "footnote"),
            f => f.Value.Contains("Note inside", StringComparison.Ordinal));
    }

    [Fact]
    public void DeleteColumn_MovesCrossingCommentStartToNextCell()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "a", "b" } } }, new { p = "After" });
        fixture.Edit(new { add_comment = fixture.ParagraphId("After"), text = "Span" });
        fixture.Rewrite("word/document.xml", doc =>
        {
            var start = doc.Descendants(W + "commentRangeStart").Single();
            start.Remove();
            doc.Descendants(W + "p").Single(p => p.Value == "a").AddFirst(start);
        });
        fixture.Edit(new { delete_column = fixture.RowIds()[0], index = 0 });
        Assert.NotNull(fixture.Paragraph("b").Element(W + "commentRangeStart"));
        Assert.Single(fixture.Read("word/comments.xml").Root!.Elements(W + "comment"));
    }

    // ---- comment threads ----

    private static void AddReplyMetadata(EditFixture fixture)
    {
        // Mark the second comment as a reply to the first, as Word does in commentsExtended, and add the
        // commentsIds / commentsExtensible entries Word writes for every comment.
        var paraIds = fixture.Read("word/comments.xml").Root!.Elements(W + "comment")
            .Select(c => c.Elements(W + "p").Last().Attribute(W14 + "paraId")!.Value).ToList();
        var parts = new Dictionary<string, (XDocument Xml, string Type, string ContentType)>
        {
            ["commentsExtended.xml"] = (new XDocument(new XElement(W15 + "commentsEx", new XAttribute(XNamespace.Xmlns + "w15", W15),
                    new XElement(W15 + "commentEx", new XAttribute(W15 + "paraId", paraIds[0]), new XAttribute(W15 + "done", 0)),
                    new XElement(W15 + "commentEx", new XAttribute(W15 + "paraId", paraIds[1]), new XAttribute(W15 + "paraIdParent", paraIds[0]), new XAttribute(W15 + "done", 0)),
                    new XElement(W15 + "commentEx", new XAttribute(W15 + "paraId", paraIds[2]), new XAttribute(W15 + "done", 0)))),
                "http://schemas.microsoft.com/office/2011/relationships/commentsExtended",
                "application/vnd.openxmlformats-officedocument.wordprocessingml.commentsExtended+xml"),
            ["commentsIds.xml"] = (new XDocument(new XElement(W16cid + "commentsIds", new XAttribute(XNamespace.Xmlns + "w16cid", W16cid),
                    paraIds.Select((id, i) => new XElement(W16cid + "commentId", new XAttribute(W16cid + "paraId", id),
                        new XAttribute(W16cid + "durableId", $"1000000{i}"))))),
                "http://schemas.microsoft.com/office/2016/09/relationships/commentsIds",
                "application/vnd.openxmlformats-officedocument.wordprocessingml.commentsIds+xml"),
            ["commentsExtensible.xml"] = (new XDocument(new XElement(W16cex + "commentsExtensible", new XAttribute(XNamespace.Xmlns + "w16cex", W16cex),
                    paraIds.Select((_, i) => new XElement(W16cex + "commentExtensible", new XAttribute(W16cex + "durableId", $"1000000{i}"),
                        new XAttribute(W16cex + "dateUtc", "2026-11-05T00:00:00Z"))))),
                "http://schemas.microsoft.com/office/2018/08/relationships/commentsExtensible",
                "application/vnd.openxmlformats-officedocument.wordprocessingml.commentsExtensible+xml")
        };
        XNamespace rel = "http://schemas.openxmlformats.org/package/2006/relationships";
        XNamespace ct = "http://schemas.openxmlformats.org/package/2006/content-types";
        fixture.Rewrite("word/_rels/document.xml.rels", rels =>
        {
            var n = 100;
            foreach (var (name, part) in parts)
                rels.Root!.Add(new XElement(rel + "Relationship", new XAttribute("Id", $"rId{n++}"),
                    new XAttribute("Type", part.Type), new XAttribute("Target", name)));
        });
        fixture.Rewrite("[Content_Types].xml", types =>
        {
            foreach (var (name, part) in parts)
                types.Root!.Add(new XElement(ct + "Override", new XAttribute("PartName", "/word/" + name),
                    new XAttribute("ContentType", part.ContentType)));
        });
        using var archive = ZipFile.Open(fixture.Path, ZipArchiveMode.Update);
        foreach (var (name, part) in parts)
        {
            using var stream = archive.CreateEntry("word/" + name).Open();
            part.Xml.Save(stream);
        }
    }

    [Fact]
    public void DeleteComment_DeletesRepliesAndPrunesCommentMetadata()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Commented" }, new { p = "Other" });
        var commented = fixture.ParagraphId("Commented");
        fixture.Edit(new { add_comment = commented, text = "Parent" });
        fixture.Edit(new { add_comment = commented, text = "Reply" });
        fixture.Edit(new { add_comment = fixture.ParagraphId("Other"), text = "Unrelated" });
        AddReplyMetadata(fixture);
        var parentId = fixture.Read("word/comments.xml").Root!.Elements(W + "comment").First().Attribute(W + "id")!.Value;

        var result = fixture.Edit(new { delete_comment = commented, annotation_id = int.Parse(parentId) });

        Assert.Equal(new[] { "Unrelated" }, fixture.Read("word/comments.xml").Root!.Elements(W + "comment").Select(c => c.Value));
        Assert.DoesNotContain(fixture.Paragraph("Commented").Descendants(), e => e.Name.LocalName.StartsWith("comment", StringComparison.Ordinal));
        Assert.Single(fixture.Read("word/commentsExtended.xml").Root!.Elements(W15 + "commentEx"));
        Assert.Single(fixture.Read("word/commentsIds.xml").Root!.Elements(W16cid + "commentId"));
        Assert.Equal("10000002", fixture.Read("word/commentsExtensible.xml").Root!.Elements(W16cex + "commentExtensible")
            .Single().Attribute(W16cex + "durableId")!.Value);
    }

    // ---- image native size ----

    private static byte[] Png(int width, int height, int? pixelsPerMeter)
    {
        static byte[] Chunk(string type, byte[] data)
        {
            var chunk = new byte[12 + data.Length];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
            System.Text.Encoding.ASCII.GetBytes(type).CopyTo(chunk, 4);
            data.CopyTo(chunk, 8);
            return chunk; // CRC is not checked by the header reader
        }
        var ihdr = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8; ihdr[9] = 2;
        var bytes = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        bytes.AddRange(Chunk("IHDR", ihdr));
        if (pixelsPerMeter is int ppm)
        {
            var phys = new byte[9];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(phys, ppm);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(phys.AsSpan(4), ppm);
            phys[8] = 1;
            bytes.AddRange(Chunk("pHYs", phys));
        }
        bytes.AddRange(Chunk("IEND", []));
        return bytes.ToArray();
    }

    private static byte[] Bmp(int width, int height, int pixelsPerMeter)
    {
        var bytes = new byte[54];
        bytes[0] = (byte)'B'; bytes[1] = (byte)'M';
        BitConverter.GetBytes(54).CopyTo(bytes, 2);
        BitConverter.GetBytes(40).CopyTo(bytes, 14);
        BitConverter.GetBytes(width).CopyTo(bytes, 18);
        BitConverter.GetBytes(height).CopyTo(bytes, 22);
        BitConverter.GetBytes((short)1).CopyTo(bytes, 26);
        BitConverter.GetBytes((short)24).CopyTo(bytes, 28);
        BitConverter.GetBytes(pixelsPerMeter).CopyTo(bytes, 38);
        BitConverter.GetBytes(pixelsPerMeter).CopyTo(bytes, 42);
        return bytes;
    }

    private static byte[] Gif(int width, int height) =>
        [(byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a', (byte)width, (byte)(width >> 8), (byte)height, (byte)(height >> 8), 0, 0, 0];

    private static byte[] Tiff(int width, int height, int dpi)
    {
        // Little-endian TIFF: IFD0 at 8 (5 entries, ends at 74) with width, height, x/y resolution (rationals at 80/88), unit inch.
        var bytes = new byte[96];
        "II"u8.ToArray().CopyTo(bytes, 0);
        BitConverter.GetBytes((short)42).CopyTo(bytes, 2);
        BitConverter.GetBytes(8).CopyTo(bytes, 4);
        BitConverter.GetBytes((short)5).CopyTo(bytes, 8);
        void Entry(int index, short tag, short type, int value)
        {
            var offset = 10 + index * 12;
            BitConverter.GetBytes(tag).CopyTo(bytes, offset);
            BitConverter.GetBytes(type).CopyTo(bytes, offset + 2);
            BitConverter.GetBytes(1).CopyTo(bytes, offset + 4);
            BitConverter.GetBytes(value).CopyTo(bytes, offset + 8);
        }
        Entry(0, 256, 4, width);
        Entry(1, 257, 4, height);
        Entry(2, 282, 5, 80);
        Entry(3, 283, 5, 88);
        Entry(4, 296, 3, 2);
        BitConverter.GetBytes(dpi).CopyTo(bytes, 80); BitConverter.GetBytes(1).CopyTo(bytes, 84);
        BitConverter.GetBytes(dpi).CopyTo(bytes, 88); BitConverter.GetBytes(1).CopyTo(bytes, 92);
        return bytes;
    }

    private static byte[] WebPLossless(int width, int height)
    {
        var bytes = new byte[30];
        "RIFF"u8.ToArray().CopyTo(bytes, 0);
        BitConverter.GetBytes(22).CopyTo(bytes, 4);
        "WEBPVP8L"u8.ToArray().CopyTo(bytes, 8);
        BitConverter.GetBytes(10).CopyTo(bytes, 16);
        bytes[20] = 0x2F;
        BitConverter.GetBytes((uint)((width - 1) | ((height - 1) << 14))).CopyTo(bytes, 21);
        return bytes;
    }

    private static byte[] JpegWithJfif(int width, int height, int dpi) =>
    [
        0xFF, 0xD8,
        0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00, 0x01, 0x01, 0x01,
        (byte)(dpi >> 8), (byte)dpi, (byte)(dpi >> 8), (byte)dpi, 0x00, 0x00,
        0xFF, 0xC0, 0x00, 0x0B, 0x08, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 0x01, 0x01, 0x11, 0x00,
        0xFF, 0xD9
    ];

    [Theory]
    [InlineData("png300", 1828800, 914400)]   // 600x300 px at 300 DPI (11811 px/m) = 2in x 1in, as Word sizes it
    [InlineData("png", 5715000, 2857500)]     // no pHYs: 96 DPI
    [InlineData("jpeg300", 1828800, 914400)]
    [InlineData("bmp300", 1828800, 914400)]
    [InlineData("gif", 5715000, 2857500)]     // Word ignores GIF resolution: always 96 DPI
    [InlineData("tiff300", 1828800, 914400)]
    [InlineData("webp", 5715000, 2857500)]
    public void ImageHeader_UsesWordNativeSize(string kind, int expectedWidth, int expectedHeight)
    {
        var data = kind switch
        {
            "png300" => Png(600, 300, 11811),
            "png" => Png(600, 300, null),
            "jpeg300" => JpegWithJfif(600, 300, 300),
            "bmp300" => Bmp(600, 300, 11811),
            "gif" => Gif(600, 300),
            "tiff300" => Tiff(600, 300, 300),
            _ => WebPLossless(600, 300)
        };
        var size = ImageHeader.GetNativeSizeEmu(data);
        Assert.NotNull(size);
        Assert.InRange(size.Value.Width, expectedWidth - 200, expectedWidth + 200);
        Assert.InRange(size.Value.Height, expectedHeight - 200, expectedHeight + 200);
    }

    [Fact]
    public void AddImage_SizesBmpFromHeaderAndRejectsUnreadableSizeWithoutDimensions()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "x" });
        var paraId = fixture.ParagraphId("x");
        var directory = System.IO.Path.GetDirectoryName(fixture.Path)!;
        var wide = System.IO.Path.Combine(directory, "wide.bmp");
        File.WriteAllBytes(wide, Bmp(100, 20, 3780));
        fixture.Edit(new { add_image = paraId, file = wide });
        XNamespace wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
        var extent = fixture.Read("word/document.xml").Descendants(wp + "extent").Single();
        Assert.InRange(int.Parse(extent.Attribute("cx")!.Value), 952500 - 300, 952500 + 300); // 100 px at 96 DPI
        Assert.InRange(int.Parse(extent.Attribute("cy")!.Value), 190500 - 300, 190500 + 300);

        var broken = System.IO.Path.Combine(directory, "broken.bmp");
        var header = Bmp(100, 20, 3780);
        BitConverter.GetBytes(20).CopyTo(header, 14); // unknown DIB header size
        File.WriteAllBytes(broken, header);
        fixture.EditFails("native size", new { add_image = paraId, file = broken });
        fixture.EditFails("native size", new { add_image = paraId, file = broken, width = "1in" });
        fixture.Edit(new { add_image = paraId, file = broken, width = "1in", height = "0.5in" });
    }

    /// <summary>Explores a whole-document view (EditFixture.Explore always sends a target).</summary>
    private static string ExploreWithoutTarget(EditFixture fixture, string view)
    {
        using var services = Program.BuildDirectServices();
        var response = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<DocuPatch.Engine.DirectRunner>(services)
            .Execute(System.Text.Json.JsonSerializer.Serialize(new { tool = "explore", @params = new { source = fixture.Path, view } }));
        Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);
        return response.Result!;
    }

    // ---- table views ----
    /// <summary>A 3-column table whose second row omits grid column 0 (gridBefore=1) and whose third row merges columns 0-1.</summary>
    private static EditFixture GridBeforeTable()
    {
        var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "a", "b", "c" }, new[] { "d", "e", "f" }, new[] { "g", "h", "i" } } });
        var rows = fixture.RowIds();
        fixture.Edit(new { merge_cells = rows[2], start = 0, count = 2 });
        fixture.Rewrite("word/document.xml", doc =>
        {
            var row = doc.Descendants(W + "tr").ElementAt(1);
            row.Elements(W + "tc").First().Remove();
            var trPr = row.Element(W + "trPr") ?? new XElement(W + "trPr");
            if (trPr.Parent == null) row.AddFirst(trPr);
            trPr.Add(new XElement(W + "gridBefore", new XAttribute(W + "val", 1)));
        });
        return fixture;
    }

    [Fact]
    public void TablesView_CountsGridBeforeAndAcceptsCellParagraphTarget()
    {
        using var fixture = GridBeforeTable();
        var overview = ExploreWithoutTarget(fixture, "tables");
        Assert.Contains("No table structure issues detected", overview);

        var detail = fixture.Explore("tables", fixture.ParagraphId("e"));
        Assert.Contains($"## Table `{fixture.RowIds()[0]}`", detail);
        Assert.Contains("Cell [0] (grid 1)", detail);
        Assert.Contains("gridBefore", detail);
    }

    [Fact]
    public void SectionView_AlignsCellsByGridColumn()
    {
        using var fixture = GridBeforeTable();
        var rows = fixture.RowIds();
        var view = fixture.Explore("section", rows[0]);
        var lines = view.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var second = lines.Single(l => l.EndsWith($"[{rows[1]}]", StringComparison.Ordinal));
        var third = lines.Single(l => l.EndsWith($"[{rows[2]}]", StringComparison.Ordinal));
        var secondCells = second.Split('|').Select(s => s.Trim()).ToList();
        Assert.Equal(new[] { "", "", "e [0]", "f [1]" }, secondCells.Take(4));
        Assert.Equal("←", third.Split('|').Select(s => s.Trim()).ElementAt(2));
        Assert.Contains($"[{rows[0]}] Table 3×3", ExploreWithoutTarget(fixture, "outline"));
    }

    [Fact]
    public void TablesView_EditHintsSucceedOnMergedTable()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "a", "b" }, new[] { "c", "d" }, new[] { "e", "f" } } });
        var rows = fixture.RowIds();
        fixture.Edit(new { merge_rows = rows[0], column = 0, count = 3 });
        var detail = fixture.Explore("tables", rows[0]);
        Assert.Contains("\"merge_rows\": \"" + rows[0] + "\", \"column\": 1", detail);
        Assert.DoesNotContain("\"merge_cells\"", detail); // cell 0 is vertically merged
        Assert.Contains("vmerge continuation", detail);
        // The add_row example appends after the last row, where no merge continues, so every value is accepted.
        var addRow = detail.Split('\n').Single(l => l.StartsWith("{\"add_row\"", StringComparison.Ordinal)).Trim();
        Assert.Equal($"{{\"add_row\": \"{rows[2]}\", \"cells\": [\"A\", \"B\"]}}", addRow);
        fixture.Edit(System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(addRow));
    }

    [Fact]
    public void ReplaceImage_ReplacesAlternateContentWithItsStaleFallback()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "x" });
        var paraId = fixture.ParagraphId("x");
        var directory = System.IO.Path.GetDirectoryName(fixture.Path)!;
        var first = System.IO.Path.Combine(directory, "first.png");
        var second = System.IO.Path.Combine(directory, "second.png");
        File.WriteAllBytes(first, Png(10, 10, null));
        File.WriteAllBytes(second, Png(20, 10, null));
        fixture.Edit(new { add_image = paraId, file = first });

        XNamespace mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";
        XNamespace v = "urn:schemas-microsoft-com:vml";
        XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        string oldRId = "";
        fixture.Rewrite("word/document.xml", doc =>
        {
            var drawing = doc.Descendants(W + "drawing").Single();
            oldRId = drawing.Descendants().Attributes(r + "embed").Single().Value;
            drawing.ReplaceWith(new XElement(mc + "AlternateContent", new XAttribute(XNamespace.Xmlns + "mc", mc),
                new XElement(mc + "Choice", new XAttribute("Requires", "wps"), new XElement(drawing)),
                new XElement(mc + "Fallback", new XElement(W + "pict",
                    new XElement(v + "shape", new XAttribute(XNamespace.Xmlns + "v", v), new XAttribute("style", "width:7.5pt;height:7.5pt"),
                        new XElement(v + "imagedata", new XAttribute(r + "id", oldRId)))))));
        });

        fixture.Edit(new { replace_image = paraId, file = second });

        var document = fixture.Read("word/document.xml");
        Assert.Empty(document.Descendants(mc + "AlternateContent"));
        Assert.Single(document.Descendants(W + "drawing"));
        XNamespace rel = "http://schemas.openxmlformats.org/package/2006/relationships";
        Assert.DoesNotContain(fixture.Read("word/_rels/document.xml.rels").Root!.Elements(rel + "Relationship"),
            e => e.Attribute("Id")?.Value == oldRId);
    }

    [Fact]
    public void SetWatermark_CreatesFirstPageHeaderForTitlePageSection()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Body" }, new { set_header = "default", content = "Header" });
        fixture.Rewrite("word/document.xml", doc =>
        {
            var sectPr = doc.Descendants(W + "sectPr").Last();
            var anchor = sectPr.Elements().LastOrDefault(e => e.Name.LocalName is "headerReference" or "footerReference" or "type" or "pgSz" or "pgMar" or "paperSrc" or "pgBorders" or "lnNumType" or "pgNumType" or "cols" or "formProt" or "vAlign" or "noEndnote");
            var titlePg = new XElement(W + "titlePg");
            if (anchor != null) anchor.AddAfterSelf(titlePg); else sectPr.AddFirst(titlePg);
        });

        fixture.Edit(new { set_watermark = "DRAFT" });

        var sectPr = fixture.Read("word/document.xml").Descendants(W + "sectPr").Last();
        var types = sectPr.Elements(W + "headerReference").Select(h => h.Attribute(W + "type")!.Value).OrderBy(t => t).ToList();
        Assert.Equal(new[] { "default", "first" }, types);
        XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        XNamespace rel = "http://schemas.openxmlformats.org/package/2006/relationships";
        var firstRId = sectPr.Elements(W + "headerReference").Single(h => h.Attribute(W + "type")!.Value == "first").Attribute(r + "id")!.Value;
        var target = fixture.Read("word/_rels/document.xml.rels").Root!.Elements(rel + "Relationship")
            .Single(e => e.Attribute("Id")?.Value == firstRId).Attribute("Target")!.Value;
        Assert.Contains(fixture.Read("word/" + target).Descendants(), e => e.Attribute("id")?.Value == "PowerPlusWaterMarkObject");
    }

    // ---- built-in Table Grid ----

    [Fact]
    public void Table_TableGridStyleIsAddedOnDemand()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "Item", "Qty" }, new[] { "Apples", "3" } }, style = "Table Grid", width = "100%" });
        Assert.Equal("TableGrid", fixture.Read("word/document.xml").Descendants(W + "tblStyle").Single().Attribute(W + "val")!.Value);
        var style = fixture.Read("word/styles.xml").Root!.Elements(W + "style")
            .Single(s => s.Attribute(W + "styleId")?.Value == "TableGrid");
        Assert.Equal("Table Grid", style.Element(W + "name")!.Attribute(W + "val")!.Value);
        Assert.Equal("table", style.Attribute(W + "type")!.Value);
        Assert.Equal(6, style.Descendants(W + "tblBorders").Single().Elements().Count());

        fixture.Edit(new { edit_table = fixture.RowIds()[0], style = "TableGrid" });
        Assert.Single(fixture.Read("word/styles.xml").Root!.Elements(W + "style"),
            s => s.Attribute(W + "styleId")?.Value == "TableGrid");
    }
}
