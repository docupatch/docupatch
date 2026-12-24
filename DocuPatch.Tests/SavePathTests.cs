using DocuPatch.Engine;

namespace DocuPatch.Tests;

/// <summary>Saving keeps the file the user has: its real location, permissions, and modification time.</summary>
public class SavePathTests
{
    private static string FirstParagraph(EditFixture fixture) => fixture.Read("word/document.xml")
        .Descendants(EditFixture.W + "p").First().Attribute(EditFixture.W14 + "paraId")!.Value;

    [Fact]
    public void Save_UpdatesTheModificationTime()
    {
        using var fixture = new EditFixture();
        var old = new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(fixture.Path, old);

        fixture.Edit(new { p = "Saved", after = "last" });

        Assert.True(File.GetLastWriteTimeUtc(fixture.Path) > DateTime.UtcNow.AddMinutes(-5));
    }

    [Fact]
    public void Save_ThroughASymbolicLink_UpdatesTheLinkedDocument()
    {
        if (OperatingSystem.IsWindows()) return; // creating links needs a privilege there
        using var fixture = new EditFixture();
        var link = Path.Combine(Path.GetDirectoryName(fixture.Path)!, "link.docx");
        File.CreateSymbolicLink(link, fixture.Path);

        var response = fixture.TryEditAt(link, new { p = "Through the link", after = "last" });

        Assert.True(response.Ok, response.Result);
        Assert.NotNull(new FileInfo(link).LinkTarget);
        Assert.Contains(fixture.Read("word/document.xml").Descendants(EditFixture.W + "p"), p => p.Value == "Through the link");
    }

    [Fact]
    public void Save_KeepsTheFilePermissions()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new EditFixture();
        File.SetUnixFileMode(fixture.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        fixture.Edit(new { p = "Private", after = "last" });

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(fixture.Path));
    }

    [Theory]
    [InlineData("~$ixture.docx")]
    [InlineData(".~lock.fixture.docx#")]
    public void Save_IsRefusedWhileAnEditorHasTheDocumentOpen(string lockName)
    {
        if (OperatingSystem.IsWindows()) return; // Windows refuses through the open file itself
        using var fixture = new EditFixture();
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(fixture.Path)!, lockName), "owner");

        var message = fixture.EditFails("FILE_LOCKED", new { p = "Blocked", after = "last" });

        Assert.Contains(lockName, message);
    }

    [Theory]
    [InlineData("~$port.docx")]            // Word's owner file for an open "port.docx"
    [InlineData("~$xture.docx")]           // not the owner file Word makes for "fixture.docx"
    public void Save_IgnoresOtherDocumentsOwnerFiles(string lockName)
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new EditFixture();
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(fixture.Path)!, lockName), "owner");

        fixture.Edit(new { p = "Saved", after = "last" });
    }

    [Fact]
    public void DryRun_IsRefusedLikeTheSaveWhileAnEditorHasTheDocumentOpen()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new EditFixture();
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(fixture.Path)!, "~$ixture.docx"), "owner");

        var response = fixture.TryEditWith(new { dryRun = true }, new { p = "Blocked", after = "last" });

        Assert.False(response.Ok);
        Assert.Contains("FILE_LOCKED", response.Result);
    }

    [Fact]
    public void Output_ReplacesAnExistingFileOnlyWithOverwrite()
    {
        using var fixture = new EditFixture();
        var output = Path.Combine(Path.GetDirectoryName(fixture.Path)!, "other.docx");
        File.WriteAllText(output, "someone else's file");

        var refused = fixture.TryEditWith(new { output }, new { p = "Copy", after = "last" });
        Assert.False(refused.Ok);
        Assert.Contains("OUTPUT_EXISTS", refused.Result);
        Assert.Equal("someone else's file", File.ReadAllText(output));

        var replaced = fixture.TryEditWith(new { output, overwrite = true }, new { p = "Copy", after = "last" });
        Assert.True(replaced.Ok, replaced.Result);
        Assert.NotEqual("someone else's file", File.ReadAllText(output));
    }

    [Fact]
    public void Save_WorksForTheLongestFileNames()
    {
        using var fixture = new EditFixture();
        var longPath = Path.Combine(Path.GetDirectoryName(fixture.Path)!, new string('n', 245) + ".docx");
        File.Copy(fixture.Path, longPath);

        var response = fixture.TryEditAt(longPath, new { p = "Long name", after = "last" });

        Assert.True(response.Ok, response.Result);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(longPath)!, "n*.docx"));
    }

    [Fact]
    public void MoveNoReplace_NeverReplacesAnExistingFile()
    {
        using var fixture = new EditFixture();
        var directory = Path.GetDirectoryName(fixture.Path)!;
        var source = Path.Combine(directory, "a.tmp");
        var destination = Path.Combine(directory, "b.tmp");
        File.WriteAllText(source, "new");
        File.WriteAllText(destination, "existing");

        Assert.ThrowsAny<IOException>(() => FileVersion.MoveNoReplace(source, destination));
        Assert.Equal("existing", File.ReadAllText(destination));

        File.Delete(destination);
        FileVersion.MoveNoReplace(source, destination);
        Assert.Equal("new", File.ReadAllText(destination));
        Assert.False(File.Exists(source));
    }

    [Fact]
    public void SiblingPath_StaysWithinTheNameLimit()
    {
        var path = FileVersion.SiblingPath(Path.Combine(Path.GetTempPath(), new string('é', 200) + ".docx"), ".recovery.docx");
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(Path.GetFileName(path)) <= 255);
        Assert.EndsWith(".recovery.docx", path);
    }

    [Fact]
    public void UnreadableSource_AndNulInAPath_AreReportedClearly()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return; // root reads anything
        using var fixture = new EditFixture();
        File.SetUnixFileMode(fixture.Path, UnixFileMode.None);
        try
        {
            var edit = fixture.TryEdit(new { p = "x", after = "last" });
            Assert.Contains("ACCESS_DENIED", edit.Result);
            Assert.Contains("ACCESS_DENIED", fixture.ExploreRaw());
        }
        finally { File.SetUnixFileMode(fixture.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }

        var nul = fixture.TryEditWith(new { output = "bad\0name.docx" }, new { p = "x", after = "last" });
        Assert.Contains("INVALID_COMMAND", nul.Result);
    }

    [Fact]
    public void Output_ThroughADanglingLink_IsCreatedWithoutOverwrite()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new EditFixture();
        var directory = Path.GetDirectoryName(fixture.Path)!;
        var link = Path.Combine(directory, "out-link.docx");
        File.CreateSymbolicLink(link, Path.Combine(directory, "out-target.docx"));

        var response = fixture.TryEditWith(new { output = link }, new { p = "Through the link", after = "last" });

        Assert.True(response.Ok, response.Result);
        Assert.True(File.Exists(Path.Combine(directory, "out-target.docx")));
        Assert.NotNull(new FileInfo(link).LinkTarget);
    }

    [Fact]
    public void DeletedSource_IsReportedAsChanged()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Loaded", after = "last" });
        var id = FirstParagraph(fixture);
        File.Delete(fixture.Path);

        var response = fixture.TryEdit(new { edit = id, text = "x" });

        Assert.False(response.Ok);
        Assert.NotEqual("INTERNAL_ERROR", response.ErrorInfo?.Code);
    }
}
