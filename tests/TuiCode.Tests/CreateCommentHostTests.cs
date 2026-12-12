using MentalDesk.Tui.Fields;
using MentalDesk.Tui.Theming;
using Terminal.Gui.Drawing;
using Attribute = Terminal.Gui.Drawing.Attribute;
using Terminal.Gui.Drivers;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using TuiCode.Abstractions;
using TuiCode.Explorer;
using TuiCode.Workbench;
using TuiCode.Workbench.Controls;
using TuiCode.Workbench.Parts;
using TuiCode.Workbench.Review;
using TuiCode.Workbench.Services;

namespace TuiCode.Tests;

// Drives `cc` (#188) through the host against a fake git and gh. Boots a TG Application — serialised (#77).
public class CreateCommentHostTests : StaticConfigurationTest
{
    private const string Head = "e11a";

    private readonly MockFileSystem _fs = new();
    private readonly FakeGitCli _git = new();
    private readonly FakeGitHubCli _gitHub = new();

    public CreateCommentHostTests()
    {
        _fs.AddFile("/work/src/a.txt", new MockFileData("alpha\nbravo\n"));
        _git.Root = _fs.Path.GetFullPath("/work");
        _git.Changes = [new GitChange(GitChangeKind.Modified, "src/a.txt")];
        _git.RepoFiles["b45e:src/a.txt"] = "alpha\nBRAVO\n";
        _git.RepoFiles[$"{Head}:src/a.txt"] = "alpha\nbravo\n";
        _gitHub.PullRequest = new GitHubPullRequest(188, "Comments", "main", "feature", default, Head);
    }

    [Fact]
    public async Task Cc_drafts_a_comment_on_the_current_line_and_shows_it_under_it()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);

        await OpenDiff(host, workbench, commands);
        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.CreateComment),
            () => Dialog(workbench) is not null,
            () => Type(host, "Rename this?"),
            () => host.App.InjectKey(Key.Enter.WithCtrl),
            () => Dialog(workbench) is null);

        var diff = workbench.Editor.Group.ActiveDiffTab!;
        Assert.Equal([new DraftComment("src/a.txt", 1, "Rename this?")], diff.Drafts);
        Assert.Equal("Draft review: 1 comment", workbench.Sidebar.Review.DraftReviewText);
    }

    [Fact]
    public async Task Enter_in_the_comment_box_is_a_newline_and_Ctrl_Enter_adds_it()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);

        await OpenDiff(host, workbench, commands);
        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.CreateComment),
            () => Dialog(workbench) is not null,
            () => Type(host, "Rename"),
            () => host.App.InjectKey(Key.Enter),
            () => Type(host, "this?"),
            () => Assert.NotNull(Dialog(workbench)),
            () => host.App.InjectKey(Key.Enter.WithCtrl),
            () => Dialog(workbench) is null);

        Assert.Equal([new DraftComment("src/a.txt", 1, "Rename\nthis?")], workbench.Editor.Group.ActiveDiffTab!.Drafts);
    }

    [Fact]
    public async Task The_comment_box_shows_it_has_focus_as_soon_as_the_dialog_opens()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var shows = false;

        await OpenDiff(host, workbench, commands);
        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.CreateComment),
            () => Dialog(workbench) is not null,
            () => { shows = Dialog(workbench)!.SubViews.OfType<MultiLineField>().Single().BorderStyle == LineStyle.Heavy; },
            () => host.App.InjectKey(Key.Esc));

        Assert.True(shows);
    }

    [Fact]
    public async Task The_comment_box_paints_its_caret_where_typing_goes_with_the_terminal_cursor_hidden()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        Cursor? cursor = null;
        Attribute? painted = null, expected = null;

        await OpenDiff(host, workbench, commands);
        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.CreateComment),
            () => Dialog(workbench) is not null,
            () => Type(host, "Hi"),
            () => { },
            () =>
            {
                cursor = host.App.Driver!.GetCursor();
                var box = Dialog(workbench)!.SubViews.OfType<MultiLineField>().Single();
                var cell = box.ViewportToScreen(new System.Drawing.Point(2, 0));
                painted = host.App.Driver.Contents![cell.Y, cell.X].Attribute;
                expected = PaintedCaretColours.Of(box);
            },
            () => host.App.InjectKey(Key.Esc));

        Assert.Equal(CursorStyle.Hidden, cursor!.Style);
        Assert.Equal(expected, painted);
    }

    [Fact]
    public async Task The_dialog_is_titled_with_the_file_and_the_line_it_comments_on()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var title = "";

        await OpenDiff(host, workbench, commands);
        await HostSteps.Run(host,
            () => host.App.InjectKey(Key.CursorDown),
            () => commands.TryExecute(CommandIds.CreateComment),
            () => Dialog(workbench) is not null,
            () => { title = Dialog(workbench)!.Title; },
            () => host.App.InjectKey(Key.Esc));

        Assert.Equal("Comment on src/a.txt:2", title);
    }

    [Fact]
    public async Task A_draft_is_back_after_restarting()
    {
        using (var workbench = BuildWorkbench())
        using (var host = BuildHost(workbench, out var commands))
        {
            await OpenDiff(host, workbench, commands);
            await HostSteps.Run(host,
                () => commands.TryExecute(CommandIds.CreateComment),
                () => Dialog(workbench) is not null,
                () => Type(host, "Rename this?"),
                () => host.App.InjectKey(Key.Enter.WithCtrl),
                () => Dialog(workbench) is null);
        }

        using var reopened = BuildWorkbench();
        using var second = BuildHost(reopened, out var reopenedCommands);
        await OpenDiff(second, reopened, reopenedCommands);

        Assert.Equal(["Rename this?"], reopened.Editor.Group.ActiveDiffTab!.Drafts.Select(d => d.Body));
        Assert.Equal("Draft review: 1 comment", reopened.Sidebar.Review.DraftReviewText);
    }

    [Fact]
    public async Task Enter_on_a_draft_row_edits_it()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);

        await OpenDiff(host, workbench, commands);
        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.CreateComment),
            () => Dialog(workbench) is not null,
            () => Type(host, "Rename this?"),
            () => host.App.InjectKey(Key.Enter.WithCtrl),
            () => Dialog(workbench) is null,
            () => host.App.InjectKey(Key.CursorDown),
            () => workbench.Editor.Group.ActiveDiffTab!.CurrentDraft is not null,
            () => host.App.InjectKey(Key.Enter),
            () => Dialog(workbench) is not null,
            () => Assert.Equal("Rename this?", Dialog(workbench)!.Body),
            () => Type(host, " Or drop it?"),
            () => host.App.InjectKey(Key.Enter.WithCtrl),
            () => Dialog(workbench) is null);

        Assert.Equal(
            [new DraftComment("src/a.txt", 1, "Rename this? Or drop it?")],
            workbench.Editor.Group.ActiveDiffTab!.Drafts);
    }

    [Fact]
    public async Task Delete_takes_the_draft_away()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);

        await OpenDiff(host, workbench, commands);
        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.CreateComment),
            () => Dialog(workbench) is not null,
            () => Type(host, "Rename this?"),
            () => host.App.InjectKey(Key.Enter.WithCtrl),
            () => Dialog(workbench) is null,
            () => host.App.InjectKey(Key.CursorDown),
            () => workbench.Editor.Group.ActiveDiffTab!.CurrentDraft is not null,
            () => host.App.InjectKey(Key.Enter),
            () => Dialog(workbench) is not null,
            () => Click(Button(workbench, "Ctrl+D Delete")),
            () => Dialog(workbench) is null);

        Assert.Empty(workbench.Editor.Group.ActiveDiffTab!.Drafts);
        Assert.Equal("", workbench.Sidebar.Review.DraftReviewText);
    }

    [Fact]
    public async Task Ctrl_D_deletes_the_draft_while_typing_in_the_box()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        string? body = null;

        await OpenDiff(host, workbench, commands);
        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.CreateComment),
            () => Dialog(workbench) is not null,
            () => Type(host, "Rename this?"),
            () => host.App.InjectKey(Key.Enter.WithCtrl),
            () => Dialog(workbench) is null,
            () => host.App.InjectKey(Key.CursorDown),
            () => workbench.Editor.Group.ActiveDiffTab!.CurrentDraft is not null,
            () => host.App.InjectKey(Key.Enter),
            () => Dialog(workbench)?.MostFocused is MultiLineField,
            () =>
            {
                var dialog = Dialog(workbench)!;
                dialog.Deleted += (_, _) => body = dialog.Body;
                host.App.InjectKey(Key.D.WithCtrl);
            },
            () => Dialog(workbench) is null);

        Assert.Equal("Rename this?", body);
        Assert.Empty(workbench.Editor.Group.ActiveDiffTab!.Drafts);
        Assert.Equal("", workbench.Sidebar.Review.DraftReviewText);
    }

    [Fact]
    public async Task A_comment_without_a_body_says_so_and_drafts_nothing()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);

        await OpenDiff(host, workbench, commands);
        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.CreateComment),
            () => Dialog(workbench) is not null,
            () => host.App.InjectKey(Key.Enter.WithCtrl),
            () => Dialog(workbench)!.Alert.Message == "Comment is needed",
            () => host.App.InjectKey(Key.Esc));

        Assert.Empty(workbench.Editor.Group.ActiveDiffTab!.Drafts);
    }

    [Fact]
    public async Task An_empty_comment_marks_its_label_and_typing_clears_the_mark()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        string? marked = null, cleared = "unset", said = "unset";
        var focused = false;
        var height = 0;
        var usual = 0;

        await OpenDiff(host, workbench, commands);
        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.CreateComment),
            () => Dialog(workbench) is not null,
            () => { usual = Dialog(workbench)!.Frame.Height; },
            () => host.App.InjectKey(Key.Enter.WithCtrl),
            () => Dialog(workbench)!.Alert.Message == "Comment is needed",
            () => { marked = Dialog(workbench)!.FieldLabel.SchemeName; focused = Dialog(workbench)!.BodyBox.HasFocus; },
            () => Type(host, "x"),
            () => Dialog(workbench)!.Alert.Lines == 0,
            () => { },
            () => { cleared = Dialog(workbench)!.FieldLabel.SchemeName; said = Dialog(workbench)!.Alert.Message; height = Dialog(workbench)!.Frame.Height; },
            () => host.App.InjectKey(Key.Esc),
            () => Dialog(workbench) is null);

        Assert.Equal(SchemeNames.Error, marked);
        Assert.True(focused);
        Assert.NotEqual(SchemeNames.Error, cleared);
        Assert.Equal("", said);
        Assert.Equal(usual, height);
        Assert.Empty(workbench.Editor.Group.ActiveDiffTab!.Drafts);
    }

    [Fact]
    public void The_comment_box_is_labelled_for_what_goes_in_it()
    {
        using var comment = new CommentView("src/a.txt", 1);
        using var reply = new CommentView(new GitHubReviewThread("src/a.txt", 1, false, false, [new GitHubComment("octocat", default, "Hm.")]));

        Assert.Equal("Comment", comment.FieldLabel.Text);
        Assert.Equal("Reply", reply.FieldLabel.Text);
    }

    [Fact]
    public async Task On_a_line_only_the_base_has_cc_says_to_comment_on_the_right()
    {
        _git.RepoFiles["b45e:src/a.txt"] = "alpha\ngone\nbravo\n";
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);

        await OpenDiff(host, workbench, commands);
        await HostSteps.Run(host,
            () => host.App.InjectKey(Key.CursorDown),
            () => workbench.Editor.Group.ActiveDiffTab!.CurrentHeadLine is null,
            () => commands.TryExecute(CommandIds.CreateComment),
            () => workbench.StatusBar.DisplayedText == "Comment on a line on the right");

        Assert.Null(Dialog(workbench));
    }

    [Fact]
    public async Task A_file_that_differs_from_the_pull_requests_head_takes_no_comment()
    {
        _git.RepoFiles[$"{Head}:src/a.txt"] = "alpha\nbravo\ncharlie\n";
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);

        await OpenDiff(host, workbench, commands);
        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.CreateComment),
            () => workbench.StatusBar.DisplayedText
                == "This file differs from #188's head: comments would land on the wrong lines");

        Assert.Null(Dialog(workbench));
        Assert.Empty(workbench.Editor.Group.ActiveDiffTab!.Drafts);
    }

    [Fact]
    public async Task Outside_a_review_diff_cc_says_where_to_comment_from()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.CreateComment),
            () => workbench.StatusBar.DisplayedText == "Open a file from the Review tab to comment");

        Assert.Null(Dialog(workbench));
    }

    [Fact]
    public async Task Sr_posts_the_drafts_with_the_review_and_clears_them()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);

        await OpenDiff(host, workbench, commands);
        await Draft(host, workbench, commands, "Rename this?");
        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.SubmitReview),
            () => Submit(workbench) is { Loaded: true },
            () => Assert.Equal("1 draft comment will be posted with it.", Submit(workbench)!.DraftsText),
            () => Type(host, "Nearly there"),
            () => host.App.InjectKey(Key.Enter.WithCtrl),
            () => Submit(workbench) is null);

        Assert.Equal([new DraftComment("src/a.txt", 1, "Rename this?")], _gitHub.ReviewComments.Single());
        Assert.Empty(workbench.Editor.Group.ActiveDiffTab!.Drafts);
        Assert.Equal("", workbench.Sidebar.Review.DraftReviewText);
    }

    [Fact]
    public async Task A_refused_review_keeps_the_drafts()
    {
        _gitHub.ReviewError = "GraphQL: Can not approve your own pull request";
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);

        await OpenDiff(host, workbench, commands);
        await Draft(host, workbench, commands, "Rename this?");
        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.SubmitReview),
            () => Submit(workbench) is { Loaded: true },
            () => Type(host, "Nearly there"),
            () => host.App.InjectKey(Key.Enter.WithCtrl),
            () => Submit(workbench)!.Alert.Message == $"Summary: {_gitHub.ReviewError}",
            () => host.App.InjectKey(Key.Esc));

        Assert.Equal([new DraftComment("src/a.txt", 1, "Rename this?")], workbench.Editor.Group.ActiveDiffTab!.Drafts);
        Assert.Equal("Draft review: 1 comment", workbench.Sidebar.Review.DraftReviewText);
    }

    [Fact]
    public async Task A_comment_longer_than_the_box_wraps_in_it_and_is_added_as_typed()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var text = string.Join(' ', Enumerable.Repeat("This line is longer than the box is wide.", 3));

        await OpenDiff(host, workbench, commands);
        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.CreateComment),
            () => Dialog(workbench) is not null,
            () => Type(host, text),
            () => host.App.InjectKey(Key.Enter.WithCtrl),
            () => Dialog(workbench) is null);

        Assert.Equal([new DraftComment("src/a.txt", 1, text)], workbench.Editor.Group.ActiveDiffTab!.Drafts);
    }

    [Fact]
    public async Task The_terminals_paste_goes_into_the_comment_box_and_leaves_the_dialog_open()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var body = "";

        await OpenDiff(host, workbench, commands);
        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.CreateComment),
            () => Dialog(workbench) is not null,
            () => Assert.True(host.App.RaisePasteEvent("one\r\ntwo")),
            () => { body = Dialog(workbench)!.Body; },
            () => host.App.InjectKey(Key.Esc),
            () => Dialog(workbench) is null);

        Assert.Equal("one\ntwo", body);
    }

    [Fact]
    public async Task Tab_in_the_comment_box_does_not_type_a_tab()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var body = "";

        await OpenDiff(host, workbench, commands);
        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.CreateComment),
            () => Dialog(workbench) is not null,
            () => Type(host, "Hi"),
            () => host.App.InjectKey(Key.Tab),
            () => { body = Dialog(workbench)!.Body; },
            () => host.App.InjectKey(Key.Esc),
            () => Dialog(workbench) is null);

        Assert.Equal("Hi", body);
    }

    [Fact]
    public async Task Shift_arrows_select_lines_and_cc_drafts_one_comment_on_them()
    {
        TwoChanges();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);

        await OpenDiff(host, workbench, commands);
        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.NextChange),
            () =>
            {
                host.App.InjectKey(Key.CursorDown.WithShift);
                host.App.InjectKey(Key.CursorDown.WithShift);
            },
            () => workbench.Editor.Group.ActiveDiffTab!.Selection == (1, 3),
            () => commands.TryExecute(CommandIds.CreateComment),
            () => Dialog(workbench) is not null,
            () =>
            {
                Assert.Equal("Comment on src/a.txt:2–4", Dialog(workbench)!.Title);
                Type(host, "Extract this?");
                host.App.InjectKey(Key.Enter.WithCtrl);
            },
            () => Dialog(workbench) is null);

        var diff = workbench.Editor.Group.ActiveDiffTab!;
        Assert.Equal([new DraftComment("src/a.txt", 4, "Extract this?", 2)], diff.Drafts);
        Assert.Null(diff.Selection);
    }

    [Fact]
    public async Task Cc_on_lines_from_two_changes_says_GitHub_takes_a_comment_on_one()
    {
        TwoChanges();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);

        await OpenDiff(host, workbench, commands);
        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.NextChange),
            () =>
            {
                for (var i = 0; i < 17; i++) host.App.InjectKey(Key.CursorDown.WithShift);
            },
            () => workbench.Editor.Group.ActiveDiffTab!.Selection == (1, 18),
            () => commands.TryExecute(CommandIds.CreateComment),
            () => workbench.StatusBar.DisplayedText.StartsWith("Select lines of one change", StringComparison.Ordinal));

        Assert.Null(Dialog(workbench));
        Assert.Empty(workbench.Editor.Group.ActiveDiffTab!.Drafts);
    }

    [Fact]
    public async Task Ctrl_C_copies_the_selected_lines_and_Esc_clears_the_selection()
    {
        TwoChanges();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        string? copied = null;
        host.CopyToClipboard = text =>
        {
            copied = text;
            return new TuiCode.Editor.CopyOutcome.Copied(text.Split('\n').Length, text.Length);
        };

        await OpenDiff(host, workbench, commands);
        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.NextChange),
            () => host.App.InjectKey(Key.CursorDown.WithShift),
            () => host.App.InjectKey(Key.C.WithCtrl),
            () => copied is not null,
            () => host.App.InjectKey(Key.Esc),
            () => workbench.Editor.Group.ActiveDiffTab!.Selection is null);

        Assert.Equal("changed 2\nline 3", copied);
    }

    // Twenty lines, changed at lines 2 and 19, so far enough apart to be two hunks.
    private void TwoChanges()
    {
        var before = Enumerable.Range(1, 20).Select(i => $"line {i}").ToArray();
        var after = before.ToArray();
        after[1] = "changed 2";
        after[18] = "changed 19";
        var text = string.Join("\n", after) + "\n";
        _fs.AddFile("/work/src/a.txt", new MockFileData(text));
        _git.RepoFiles["b45e:src/a.txt"] = string.Join("\n", before) + "\n";
        _git.RepoFiles[$"{Head}:src/a.txt"] = text;
    }

    /// <summary>Opens the review's only file as a diff, with its threads and drafts in.</summary>
    private static Task OpenDiff(WorkbenchHost host, Workbench.Workbench workbench, CommandService commands) =>
        HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.FocusReview),
            () => workbench.Sidebar.Review.ListHasFocus,
            () => host.App.InjectKey(Key.Enter),
            () => workbench.Editor.Group.ActiveDiffTab is not null);

    private static Task Draft(WorkbenchHost host, Workbench.Workbench workbench, CommandService commands, string body) =>
        HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.CreateComment),
            () => Dialog(workbench) is not null,
            () => Type(host, body),
            () => host.App.InjectKey(Key.Enter.WithCtrl),
            () => Dialog(workbench) is null);

    private static CommentView? Dialog(Workbench.Workbench workbench) =>
        workbench.SubViews.OfType<CommentView>().SingleOrDefault();

    private static SubmitReviewView? Submit(Workbench.Workbench workbench) =>
        workbench.SubViews.OfType<SubmitReviewView>().SingleOrDefault();

    private static Button Button(Workbench.Workbench workbench, string text) =>
        Dialog(workbench)!.SubViews.OfType<Button>().Single(button => button.Text.Trim() == text);

    private static void Click(View view) =>
        view.NewMouseEvent(new Mouse { Flags = MouseFlags.LeftButtonClicked, Position = new System.Drawing.Point(1, 0) });

    private static void Type(WorkbenchHost host, string text)
    {
        foreach (var c in text) host.App.InjectKey(new Key(c));
    }

    private Workbench.Workbench BuildWorkbench()
    {
        var sidebar = new SidebarPart(new FileExplorerView(), review: new ReviewView(_git, _gitHub));
        var workbench = new Workbench.Workbench(sidebar, new EditorPart(), new StatusBarPart());
        workbench.Sidebar.Explorer.Open(_fs.DirectoryInfo.New("/work"));
        return workbench;
    }

    private WorkbenchHost BuildHost(Workbench.Workbench workbench, out CommandService commands)
    {
        commands = new CommandService();
        return new WorkbenchHost(workbench, commands, new KeybindingService(commands), new InputScopeStack(),
            new InMemorySettingsService(), driverName: DriverRegistry.Names.ANSI, git: _git, gitHub: _gitHub);
    }
}
