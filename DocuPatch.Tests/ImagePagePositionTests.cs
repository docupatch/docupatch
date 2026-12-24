using System.Xml.Linq;
using DocuPatch.Engine;

namespace DocuPatch.Tests;

/// <summary>
/// Floating pictures positioned from the page, the margins, or the column/paragraph (position.from,
/// x_from, y_from) with offsets or alignments. The generated XML was checked in Word 16 via COM: a picture
/// with from "page" and x/y 0 reports RelativeHorizontalPosition/RelativeVerticalPosition = page, left/top 0.
/// </summary>
public class ImagePagePositionTests
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace Wp = Namespaces.Wp;

    /// <summary>A minimal 100x20 PNG header (the header reader does not check pixel data or CRCs).</summary>
    private static string WritePng(EditFixture fixture)
    {
        static byte[] Chunk(string type, byte[] data)
        {
            var chunk = new byte[12 + data.Length];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
            System.Text.Encoding.ASCII.GetBytes(type).CopyTo(chunk, 4);
            data.CopyTo(chunk, 8);
            return chunk;
        }
        var ihdr = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr, 100);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), 20);
        ihdr[8] = 8; ihdr[9] = 2;
        var bytes = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        bytes.AddRange(Chunk("IHDR", ihdr));
        bytes.AddRange(Chunk("IEND", []));
        var path = Path.Combine(Path.GetDirectoryName(fixture.Path)!, "band.png");
        File.WriteAllBytes(path, bytes.ToArray());
        return path;
    }

    private static (string From, string Kind, string Value) Axis(EditFixture fixture, string axis, int index = 0)
    {
        var element = fixture.Read("word/document.xml").Descendants(Wp + "anchor").ElementAt(index).Element(Wp + axis)!;
        var child = element.Elements().Single();
        return (element.Attribute("relativeFrom")!.Value, child.Name.LocalName, child.Value);
    }

    [Fact]
    public void Position_FromPage_AnchorsBothAxesToThePage()
    {
        using var fixture = new EditFixture();
        var png = WritePng(fixture);
        fixture.Edit(new { p = "Body" });
        fixture.Edit(new
        {
            add_image = fixture.ParagraphId("Body"), file = png, floating = true, wrap = "behind",
            width = "8.5in", height = "1.5in", position = new { x = "0", y = "0", from = "page" }
        });

        Assert.Equal(("page", "posOffset", "0"), Axis(fixture, "positionH"));
        Assert.Equal(("page", "posOffset", "0"), Axis(fixture, "positionV"));
    }

    [Fact]
    public void Position_SeparateAxes_TakeAlignmentsAndMarginAreas()
    {
        using var fixture = new EditFixture();
        var png = WritePng(fixture);
        fixture.Edit(new { p = "Body" });
        fixture.Edit(new
        {
            add_image = fixture.ParagraphId("Body"), file = png, floating = true,
            position = new { x = "center", x_from = "page", y = "bottom", y_from = "bottom_margin" }
        });

        Assert.Equal(("page", "align", "center"), Axis(fixture, "positionH"));
        Assert.Equal(("bottomMargin", "align", "bottom"), Axis(fixture, "positionV"));
    }

    [Fact]
    public void Position_Default_StaysColumnAndParagraph_AndAllowsNegativeOffsets()
    {
        using var fixture = new EditFixture();
        var png = WritePng(fixture);
        fixture.Edit(new { p = "Body" });
        fixture.Edit(new { add_image = fixture.ParagraphId("Body"), file = png, floating = true, position = new { x = "-0.25in" } });

        Assert.Equal(("column", "posOffset", "-228600"), Axis(fixture, "positionH"));
        Assert.Equal(("paragraph", "posOffset", "0"), Axis(fixture, "positionV"));
    }

    [Fact]
    public void ReplaceImage_ChangesOnlyThePartsGiven()
    {
        using var fixture = new EditFixture();
        var png = WritePng(fixture);
        fixture.Edit(new { p = "Body" });
        var paraId = fixture.ParagraphId("Body");
        fixture.Edit(new { add_image = paraId, file = png, floating = true, position = new { x = "1in", y = "2in" } });

        fixture.Edit(new { replace_image = paraId, file = png, position = new { from = "page" } });

        Assert.Equal(("page", "posOffset", "914400"), Axis(fixture, "positionH"));
        Assert.Equal(("page", "posOffset", "1828800"), Axis(fixture, "positionV"));
    }

    [Theory]
    [InlineData("{\"from\":\"column\"}", "does not apply to both axes")]
    [InlineData("{\"from\":\"page\",\"x_from\":\"margin\"}", "cannot be combined")]
    [InlineData("{\"x_from\":\"paragraph\"}", "Invalid position x_from")]
    [InlineData("{\"y\":\"left\"}", "Invalid position y")]
    [InlineData("{\"anchor\":\"page\"}", "Unknown position key")]
    public void Position_RejectsInvalidCombinations(string positionJson, string message)
    {
        using var fixture = new EditFixture();
        var png = WritePng(fixture);
        fixture.Edit(new { p = "Body" });
        var position = System.Text.Json.JsonDocument.Parse(positionJson).RootElement;

        fixture.EditFails(message, new { add_image = fixture.ParagraphId("Body"), file = png, floating = true, position });
    }
}
