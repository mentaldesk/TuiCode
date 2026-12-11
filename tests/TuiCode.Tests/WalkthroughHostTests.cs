using TuiCode.Abstractions;
using TuiCode.Editor;
using TuiCode.Explorer;
using TuiCode.Workbench;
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

    private readonly MockFileSystem _fs = new();
    private readonly FakeGitCli _git = new();
    private readonly FakeGitHubCli _gitHub = new();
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
    public async Task Without_a_walkthrough_there_is_no_button_and_gw_says_where_it_looked()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, out var commands);
        string? said = null;

        await HostSteps.Run(host,
            () => commands.TryExecute(CommandIds.FocusReview),
            () => workbench.Sidebar.Review.ListHasFocus,
            () => Assert.False(workbench.Sidebar.Review.HasWalkthroughButton),
            () => commands.TryExecute(CommandIds.GoToWalkthrough),
            () => workbench.StatusBar.Message is { } message && (said = message).StartsWith("No walkthrough", StringComparison.Ordinal));

        Assert.Contains(_fs.Path.GetFullPath("/home/.tui/walkthroughs"), said);
        Assert.Null(workbench.Editor.Groups.Walkthrough);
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
        Assert.Equal([1], _store.Reviewed(workbench.Sidebar.Review.Review!));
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

    private void WriteWalkthrough() =>
        _fs.AddFile(_store.PathFor(new BranchReview(_fs.Path.GetFullPath("/work"), "feature", "main", "b45e", [])), new MockFileData(Json));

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
        var host = new WorkbenchHost(workbench, commands, new KeybindingService(commands), new InputScopeStack(),
            new InMemorySettingsService(), driverName: DriverRegistry.Names.ANSI, git: _git) { Walkthroughs = _store };
        return host;
    }
}
