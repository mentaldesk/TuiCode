using TuiCode.Editor;
using TuiCode.Workbench.Review;

namespace TuiCode.Tests;

public class WalkthroughTests
{
    private const string Json = """
        {
          "head": "67083c69d9a46d97d1e6979605d4dfb8a0edeeb9",
          "intro": ["Lets a build opt in to `SentryUseCLIv4`."],
          "stops": [
            {
              "title": "The switch",
              "part": "Build",
              "notes": ["Adds the property."],
              "changes": [{ "path": "a.txt", "from": 1, "to": 3 }]
            },
            { "part": "Build", "notes": ["No title, so not a stop."] },
            {
              "title": "Uploads",
              "part": "Product code",
              "builds": [1],
              "why": "Needs the switch.",
              "flags": [
                { "kind": "question", "path": "a.txt", "line": 9, "text": "Waits for `symbols`." },
                { "kind": "fix", "path": "a.txt", "line": 10, "text": "Typo." },
                { "kind": "checked", "path": "a.txt", "line": 11, "text": "Fine." }
              ],
              "changes": [{ "path": "a.txt", "from": 8, "to": 12 }],
              "more": [{ "path": "b.txt", "from": 1, "to": 2 }]
            }
          ]
        }
        """;

    [Fact]
    public void Parse_reads_the_intro_stops_flags_and_ranges()
    {
        var walkthrough = Walkthrough.Parse(Json)!;

        Assert.Equal("67083c69d9a46d97d1e6979605d4dfb8a0edeeb9", walkthrough.Head);
        Assert.Equal(["Lets a build opt in to `SentryUseCLIv4`."], walkthrough.Intro);
        Assert.Equal(["The switch", "Uploads"], walkthrough.Stops.Select(s => s.Title));
        var uploads = walkthrough.Stops[1];
        Assert.Equal(2, uploads.Number);
        Assert.Equal([1], uploads.Builds);
        Assert.Equal("Needs the switch.", uploads.Why);
        Assert.Equal([FlagKind.Question, FlagKind.Fix, FlagKind.Checked], uploads.Flags.Select(f => f.Kind));
        Assert.Equal(2, uploads.Asks);
        Assert.Equal(new WalkthroughRange("a.txt", 8, 12), Assert.Single(uploads.Changes));
        Assert.Equal(new WalkthroughRange("b.txt", 1, 2), Assert.Single(uploads.More));
        Assert.Equal(["a.txt", "b.txt"], walkthrough.Paths);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{\"intro\": []}")]
    [InlineData("{\"stops\": 3}")]
    public void Parse_returns_null_for_text_that_isnt_a_walkthrough(string json) =>
        Assert.Null(Walkthrough.Parse(json));

    [Fact]
    public void FileDiff_keeps_three_lines_of_context_around_each_change()
    {
        string[] before = ["1", "2", "3", "4", "5", "6", "7", "8", "9", "10", "11", "12", "13", "14"];
        string[] after = ["1", "2", "3", "4", "5", "six", "7", "8", "9", "10", "11", "12", "13", "14"];

        var diff = new FileDiff("a.txt", before, after);

        Assert.Equal(["3", "4", "5", "6", "six", "7", "8", "9"], diff.Lines.Select(l => l.Text));
        Assert.Equal((1, 1), (diff.Added, diff.Removed));
    }

    [Fact]
    public void FileDiff_places_a_removed_line_at_the_line_it_sat_before()
    {
        var diff = new FileDiff("a.txt", ["a", "gone", "b"], ["a", "b"]);

        var removed = Assert.Single(diff.Lines, l => l.Kind == DiffLineKind.Removed);
        Assert.Equal((2, (int?)null, 2), (removed.Old!.Value, removed.New, removed.Place));
        Assert.Equal([1, 2, 2], diff.Lines.Select(l => l.Place));
    }

    [Fact]
    public void FileDiff_places_a_deleted_file_s_lines_by_their_old_numbers()
    {
        var diff = new FileDiff("a.txt", ["a", "b", "c"], [], deleted: true);

        Assert.Equal([1, 2, 3], diff.Lines.Select(l => l.Place));
        Assert.Equal([0, 1], diff.Select(1, 2));
    }

    [Fact]
    public void A_stop_shows_the_diff_lines_its_range_takes_with_a_gap_naming_the_stop_that_explains_the_rest()
    {
        string[] before = [.. Enumerable.Range(1, 20).Select(i => $"line {i}")];
        var after = before.ToArray();
        after[1] = "changed 2";
        after[17] = "changed 18";
        var file = new FileDiff("a.txt", before, after);
        var walkthrough = new Walkthrough(null, [],
        [
            Stop(1, "First", [new WalkthroughRange("a.txt", 1, 3), new WalkthroughRange("a.txt", 19, 20)]),
            Stop(2, "Second", [new WalkthroughRange("a.txt", 15, 18)]),
        ]);

        var rows = WalkthroughPage.Lay(walkthrough, 1, Files(file), 80, moreOpen: false, "intro");

        var code = rows.Where(r => r.Kind is PageRowKind.Code or PageRowKind.Gap).ToList();
        Assert.Equal(
            ["line 1", "line 2", "changed 2", "line 3", "gap 2", "line 19", "line 20"],
            code.Select(r => r.Kind == PageRowKind.Gap ? $"gap {r.Stop}" : r.Line.Text));
        Assert.Single(WalkthroughPage.ChangeStarts(rows));
    }

    [Fact]
    public void A_range_across_two_hunks_shows_a_gap_where_git_leaves_lines_out()
    {
        string[] before = [.. Enumerable.Range(1, 20).Select(i => $"line {i}")];
        var after = before.ToArray();
        after[1] = "changed 2";
        after[17] = "changed 18";
        var file = new FileDiff("a.txt", before, after);
        var walkthrough = new Walkthrough(null, [], [Stop(1, "Both", [new WalkthroughRange("a.txt", 1, 20)])]);

        var rows = WalkthroughPage.Lay(walkthrough, 1, Files(file), 80, moreOpen: false, "intro");

        var code = rows.Where(r => r.Kind is PageRowKind.Code or PageRowKind.Gap).Select(r => r.Kind == PageRowKind.Gap ? "gap" : r.Line.Text).ToList();
        Assert.Equal(["line 4", "line 5", "gap", "line 15", "line 16"], code[4..9]);
    }

    [Fact]
    public void More_changes_stay_folded_until_opened()
    {
        var file = new FileDiff("b.txt", ["x"], ["y"]);
        var stop = Stop(1, "One", []) with { More = [new WalkthroughRange("b.txt", 1, 1)] };
        var walkthrough = new Walkthrough(null, [], [stop]);

        var folded = WalkthroughPage.Lay(walkthrough, 1, Files(file), 80, moreOpen: false, "intro");
        var open = WalkthroughPage.Lay(walkthrough, 1, Files(file), 80, moreOpen: true, "intro");

        var more = Assert.Single(folded, r => r.Kind == PageRowKind.More);
        Assert.Equal("▸ More changes like these: 2 lines in b.txt", more.Spans[0].Text);
        Assert.DoesNotContain(folded, r => r.Kind == PageRowKind.Code);
        Assert.Equal(["x", "y"], open.Where(r => r.Kind == PageRowKind.Code).Select(r => r.Line.Text));
    }

    [Fact]
    public void A_range_in_a_file_the_branch_doesnt_change_says_so()
    {
        var walkthrough = new Walkthrough(null, [], [Stop(1, "One", [new WalkthroughRange("missing.txt", 1, 5)])]);

        var rows = WalkthroughPage.Lay(walkthrough, 1, Files(), 80, moreOpen: false, "intro");

        Assert.Contains(rows, r => r.Spans.Any(s => s.Text == "Not changed in this branch"));
    }

    [Fact]
    public void Wrap_breaks_at_spaces_and_keeps_inline_code_as_its_own_span()
    {
        var lines = WalkthroughPage.Wrap(WalkthroughPage.Inline("Sets `SentryUseCLIv4` to true for every build", SpanStyle.Text), 20);

        Assert.Equal(["Sets SentryUseCLIv4", "to true for every", "build"], lines.Select(l => string.Concat(l.Select(s => s.Text))));
        Assert.Equal([SpanStyle.Text, SpanStyle.Code], lines[0].Select(s => s.Style));
    }

    [Fact]
    public void Wrap_breaks_a_word_wider_than_the_line()
    {
        var lines = WalkthroughPage.Wrap([new Span("abcdefghij")], 4);

        Assert.Equal(["abcd", "efgh", "ij"], lines.Select(l => string.Concat(l.Select(s => s.Text))));
    }

    [Fact]
    public void Copy_takes_the_whole_flag_from_any_of_its_rows_with_its_kind_and_place_first()
    {
        const string text = "`Close()` runs `Reset()`, which sets the observer to null until something registers again.";
        var placed = new WalkthroughFlag(FlagKind.Question, "src/Tracker.cs", 277, text);
        var unplaced = new WalkthroughFlag(FlagKind.Note, "", 0, text);
        var walkthrough = new Walkthrough(null, [], [Stop(1, "One", []) with { Flags = [placed, unplaced] }]);

        var rows = WalkthroughPage.Lay(walkthrough, 1, Files(), 30, moreOpen: false, "intro").Where(r => r.Kind == PageRowKind.Flag).ToList();

        Assert.True(rows.Count(r => r.Flag == placed) > 3);
        Assert.All(rows.Where(r => r.Flag == placed), row =>
            Assert.Equal(new PageCopy($"Worth a look · Tracker.cs:277\n{text}", PageCopyKind.Flag), WalkthroughPage.Copy(row)));
        Assert.All(rows.Where(r => r.Flag == unplaced), row =>
            Assert.Equal(new PageCopy($"Note\n{text}", PageCopyKind.Flag), WalkthroughPage.Copy(row)));
    }

    [Fact]
    public void Copy_takes_the_whole_paragraph_from_any_row_of_a_note_or_the_introduction()
    {
        const string intro = "Two changes to `a.txt`, and why whatever reads it next needs both of them.";
        const string why = "Needs `Reset()` from the stop before, which it calls on every close.";
        const string note = "Renames `line 2` so that whatever reads the file next finds the name it expects.";
        var walkthrough = new Walkthrough(null, [intro], [Stop(1, "One", []) with { Why = why, Notes = [note] }]);

        var introduction = WalkthroughPage.Lay(walkthrough, 0, Files(), 30, moreOpen: false, "intro").Where(r => r.Kind == PageRowKind.Prose).ToList();
        var stop = WalkthroughPage.Lay(walkthrough, 1, Files(), 30, moreOpen: false, "intro").Where(r => r.Kind == PageRowKind.Prose).ToList();

        Assert.True(introduction.Count > 2);
        Assert.All(introduction, row => Assert.Equal(new PageCopy(intro, PageCopyKind.Note), WalkthroughPage.Copy(row)));
        Assert.Equal([why, note], stop.Select(r => WalkthroughPage.Copy(r).Text).Distinct());
        Assert.All(stop, row => Assert.Equal(PageCopyKind.Note, WalkthroughPage.Copy(row).Kind));
    }

    [Fact]
    public void Copy_takes_a_stop_s_title_and_any_other_row_as_it_shows()
    {
        var file = new FileDiff("a.txt", ["x"], ["y"]);
        var walkthrough = new Walkthrough(null, [], [Stop(1, "The `switch`", [new WalkthroughRange("a.txt", 1, 1)]) with { Part = "Build" }]);

        var rows = WalkthroughPage.Lay(walkthrough, 1, Files(file), 30, moreOpen: false, "intro");

        Assert.Equal(new PageCopy("The `switch`", PageCopyKind.Title), WalkthroughPage.Copy(rows.Single(r => r.Kind == PageRowKind.Title)));
        Assert.Equal(new PageCopy("Build", PageCopyKind.Lines), WalkthroughPage.Copy(rows.Single(r => r.Kind == PageRowKind.Meta)));
        Assert.Equal(["x", "y"], rows.Where(r => r.Kind == PageRowKind.Code).Select(r => WalkthroughPage.Copy(r)).Select(c => c.Kind == PageCopyKind.Lines ? c.Text : ""));
    }

    [Fact]
    public void A_stop_s_fingerprint_changes_with_its_lines_and_nothing_else()
    {
        var walkthrough = Walkthrough.Parse(Json)!;
        var stop = walkthrough.Stops[0];
        string[] before = ["a", "b", "c", "d", "e", "f", "g", "h", "i", "j"];
        var after = before.ToArray();
        after[1] = "B";
        var other = after.ToArray();
        other[8] = "I";
        var touched = after.ToArray();
        touched[2] = "C";

        var print = WalkthroughPage.Fingerprint(stop, Files(new FileDiff("a.txt", before, after)));

        Assert.Equal(print, WalkthroughPage.Fingerprint(stop, Files(new FileDiff("a.txt", before, after))));
        Assert.Equal(print, WalkthroughPage.Fingerprint(stop, Files(new FileDiff("a.txt", before, other))));
        Assert.NotEqual(print, WalkthroughPage.Fingerprint(stop, Files(new FileDiff("a.txt", before, touched))));
    }

    [Fact]
    public void Reviewed_stops_are_kept_per_branch()
    {
        var fs = new MockFileSystem();
        var store = new WalkthroughStore(fs, "/home/.tui/walkthroughs");
        var review = Review("feature");

        store.SetReviewed(review, 3, "c3");
        store.SetReviewed(review, 1, "a1");
        store.SetReviewed(review, 3, null);

        Assert.Equal(new Dictionary<int, string> { [1] = "a1" }, store.Reviewed(review));
        Assert.Empty(store.Reviewed(Review("other")));
    }

    [Fact]
    public void A_branch_without_a_walkthrough_reads_as_none()
    {
        var fs = new MockFileSystem();
        var store = new WalkthroughStore(fs, "/home/.tui/walkthroughs");

        Assert.Null(store.Read(Review("feature")));
        fs.AddFile(store.PathFor(Review("feature")), new MockFileData(Json));
        Assert.Equal(2, store.Read(Review("feature"))!.Stops.Count);
    }

    [Fact]
    public void A_stop_is_written_unless_it_says_otherwise()
    {
        var walkthrough = Walkthrough.Parse(Json.Replace("\"title\": \"Uploads\",", "\"title\": \"Uploads\", \"written\": false,"))!;

        Assert.True(walkthrough.Stops[0].Written);
        Assert.False(walkthrough.Stops[1].Written);
    }

    [Fact]
    public void While_it_s_being_written_the_page_says_how_far_it_has_got_beside_a_spinner()
    {
        var walkthrough = Walkthrough.Parse(Json.Replace("\"title\": \"Uploads\",", "\"title\": \"Uploads\", \"written\": false,"))!;

        var intro = WalkthroughPage.Lay(walkthrough, 0, Files(), 80, moreOpen: false, "intro", writing: true);
        var outlined = WalkthroughPage.Lay(walkthrough, 2, Files(), 80, moreOpen: false, "intro", writing: true);
        var stopped = WalkthroughPage.Lay(walkthrough, 2, Files(), 80, moreOpen: false, "intro");
        var empty = WalkthroughPage.Lay(new Walkthrough(null, [], []), 0, Files(), 80, moreOpen: false, "intro", writing: true);

        Assert.Equal("Writing… 1 of 2 stops written", Text(intro.First(r => r.Kind == PageRowKind.Meta)));
        Assert.Equal("Being written…", Text(outlined.First(r => r.Kind == PageRowKind.Prose)));
        Assert.Equal("Not written: the writing stopped before this stop.", Text(stopped.First(r => r.Kind == PageRowKind.Prose)));
        Assert.Equal("Writing the outline…", Text(empty.First(r => r.Kind == PageRowKind.Meta)));
        Assert.True(empty.First(r => r.Kind == PageRowKind.Meta).Busy);
        Assert.True(outlined.First(r => r.Kind == PageRowKind.Prose).Busy);
        Assert.DoesNotContain(stopped, r => r.Busy);
    }

    [Fact]
    public void Clearing_a_branch_s_walkthrough_forgets_its_reviewed_stops_too()
    {
        var fs = new MockFileSystem();
        var store = new WalkthroughStore(fs, "/home/.tui/walkthroughs");
        var review = Review("feature");
        fs.AddFile(store.PathFor(review), new MockFileData(Json));
        store.SetReviewed(review, 1, "a1");

        store.Clear(review);

        Assert.Null(store.ReadText(review));
        Assert.Empty(store.Reviewed(review));
        Assert.True(fs.Directory.Exists(fs.Path.GetDirectoryName(store.PathFor(review))));
    }

    private static string Text(PageRow row) => string.Concat(row.Spans.Select(s => s.Text)).Trim();

    private static BranchReview Review(string branch) => new("/work", branch, "main", "b45e", []);

    private static WalkthroughStop Stop(int number, string title, IReadOnlyList<WalkthroughRange> changes) =>
        new(number, title, "", [], "", [], [], changes, []);

    private static Dictionary<string, FileDiff> Files(params FileDiff[] files) => files.ToDictionary(f => f.Path);
}
