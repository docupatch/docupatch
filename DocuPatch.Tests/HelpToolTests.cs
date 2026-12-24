using DocuPatch.Engine;
using DocuPatch.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocuPatch.Tests;

public class HelpToolTests
{
    private readonly HelpTool _help = new(NullLogger<HelpTool>.Instance);

    [Fact]
    public void HelpList_IncludesEveryAcceptedEditOperation()
    {
        var result = _help.GetHelp();

        foreach (var operation in CommandValidator.SupportedOperations)
        {
            Assert.Contains($"- {operation}\n", result + "\n", StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("set_metadata", "docProps/core.xml")]
    [InlineData("edit_section", "margins")]
    [InlineData("add_page_break", "manual page break")]
    [InlineData("h6", "Create headings")]
    public void Help_ReturnsActionableDocumentationForPreviouslyHiddenOperations(
        string operation,
        string expectedText)
    {
        var result = _help.GetHelp(operation);

        Assert.DoesNotContain("not found", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expectedText, result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Help_RecognizesEverySupportedOperation()
    {
        foreach (var operation in CommandValidator.SupportedOperations)
            Assert.DoesNotContain("not found", _help.GetHelp(operation), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("merge_rows", "grid column")]
    [InlineData("delete_image", "index")]
    [InlineData("remove_footer", "inherit")]
    [InlineData("repair_missing_ids", "DUPLICATE_PARA_IDS")]
    [InlineData("markdown", "[TAB:left]")]
    [InlineData("edit_tool", "INVALID_STRUCTURE")]
    [InlineData("edit_section", "`header`, `footer`, and `gutter`")]
    [InlineData("edit_section", "`count_by`, `start`, `restart`, and `distance`")]
    [InlineData("edit_section", "`style`, `color`, `width`, `offset`, and `sides`")]
    [InlineData("edit_section", "art borders are not supported")]
    [InlineData("edit_row", "`cant_split`")]
    [InlineData("edit_row", "`height_rule`")]
    [InlineData("edit_grid_column", "`grid_column`")]
    [InlineData("edit_grid_column", "`grid_width`")]
    [InlineData("table", "Repeat Header Rows")]
    [InlineData("table", "fills the remaining text width")]
    [InlineData("add_image", "require `floating: true`")]
    [InlineData("bullet", "paragraph style")]
    [InlineData("numbered", "paragraph style")]
    [InlineData("bullet", "join that style's list")]
    [InlineData("numbered", "join that style's list")]
    [InlineData("set_list", "joins that style's list")]
    [InlineData("lists", "Which indent wins")]
    [InlineData("lists", "List Overrides Detected")]
    [InlineData("lists", "Restarting numbering")]
    [InlineData("bullet", "starts deeper than level 0")]
    [InlineData("add_field", "\"November 9, 2026\"")]
    [InlineData("add_image", "\"from\": \"page\"")]
    [InlineData("add_image", "`y_from`")]
    [InlineData("set_theme_fonts", "Design > Fonts")]
    [InlineData("set_theme_colors", "Design > Colors")]
    [InlineData("edit_style", "**Linked styles:**")]
    [InlineData("edit_style", "\"Header Char\"")]
    [InlineData("edit_style", "\"+Headings\"")]
    [InlineData("formatting", "`\"+Body\"`")]
    [InlineData("set_theme_fonts", "\"font\": \"+Headings\"")]
    [InlineData("formatting", "\"accent1 darker 25%\"")]
    [InlineData("lists", "contextual_spacing: true")]
    [InlineData("lists", "first list Word makes in a stretch of the document")]
    [InlineData("lists", "Tab on its first item indents the whole list")]
    [InlineData("bullet", "later clicks can reuse that list and its position")]
    [InlineData("numbered", "later clicks can reuse that list and its position")]
    [InlineData("set_list", "reuse the list they made last")]
    [InlineData("set_list", "a list style in `style` gives its own kind")]
    [InlineData("create_style", "`contextual_spacing`")]
    [InlineData("edit_style", "clear: [\"contextual_spacing\"]")]
    [InlineData("formatting", "`contextual_spacing`")]
    [InlineData("numbered", "restarts the style's list")]
    [InlineData("edit_cell", "object forms cannot be mixed")]
    [InlineData("edit_table", "applied to every table border")]
    public void Help_DocumentsCommandSpecificBehavior(string topic, string expectedText)
    {
        var result = _help.GetHelp(topic);

        Assert.DoesNotContain("not found", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Dedicated option-level help has not yet been added", result, StringComparison.Ordinal);
        Assert.Contains(expectedText, result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("add_comment")]
    [InlineData("delete_footnote")]
    [InlineData("delete_endnote")]
    public void Help_ExplainsAnnotationSelection(string operation)
    {
        var result = _help.GetHelp(operation);
        Assert.Contains("annotation_id", result);
        Assert.Contains("more than one", result);
        Assert.Contains("paragraph ID", result);
    }
}
