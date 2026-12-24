using System.Text.Json;
using System.ComponentModel;
using System.Reflection;
using DocuPatch.Models;
using DocuPatch.Tools;

namespace DocuPatch.Tests;

public class EditResultTests
{
    [Fact]
    public void SuccessfulResult_StatesTheActualValidationScope()
    {
        var result = new EditResult { ProtectedElementsValid = true, PackageIntegrityValid = true };
        result.Succeeded.Add(new CommandResult
        {
            Index = 0,
            CommandType = CommandType.Edit,
            Success = true,
            ModifiedId = "A1B2C3D4"
        });

        var markdown = result.ToMarkdown();
        var json = JsonSerializer.Serialize(result.ToJsonObject());

        Assert.Contains("Protected-element checks: passed", markdown, StringComparison.Ordinal);
        Assert.Contains("Package-integrity checks: passed", markdown, StringComparison.Ordinal);
        Assert.Contains("Rendered appearance and full OOXML schema conformance are not verified", markdown, StringComparison.Ordinal);
        Assert.Contains("\"safety_checks_passed\":true", json, StringComparison.Ordinal);
        Assert.DoesNotContain("rendering_evaluated", json, StringComparison.Ordinal);
        Assert.DoesNotContain("pagination_evaluated", json, StringComparison.Ordinal);
    }

    [Fact]
    public void EditTool_DoesNotClaimToValidateRenderingOrFullSchemaConformance()
    {
        var method = typeof(EditTool).GetMethod(nameof(EditTool.Edit));
        var description = method?.GetCustomAttribute<DescriptionAttribute>()?.Description;

        Assert.Contains("protected-element checks, and package-integrity checks", description, StringComparison.Ordinal);
        Assert.Contains("does not verify rendered appearance or full OOXML schema conformance", description, StringComparison.Ordinal);
    }
}
