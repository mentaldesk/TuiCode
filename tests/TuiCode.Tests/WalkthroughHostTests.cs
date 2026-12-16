using MentalDesk.Tui.Dialogs;
using TuiCode.Abstractions;
using TuiCode.Editor;
using TuiCode.Explorer;
using TuiCode.Workbench;
using TuiCode.Workbench.Assistant;
using TuiCode.Workbench.Configuration;
using TuiCode.Workbench.Find;
using TuiCode.Workbench.Help;
using TuiCode.Workbench.Parts;
using TuiCode.Workbench.Review;
using TuiCode.Workbench.Services;

namespace TuiCode.Tests;

// Drives walkthrough mode (#719) through the host against a fake git. Boots a TG Application — serialised (#77).
public class WalkthroughHostTests : StaticConfigurationTest
{
    private const string Json = """
        {
          "intro": ["Two changes to one file."],
          "stops": [
            {
              "title": "The top",
              "part": "Code",
              "flags": [{ "kind": "question", "path": "a.txt", "line": 2, "text": "Is this right?" }],
              "changes": [{ "path": "a.txt", "from": 1, "to": 4 }]
            },
            {
              "title": "The bottom",
              "part": "Code",
              "changes": [{ "path": "a.txt", "from": 17, "to": 20 }]
            }
          ]
        }
        """;

    private const string Intro = "Two changes to `a.txt`, and why whatever reads it next needs both of them before it can find the names it expects, which this walkthrough goes through one stop at a time.";
    private const string Note = "Renames `line 2` so that whatever reads the file afterwards finds the name it expects, which the second stop then relies on when it changes the last lines of the same file.";
    private const string Flag = "`Close()` runs `Reset()`, which sets the observer to null, so a test that runs after this one with nothing in between that registers again fails with that exception instead of checking anything at all.";

    private static readonly string Long = $$"""
        {
          "intro": ["{{Intro}}"],
          "stops": [
            {
              "title": "The top",
              "part": "Code",
              "notes": ["{{Note}}"],
              "flags": [{ "kind": "question", "path": "a.txt", "line": 2, "text": "{{Flag}}" }],
              "changes": [{ "path": "a.txt", "from": 1, "to": 4 }]
            }
          ]
        }
        """;

    private readonly MockFileSystem _fs = new();
    private readonly FakeGitCli _git = new();
    private readonly FakeGitHubCli _gitHub = new();
    private readonly FakeAgent _agent = new();
    private readonly WalkthroughStore _store;

    public WalkthroughHostTests()
    {
        var before = Enumerable.Range(1, 20).Select(i => $"line {i}").ToArray();
        var after = before.ToArray();
        after[1] = "changed 2";
        after[18] = "changed 19";
        _fs.AddDirectory("/work/.git");
        _fs.AddFile("/work/a.txt", new MockFileData(string.Join("\n", after) + "\n"));
        _git.Root = _fs.Path.GetFullPath("/work");
        _git.Changes = [new GitChange(GitChangeKind.Modified, "a.txt")];
        _git.RepoFiles["b45e:a.txt"] = string.Join("\n", before) + "\n";
        _store = new WalkthroughStore(_fs, _fs.Path.GetFullPath("/home/.tui/walkthroughs"));
    }

    [Fact]
    public async Task Gw_opens_the_walkthrough_and_the_Review_tab_lists_its_stops()
    {
        WriteWalkthrough();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var review = workbench.Sidebar.Review;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.FocusReview),
            () => review.ListHasFocus,
            () =>
            {
                Assert.True(review.HasWalkthroughButton);
                Assert.False(review.HasExitWalkthrough);
                host.App.InjectKey(Key.G.WithCtrl);
                host.App.InjectKey(Key.W);
            },
            () => workbench.Editor.Group.ActiveWalkthroughTab is { IsFocused: true });

        Assert.Equal("Walkthrough", workbench.Editor.Group.ActiveWalkthroughTab!.Title);
        Assert.True(review.InWalkthrough);
        Assert.False(review.HasWalkthroughButton);
        Assert.True(review.HasExitWalkthrough);
        Assert.Equal(["  Introduction", "Code", "  1 The top", "  2 The bottom"], review.Stops.Lines);
        Assert.Equal("Reviewed 0 of 2", review.ReviewedText);
    }

    [Fact]
    public async Task Without_a_walkthrough_or_an_agent_there_is_no_button_and_gw_says_what_writing_one_needs()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands, installed: false);
        string? said = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.FocusReview),
            () => workbench.Sidebar.Review.ListHasFocus,
            () => Assert.False(workbench.Sidebar.Review.HasWalkthroughButton),
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => workbench.StatusBar.Message is { } message && (said = message).StartsWith("No walkthrough", StringComparison.Ordinal));

        Assert.Contains("Settings › AI Assistance", said);
        Assert.Null(workbench.Editor.Groups.Walkthrough);
    }

    [Fact]
    public async Task Gw_without_a_walkthrough_has_the_agent_write_one_and_the_tab_fills_in_as_it_saves()
    {
        var path = _store.PathFor(Branch());
        var outlined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _agent.OnPrompt = async (agent, _) =>
        {
            agent.Say("Writing it.");
            _fs.AddFile(path, new MockFileData(Json.Replace("\"part\"", "\"written\": false, \"part\"")));
            await outlined.Task;
            _fs.AddFile(path, new MockFileData(Json));
        };
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var review = workbench.Sidebar.Review;
        WalkthroughTab? tab = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { Walkthrough.Stops.Count: 2 },
            () => review.WritingSpins,
            () =>
            {
                Assert.True(tab!.Writing);
                Assert.Equal("Writing…  •  Ctrl+H stop", review.WritingText);
                Assert.Equal(["  Introduction", "Code", "◌ 1 The top", "◌ 2 The bottom"], review.Stops.Lines);
                outlined.SetResult();
            },
            () => workbench.StatusBar.Message == "Walkthrough written: 2 stops");

        Assert.False(tab!.Writing);
        Assert.Equal("", review.WritingText);
        Assert.Equal(["  Introduction", "Code", "  1 The top", "  2 The bottom"], review.Stops.Lines);
        Assert.True(workbench.IsAssistantShowing);
        var prompt = _agent.Received("session/prompt").Single()!["prompt"]!.AsArray();
        Assert.Equal(WalkthroughInstructions.Question, prompt[0]!["text"]!.GetValue<string>());
        Assert.Contains(path, prompt[1]!["resource"]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Ctrl_H_in_the_Review_tab_stops_the_writing_and_keeps_what_was_written()
    {
        var path = _store.PathFor(Branch());
        _agent.OnPrompt = async (agent, _) =>
        {
            _fs.AddFile(path, new MockFileData(Json.Replace("\"title\": \"The bottom\",", "\"title\": \"The bottom\", \"written\": false,")));
            await agent.Cancelled.Task;
        };
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var review = workbench.Sidebar.Review;
        WalkthroughTab? tab = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { Walkthrough.Stops.Count: 2 },
            () => commands.TryExecute(CommandIds.FocusReview),
            () => review.StopsHaveFocus,
            () => host.App.InjectKey(Key.H.WithCtrl),
            () => !tab!.Writing);

        Assert.Equal("Stopped  •  1 of 2 written", review.WritingText);
        Assert.False(review.WritingSpins);
        Assert.Same(tab, workbench.Editor.Groups.Walkthrough);
        Assert.True(review.StopsHaveFocus);
    }

    [Fact]
    public async Task Esc_in_the_Review_tab_while_writing_goes_to_the_walkthrough_and_the_writing_carries_on()
    {
        var path = _store.PathFor(Branch());
        _agent.OnPrompt = async (agent, _) =>
        {
            _fs.AddFile(path, new MockFileData(Json.Replace("\"title\": \"The bottom\",", "\"title\": \"The bottom\", \"written\": false,")));
            await agent.Cancelled.Task;
        };
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var review = workbench.Sidebar.Review;
        WalkthroughTab? tab = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { Walkthrough.Stops.Count: 2 },
            () => commands.TryExecute(CommandIds.FocusReview),
            () => review.StopsHaveFocus,
            () => host.App.InjectKey(Key.Esc),
            () => tab!.IsFocused);

        Assert.True(tab!.Writing);
        Assert.Empty(_agent.Received("session/cancel"));
        Assert.True(review.WritingSpins);
    }

    [Fact]
    public async Task AI_assistance_is_about_the_code_on_the_walkthrough_s_current_row_until_it_closes()
    {
        WriteWalkthrough();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        WalkthroughTab? tab = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { IsFocused: true },
            () => commands.TryExecute(CommandIds.AiAssistance),
            () => workbench.IsAssistantShowing,
            () => Assert.Equal("About the walkthrough's introduction", workbench.Assistant.ContextText),
            () => commands.TryExecute(CommandIds.FocusEditorBody),
            () => tab!.IsFocused,
            () => commands.TryExecute(CommandIds.NextStop),
            () => commands.TryExecute(CommandIds.NextChange),
            () => workbench.Assistant.ContextText.Contains("lines", StringComparison.Ordinal),
            () => Assert.Equal("About stop 1, lines 1–4 of a.txt", workbench.Assistant.ContextText),
            () => commands.TryExecute(CommandIds.CloseWalkthrough),
            () => workbench.Editor.Groups.Walkthrough is null && workbench.Assistant.ContextText.Length == 0);
    }

    [Fact]
    public async Task Alt_down_past_a_stop_s_last_change_goes_on_to_the_next_stop_s_title()
    {
        WriteWalkthrough();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        WalkthroughTab? tab = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { IsFocused: true },
            () => host.App.InjectKey(Key.CursorDown.WithAlt),
            () => tab!.Stop == 1,
            () => host.App.InjectKey(Key.CursorDown.WithAlt),
            () => tab!.Current is { IsChange: true },
            () => host.App.InjectKey(Key.CursorDown.WithAlt),
            () => tab!.Stop == 2);

        Assert.Equal(0, tab!.CurrentRow);
        Assert.Equal(2, workbench.Sidebar.Review.SelectedStop);
    }

    [Fact]
    public async Task Space_marks_the_stop_reviewed_and_moves_on_to_the_next_one_that_isnt()
    {
        WriteWalkthrough();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        WalkthroughTab? tab = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { IsFocused: true },
            () => commands.TryExecute(CommandIds.NextStop),
            () => tab!.Stop == 1,
            () => host.App.InjectKey(Key.Space),
            () => tab!.Stop == 2);

        Assert.Equal("Reviewed 1 of 2", workbench.Sidebar.Review.ReviewedText);
        Assert.Equal([1], _store.Reviewed(workbench.Sidebar.Review.Review!).Keys);
    }

    [Fact]
    public async Task Enter_on_a_code_row_opens_the_file_at_that_line()
    {
        WriteWalkthrough();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        WalkthroughTab? tab = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { IsFocused: true },
            () => commands.TryExecute(CommandIds.NextStop),
            () => commands.TryExecute(CommandIds.NextChange),
            () => tab!.Current is { IsChange: true },
            () => host.App.InjectKey(Key.CursorDown),
            () => tab!.Current is { Kind: PageRowKind.Code, Line.New: 2 },
            () => host.App.InjectKey(Key.Enter),
            () => workbench.Editor.Group.ActiveTab is not null);

        var file = workbench.Editor.Group.ActiveTab!;
        Assert.Equal(_fs.Path.GetFullPath("/work/a.txt"), file.File.FullName);
        Assert.Equal(1, file.CursorRow);
    }

    [Fact]
    public async Task Closing_the_walkthrough_s_tab_puts_the_files_back_in_the_Review_tab()
    {
        WriteWalkthrough();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var review = workbench.Sidebar.Review;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => workbench.Editor.Group.ActiveWalkthroughTab is { IsFocused: true },
            () => commands.TryExecute(CommandIds.CloseActiveEditor),
            () => !review.InWalkthrough);

        Assert.Null(workbench.Editor.Groups.Walkthrough);
        Assert.True(review.HasWalkthroughButton);
        Assert.False(review.HasExitWalkthrough);
    }

    [Fact]
    public async Task Exit_walkthrough_closes_the_tab_and_hands_the_keys_to_the_file_list()
    {
        WriteWalkthrough();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var review = workbench.Sidebar.Review;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => workbench.Editor.Group.ActiveWalkthroughTab is { IsFocused: true },
            () => commands.TryExecute(CommandIds.FocusReview),
            () => review.StopsHaveFocus,
            () => host.App.InjectKey(Key.End),
            () => host.App.InjectKey(Key.CursorDown),
            () => review.ExitWalkthroughButton.HasFocus,
            () => host.App.InjectKey(Key.Enter),
            () => review.ListHasFocus);

        Assert.False(review.InWalkthrough);
        Assert.Null(workbench.Editor.Groups.Walkthrough);
    }

    [Fact]
    public async Task Enter_on_a_stop_in_the_Review_tab_shows_it_in_the_walkthrough()
    {
        WriteWalkthrough();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var review = workbench.Sidebar.Review;
        WalkthroughTab? tab = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { IsFocused: true },
            () => commands.TryExecute(CommandIds.FocusReview),
            () => review.StopsHaveFocus,
            () => host.App.InjectKey(Key.End),
            () => host.App.InjectKey(Key.Enter),
            () => tab!.IsFocused);

        Assert.Equal(2, tab!.Stop);
    }

    [Fact]
    public async Task A_stop_whose_lines_changed_since_it_was_reviewed_says_changed_and_isnt_counted()
    {
        WriteWalkthrough();
        _store.SetReviewed(Branch(), 1, "stale");
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var review = workbench.Sidebar.Review;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => workbench.Editor.Group.ActiveWalkthroughTab is { IsFocused: true });

        Assert.Equal("Reviewed 0 of 2", review.ReviewedText);
        Assert.Equal(["  Introduction", "Code", "  1 The top", "  2 The bottom"], review.Stops.Lines);
        Assert.StartsWith(ReviewRow.ChangedMark, review.Stops.BadgeText(1));
        Assert.DoesNotContain(ReviewRow.ChangedMark, review.Stops.BadgeText(2));
    }

    [Fact]
    public async Task Reviewing_every_stop_that_touches_a_file_marks_it_viewed_on_GitHub()
    {
        WriteWalkthrough();
        PullRequest();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var review = workbench.Sidebar.Review;
        WalkthroughTab? tab = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { IsFocused: true },
            () => review.Review is { Viewed: not null },
            () => commands.TryExecute(CommandIds.NextStop),
            () => host.App.InjectKey(Key.Space),
            () => tab!.Stop == 2,
            () => Assert.Empty(_gitHub.ViewedChanges),
            () => host.App.InjectKey(Key.Space),
            () => _gitHub.ViewedChanges.Count == 1);

        Assert.Equal(("PR_1", "a.txt", true), _gitHub.ViewedChanges.Single());
    }

    [Fact]
    public async Task A_thread_on_a_stop_s_lines_shows_under_its_line_and_badges_the_stop()
    {
        WriteWalkthrough();
        PullRequest();
        _gitHub.ReviewThreads = [new GitHubReviewThread("a.txt", 2, false, false, [new GitHubComment("octocat", default, "Why?")], 7)];
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        WalkthroughTab? tab = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { IsFocused: true },
            () => workbench.Sidebar.Review.Stops.BadgeText(1).Length > 0,
            () => commands.TryExecute(CommandIds.NextStop),
            () => tab!.Rows.Any(r => r.Kind == PageRowKind.Comment));

        Assert.Equal("● 1", workbench.Sidebar.Review.Stops.BadgeText(1)[..3]);
        var rows = tab!.Rows.ToList();
        var comment = rows.FindIndex(r => r.Kind == PageRowKind.Comment);
        Assert.Equal(2, rows[comment - 1].Line.New);
        Assert.Equal("octocat", rows[comment].Thread!.First!.Author);
    }

    [Fact]
    public async Task Cc_on_a_flag_drafts_a_comment_on_its_line_starting_from_the_flag_s_text()
    {
        WriteWalkthrough();
        PullRequest();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        WalkthroughTab? tab = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { IsFocused: true },
            () => workbench.Sidebar.Review.Review is { PullRequest: not null },
            () => commands.TryExecute(CommandIds.NextStop),
            () => tab!.Stop == 1,
            () =>
            {
                while (tab!.Current?.Kind != PageRowKind.Flag) host.App.InjectKey(Key.CursorDown);
                commands.TryExecute(CommandIds.CreateComment);
            },
            () => Comment(workbench) is { Body: "Is this right?" },
            () => host.App.InjectKey(Key.Enter.WithCtrl),
            () => Comment(workbench) is null && tab!.Rows.Any(r => r.Draft is not null));

        Assert.Equal("Draft review: 1 comment", workbench.Sidebar.Review.DraftReviewText);
        var rows = tab!.Rows.ToList();
        var draft = rows.FindIndex(r => r.Draft is not null);
        Assert.Equal(new DraftComment("a.txt", 2, "Is this right?"), rows[draft].Draft);
        Assert.Equal(2, rows[draft - 1].Line.New);
    }

    [Fact]
    public async Task Ctrl_F_finds_text_in_any_stop_and_shows_the_stop_it_s_in()
    {
        WriteWalkthrough();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        WalkthroughTab? tab = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { IsFocused: true },
            () => host.App.InjectKey(Key.F.WithCtrl),
            () => { foreach (var c in "changed 19") host.App.InjectKey(new Key(c)); },
            () => tab!.Stop == 2);

        Assert.Equal(PageRowKind.Code, tab!.Current!.Kind);
        Assert.Equal(19, tab.Current.Line.New);
    }

    [Fact]
    public async Task Alt_down_and_up_in_the_stops_list_show_the_next_and_previous_stop()
    {
        WriteWalkthrough();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var review = workbench.Sidebar.Review;
        WalkthroughTab? tab = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { IsFocused: true },
            () => commands.TryExecute(CommandIds.FocusReview),
            () => review.StopsHaveFocus,
            () => host.App.InjectKey(Key.CursorDown.WithAlt),
            () => tab!.Stop == 1 && review.SelectedStop == 1,
            () => host.App.InjectKey(Key.CursorDown.WithAlt),
            () => tab!.Stop == 2,
            () => host.App.InjectKey(Key.CursorUp.WithAlt),
            () => tab!.Stop == 1);

        Assert.True(review.StopsHaveFocus);
        Assert.Equal(1, review.SelectedStop);
    }

    [Fact]
    public async Task PgDn_and_PgUp_in_the_stops_list_scroll_the_walkthrough_and_leave_the_keys_there()
    {
        WriteWalkthrough();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var review = workbench.Sidebar.Review;
        WalkthroughTab? tab = null;
        var top = 0;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { IsFocused: true },
            () => commands.TryExecute(CommandIds.FocusReview),
            () => review.StopsHaveFocus,
            () => host.App.InjectKey(Key.CursorDown.WithAlt),
            () => tab!.Stop == 1,
            () =>
            {
                top = tab!.CurrentRow;
                host.App.InjectKey(Key.PageDown);
            },
            () => tab!.CurrentRow > top,
            () => host.App.InjectKey(Key.PageUp),
            () => tab!.CurrentRow == top);

        Assert.True(review.StopsHaveFocus);
        Assert.Equal(1, review.SelectedStop);
        Assert.Equal(1, tab!.Stop);
    }

    [Fact]
    public async Task Walkthrough_on_the_command_line_opens_the_branchs_walkthrough()
    {
        WriteWalkthrough();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out _);

        host.OpenWhenRunning(new StartupTarget(_fs.DirectoryInfo.New("/work"), [], Walkthrough: true));
        await HostSteps.Run(host, () => workbench.Editor.Group.ActiveWalkthroughTab is { IsFocused: true });

        Assert.True(workbench.Sidebar.Review.InWalkthrough);
    }

    [Fact]
    public async Task Pr_and_walkthrough_on_the_command_line_check_the_pull_request_out_and_open_its_walkthrough()
    {
        WriteWalkthrough();
        _fs.AddFile("/pr-6109/a.txt", new MockFileData(_fs.File.ReadAllText("/work/a.txt")));
        _gitHub.OpenPullRequests = [new GitHubPullRequestSummary(6109, "Walk", "octocat", "feature")];
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out _);

        host.OpenWhenRunning(new StartupTarget(_fs.DirectoryInfo.New("/work"), [], PullRequest: new StartupPullRequest(6109), Walkthrough: true));
        await HostSteps.Run(host, () => workbench.Editor.Group.ActiveWalkthroughTab is { IsFocused: true });

        Assert.Equal(_fs.Path.GetFullPath("/pr-6109"), workbench.Sidebar.Explorer.Root?.FullName);
        Assert.Equal([(_fs.Path.GetFullPath("/pr-6109"), 6109)], _gitHub.Checkouts);
    }

    [Fact]
    public async Task Shift_arrows_select_lines_of_one_file_and_cc_drafts_a_comment_on_them()
    {
        WriteWalkthrough();
        PullRequest();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        WalkthroughTab? tab = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { IsFocused: true },
            () => workbench.Sidebar.Review.Review is { PullRequest: not null },
            () => commands.TryExecute(CommandIds.NextStop),
            () => tab!.Stop == 1,
            () =>
            {
                while (tab!.Current?.Kind != PageRowKind.Code) host.App.InjectKey(Key.CursorDown);
                for (var i = 0; i < 3; i++) host.App.InjectKey(Key.CursorDown.WithShift);
            },
            () => tab!.SelectedNewLines == (1, 3),
            () => commands.TryExecute(CommandIds.CreateComment),
            () => Comment(workbench) is { Body: "Is this right?" },
            () =>
            {
                Assert.Equal("Comment on a.txt:1–3", Comment(workbench)!.Title);
                host.App.InjectKey(Key.Enter.WithCtrl);
            },
            () => Comment(workbench) is null && tab!.Rows.Any(r => r.Draft is not null));

        var rows = tab!.Rows.ToList();
        var draft = rows.FindIndex(r => r.Draft is not null);
        Assert.Equal(new DraftComment("a.txt", 3, "Is this right?", 1), rows[draft].Draft);
        Assert.Equal(3, rows[draft - 1].Line.New);
        Assert.Null(tab.Selection);
    }

    [Fact]
    public async Task A_selection_stays_in_the_run_of_code_it_started_in()
    {
        WriteWalkthrough();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        WalkthroughTab? tab = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { IsFocused: true },
            () => commands.TryExecute(CommandIds.NextStop),
            () => tab!.Stop == 1,
            () =>
            {
                while (tab!.Current?.Kind != PageRowKind.Code) host.App.InjectKey(Key.CursorDown);
                for (var i = 0; i < 20; i++) host.App.InjectKey(Key.CursorDown.WithShift);
            },
            () => tab!.Selection is not null);

        var (first, last) = tab!.Selection!.Value;
        Assert.Equal(PageRowKind.Code, tab.Rows[last].Kind);
        Assert.NotEqual(PageRowKind.Code, tab.Rows[last + 1].Kind);
        Assert.Equal([1, 2, 3, 4], tab.Rows.Skip(first).Take(last - first + 1).Select(r => r.Line.New).OfType<int>());
        Assert.Contains("5 lines selected", tab.Status);
    }

    [Fact]
    public async Task Ctrl_C_copies_the_whole_flag_note_or_title_the_row_is_part_of_and_says_which()
    {
        WriteWalkthrough(Long);
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var copied = Copies(host);
        var said = new List<string>();
        WalkthroughTab? tab = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { IsFocused: true },
            () => CopyRow(host, tab!, r => r.Paragraph == Intro),
            () => Said(copied, 1, workbench, said),
            () => commands.TryExecute(CommandIds.NextStop),
            () => tab!.Stop == 1,
            () => CopyRow(host, tab!, r => r.Kind == PageRowKind.Title),
            () => Said(copied, 2, workbench, said),
            () => CopyRow(host, tab!, r => r.Paragraph == Note),
            () => Said(copied, 3, workbench, said),
            () => CopyRow(host, tab!, r => r.Kind == PageRowKind.Flag),
            () => Said(copied, 4, workbench, said),
            () => CopyRow(host, tab!, r => r is { Kind: PageRowKind.Code, Line.New: 1 }),
            () => Said(copied, 5, workbench, said));

        Assert.True(tab!.Rows.Count(r => r.Kind == PageRowKind.Flag) > 2);
        Assert.True(tab.Rows.Count(r => r.Paragraph == Note) > 1);
        var flag = $"Worth a look · a.txt:2\n{Flag}";
        Assert.Equal([Intro, "The top", Note, flag, "line 1"], copied);
        Assert.Equal(
        [
            $"Copied the note  •  {Intro.Length} characters",
            "Copied the title  •  7 characters",
            $"Copied the note  •  {Note.Length} characters",
            $"Copied the flag  •  {flag.Length} characters",
            "Copied 1 line  •  6 characters",
        ], said);
    }

    [Fact]
    public async Task On_a_branch_with_a_pull_request_copying_a_flag_says_cc_comments_it_there()
    {
        WriteWalkthrough(Long);
        PullRequest();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var copied = Copies(host, throughTerminal: true);
        var said = new List<string>();
        WalkthroughTab? tab = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { IsFocused: true },
            () => workbench.Sidebar.Review.Review is { PullRequest: not null },
            () => commands.TryExecute(CommandIds.NextStop),
            () => tab!.Stop == 1,
            () => CopyRow(host, tab!, r => r.Kind == PageRowKind.Flag),
            () => Said(copied, 1, workbench, said),
            () => CopyRow(host, tab!, r => r.Paragraph == Note),
            () => Said(copied, 2, workbench, said));

        Assert.Equal(
        [
            $"Copied the flag  •  {copied[0].Length} characters through the terminal  •  cc comments it on #719",
            $"Copied the note  •  {Note.Length} characters through the terminal",
        ], said);
    }

    [Fact]
    public async Task Copying_a_flag_cc_cannot_comment_on_gives_no_cc_hint()
    {
        WriteWalkthrough("""
            {
              "stops": [
                {
                  "title": "The top",
                  "part": "Code",
                  "flags": [
                    { "kind": "question", "path": "a.txt", "line": 2, "text": "Changed here?" },
                    { "kind": "question", "path": "b.txt", "line": 5, "text": "Untouched there?" },
                    { "kind": "question", "text": "Anywhere?" }
                  ],
                  "changes": [{ "path": "a.txt", "from": 1, "to": 4 }]
                }
              ]
            }
            """);
        PullRequest();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var copied = Copies(host);
        var said = new List<string>();
        WalkthroughTab? tab = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { IsFocused: true },
            () => workbench.Sidebar.Review.Review is { PullRequest: not null },
            () => commands.TryExecute(CommandIds.NextStop),
            () => tab!.Stop == 1,
            () => CopyRow(host, tab!, r => r is { Kind: PageRowKind.Flag, Flag.Path: "a.txt" }),
            () => Said(copied, 1, workbench, said),
            () => CopyRow(host, tab!, r => r is { Kind: PageRowKind.Flag, Flag.Path: "b.txt" }),
            () => Said(copied, 2, workbench, said),
            () => CopyRow(host, tab!, r => r is { Kind: PageRowKind.Flag, Flag.Path: "" }),
            () => Said(copied, 3, workbench, said));

        Assert.Equal(
        [
            $"Copied the flag  •  {copied[0].Length} characters  •  cc comments it on #719",
            $"Copied the flag  •  {copied[1].Length} characters",
            $"Copied the flag  •  {copied[2].Length} characters",
        ], said);
    }

    [Fact]
    public async Task Ctrl_C_on_a_comment_row_or_selected_lines_copies_them_as_before()
    {
        WriteWalkthrough();
        PullRequest();
        _gitHub.ReviewThreads = [new GitHubReviewThread("a.txt", 2, false, false, [new GitHubComment("octocat", default, "Why?")], 7)];
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var copied = Copies(host);
        var said = new List<string>();
        WalkthroughTab? tab = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { IsFocused: true },
            () => commands.TryExecute(CommandIds.NextStop),
            () => tab!.Rows.Any(r => r.Kind == PageRowKind.Comment),
            () => CopyRow(host, tab!, r => r.Kind == PageRowKind.Comment),
            () => Said(copied, 1, workbench, said),
            () =>
            {
                MoveTo(host, tab!, r => r is { Kind: PageRowKind.Code, Line.New: 1 });
                host.App.InjectKey(Key.CursorDown.WithShift);
                host.App.InjectKey(Key.CursorDown.WithShift);
                host.App.InjectKey(Key.C.WithCtrl);
            },
            () => Said(copied, 2, workbench, said));

        var comment = tab!.Rows.First(r => r.Kind == PageRowKind.Comment).Text;
        Assert.Equal([comment, "line 1\nline 2\nchanged 2"], copied);
        Assert.Equal([$"Copied 1 line  •  {comment.Length} characters", "Copied 3 lines  •  23 characters"], said);
    }

    [Fact]
    public async Task Ctrl_F_after_copying_a_flag_still_starts_with_nothing_to_find()
    {
        WriteWalkthrough(Long);
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        var copied = Copies(host);
        WalkthroughTab? tab = null;
        FindBarView? bar = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => (tab = workbench.Editor.Group.ActiveWalkthroughTab) is { IsFocused: true },
            () => commands.TryExecute(CommandIds.NextStop),
            () => tab!.Stop == 1,
            () => CopyRow(host, tab!, r => r.Kind == PageRowKind.Flag),
            () => copied.Count == 1,
            () => host.App.InjectKey(Key.F.WithCtrl),
            () => (bar = workbench.SubViewsDeep().OfType<FindBarView>().SingleOrDefault()) is { HasFocus: true });

        Assert.Equal("", bar!.Query);
    }

    [Fact]
    public async Task F1_in_the_walkthrough_says_Ctrl_C_copies_the_row_s_flag_note_or_line()
    {
        WriteWalkthrough();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        KeysDialog? help = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => workbench.Editor.Group.ActiveWalkthroughTab is { IsFocused: true },
            () => host.App.InjectKey(Key.F1),
            () => (help = workbench.SubViews.OfType<KeysDialog>().SingleOrDefault()) is not null,
            () => host.App.InjectKey(Key.Esc));

        Assert.Equal("Walkthrough", help!.Sheet.Here!.Heading);
        Assert.Contains(new KeyRow("Ctrl+C", "Copy the selected lines, or this row's flag, note or line"), help.Sheet.Here.Rows());
    }

    private static List<string> Copies(WorkbenchHost host, bool throughTerminal = false)
    {
        var copied = new List<string>();
        host.CopyToClipboard = text =>
        {
            copied.Add(text);
            return new CopyOutcome.Copied(text.Split('\n').Length, text.Length, throughTerminal);
        };
        return copied;
    }

    private static bool Said(List<string> copied, int count, Workbench.Workbench workbench, List<string> said)
    {
        if (copied.Count < count) return false;
        said.Add(workbench.StatusBar.Message);
        return true;
    }

    private static void MoveTo(WorkbenchHost host, WalkthroughTab tab, Predicate<PageRow> row)
    {
        var target = tab.Rows.ToList().FindLastIndex(row);
        Assert.True(target >= 0);
        while (tab.CurrentRow < target) host.App.InjectKey(Key.CursorDown);
        while (tab.CurrentRow > target) host.App.InjectKey(Key.CursorUp);
    }

    private static void CopyRow(WorkbenchHost host, WalkthroughTab tab, Predicate<PageRow> row)
    {
        MoveTo(host, tab, row);
        host.App.InjectKey(Key.C.WithCtrl);
    }

    private void PullRequest()
    {
        _gitHub.PullRequest = new GitHubPullRequest(719, "Walk", "main", "feature", default, "e11a", "PR_1");
        _git.RepoFiles["e11a:a.txt"] = _fs.File.ReadAllText("/work/a.txt");
    }

    private static CommentView? Comment(Workbench.Workbench workbench) =>
        workbench.SubViews.OfType<CommentView>().SingleOrDefault();

    private BranchReview Branch() => new(_fs.Path.GetFullPath("/work"), "feature", "main", "b45e", []);

    private void WriteWalkthrough(string json = Json) => _fs.AddFile(_store.PathFor(Branch()), new MockFileData(json));

    private Workbench.Workbench BuildWorkbench()
    {
        var sidebar = new SidebarPart(new FileExplorerView(), review: new ReviewView(_git, _gitHub));
        var workbench = new Workbench.Workbench(sidebar, new EditorPart(), new StatusBarPart());
        workbench.Sidebar.Explorer.Open(_fs.DirectoryInfo.New("/work"));
        return workbench;
    }

    private WorkbenchHost BuildHost(Workbench.Workbench workbench, out CommandService commands, bool installed = true)
    {
        commands = new CommandService();
        var host = new WorkbenchHost(workbench, commands, new KeybindingService(commands), new InputScopeStack(),
            new InMemorySettingsService(), driverName: DriverRegistry.Names.ANSI, git: _git, gitHub: _gitHub, fileSystem: _fs, agents: _agent,
            assistantSessions: new AssistantSessions(_fs, _fs.Path.GetFullPath("/home/.tui/TuiCode.assistant.json")))
        {
            Walkthroughs = _store,
            CommandInstalled = _ => installed,
        };
        HostSteps.PinScreenSize(host, 140, 30);
        return host;
    }
}
