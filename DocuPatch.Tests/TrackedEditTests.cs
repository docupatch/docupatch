using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Engine.Revisions;

namespace DocuPatch.Tests;

public class TrackedEditTests
{
    private static readonly XNamespace W = EditFixture.W;
    private static readonly XNamespace W14 = EditFixture.W14;
    private static readonly object Track = new { track_changes = true, author = "Claude" };

    private static XElement Document(EditFixture f) => XDocument.Parse(PackageText(f, "word/document.xml")).Root!;
    private static string PackageText(EditFixture f, string part)
    {
        using var zip = System.IO.Compression.ZipFile.OpenRead(f.Path);
        using var reader = new StreamReader(zip.GetEntry(part)!.Open());
        return reader.ReadToEnd();
    }
    private static string Id(EditFixture f, string text) =>
        Document(f).Descendants(W + "p").First(p => p.Value.Contains(text)).Attribute(W14 + "paraId")!.Value;
    private static string Tracked(EditFixture f, params object[] commands)
    {
        var before = Document(f);
        var result = f.TryEditWith(Track, commands);
        Assert.True(result.Ok, result.ErrorInfo?.Message ?? result.Result);
        // Rejecting only what this edit recorded gives the document back.
        var rejected = Document(f);
        var known = RevisionResolver.Changes(before).Select(e => e.Attribute(W + "id")?.Value).ToHashSet();
        RevisionResolver.Resolve(rejected, false, e => !known.Contains(e.Attribute(W + "id")?.Value) && e.Attribute(W + "author")?.Value == "Claude");
        Assert.Equal(RevisionCheck.Lines(before.Element(W + "body")!), RevisionCheck.Lines(rejected.Element(W + "body")!));
        return result.Result!;
    }

    private static EditFixture Sample()
    {
        var f = new EditFixture();
        f.Edit(new { h1 = "Agreement" }, new { p = "Payment is due within thirty days." }, new { p = "Second paragraph." },
            new { bullet = new[] { "First item", "Second item" } },
            new { table = new[] { new[] { "Name", "Cost" }, new[] { "Desk", "100" }, new[] { "Chair", "50" } } }, new { p = "Closing." });
        return f;
    }

    [Fact]
    public void EditsAreRecordedAndASecondRoundStacksOnThem()
    {
        using var f = Sample();
        var text = Tracked(f, new { edit = Id(f, "Payment"), find = "thirty", replace_with = "sixty" });
        Assert.Contains("2 tracked changes recorded", text);
        Assert.Contains("Payment is due within sixty days.", f.Explore());
        Assert.False(f.TryEdit(new { p = "plain" }).Ok); // still refused without tracking
        Tracked(f, new { edit = Id(f, "Payment"), find = "days", replace_with = "business days" }, new { add_after = Id(f, "Second paragraph"), p = "New clause." });
        Assert.Contains("within sixty business days", f.Explore());
    }

    [Fact]
    public void CommonCommandsAreTrackable()
    {
        using var f = Sample();
        var row = Document(f).Descendants(W + "tr").Last().Attribute(W14 + "paraId")!.Value;
        Tracked(f, new { delete = Id(f, "Second paragraph") });
        Tracked(f, new { delete_row = row });
        Tracked(f, new { edit = Id(f, "Agreement"), alignment = "center", bold = true });
        Tracked(f, new { add_after = Id(f, "First item"), text = "Middle item" });
        Tracked(f, new { p = "At the end" }, new { bullet = new[] { "x", "y" } });
        Tracked(f, new { table = new[] { new[] { "a", "b" } } }, new { p = "after table" });
        Tracked(f, new { add_footnote = Id(f, "Closing"), text = "A note" });
        Tracked(f, new { add_hyperlink = Id(f, "Closing"), text = "site", url = "https://example.com" });
        Tracked(f, new { move = Id(f, "Closing"), after = Id(f, "Agreement") });
    }

    [Fact]
    public void WhatWordCannotTrackIsRefusedAndNothingIsSaved()
    {
        using var f = Sample();
        foreach (var command in new object[]
                 {
                     new { set_metadata = new { title = "x" } }, new { set_header = "default", content = "Top" },
                     new { edit_style = "Heading1", bold = false, color = "FF0000" }
                 })
        {
            var before = File.ReadAllBytes(f.Path);
            var result = f.TryEditWith(Track, command);
            Assert.False(result.Ok, result.Result);
            Assert.True((result.Result + result.ErrorInfo?.Code).Contains("CHANGE_NOT_TRACKABLE"), result.Result);
            Assert.Equal(before, File.ReadAllBytes(f.Path));
        }
    }

    [Fact]
    public void CommentsAndNotesOnDeletedTextStayUntilItIsAccepted()
    {
        using var f = Sample();
        f.Edit(new { add_comment = Id(f, "Second paragraph"), text = "Why?" }, new { add_footnote = Id(f, "Second paragraph"), text = "Source" });
        Tracked(f, new { delete = Id(f, "Second paragraph") });
        Assert.Contains("Why?", PackageText(f, "word/comments.xml"));
        Assert.Contains("Source", PackageText(f, "word/footnotes.xml"));
    }

    [Fact]
    public void MovingBetweenACellAndTheBodyKeepsIdsUnique()
    {
        using var f = Sample();
        Tracked(f, new { move = Id(f, "Second paragraph"), after = Id(f, "Chair") });
        var ids = Document(f).Descendants().Select(e => e.Attribute(W14 + "paraId")?.Value).OfType<string>().ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Ok(f.TryEdit(new { accept_changes = "all" }));
    }

    [Theory]
    [InlineData("accept_changes")]
    [InlineData("reject_changes")]
    public void MovedTextKeepsItsCommentThreadAndNoteEitherWay(string resolve)
    {
        using var f = Sample();
        f.Edit(new { add_comment = Id(f, "Second paragraph"), text = "Why?" }, new { add_footnote = Id(f, "Second paragraph"), text = "Source" });
        var id = int.Parse(XDocument.Parse(PackageText(f, "word/comments.xml")).Root!.Elements().Single().Attribute(W + "id")!.Value);
        f.Edit(new { reply_comment = id, text = "Because" });
        Tracked(f, new { move = Id(f, "Second paragraph"), after = Id(f, "Closing") });
        Ok(f.TryEdit(new Dictionary<string, object> { [resolve] = "all" }));
        var paragraph = Document(f).Descendants(W + "p").Single(p => p.Value.Contains("Second paragraph"));
        Assert.Equal(2, paragraph.Descendants(W + "commentReference").Count());
        Assert.Equal(2, Document(f).Descendants(W + "commentReference").Count());
        Assert.Equal(2, XDocument.Parse(PackageText(f, "word/comments.xml")).Root!.Elements().Count());
        var note = Assert.Single(Document(f).Descendants(W + "footnoteReference")).Attribute(W + "id")!.Value;
        Assert.Contains("Source", XDocument.Parse(PackageText(f, "word/footnotes.xml")).Root!.Elements().Single(e => e.Attribute(W + "id")?.Value == note).Value);
        Assert.Contains("reply to", f.Explore());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlainParagraphInsertedInAListKeepsTheListTogether(bool numberedByStyle)
    {
        using var f = Sample();
        f.Edit(new { numbered = new[] { "Item one", "Item two" } });
        if (numberedByStyle)
        {
            var numId = Document(f).Descendants(W + "p").Single(p => p.Value == "Item two").Descendants(W + "numId").Single().Attribute(W + "val")!.Value;
            f.Edit(new { create_style = "Clause", numbering = new { num_id = int.Parse(numId), level = 0 } });
            f.Edit(new { edit = Id(f, "Item one"), style = "Clause" }, new { edit = Id(f, "Item two"), style = "Clause" });
        }
        Tracked(f, new { add_after = Id(f, "Item one"), text = "Plain", style = "Normal" });
        var added = Document(f).Descendants(W + "p").Single(p => p.Value == "Plain");
        Assert.Single(added.Descendants(W + "pPrChange"));
        Ok(f.TryEdit(new { reject_changes = Id(f, "Plain") })); // one change to the reader: text, mark, and formatting
        Assert.DoesNotContain("Plain", Document(f).Value);
        Assert.Empty(Document(f).Descendants(W + "pPrChange"));
    }

    [Fact]
    public void DryRunReportsAndSavesNothing()
    {
        using var f = Sample();
        var before = File.ReadAllBytes(f.Path);
        var result = f.TryEditWith(new { track_changes = true, dry_run = true }, new { p = "x" });
        Assert.True(result.Ok, result.Result);
        Assert.Contains("would be recorded", result.Result);
        Assert.Equal(before, File.ReadAllBytes(f.Path));
    }

    private static string Ok(DirectResponse r) { Assert.True(r.Ok, r.ErrorInfo?.Message ?? r.Result); return r.Result!; }

    [Fact]
    public void ChangesCanBeListedAndResolvedByIdAuthorAndPlace()
    {
        using var f = Sample();
        var start = RevisionCheck.Lines(Document(f).Element(W + "body")!);
        Ok(f.TryEditWith(new { track_changes = true, author = "Ann" }, new { edit = Id(f, "Payment"), find = "thirty", replace_with = "sixty" }));
        Ok(f.TryEditWith(new { track_changes = true, author = "Bob" }, new { edit = Id(f, "Second paragraph"), find = "Second", replace_with = "Third" }));
        var list = f.Explore("changes");
        Assert.Contains("Ann 2, Bob 2", list);
        Assert.Contains("deleted \"thirty\"", list);
        Ok(f.TryEdit(new { reject_changes = "all", author = "Bob" }));
        Assert.Contains("Second paragraph.", f.Explore());
        var ids = RevisionResolver.Changes(Document(f)).Select(c => int.Parse(c.Attribute(W + "id")!.Value)).ToArray();
        Ok(f.TryEdit(new { reject_changes = ids }));
        Assert.Contains("No pending changes", f.Explore("changes"));
        Assert.Equal(start, RevisionCheck.Lines(Document(f).Element(W + "body")!));
        f.Edit(new { p = "Ordinary editing works again" });
    }

    [Fact]
    public void ResolvingIsRefusedWhenMixedOrWhenNothingMatches()
    {
        using var f = Sample();
        Tracked(f, new { p = "x" });
        f.EditFails("cannot be combined", new { accept_changes = "all" }, new { p = "y" });
        f.EditFails("no pending changes by 'Zed'", new { accept_changes = "all", author = "Zed" });
        f.EditFails("No pending change has ID", new { accept_changes = 99999 });
    }

    [Fact]
    public void AcceptingADeletionTakesItsCommentsAndNotes()
    {
        using var f = Sample();
        f.Edit(new { add_comment = Id(f, "Second paragraph"), text = "Why?" }, new { add_footnote = Id(f, "Second paragraph"), text = "Source" });
        Tracked(f, new { delete = Id(f, "Second paragraph") });
        Ok(f.TryEdit(new { accept_changes = "all" }));
        Assert.DoesNotContain("Why?", PackageText(f, "word/comments.xml"));
        Assert.DoesNotContain("Source", PackageText(f, "word/footnotes.xml"));
        Assert.DoesNotContain("commentReference", PackageText(f, "word/document.xml"));
    }

    [Fact]
    public void CommentThreadsCanBeAnsweredResolvedAndReopened()
    {
        using var f = Sample();
        f.Edit(new { add_comment = Id(f, "Payment"), text = "Why thirty?", author = "Ann" });
        var id = int.Parse(XDocument.Parse(PackageText(f, "word/comments.xml")).Root!.Elements().Single().Attribute(W + "id")!.Value);
        f.Edit(new { reply_comment = id, text = "Standard terms", author = "Claude" });
        f.Edit(new { reply_comment = $"comment-{id + 1}", text = "Thanks", author = "Ann" });
        var view = f.Explore();
        Assert.Equal(2, view.Split($"reply to comment-{id}").Length - 1);
        f.Edit(new { resolve_comment = id + 1 });
        Assert.Contains("resolved", f.Explore());
        f.Edit(new { resolve_comment = id, resolved = false });
        Assert.DoesNotContain(", resolved", f.Explore());
        Assert.Contains("commentsExtended+xml", PackageText(f, "[Content_Types].xml"));
        Assert.Equal(3, Document(f).Descendants(W + "commentReference").Count());
        f.Edit(new { delete_comment = Id(f, "Payment"), annotation_id = id });
        Assert.Empty(Document(f).Descendants(W + "commentReference"));
        f.EditFails("No comment has ID", new { reply_comment = 77, text = "x" });
    }

    [Fact]
    public void RepliesWorkBesidePendingChangesAndAreNotTracked()
    {
        using var f = Sample();
        f.Edit(new { add_comment = Id(f, "Payment"), text = "Why?", author = "Ann" });
        Tracked(f, new { edit = Id(f, "Payment"), find = "thirty", replace_with = "sixty" });
        var count = RevisionResolver.Changes(Document(f)).Count();
        var id = XDocument.Parse(PackageText(f, "word/comments.xml")).Root!.Elements().Single().Attribute(W + "id")!.Value;
        Assert.Contains("0 tracked changes", Tracked(f, new { reply_comment = int.Parse(id), text = "Changed", author = "Claude" }));
        Assert.Equal(count, RevisionResolver.Changes(Document(f)).Count());
        Assert.Contains("reply to", f.Explore());
        // Without its own author, a reply is signed with the edit's author.
        Assert.Contains("as Claude", Tracked(f, new { reply_comment = int.Parse(id), text = "Done" }));
    }
}
