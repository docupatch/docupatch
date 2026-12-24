using DocuPatch.Commands.Style;

namespace DocuPatch.Tests;

/// <summary>
/// next_style takes a paragraph style ID or display name, like based_on and style, and writes the style ID
/// to w:next (Word ignores a w:next that names a display name instead of an ID).
/// </summary>
public class NextStyleTests
{
    private static string? Next(EditFixture fixture, string styleId) =>
        StyleHelpers.FindStyleById(fixture.Read("word/styles.xml"), styleId)!
            .Element(EditFixture.W + "next")?.Attribute(EditFixture.W + "val")?.Value;

    [Fact]
    public void CreateStyle_NextStyleDisplayName_WritesTheStyleId()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "Body Copy" },
            new { create_style = "Section Title", based_on = "heading 1", next_style = "Body Copy" });

        Assert.Equal("BodyCopy", Next(fixture, "SectionTitle"));
    }

    [Fact]
    public void EditStyle_NextStyleDisplayName_WritesTheStyleId()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "Body Copy" });
        fixture.Edit(new { edit_style = "Heading1", next_style = "body copy" });

        Assert.Equal("BodyCopy", Next(fixture, "Heading1"));
    }

    [Fact]
    public void CreateStyle_NextStyleOwnName_PointsAtItself()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "Body Copy", next_style = "Body Copy" });

        Assert.Equal("BodyCopy", Next(fixture, "BodyCopy"));
    }

    [Fact]
    public void NextStyle_StyleId_StillWorks()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "Body Copy" },
            new { edit_style = "Heading1", next_style = "BodyCopy" });

        Assert.Equal("BodyCopy", Next(fixture, "Heading1"));
    }

    [Fact]
    public void NextStyle_UnknownName_IsRejected()
    {
        using var fixture = new EditFixture();
        fixture.EditFails("No Such Style", new { edit_style = "Heading1", next_style = "No Such Style" });
    }
}
