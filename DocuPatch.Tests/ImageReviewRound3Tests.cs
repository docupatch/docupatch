using System.Xml.Linq;
using DocuPatch.Commands;

namespace DocuPatch.Tests;

/// <summary>
/// Regressions from the November 2026 review: image header parsing and percentage sizes.
/// </summary>
public class ImageReviewRound3Tests
{
    private static readonly XNamespace W = EditFixture.W;
    private static readonly XNamespace Wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";

    private static byte[] BigEndian(uint value) =>
        [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    private static byte[] Chunk(string type, byte[] data) =>
        [.. BigEndian((uint)data.Length), .. System.Text.Encoding.ASCII.GetBytes(type), .. data, 0, 0, 0, 0];

    private static byte[] PngStart(int width, int height) =>
    [
        0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A,
        .. Chunk("IHDR", [.. BigEndian((uint)width), .. BigEndian((uint)height), 8, 2, 0, 0, 0])
    ];

    private static byte[] Png(int width, int height) => [.. PngStart(width, height), .. Chunk("IEND", [])];

    [Theory]
    [InlineData(0xFFFFFFF4u)]   // 12 + (int)length == 0: the reader used to stay on this chunk forever
    [InlineData(0x80000000u)]
    [InlineData(0x7FFFFFFFu)]
    public async Task PngWithATruncatedChunkAndAHugeLength_IsReadWithoutHanging(uint chunkLength)
    {
        byte[] data = [.. PngStart(50, 50), .. BigEndian(chunkLength), (byte)'t', (byte)'E', (byte)'X', (byte)'t', (byte)'a', (byte)'b'];

        var read = Task.Run(() => ImageHeader.GetNativeSizeEmu(data));

        Assert.Same(read, await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(10))));
        Assert.NotNull(await read);
    }

    [Theory]
    [InlineData("100%", 9360 * 635)]
    [InlineData("50%", 4680 * 635)]
    public void ImageWidthPercentage_IsOfTheTextWidth(string width, int expectedEmu)
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Anchor" });

        fixture.Edit(new { add_image = fixture.ParagraphId("Anchor"), base64 = Convert.ToBase64String(Png(200, 100)), width });

        var extent = fixture.Read("word/document.xml").Descendants(Wp + "extent").Single();
        Assert.Equal(expectedEmu, int.Parse(extent.Attribute("cx")!.Value));
        Assert.Equal(expectedEmu / 2, int.Parse(extent.Attribute("cy")!.Value));
    }

    [Fact]
    public void ImageWidthPercentage_FollowsTheSectionsMargins()
    {
        using var fixture = new EditFixture();
        fixture.Rewrite("word/document.xml", doc =>
        {
            var pgMar = doc.Descendants(W + "pgMar").Single();
            pgMar.SetAttributeValue(W + "left", 1800);
            pgMar.SetAttributeValue(W + "right", 1800);
        });
        fixture.Edit(new { p = "Anchor" });

        fixture.Edit(new { add_image = fixture.ParagraphId("Anchor"), base64 = Convert.ToBase64String(Png(200, 100)), width = "100%" });

        var extent = fixture.Read("word/document.xml").Descendants(Wp + "extent").Single();
        Assert.Equal((12240 - 3600) * 635, int.Parse(extent.Attribute("cx")!.Value));
    }
}
