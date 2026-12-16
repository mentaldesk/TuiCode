using MentalDesk.Tui;
using MentalDesk.Tui.Working;
using TuiCode.Abstractions;
using TuiCode.Workbench.Help;
using KeyColumn = MentalDesk.Tui.Keys.KeyColumn;
using KeyRow = MentalDesk.Tui.Keys.KeyRow;
using TuiCode.Editor;
using TuiCode.Workbench.Assistant;
using TuiCode.Workbench.Focus;
using TuiCode.Workbench.Git;
using TuiCode.Workbench.Navigation;
using TuiCode.Workbench.Review;

namespace TuiCode.Workbench;

// A walkthrough of the branch's changes (#719): a tab in the editor group, with the Review tab listing its stops.
// Where the branch has none, AI assistance's agent writes one, and the tab fills in as it saves each stop.
public sealed partial class WorkbenchHost
{
    private sealed class Walk(BranchReview review, IReadOnlyDictionary<int, string> marks)
    {
        public BranchReview Review { get; } = review;

        public Dictionary<int, string> Marks { get; } = new(marks);

        public StopMarks Shown { get; set; } = StopMarks.None;

        public bool Writing { get; set; }

        public Work? Progress { get; set; }

        /// <summary>The walkthrough's file as last read, so a save that changed nothing reads nothing.</summary>
        public string? Text { get; set; }

        /// <summary>Counts loads of the files' base versions, so only the latest is shown.</summary>
        public int Loads { get; set; }

        public long CheckedAt { get; set; }
    }

    private Walk? _walk;

    internal WalkthroughStore Walkthroughs
    {
        get => field ??= WalkthroughStore.ForUser(_workbench.Sidebar.Explorer.Root?.FileSystem ?? new FileSystem());
        set;
    }

    private WalkthroughTab? OpenWalkthroughTab => _workbench.Editor.Groups.Walkthrough;

    private void RegisterWalkthroughCommands()
    {
        bool Open() => OpenWalkthroughTab is not null;
        bool InRepo() => GitRepository.Contains(_workbench.Sidebar.Explorer.Root);
        _commands.Register(CommandIds.GoToWalkthrough, "Go to walkthrough", GoToWalkthrough, CommandScope.Global, InRepo);
        _commands.Register(CommandIds.CloseWalkthrough, "Close walkthrough", CloseWalkthrough, CommandScope.Global, Open);
        _commands.Register(CommandIds.NextStop, "Next stop", () => StepStop(1), CommandScope.Global, Open);
        _commands.Register(CommandIds.PreviousStop, "Previous stop", () => StepStop(-1), CommandScope.Global, Open);
        _commands.Register(CommandIds.RewriteWalkthrough, "Rewrite walkthrough", RewriteWalkthrough, CommandScope.Global,
            () => InRepo() && _walk is not { Writing: true });
        _commands.Register(CommandIds.StopWritingWalkthrough, "Stop writing walkthrough", () => _assistant?.Stop(), CommandScope.Review,
            () => _walk is { Writing: true });
        _commands.Register(CommandIds.ScrollWalkthroughUp, "Scroll walkthrough up", () => ShowingWalkthroughTab()?.Page(-1),
            CommandScope.Review, () => ShowingWalkthroughTab() is not null);
        _commands.Register(CommandIds.ScrollWalkthroughDown, "Scroll walkthrough down", () => ShowingWalkthroughTab()?.Page(1),
            CommandScope.Review, () => ShowingWalkthroughTab() is not null);

        var review = _workbench.Sidebar.Review;
        review.CanWalkThrough = branch => Walkthroughs.Exists(branch) || WritingAgent() is not null;
        review.WalkthroughActivated += (_, _) => GoToWalkthrough();
        review.WalkthroughExited += (_, _) =>
        {
            CloseWalkthrough();
            MoveFocus(FocusRegion.Review);
        };
        review.StopActivated += (_, stop) =>
        {
            if (OpenWalkthroughTab is not { } tab) return;
            ShowWalkthroughTab(tab);
            tab.ShowStop(stop, atTitle: true);
        };
    }

    /// <summary><c>gw</c>: back to the walkthrough's tab, or opens the branch's walkthrough, writing it first if there's none.</summary>
    private void GoToWalkthrough()
    {
        if (OpenWalkthroughTab is { } open)
        {
            ShowWalkthroughTab(open);
            return;
        }
        WithReview(review =>
        {
            if (Walkthroughs.Read(review) is { } walkthrough) OpenWalkthrough(review, walkthrough);
            else WriteWalkthrough(review);
        });
    }

    private void RewriteWalkthrough()
    {
        CloseWalkthrough();
        WithReview(WriteWalkthrough);
    }

    private void WithReview(Action<BranchReview> then)
    {
        var reviewView = _workbench.Sidebar.Review;
        if (reviewView.Review is { Changes.Count: > 0 } loaded)
        {
            then(loaded);
            return;
        }
        WhenDone(reviewView.Refresh(), () =>
        {
            if (reviewView.Review is { Changes.Count: > 0 } reloaded) then(reloaded);
            else _workbench.StatusBar.ShowMessage(reviewView.Review is null ? "Not a git repository" : "No changes to walk through");
        });
    }

    private void OpenWalkthrough(BranchReview review, Walkthrough walkthrough)
    {
        var walk = new Walk(review, Walkthroughs.Reviewed(review));
        LoadFiles(walk, walkthrough, new Dictionary<string, FileDiff>(StringComparer.Ordinal), files => ShowNewWalkthrough(walk, walkthrough, files));
    }

    private AgentSpec? WritingAgent() =>
        _assistant is not null && AgentPresets.Resolve(_settings.Assistant) is { } agent && CommandInstalled(agent.Program) ? agent : null;

    private void WriteWalkthrough(BranchReview review)
    {
        var agent = WritingAgent();
        if (agent is null)
        {
            var configured = AgentPresets.Resolve(_settings.Assistant);
            var missing = configured is null ? "no AI agent is set up" : $"{configured.Program} isn't on PATH";
            _workbench.StatusBar.ShowMessage($"No walkthrough for this branch yet, and {missing} to write one. " +
                $"Choose one in Settings › AI Assistance ({CommandMnemonics.For(CommandIds.OpenSettings)})");
            return;
        }
        if (_assistant.IsAnswering)
        {
            _workbench.StatusBar.ShowMessage("AI assistance is still answering: stop it or wait, then ask for the walkthrough again");
            return;
        }
        _assistant.Configure(agent);
        _workbench.ShowAssistant(true);
        StartAssistant();

        Walkthroughs.Clear(review);
        var walk = new Walk(review, new Dictionary<int, string>()) { Writing = true };
        ShowNewWalkthrough(walk, new Walkthrough(null, [], []), new Dictionary<string, FileDiff>(StringComparer.Ordinal));
        var answered = _assistant.Ask(WalkthroughInstructions.Question, null, WalkthroughInstructions.For(review, Walkthroughs.PathFor(review)));
        WhenDone(answered, () => WritingEnded(walk, agent.Name, answered.Result));
    }

    private void ShowNewWalkthrough(Walk walk, Walkthrough walkthrough, IReadOnlyDictionary<string, FileDiff> files)
    {
        if (OpenWalkthroughTab is { } opened)
        {
            ShowWalkthroughTab(opened);
            return;
        }
        var review = walk.Review;
        var intro = review.PullRequest is null ? review.Branch : review.TitleLine;
        var tab = new WalkthroughTab(walkthrough, files, "Walkthrough", intro, _workbench.Editor.Groups.Syntax) { Writing = walk.Writing };
        _walk = walk;
        tab.StopChanged += (_, stop) => _workbench.Sidebar.Review.SelectStop(stop);
        tab.Closed += (_, _) =>
        {
            walk.Progress?.Done();
            if (_walk is { Writing: true }) _assistant?.Stop();
            _walk = null;
            _workbench.Sidebar.Review.ExitWalkthrough();
        };
        _workbench.Editor.Group.OpenWalkthrough(tab);
        ShowWalkthroughComments();
        walk.Shown = MarksFor(walk, tab);
        _workbench.Sidebar.Review.ShowWalkthrough(walkthrough, walk.Shown, 0);
        ShowWritingProgress(walk);
        MoveFocus(FocusRegion.Walkthrough);
    }

    /// <summary>Reads each file's base version the walkthrough names and <paramref name="known"/> hasn't, then hands them all on.</summary>
    private void LoadFiles(Walk walk, Walkthrough walkthrough, IReadOnlyDictionary<string, FileDiff> known, Action<IReadOnlyDictionary<string, FileDiff>> then)
    {
        var review = walk.Review;
        var changes = review.Changes.ToDictionary(c => c.Path, StringComparer.Ordinal);
        var missing = walkthrough.Paths.Where(p => changes.ContainsKey(p) && !known.ContainsKey(p)).Select(p => changes[p]).ToList();
        var load = ++walk.Loads;
        var bases = missing.ToDictionary(c => c.Path, c => c.Kind == GitChangeKind.Added
            ? Task.FromResult(GitResult<string?>.Success(null))
            : Task.Run(() => _git.ShowRepoFileAsync(review.RepoRoot, c.OldPath ?? c.Path, review.MergeBase)));
        WhenDone(Task.WhenAll(bases.Values), () =>
        {
            if (load != walk.Loads) return;
            if (bases.Values.Select(t => t.Result.Error).FirstOrDefault(e => e is not null) is { } error)
            {
                _workbench.StatusBar.ShowMessage(error, Severity.Error);
                return;
            }
            var files = new Dictionary<string, FileDiff>(known, StringComparer.Ordinal);
            foreach (var change in missing)
                files[change.Path] = new FileDiff(change.Path, bases[change.Path].Result.Value is { } text ? DiffTab.SplitLines(text) : [],
                    WorkingLines(review, change), deleted: change.Kind == GitChangeKind.Deleted);
            then(files);
        });
    }

    private IReadOnlyList<string> WorkingLines(BranchReview review, GitChange change)
    {
        if (change.Kind == GitChangeKind.Deleted) return [];
        var fs = _workbench.Sidebar.Explorer.Root?.FileSystem ?? new FileSystem();
        var file = fs.FileInfo.New(fs.Path.Combine(review.RepoRoot, change.Path));
        if (_workbench.Editor.Groups.Tabs.FirstOrDefault(t => t.File.FullName == file.FullName) is { } tab) return tab.Lines;
        return file.Exists ? DiffTab.ReadLines(file) : [];
    }

    // The agent saves the walkthrough from its own process as it goes, so while it writes, the file is read a few times a second.
    private void FollowWalkthroughWriting()
    {
        if (_walk is not { Writing: true } walk || Environment.TickCount64 - walk.CheckedAt < 250) return;
        walk.CheckedAt = Environment.TickCount64;
        TakeUpWalkthrough(walk);
    }

    private void TakeUpWalkthrough(Walk walk)
    {
        var text = Walkthroughs.ReadText(walk.Review);
        if (text is null || text == walk.Text || OpenWalkthroughTab is not { } tab) return;
        walk.Text = text;
        if (Walkthrough.Parse(text) is not { } walkthrough) return;
        LoadFiles(walk, walkthrough, tab.Files, files =>
        {
            if (_walk != walk) return;
            tab.Update(walkthrough, files);
            walk.Shown = MarksFor(walk, tab);
            _workbench.Sidebar.Review.ShowWalkthrough(walkthrough, walk.Shown, tab.Stop);
            ShowWritingProgress(walk);
        });
    }

    private void ShowWritingProgress(Walk walk)
    {
        if (!walk.Writing || walk.Progress is { Running: true }) return;
        (string, Action)? stop = KeyOf(CommandIds.StopWritingWalkthrough) is { } key ? ($"{key} stop", () => _assistant?.Stop()) : null;
        walk.Progress = _workbench.Sidebar.Review.StartWriting("Writing…", stop);
    }

    private void WritingEnded(Walk walk, string agent, string? reason)
    {
        if (_walk != walk || OpenWalkthroughTab is not { } tab) return;
        walk.Writing = false;
        tab.Writing = false;
        _workbench.Sidebar.Review.WritingEnded();
        TakeUpWalkthrough(walk);
        var written = Walkthroughs.Read(walk.Review);
        if (written is not { Stops.Count: > 0 })
        {
            walk.Progress?.Done();
            CloseWalkthrough();
            if (reason == "cancelled") _workbench.StatusBar.ShowMessage("Stopped writing the walkthrough");
            else _workbench.StatusBar.ShowMessage($"{agent} didn't write a walkthrough: AI assistance says what happened", Severity.Error);
            return;
        }
        if (reason == "cancelled")
        {
            walk.Progress?.Stopped($"Stopped  •  {written.Stops.Count(s => s.Written)} of {written.Stops.Count} written");
            return;
        }
        walk.Progress?.Done();
        _workbench.StatusBar.ShowMessage($"Walkthrough written: {written.Stops.Count} stops");
    }

    /// <summary>The walkthrough's tab while the Review tab lists its stops and the tab is the one its group shows.</summary>
    private WalkthroughTab? ShowingWalkthroughTab() =>
        _workbench.Sidebar.Review.InWalkthrough && OpenWalkthroughTab is { } tab && _workbench.Editor.Groups.Holding(tab)?.Value == tab
            ? tab
            : null;

    private void ShowWalkthroughTab(WalkthroughTab tab)
    {
        if (_workbench.Editor.Groups.Holding(tab) is { } group)
        {
            _workbench.Editor.Groups.Focused = group;
            group.Value = tab;
        }
        MoveFocus(FocusRegion.Walkthrough);
    }

    private void CloseWalkthrough()
    {
        if (OpenWalkthroughTab is { } tab) _workbench.Editor.Groups.Holding(tab)?.Close([tab]);
    }

    private void StepStop(int direction)
    {
        if (OpenWalkthroughTab is not { } tab) return;
        var stop = tab.Stop + direction;
        if (stop < 0 || stop > tab.Walkthrough.Stops.Count)
        {
            _workbench.StatusBar.ShowMessage(direction > 0 ? "Last stop in the walkthrough" : "This is the introduction");
            return;
        }
        tab.ShowStop(stop, atTitle: true);
    }

    /// <summary>The stop Space marks reviewed: the one the walkthrough's tab shows, or the one selected in the Review tab.</summary>
    private int? StopToMark() => _focus.Region switch
    {
        FocusRegion.Walkthrough => _workbench.Editor.Group.ActiveWalkthroughTab is { Stop: > 0 and var stop } ? stop : null,
        FocusRegion.Review when _workbench.Sidebar.Review is { InWalkthrough: true, SelectedStop: > 0 and var stop } => stop,
        _ => null,
    };

    private bool StopIsReviewed(int stop) => _walk?.Shown.Reviewed.Contains(stop) == true;

    private StopMarks MarksFor(Walk walk, WalkthroughTab tab)
    {
        var stops = tab.Walkthrough.Stops;
        var reviewed = new HashSet<int>();
        var changed = new HashSet<int>();
        foreach (var (stop, mark) in walk.Marks)
        {
            if (stop < 1 || stop > stops.Count) continue;
            if (WalkthroughPage.Fingerprint(stops[stop - 1], tab.Files) == mark) reviewed.Add(stop);
            else changed.Add(stop);
        }
        var threads = new Dictionary<int, IReadOnlyList<GitHubReviewThread>>();
        foreach (var stop in stops)
        {
            var on = WalkthroughThreads(walk).Where(t => t.Line is { } line && stop.Changes.Concat(stop.More)
                .Any(r => r.Path == t.Path && line >= r.From && line <= r.To && tab.Files.TryGetValue(r.Path, out var f) && !f.IsDeleted)).ToList();
            if (on.Count > 0) threads[stop.Number] = on;
        }
        return new StopMarks(reviewed, changed, threads);
    }

    /// <summary>The PR's threads on the head's lines, once they've loaded for the branch the walkthrough is of.</summary>
    private IReadOnlyList<GitHubReviewThread> WalkthroughThreads(Walk walk) =>
        _workbench.Sidebar.Review.Review is { } review && review.MergeBase == walk.Review.MergeBase
            ? [.. review.Threads.Where(t => !t.Outdated && t.Line is not null)]
            : [];

    private void ShowStopMarks(Walk walk, WalkthroughTab tab)
    {
        walk.Shown = MarksFor(walk, tab);
        _workbench.Sidebar.Review.SetStopMarks(walk.Shown);
    }

    /// <summary>
    /// Space on a stop: marks it reviewed, or not. From the walkthrough's tab, marking it moves on to the next stop
    /// that isn't, as <c>tv</c> does in a review diff.
    /// </summary>
    private void ToggleReviewed(int stop)
    {
        if (_walk is not { } walk || OpenWalkthroughTab is not { } tab) return;
        var mark = !walk.Shown.Reviewed.Contains(stop);
        var fingerprint = mark ? WalkthroughPage.Fingerprint(tab.Walkthrough.Stops[stop - 1], tab.Files) : null;
        if (fingerprint is null) walk.Marks.Remove(stop);
        else walk.Marks[stop] = fingerprint;
        Walkthroughs.SetReviewed(walk.Review, stop, fingerprint);
        ShowStopMarks(walk, tab);
        if (!mark) return;
        MarkFilesViewed(walk, tab, stop);
        if (_focus.Region != FocusRegion.Walkthrough) return;
        var reviewed = walk.Shown.Reviewed;
        var count = tab.Walkthrough.Stops.Count;
        var next = Enumerable.Range(1, count).Select(i => (stop + i - 1) % count + 1).FirstOrDefault(s => !reviewed.Contains(s));
        if (next == 0)
        {
            _workbench.StatusBar.ShowMessage("All stops reviewed");
            return;
        }
        tab.ShowStop(next, atTitle: true);
    }

    /// <summary>Marks viewed each file <paramref name="stop"/> takes whose every stop is now reviewed. Unmarking a stop leaves files alone.</summary>
    private void MarkFilesViewed(Walk walk, WalkthroughTab tab, int stop)
    {
        if (_workbench.Sidebar.Review.Review is not { Viewed: not null } review || review.MergeBase != walk.Review.MergeBase) return;
        var stops = tab.Walkthrough.Stops;
        bool Takes(WalkthroughStop s, string path) => s.Changes.Concat(s.More).Any(r => r.Path == path);
        var paths = stops[stop - 1].Changes.Concat(stops[stop - 1].More).Select(r => r.Path).Distinct()
            .Where(path => review.Changes.Any(c => c.Path == path) && !review.IsViewed(path))
            .Where(path => stops.Where(s => Takes(s, path)).All(s => walk.Shown.Reviewed.Contains(s.Number)))
            .ToList();
        if (paths.Count > 0) SetFilesViewed(review, paths, viewed: true);
    }

    /// <summary><c>cc</c> in the walkthrough: a draft on the row's line starting from its flag's text, a reply on a thread, or an edit on a draft.</summary>
    private void CommentFromWalkthrough(WalkthroughTab tab)
    {
        if (tab.CurrentThread is { } thread)
        {
            OpenReply(thread, fromReviewTab: false);
            return;
        }
        if (tab.CurrentDraft is { } draft)
        {
            OpenWalkthroughComment(draft.Path, draft.Line, draft);
            return;
        }
        if (WalkthroughReview() is not { PullRequest: { } pullRequest } review)
        {
            _workbench.StatusBar.ShowMessage("This branch has no pull request to comment on");
            return;
        }
        var (path, line, start) = tab.Current switch
        {
            { Kind: PageRowKind.Flag, Flag: { } flag } => (flag.Path, (int?)flag.Line, flag.Text),
            { Kind: PageRowKind.Code, File: { } file } row => (file.Path, row.Line.New, row.Flag?.Text),
            _ => (null, null, null),
        };
        int? first = null;
        if (tab.Selection is not null)
        {
            (path, line, start) = (tab.SelectedFile?.Path, tab.SelectedNewLines?.Last, tab.SelectedFlag?.Text);
            first = tab.SelectedNewLines?.First;
        }
        if (path is null)
        {
            _workbench.StatusBar.ShowMessage("Comment on a line of code, or on a flag");
            return;
        }
        if (line is not { } at || Commentable(tab, path) is not { } diff)
        {
            _workbench.StatusBar.ShowMessage("Comment on a line this branch keeps: GitHub can't take one on a removed line");
            return;
        }

        var head = Task.Run(() => _git.ShowRepoFileAsync(review.RepoRoot, path, pullRequest.HeadSha));
        WhenDone(head, () =>
        {
            if (head.Result.Error is { } error)
            {
                _workbench.StatusBar.ShowMessage(error, Severity.Error);
                return;
            }
            if (head.Result.Value is not { } text || !DiffTab.SplitLines(text).SequenceEqual(diff.After))
            {
                _workbench.StatusBar.ShowMessage(
                    $"{path} differs from #{pullRequest.Number}'s head: comments would land on the wrong lines");
                return;
            }
            OpenDrafts(review);
            OpenWalkthroughComment(path, at, null, start, first);
        });
    }

    /// <summary>The Review tab's review, while it's of the walkthrough's branch.</summary>
    private BranchReview? WalkthroughReview() =>
        _walk is { } walk && _workbench.Sidebar.Review.Review is { } review && review.MergeBase == walk.Review.MergeBase ? review : null;

    /// <summary>The diff of <paramref name="path"/>, when the branch changes and keeps it, so GitHub takes a comment on it.</summary>
    private static FileDiff? Commentable(WalkthroughTab tab, string path) =>
        tab.Files.TryGetValue(path, out var diff) && !diff.IsDeleted ? diff : null;

    private void CopyFromWalkthrough(WalkthroughTab tab)
    {
        var copy = tab.Copy;
        if (copy.Text.Length == 0)
        {
            _workbench.StatusBar.ShowMessage("Nothing to copy on this row");
            return;
        }
        var what = copy.Kind switch
        {
            PageCopyKind.Flag => "the flag",
            PageCopyKind.Note => "the note",
            PageCopyKind.Title => "the title",
            _ => null,
        };
        var hint = copy.Kind == PageCopyKind.Flag && tab.Current is { Flag: { } flag } && Commentable(tab, flag.Path) is not null
            && WalkthroughReview() is { PullRequest: { } pullRequest }
            ?$"  •  {CommandMnemonics.For(CommandIds.CreateComment)} comments it on #{pullRequest.Number}"
            : string.Empty;
        _workbench.ShowCopy(CopyToClipboard(copy.Text), what, hint);
    }

    private void OpenWalkthroughComment(string path, int line, DraftComment? draft, string? start = null, int? first = null)
    {
        if (_activeComment is not null) return;
        var view = new CommentView(path, line, draft, start, first);
        view.Added += (_, body) =>
        {
            if (draft is null) Drafts.Add(path, line, body, first);
            else Drafts.Replace(draft, body);
            OpenWalkthroughTab?.ClearSelection();
            view.Finish();
            ShowDraftsOn(path);
        };
        view.Deleted += (_, _) =>
        {
            if (draft is not null) Drafts.Remove(draft);
            view.Finish();
            ShowDraftsOn(path);
        };
        ShowComment(view, fromReviewTab: false);
    }

    /// <summary>Shows a file's drafts wherever its lines are: its review diffs, the walkthrough and the Review tab's count.</summary>
    private void ShowDraftsOn(string path)
    {
        var review = _workbench.Sidebar.Review.Review;
        var fs = _workbench.Sidebar.Explorer.Root?.FileSystem ?? new FileSystem();
        foreach (var diff in _workbench.Editor.Groups.DiffTabs)
            if (review is not null && diff.Review is { } spot && spot.Key == review.MergeBase && RepoPath(fs, review.RepoRoot, diff.File) == path)
                diff.ShowDrafts(Drafts.On(path));
        ShowWalkthroughComments();
        _workbench.Sidebar.Review.ShowDraftReview(Drafts.Line);
    }

    private void ShowWalkthroughComments()
    {
        if (_walk is not { } walk || OpenWalkthroughTab is not { } tab) return;
        var pullRequest = _workbench.Sidebar.Review.Review is { PullRequest: not null } review && review.MergeBase == walk.Review.MergeBase;
        if (pullRequest) OpenDrafts(_workbench.Sidebar.Review.Review!);
        tab.ShowComments(WalkthroughThreads(walk), pullRequest ? [.. Drafts.All] : []);
    }

    private void OpenWalkthroughLine(WalkthroughTarget target)
    {
        if (_walk is not { Review: var review }) return;
        var fs = _workbench.Sidebar.Explorer.Root?.FileSystem ?? new FileSystem();
        var path = fs.Path.Combine(review.RepoRoot, target.Path);
        if (!fs.File.Exists(path))
        {
            _workbench.StatusBar.ShowMessage("Deleted in this branch");
            return;
        }
        var line = Math.Max(0, target.Line - 1);
        EditorTab tab;
        _suppressHistory = true;
        try
        {
            tab = _workbench.Editor.Open(fs.FileInfo.New(path));
            tab.MoveCursor(line, 0);
            tab.RevealLines(line, line);
        }
        finally { _suppressHistory = false; }
        MoveFocus(FocusRegion.Editor);
        _history.Visit(new CursorLocation(tab.File.FullName, tab.CursorRow, 0), explicitJump: true);
    }

    /// <summary>Points AI assistance's About line at the walkthrough: the code the current row is in, or else the stop's words.</summary>
    private void FollowWalkthrough(WalkthroughTab tab, bool reread)
    {
        var at = (tab, tab.Walkthrough, tab.Stop, tab.CurrentRow);
        if (!reread && at == _followedWalk) return;
        _followedWalk = at;
        _followed = default;
        _askContext = WalkthroughContext(tab);
        _workbench.Assistant.ShowContext(_askContext?.Label);
    }

    private (WalkthroughTab?, Walkthrough?, int, int) _followedWalk;

    private AskContext? WalkthroughContext(WalkthroughTab tab)
    {
        if (_walk is not { Review: var review }) return null;
        var fs = _workbench.Sidebar.Explorer.Root?.FileSystem ?? new FileSystem();
        if (tab.Block is { } block)
        {
            var code = AskContext.Of(fs.Path.Combine(review.RepoRoot, block.File.Path), AssistantRoot(), block.Text, (block.First, block.Last), 0);
            return tab.Stop == 0 ? code : code with { Label = $"stop {tab.Stop}, {code.Label}" };
        }
        if (tab.Stop == 0) return Words(tab.Walkthrough.Intro, "the walkthrough's introduction");
        var stop = tab.Walkthrough.Stops[tab.Stop - 1];
        return Words([stop.Title, stop.Why, .. stop.Notes, .. stop.Flags.Select(f => $"{f.Label} at {f.Path}:{f.Line}: {f.Text}")],
            $"stop {stop.Number} of the walkthrough");

        AskContext Words(IEnumerable<string> lines, string label)
        {
            var text = lines.Where(l => l.Length > 0).ToList();
            return new AskContext(Walkthroughs.PathFor(review), label, 0, Math.Max(0, text.Count - 1), text)
            {
                Label = label,
                Uri = $"tuicode:walkthrough#stop-{tab.Stop}",
            };
        }
    }

    private KeyColumn WalkthroughHelp() => HelpSheet.Place("Walkthrough",
    [
        .. KeyRowOf(CommandIds.NextChange, "Next change, then the next stop"),
        .. KeyRowOf(CommandIds.PreviousChange, "Previous change"),
        .. KeyRowOf(CommandIds.NextStop, "Next stop"),
        .. KeyRowOf(CommandIds.PreviousStop, "Previous stop"),
        .. KeyRowOf(CommandIds.ToggleViewed, "Mark stop reviewed or not"),
        new("Enter", "Go to the line, or open what's under it"),
        new("↑ ↓ PgUp PgDn", "Move through the stop"),
        .. KeyRowOf(CommandIds.FindInFile, "Find in the walkthrough"),
        .. KeyRowOf(CommandIds.CreateComment, "Comment on the selected lines or this one, or reply to the thread"),
        .. SelectionHelp("Copy the selected lines, or this row's flag, note or line"),
        .. KeyRowOf(CommandIds.CloseActiveEditor, "Close the walkthrough"),
    ]);

    private IEnumerable<KeyRow> AllKeysRow(string commandId, string description) =>
        _keybindings.Bindings.Where(b => b.CommandId == commandId).Select(b => b.Display).ToList() is { Count: > 0 } keys
            ? [new KeyRow(string.Join(", ", keys), description)]
            : [];

    private KeyRow[] StopsHelp() =>
    [
        new("Enter", "Show the stop"),
        new("↑ ↓", "Choose a stop"),
        .. KeyRowOf(CommandIds.ToggleViewed, "Mark stop reviewed or not"),
        .. AllKeysRow(CommandIds.NextStop, "Show the next stop"),
        .. AllKeysRow(CommandIds.PreviousStop, "Show the previous stop"),
    ];
}
