using MentalDesk.Tui;
using MentalDesk.Tui.Chrome;
using MentalDesk.Tui.Layout;
using TuiCode.Abstractions;
using TuiCode.Editor;
using TuiCode.Workbench.Assistant;
using TuiCode.Workbench.Configuration;
using TuiCode.Workbench.Find;
using TuiCode.Workbench.History;
using TuiCode.Workbench.Languages;
using TuiCode.Workbench.Navigation;
using TuiCode.Workbench.Parts;
using TuiCode.Workbench.Review;
using TuiCode.Workbench.Workspace;
using PaneRegion = MentalDesk.Tui.Focus.FocusRegion;

namespace TuiCode.Workbench;

public sealed class Workbench : Window
{
    public const string PlainTextName = "Plain Text";

    public SidebarPart Sidebar { get; }
    public EditorPart Editor { get; }
    public StatusBarPart StatusBar { get; }
    public MenuBar MenuBar { get; } = new();
    public PanelPart Panel { get; }
    public HistoryView History => Panel.History;

    /// <summary>The AI assistance sidebar on the right (#619).</summary>
    public AssistantPart AssistantSidebar { get; }

    public AssistantView Assistant => AssistantSidebar.Assistant;

    /// <summary>A dialog is open over the workbench: every view the host adds beside the six parts is one.</summary>
    public bool HasDialog => SubViews.Any(view => view != MenuBar && view != Sidebar && view != Editor && view != Panel && view != AssistantSidebar
        && view != StatusBar && view is not QuickInfoView && view is not CompletionView);

    /// <summary>The user has the History panel on (#534); it shows only while the active tab has history.</summary>
    public bool IsHistoryOn { get; private set; }

    public bool IsHistoryShowing { get; private set; }

    public event EventHandler? HistoryOnChanged;

    public event EventHandler? HistoryShowingChanged;

    public bool IsAssistantShowing => AssistantSidebar.Visible;

    public event EventHandler? AssistantShowingChanged;

    public bool IsSidebarVisible { get; private set; } = true;

    private readonly WorkspaceStateStore? _workspaceState;
    private readonly FilePositionStore? _positions;

    // Null while switching folders or shutting down, so closing the old folder's tabs isn't saved as its state.
    private string? _workspaceFolder;

    public Workbench(SidebarPart sidebar, EditorPart editor, StatusBarPart statusBar, WorkspaceStateStore? workspaceState = null, FilePositionStore? positions = null,
        PanelPart? panel = null, RecoveryStore? recovery = null, AssistantPart? assistant = null)
    {
        Panel = panel ?? new PanelPart();
        AssistantSidebar = assistant ?? new AssistantPart();
        _workspaceState = workspaceState;
        _positions = positions;
        Sidebar = sidebar;
        Editor = editor;
        StatusBar = statusBar;

        Title = string.Empty;
        BorderStyle = LineStyle.None;

        sidebar.Y = Pos.Bottom(MenuBar);
        sidebar.Height = Dim.Fill(1);

        editor.Y = Pos.Bottom(MenuBar);
        editor.Height = Dim.Fill(1);

        Panel.X = Pos.Left(editor);
        Panel.Y = Pos.Bottom(editor);
        Panel.Width = Dim.Width(editor);
        Panel.Height = 0;
        Panel.Visible = false;

        AssistantSidebar.Y = Pos.Bottom(MenuBar);
        AssistantSidebar.Height = Dim.Fill(1);
        AssistantSidebar.Visible = false;

        statusBar.X = 0;
        statusBar.Y = Pos.AnchorEnd(1);
        statusBar.Width = Dim.Fill();
        statusBar.Height = 1;

        Add(MenuBar, sidebar, editor, Panel, AssistantSidebar, statusBar);

        sidebar.ActiveTabChanged += (_, _) => SaveWorkspaceState();

        sidebar.Explorer.FileActivated += (_, file) => OpenFile(file);

        sidebar.Search.RootProvider = () => sidebar.Explorer.Root;
        sidebar.Search.OpenBuffers = new EditorBuffers(editor.Groups);
        sidebar.Search.MatchActivated += (_, hit) => OpenMatch(hit.File, hit.Match);
        sidebar.Search.Message += (_, message) => statusBar.ShowMessage(message);

        sidebar.Review.RootProvider = () => sidebar.Explorer.Root;
        sidebar.Review.RefreshFailed += (_, error) =>
        {
            statusBar.Withdraw(_reviewFailure);
            _reviewFailure = statusBar.ShowNews($"Couldn't refresh the review: {error}", Severity.Error);
        };
        sidebar.Review.Refreshed += (_, _) => statusBar.Withdraw(_reviewFailure);

        editor.FileSaved += (_, file) =>
        {
            statusBar.ShowMessage($"Saved: {file.FullName}");
            RefreshReviewIfShowing();
        };

        editor.Groups.Copied += (_, outcome) => ShowCopy(outcome);
        editor.Groups.EditRefused += (_, _) => statusBar.ShowMessage(DecompiledFiles.Refusal);

        if (recovery is not null)
        {
            UnsavedEdits = new UnsavedEdits(editor.Groups, recovery);
            UnsavedEdits.Recovered += (_, _) => OnRecovered();
        }

        editor.Groups.EditorOpening += (_, tab) =>
        {
            if (Decompiled?.At(tab.File.FullName) is { } decompiled)
            {
                tab.ReadOnly = true;
                tab.DisplayName = decompiled.Title;
                return;
            }
            if (tab.IsRecovered) return;
            if (_positions?.Load(tab.File.FullName) is { } position) tab.RestoreViewPosition(position);
        };
        editor.Groups.EditorClosing += (_, tab) => RememberPositions([tab]);

        editor.Groups.ActiveTabChanged += (_, tab) =>
        {
            ShowActiveFile(tab);
            SaveWorkspaceState();
        };
        editor.Groups.GrammarChanged += (_, tab) =>
        {
            if (ReferenceEquals(tab, editor.Group.ActiveTab)) ShowActiveFile(tab);
        };
    }

    /// <summary>Keeps dirty tabs' edits through TuiCode ending unexpectedly (#579); null keeps nothing.</summary>
    public UnsavedEdits? UnsavedEdits { get; }

    private int _recovered;
    private StatusMessage? _reviewFailure;
    private StatusMessage? _languageTrouble;
    private LanguageServer? _troubledServer;

    // Tabs come back one by one, so the count waits for the loop to finish opening them.
    private void OnRecovered()
    {
        if (_recovered++ > 0 || App is not { } app) return;
        app.AddTimeout(TimeSpan.Zero, () =>
        {
            StatusBar.ShowNews($"⟲ Recovered unsaved edits in {Plural.Count(_recovered, "file")}");
            _recovered = 0;
            return false;
        });
    }

    /// <summary>The library sources Go to definition has decompiled; null opens none read-only.</summary>
    public DecompiledFiles? Decompiled { get; set; }

    /// <summary>The language servers for the open folder; null runs none.</summary>
    public LanguageServers? Languages
    {
        get;
        set
        {
            if (field is not null) field.StateChanged -= OnLanguageServerChanged;
            field = value;
            if (value is not null) value.StateChanged += OnLanguageServerChanged;
        }
    }

    private void OnLanguageServerChanged(object? sender, EventArgs e)
    {
        var tab = Editor.Group.ActiveTab;
        ShowLanguage(tab);
        ShowLanguageTrouble(tab);
    }

    // Once per server: a restarted server is a new one, and takes the old one's trouble off.
    private void ShowLanguageTrouble(EditorTab? tab)
    {
        if (tab is null || Languages?.ServerFor(tab) is not { } server || server == _troubledServer) return;
        var trouble = LanguageTrouble(server);
        if (trouble is null && server.Spec.LanguageId != _troubledServer?.Spec.LanguageId) return;
        StatusBar.Withdraw(_languageTrouble);
        (_troubledServer, _languageTrouble) = trouble is var (text, severity) ? (server, StatusBar.ShowNews(text, severity)) : (null, null);
    }

    private void ShowActiveFile(EditorTab? tab)
    {
        StatusBar.SetResting((tab is { ReadOnly: true } ? Decompiled?.At(tab.File.FullName)?.Origin : null)
            ?? tab?.File.FullName ?? Editor.Group.ActiveDiffTab?.Title ?? Editor.Group.ActiveDocumentTab?.Title
            ?? Editor.Group.ActiveWalkthroughTab?.Title);
        ShowLanguage(tab);
        ShowLanguageTrouble(tab);
        StatusBar.SetWrap(tab is { WordWrap: true });
    }

    private void ShowLanguage(EditorTab? tab)
    {
        if (tab is not { HasSyntax: true })
        {
            StatusBar.SetGrammar(null);
            return;
        }
        var name = tab.Grammar?.Name ?? PlainTextName;
        StatusBar.SetGrammar(Languages?.ServerFor(tab)?.State switch
        {
            LanguageServerState.Loading => $"{name} ◌ loading",
            LanguageServerState.Ready => $"{name} ● ready",
            LanguageServerState.Stopped => $"{name} stopped",
            _ => name,
        });
    }

    /// <summary>What the language server needs from the user, if anything.</summary>
    private static (string Text, Severity Severity)? LanguageTrouble(LanguageServer running) => running switch
    {
        { State: LanguageServerState.Missing } server => (server.Spec.NotInstalled, Severity.Info),
        { State: LanguageServerState.Stopped, Failure: { } failure } server => ($"{server.Spec.Name} language server stopped: {failure}", Severity.Error),
        _ => null,
    };

    /// <param name="what">What was copied, as <c>the flag</c>; null counts its lines.</param>
    internal void ShowCopy(CopyOutcome outcome, string? what = null, string after = "")
    {
        if (outcome is CopyOutcome.Failed(var reason))
        {
            StatusBar.ShowMessage($"Copy failed: {reason}", Severity.Error);
            return;
        }
        var (lines, characters, throughTerminal) = (CopyOutcome.Copied)outcome;
        var message = $"Copied {what ?? Plural.Count(lines, "line")}  •  {Plural.Count(characters, "character")}{(throughTerminal ? " through the terminal" : "")}{after}";
        StatusBar.ShowMessage(message);
    }

    /// <summary>Show the active tab's cursor position and selection; the host calls this every main-loop iteration.</summary>
    public void ShowCursorPosition()
    {
        var tab = Editor.Group.ActiveTab;
        StatusBar.SetPosition(tab is null ? null : (tab.CursorRow, tab.CursorColumn));
        StatusBar.SetSelection(tab?.CaretCount ?? 1, tab?.CountSelection()?.Characters);
        ShowConflicts(tab);
        StatusBar.SetDiffStatus(Editor.Group.ActiveDiffTab is { IsFocused: true } diff
            ? string.Join("  •  ", new[] { BranchReview.SpotLabel(diff.Review, Sidebar.Review.Review), diff.History?.Label, diff.LineCounts, diff.ChangeStatus, diff.SelectionStatus }.Where(part => !string.IsNullOrEmpty(part)))
            : Editor.Group.ActiveWalkthroughTab is { IsFocused: true } walkthrough ? walkthrough.Status : null);
    }

    private (EditorTab? Tab, int Count) _conflicts;

    private void ShowConflicts(EditorTab? tab)
    {
        var count = tab?.Conflicts.Count ?? 0;
        if (tab is not null && ReferenceEquals(tab, _conflicts.Tab) && _conflicts.Count > 0 && count == 0)
            StatusBar.ShowMessage($"No conflicts left in {tab.File.Name}");
        _conflicts = (tab, count);
        StatusBar.SetConflictStatus(tab?.ConflictStatus);
    }

    /// <summary>A file has been opened in the editor; the host moves the keys into it through the focus service (#228).</summary>
    public event EventHandler? FileOpened;

    /// <summary>A folder's saved state is back, with the part that had the keys; <see cref="EditorGroups.Focused"/> is the group that did.</summary>
    public event EventHandler<WorkspaceFocus>? TabsRestored;

    /// <summary>Where the keys are, kept with the folder (#645); the host keeps it up to date.</summary>
    public WorkspaceFocus Focus
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            SaveWorkspaceState();
        }
    }

    /// <summary>Open a file in the editor. Shared by the explorer and the Open dialog.</summary>
    public void OpenFile(IFileInfo file)
    {
        Editor.Open(file);
        FileOpened?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Reopens the most recently closed file tab where it was (#578).</summary>
    public void ReopenClosedTab()
    {
        if (Editor.Groups.ReopenClosed() is null) return;
        FileOpened?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Open a file with <paramref name="match"/> selected — where a search result lands.</summary>
    public void OpenMatch(IFileInfo file, TextMatch match)
    {
        var tab = Editor.Open(file);
        tab.Select(match);
        tab.RevealLines(match.Row, match.Row);
        StatusBar.ShowMessage($"{file.FullName}:{match.Row + 1}:{match.Column + 1}");
        FileOpened?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Open what the command line asked for (#263): the workspace, or "No folder open" when there's none (#451),
    /// then every file it named, each at the position it carried (#265), with the first one active (#266).
    /// Positions are 1-based on the command line; the cursor is 0-based.
    /// Call it from the running loop, not before <c>Application.Init</c>: a tab opened before the first
    /// layout loses the keyboard to a session-restored one, and there's no viewport to reveal in yet.
    /// </summary>
    public void OpenStartupTarget(StartupTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Workspace is { } workspace) OpenFolder(workspace, target.RememberTabs);
        else if (target.Files.Count == 0) throw new ArgumentException("Nothing to open.", nameof(target));
        else Sidebar.ShowNoFolder(true);
        foreach (var startup in target.Files)
            Place(startup);
        // Opening left the last tab active, and only the visible tab has a viewport to reveal in.
        if (target.Files is [var first, _, ..]) Place(first);
    }

    private void Place(StartupFile startup)
    {
        OpenFile(startup.File);
        if (startup.Position is not { } position || Editor.Group.ActiveTab is not { } tab) return;
        tab.MoveCursor(position.Line - 1, position.Column - 1);
        tab.RevealLines(position.Line - 1, position.Line - 1);
    }

    /// <summary>The folders this workspace has been switched to before, most recently used first.</summary>
    public IReadOnlyList<string> RecentFolders => _workspaceState?.Folders() ?? [];

    public event EventHandler<IDirectoryInfo>? FolderOpened;

    /// <summary>
    /// Switch the workspace to <paramref name="directory"/>: close every open editor, re-root the
    /// explorer and reopen the files that were open when this folder was last used (#13).
    /// </summary>
    public void OpenFolder(IDirectoryInfo directory, bool rememberTabs = true)
    {
        SaveWorkspaceState();
        _workspaceFolder = null;
        SetHistoryOn(false);
        ShowAssistant(false);
        Languages?.OpenFolder(directory.FullName);
        RememberPositions(Editor.Groups.Tabs);
        UnsavedEdits?.Discard(Editor.Groups.Tabs);
        Editor.Groups.CloseAll();
        Sidebar.ShowNoFolder(false);
        Sidebar.Explorer.Open(directory);
        FolderOpened?.Invoke(this, directory);
        Sidebar.Search.RunSearch();
        var state = rememberTabs ? _workspaceState?.Load(directory.FullName) : null;
        Sidebar.Review.SelectWhenLoaded(state?.ReviewSelected);
        RefreshReviewIfShowing();
        StatusBar.ShowMessage($"Opened folder: {directory.FullName}");

        if (!rememberTabs) return;
        if (state is not null) Restore(directory, state);
        _workspaceFolder = directory.FullName;
        SaveWorkspaceState();
    }

    /// <summary>Closes the focused group's tabs but its active one, unsaved changes and all.</summary>
    public void CloseOtherTabs()
    {
        Editor.Group.Close(Editor.Group.Others);
        SaveWorkspaceState();
    }

    /// <summary>Closes every tab in both groups, unsaved changes and all.</summary>
    public void CloseAllTabs()
    {
        foreach (var group in Editor.Groups.All.Reverse())
            group.Close([.. group.TabCollection]);
        SaveWorkspaceState();
    }

    /// <summary>Permanently delete <paramref name="item"/> and close its tabs, unsaved changes and all.</summary>
    public void Delete(IFileSystemInfo item)
    {
        Sidebar.Explorer.Delete(item);
        AfterRemoving(item, $"Deleted: {item.FullName}");
    }

    /// <summary>Move <paramref name="item"/> to <paramref name="trash"/>; throws, changing nothing, when it can't.</summary>
    public void Trash(IFileSystemInfo item, ITrash trash)
    {
        Sidebar.Explorer.Trash(item, trash);
        AfterRemoving(item, $"🗑 Moved '{item.Name}' to the {trash.Name}");
    }

    private void AfterRemoving(IFileSystemInfo item, string message)
    {
        Editor.Groups.CloseUnder(item.FullName);
        Sidebar.Search.RunSearch();
        StatusBar.ShowMessage(message);
        SaveWorkspaceState();
    }

    /// <summary>Rename or move <paramref name="item"/>; its tabs follow. Returns <paramref name="item"/> itself when the path doesn't change.</summary>
    public IFileSystemInfo Move(IFileSystemInfo item, string relativePath)
    {
        var moved = Sidebar.Explorer.Move(item, relativePath);
        if (ReferenceEquals(moved, item)) return item;

        Editor.Groups.Relocate(item.FullName, moved.FullName);
        ShowActiveFile(Editor.Group.ActiveTab);
        Sidebar.Search.RunSearch();
        StatusBar.ShowMessage($"Renamed: {moved.FullName}");
        SaveWorkspaceState();
        return moved;
    }

    private void Restore(IDirectoryInfo directory, WorkspaceState state)
    {
        if (state.Sidebar is { } sidebarTab)
        {
            Sidebar.ShowTab(sidebarTab);
            SetSidebarVisible(!state.SidebarHidden);
        }
        if (state.ExplorerSelected is { } row) Sidebar.Explorer.Restore(row.Path, row.Folder);

        var groups = Editor.Groups;
        var first = Restore(groups.First, state.Files, state.ActiveFile);
        var second = state.Second is { } split ? Restore(groups.Second, split.Files, split.ActiveFile) : null;
        if (first is not null) groups.Holding(first)?.Focus(first.File.FullName);
        if (second is not null) groups.Holding(second)?.Focus(second.File.FullName);
        groups.Focused = state.SecondFocused && groups.IsSplit ? groups.Second : groups.First;
        SetHistoryOn(state.History);
        ShowAssistant(state.Assistant);
        TabsRestored?.Invoke(this, state.Focus);

        EditorTab? Restore(EditorGroup group, IReadOnlyList<string> files, string? activeFile)
        {
            EditorTab? active = null;
            foreach (var path in files)
            {
                var file = directory.FileSystem.FileInfo.New(path);
                if ((!file.Exists && UnsavedEdits?.Has(path) != true) || groups.Holding(path) is not null) continue;
                try
                {
                    var tab = group.OpenOrFocus(file);
                    if (path == activeFile) active = tab;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
            return active;
        }
    }

    private void SaveWorkspaceState()
    {
        if (_workspaceState is null || _workspaceFolder is null) return;
        var groups = Editor.Groups;
        _workspaceState.Save(_workspaceFolder, new WorkspaceState(Files(groups.First), ActiveFile(groups.First))
        {
            Second = groups.IsSplit ? new WorkspaceGroup(Files(groups.Second), ActiveFile(groups.Second)) : null,
            SecondFocused = groups.IsSplit && ReferenceEquals(groups.Focused, groups.Second),
            History = IsHistoryOn,
            Assistant = IsAssistantShowing,
            Sidebar = Sidebar.ActiveTab,
            SidebarHidden = !IsSidebarVisible,
            Focus = Focus,
            ExplorerSelected = Sidebar.Explorer.SelectedObject is { } selected ? new ExplorerRow(selected.FullName, selected is IDirectoryInfo) : null,
            ReviewSelected = Sidebar.Review.SelectedPathIn(_workspaceFolder),
        });

        static List<string> Files(EditorGroup group) => [.. group.Tabs.Where(t => !t.ReadOnly).Select(t => t.File.FullName)];
        static string? ActiveFile(EditorGroup group) => (group.ActiveTab ?? group.ActiveDiffTab?.Source) is { ReadOnly: false } tab ? tab.File.FullName : null;
    }

    private void RememberPositions(IEnumerable<EditorTab> tabs) =>
        _positions?.Save(tabs.Where(tab => !tab.ReadOnly).Select(tab => (tab.File.FullName, tab.ViewPosition)));

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            UnsavedEdits?.Dispose();
            SaveWorkspaceState();
            _workspaceFolder = null;
            RememberPositions(Editor.Groups.Tabs);
        }
        base.Dispose(disposing);
    }

    /// <summary>Hands the widths of both side panes and the editor to the library, which reads the saved ones now.</summary>
    public SidePanes ArrangePanes(Func<PaneRegion?> focused, Action<string> say, ISettingsService settings) =>
        new SidePanes(this, focused, say, () => PaneWidths.Read(settings), widths => PaneWidths.Write(settings, widths))
            .AddSide(Sidebar, PaneWidths.Sidebar, PaneWidths.SidebarDefault)
            .AddMain(Editor)
            .AddSide(AssistantSidebar, PaneWidths.Assistant, PaneWidths.AssistantDefault);

    protected override void OnSubViewsLaidOut(LayoutEventArgs args)
    {
        base.OnSubViewsLaidOut(args);
        ApplyPanelHeight();
    }

    public void SetHistoryOn(bool on)
    {
        if (IsHistoryOn == on) return;
        IsHistoryOn = on;
        HistoryOnChanged?.Invoke(this, EventArgs.Empty);
        SaveWorkspaceState();
    }

    /// <summary>Puts the History tab in the panel under the editor, or takes it out.</summary>
    public void ShowHistory(bool showing)
    {
        if (IsHistoryShowing == showing) return;
        IsHistoryShowing = showing;
        Panel.SetOpen(showing);
        ApplyPanelHeight();
        HistoryShowingChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ShowAssistant(bool showing)
    {
        if (IsAssistantShowing == showing) return;
        AssistantSidebar.Visible = showing;
        SaveWorkspaceState();
        AssistantShowingChanged?.Invoke(this, EventArgs.Empty);
    }

    // The panel gives the editor back its rows when History is closed.
    private void ApplyPanelHeight()
    {
        // Less the menu bar and the status bar.
        var available = Viewport.Height - 2;
        var height = Panel.IsOpen ? PanelPart.RowsFor(available) : 0;
        Panel.Visible = height > 0;
        if (Panel.Height is DimAbsolute { Size: var size } && size == height) return;
        Panel.Height = height;
        Editor.Height = Dim.Fill(1 + height);
        SetNeedsLayout();
    }

    public void SetSidebarVisible(bool visible)
    {
        if (IsSidebarVisible == visible) return;
        IsSidebarVisible = visible;
        Sidebar.Visible = visible;
        SetNeedsLayout();
        RefreshReviewIfShowing();
        SaveWorkspaceState();
    }

    /// <summary>The Review tab refreshes itself when it's switched to; this covers the other times it needs to.</summary>
    public void RefreshReviewIfShowing()
    {
        if (IsSidebarVisible && Sidebar.ActiveTab == SidebarTab.Review) Sidebar.Review.Refresh();
    }

    public void ToggleSidebar() => SetSidebarVisible(!IsSidebarVisible);
}
