using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MentalDesk.Tui;
using MentalDesk.Tui.Chrome;
using MentalDesk.Tui.Dialogs;
using MentalDesk.Tui.Layout;
using MentalDesk.Tui.Paths;
using LoadState = MentalDesk.Tui.Loading.LoadState;
using PaneRegion = MentalDesk.Tui.Focus.FocusRegion;
using KeyColumn = MentalDesk.Tui.Keys.KeyColumn;
using KeyRow = MentalDesk.Tui.Keys.KeyRow;
using KeysDialog = MentalDesk.Tui.Keys.KeysDialog;
using MentalDesk.Tui.Shell;
using Terminal.Gui.Drivers;
using Terminal.Gui.Time;
using TuiCode.Abstractions;
using TuiCode.Editor;
using TuiCode.Icons;
using TuiCode.Search;
using TuiCode.Syntax;
using TuiCode.Workbench.About;
using TuiCode.Workbench.Actions;
using TuiCode.Workbench.Assistant;
using TuiCode.Workbench.Configuration;
using TuiCode.Workbench.Controls;
using TuiCode.Workbench.Diagnostics;
using TuiCode.Workbench.DocumentInfo;
using TuiCode.Workbench.Files;
using TuiCode.Workbench.Find;
using TuiCode.Workbench.Focus;
using TuiCode.Workbench.Git;
using TuiCode.Workbench.Grammars;
using TuiCode.Workbench.Help;
using TuiCode.Workbench.History;
using TuiCode.Workbench.Languages;
using TuiCode.Workbench.Logging;
using TuiCode.Workbench.Menus;
using TuiCode.Workbench.Mnemonics;
using TuiCode.Workbench.Navigation;
using TuiCode.Workbench.Parts;
using TuiCode.Workbench.Rename;
using TuiCode.Workbench.Usages;
using TuiCode.Workbench.Review;
using TuiCode.Workbench.Services;
using TuiCode.Workbench.Settings;
using TuiCode.Workbench.Themes;
using TuiCode.Workbench.Workspace;
using FocusBorder = MentalDesk.Tui.Focus.FocusBorder;

namespace TuiCode.Workbench;

public sealed partial class WorkbenchHost : IDisposable
{
    private const int MaxIndexedEditorBindings = 9;

    // A revert bigger than a screenful can't be seen, so its message carries the way back (#245).
    private const int LargeRevert = 50;

    // On Windows the Win32 console reports Ctrl+Enter as Ctrl + LineFeed (0x0A) instead of
    // Ctrl + Enter (CR, 0x0D): plain Enter yields CR, but holding Ctrl swaps the produced char
    // to LF, and TG's native WindowsDriver passes that control char straight through as the
    // keycode. The result (0x4000000A) never matches a "Ctrl+Enter" binding (0x4000000D), so the
    // chord is dead on Windows. We rewrite it back to Ctrl+Enter for binding lookup. Windows-only:
    // the ansi/kitty path elsewhere already delivers Ctrl+Enter as CR. (See AGENTS.md key handling.)
    private const KeyCode WindowsCtrlLineFeed = KeyCode.CtrlMask | (KeyCode)0x0A;
    private const KeyCode CtrlEnter = KeyCode.CtrlMask | KeyCode.Enter;

    // Without the kitty protocol Ctrl+/ arrives as 0x1F, which the ansi and dotnet drivers decode as Ctrl+7 (#388).
    private const KeyCode LegacyCtrlSlash = KeyCode.CtrlMask | KeyCode.D7;
    private const KeyCode CtrlSlash = KeyCode.CtrlMask | (KeyCode)'/';

    private readonly TerminalFlowControl _flowControl;
    private readonly IApplication _app;
    private readonly Workbench _workbench;
    private readonly ICommandService _commands;
    private readonly IKeybindingService _keybindings;
    private readonly IInputScopeStack _scopes;
    private readonly ISettingsService _settings;
    private readonly IReadOnlyList<ITerminalIntegration> _terminalIntegrations;
    private readonly IEnvironment _environment;
    private readonly ILogger<WorkbenchHost> _logger;
    private readonly LogFile? _log;
    private readonly FileIcons? _icons;
    private readonly IGitCli _git;
    private readonly ITrash _trash;
    private readonly IGitHubCli _gitHub;
    private readonly TerminalCursors _terminalCursors;
    private readonly IDisposable _titleTakeOver;
    private readonly CommandMenu _menu;
    // Open menus take arrows, Enter and Esc for themselves, so no workbench key fires under one.
    private readonly KeybindingService _menuKeys = new(new CommandService());
    private FocusRegion _menuOpenedFrom;
    private long _menuShownAt;
    private readonly FindController _find;
    private readonly FocusService _focus;
    private readonly SidePanes _panes;
    private readonly DiskChanges _diskChanges;
    private readonly CommittedBaselines _baselines;
    private readonly FileHistoryPanel _fileHistory;
    private readonly FolderWatcher _folderWatcher;
    private readonly CursorLocationHistory _history = new();
    // Set while we drive the cursor ourselves (Back/Forward, Go-to-line) so those moves
    // don't get re-recorded as fresh jumps.
    private bool _suppressHistory;
    private SettingsView? _activeSettings;
    private ActionView? _activeActions;
    private KeysDialog? _activeHelp;
    private LibraryScope? _helpScope;
    private GoToLineView? _activeGoToLine;
    private MessagesDialog? _activeMessages;
    private StatusMessage? _cutMessage;
    private StatusMessage? _answeringMessage;
    private SymbolPickerView? _activeSymbolPicker;
    private DefinitionPickerView? _activeDefinitionPicker;
    private TypePickerView? _activeTypePicker;
    // Only the latest Go to definition jumps, however the answers come back.
    private int _definitionRequest;
    private QuickInfoView? _activeQuickInfo;
    private LayeredScope? _quickInfoScope;
    private (EditorTab Tab, System.Drawing.Point? Caret, System.Drawing.Rectangle Text) _quickInfoAt;
    private int _quickInfoRequest;
    private IFileSystem? _usagesFileSystem;
    private int _renameRequest;
    private RenameSymbolView? _activeRename;
    private GrammarPickerView? _activeGrammarPicker;
    private DiagnosticsView? _activeDiagnostics;
    private string? _cursorColour;
    private AboutView? _activeAbout;
    private readonly ImageView _aboutImage = AboutView.CreateImage();
    private DocumentInfoView? _activeDocumentInfo;
    private BlameView? _activeBlame;

    internal Times Times { get; set; } = new();
    private bool? _sixelSupported;
    private MnemonicView? _activeMnemonics;
    private PathPicker? _activePathPicker;
    private PathPromptView? _activePathPrompt;
    private ConfirmDialog? _activeConfirm;
    private RevisionPickerView? _activeRevisionPicker;
    private PullRequestPickerView? _activePullRequestPicker;
    private RecentFolderPickerView? _activeRecentFolderPicker;
    private WorktreePickerView? _activeWorktreePicker;
    private SubmitReviewView? _activeSubmitReview;
    private CommentView? _activeComment;
    private DraftComments? _draftComments;
    private readonly AssistantController? _assistant;
    private AskContext? _askContext;
    private bool _answering;
    private bool _launchedFromExplorer;
    private bool _userBoundLegacyCtrlSlash;
    private bool _disposed;

    public WorkbenchHost(
        Workbench workbench,
        ICommandService commands,
        IKeybindingService keybindings,
        IInputScopeStack scopes,
        ISettingsService settings,
        IEnumerable<ITerminalIntegration>? terminalIntegrations = null,
        IEnvironment? environment = null,
        ITimeProvider? timeProvider = null,
        string? driverName = null,
        ILogger<WorkbenchHost>? logger = null,
        FileIcons? icons = null,
        IGitCli? git = null,
        IGitHubCli? gitHub = null,
        IFileSystem? fileSystem = null,
        ILanguageServerLauncher? languageServers = null,
        LogFile? log = null,
        ITrash? trash = null,
        ILanguageServerLauncher? agents = null,
        AssistantSessions? assistantSessions = null)
    {
        // Neutralize TG's default Esc-as-Quit by reassigning the built-in
        // Quit command to a key we never bind in our own service. Our Ctrl+Q
        // binding fires through the IKeybindingService instead.
        NeutralizeBuiltinQuitKey();

        _flowControl = new TerminalFlowControl();
        _app = Application.Create(timeProvider ?? new SystemTimeProvider());
        // Production passes null so TG auto-selects the best platform driver. Tests pass
        // DriverRegistry.Names.ANSI to force the headless ANSI driver: the real WindowsDriver
        // blocks on console input when no console is attached, hanging headless CI/test runs
        // (and RunAsync never observes the cancellation token while blocked there).
        _app.Init(driverName: driverName!);

        // OSC 1337 SetUserVar TUICODE_ACTIVE=1 (base64 "MQ=="). WezTerm's tuicode.lua and kitty's
        // tuicode.conf key off this user-var to remap keys only while TuiCode runs; other terminals
        // strip the unknown OSC silently. Unconditional — no detection needed.
        WriteToTerminal(TerminalModes.Active);
        if (_app.Driver is { } output) output.Clipboard = new TerminalClipboard(output.Clipboard, output.WriteRaw);
        _terminalCursors = new TerminalCursors(_app);
        _terminalCursors.Detect();
        Title = new TerminalTitle(sequence => WriteTitle(sequence)) { App = "TuiCode" };
        _titleTakeOver = TerminalTitle.TakeOver(_app);
        // Detected up front so About can show a spinner rather than ASCII art that the image then replaces.
        if (_app.Driver is { } driver)
            SixelProbe.Detect(driver, supported => _app.Invoke(() =>
            {
                _sixelSupported = supported;
                if (_activeAbout is { } about) PresentAbout(about);
            }));
        _workbench = workbench;
        _commands = commands;
        _keybindings = keybindings;
        _scopes = scopes;
        _settings = settings;
        _terminalIntegrations = (terminalIntegrations ?? Array.Empty<ITerminalIntegration>()).ToArray();
        _environment = environment ?? new SystemEnvironment();
        ShellSuspend = new ShellSuspend(_environment, JobControl.IsAvailable, WriteToTerminal, () => _app.Driver?.Suspend(), Title);
        Browser = SystemBrowser.For(_environment);
        CopyToClipboard = text => VerifiedClipboard.Copy(_app.Clipboard, text);
        _logger = logger ?? NullLogger<WorkbenchHost>.Instance;
        _log = log;
        _icons = icons;
        _git = git ?? new GitCli(new FileSystem());
        _trash = trash ?? SystemTrash.For(new FileSystem(), _environment);
        _workbench.Sidebar.Search.Git = _git;
        _workbench.Sidebar.Search.InRepository = GitRepository.Contains;
        _gitHub = gitHub ?? new GitHubCli();
        _focus = new FocusService(FocusedView);
        _find = new FindController(_workbench.Editor.Groups, _scopes, _keybindings);
        _find.Closed += (_, _) => FocusEditorBody();
        _panes = _workbench.ArrangePanes(FocusedPane, message => _workbench.StatusBar.ShowMessage(message), _settings);
        _workbench.FolderOpened += (_, folder) => ShowPlace(folder.FullName);
        _workbench.StatusBar.Bar.UnreadErrorsChanged += (_, _) => Title.UnseenErrors = _workbench.StatusBar.Bar.UnreadErrors;

        RegisterDefaultCommands();
        _menu = new CommandMenu(_workbench.MenuBar, _commands, _keybindings, () => !_workbench.HasDialog,
            id => IsAvailableFrom(id, _menu.IsOpen ? _menuOpenedFrom : _focus.Region));
        _menu.Opened += (_, _) => OnMenuOpened();
        _menu.Closed += (_, picked) => OnMenuClosed(picked);
        ApplyKeybindings(_settings.KeybindingOverrides);
        _workbench.Editor.Groups.Settings = _settings.Editor;
        ApplyTokenTheme();
        _settings.ThemeChanged += (_, _) => ApplyTokenTheme();

        RegisterFocusRegions();

        // Workbench scope is the bottom of the input stack; never popped. The find bar layers above it while it's open.
        _keybindings.FocusedScope = FocusedScope;
        _scopes.Push(_keybindings);

        ApplyIconStyle();
        if (_icons is not null) _icons.Changed += (_, _) => ApplyIconStyle();

        fileSystem ??= new FileSystem();
        _workbench.Decompiled = new DecompiledFiles(fileSystem);
        // Tell a tab its file changed the moment it happens, rather than at the save it would lose (#268).
        _diskChanges = new DiskChanges(
            _workbench.Editor.Groups,
            _workbench.Sidebar.Explorer,
            message => _workbench.StatusBar.ShowNews(message),
            new DiskWatcher(fileSystem, ScheduleFlush, _logger));
        _baselines = new CommittedBaselines(
            _workbench.Editor.Groups, _git, action => _app.Invoke(action), new HeadWatcher(fileSystem, ScheduleFlush, _logger));
        _fileHistory = new FileHistoryPanel(_workbench, _git, action => _app.Invoke(action));
        _fileHistory.NothingToShow += (_, reason) => _workbench.StatusBar.ShowMessage(reason);
        _fileHistory.ShownOnRequest += (_, _) => MoveFocus(FocusRegion.History);
        _workbench.HistoryShowingChanged += (_, _) =>
        {
            if (!_workbench.IsHistoryShowing && _focus.Region == FocusRegion.History) FocusEditorBody();
            else if (_workbench.IsHistoryShowing && _restoreTo == FocusRegion.History && _focus.Focus(FocusRegion.History)) _restoreTo = null;
        };
        _workbench.AssistantShowingChanged += (_, _) =>
        {
            if (!_workbench.IsAssistantShowing && _focus.Region == FocusRegion.Assistant) FocusEditorBody();
        };
        _focus.RegionChanged += (_, region) =>
        {
            if (region == FocusRegion.Assistant) FollowEditor(reread: true);
        };
        _workbench.History.CommitActivated += (_, commit) => OpenHistoryCommit(commit);

        if (languageServers is not null)
        {
            _workbench.Languages = new LanguageServers(_workbench.Editor.Groups, languageServers, action => _app.Invoke(action), ScheduleFlush);
            _workbench.Languages.Configure(_settings.LanguageServers);
        }
        CommandInstalled = command => CommandPath.Exists(command, fileSystem, _environment);

        if (agents is not null)
        {
            _assistant = new AssistantController(agents, fileSystem, assistantSessions, action => _app.Invoke(action), _workbench.Assistant.Conversation)
            {
                OpenBuffer = OpenBufferLines,
                WriteBuffer = WriteAgentText,
                ReviewKey = () => KeyOf(CommandIds.FocusReview),
            };
            _assistant.Changed += (_, _) => ShowAssistant();
            _assistant.Configure(AgentPresets.Resolve(_settings.Assistant));
        }
        ApplyToolCallsSetting();
        ShowAssistant();

        _workbench.Sidebar.Usages.Following += (_, lookup) => FollowUsage(lookup);
        _workbench.Sidebar.Usages.UsageActivated += (_, location) =>
        {
            if (_usagesFileSystem is { } usages) JumpTo(usages, _workbench.Editor.Group.ActiveTab, location);
        };

        var explorer = _workbench.Sidebar.Explorer;
        if (_workbench.UnsavedEdits is { } unsaved)
        {
            unsaved.Schedule = ScheduleFlush;
            _terminating = [.. new[] { PosixSignal.SIGHUP, PosixSignal.SIGTERM }.Select(signal => PosixSignalRegistration.Create(signal, KeepUnsavedEdits))];
        }

        _folderWatcher = new FolderWatcher(fileSystem, ScheduleFlush, _logger);
        explorer.ExpandedFoldersChanged += (_, _) => _folderWatcher.Follow(explorer.ExpandedFolders);
        _folderWatcher.Changed += (_, folders) => explorer.Refresh(folders);
        _folderWatcher.Follow(explorer.ExpandedFolders);

        _app.Keyboard.KeyDown += OnAppKeyDown;
        // TG raises no event for most programmatic cursor moves (find, multi-caret, line moves), so poll.
        _app.Iteration += OnIteration;
        _keybindings.ChordChanged += OnChordChanged;

        // Feed the cursor-location history (#35): within-file moves come from CursorMoved,
        // file switches (manual tab cycling, opening a file) from ActiveTabChanged. The
        // history's own heuristic decides which of these count as navigable jumps.
        _workbench.Editor.Groups.CursorMoved += OnEditorCursorMoved;
        _workbench.Editor.Groups.PinnedLineClicked += (_, pinned) => JumpToLine(pinned.Tab, pinned.Line);
        _workbench.Editor.Groups.ActiveTabChanged += OnActiveTabChanged;
        _workbench.StatusBar.MessagesRequested += (_, _) => ShowMessages();
        _workbench.Sidebar.Review.FileActivated += (_, e) => OpenReviewDiff(e.Review, e.Change);
        _workbench.Sidebar.Review.PullRequestActivated += (_, review) => OpenOverview(review);
        _workbench.Sidebar.Review.OutdatedThreadsActivated += (_, e) => OpenOutdatedThreads(e.Review, e.Node);
        _workbench.Sidebar.Review.ThreadsLoaded += (_, review) =>
        {
            ShowCommentsInOpenDiffs(review);
            if (_walk is { } walk && OpenWalkthroughTab is { } tab) ShowStopMarks(walk, tab);
            ShowWalkthroughComments();
        };
        // The review pane rebuilds on a save, a sidebar switch and each stage of its background load, which
        // can take Terminal.Gui's focus with it; nobody asked it to, so the keys go back (#228).
        _workbench.Sidebar.Review.Refreshed += (_, _) => SettleFocusAfterRedraw();
        // Opening a file is a move into the Editor region, so the service makes it: the tab it opens may
        // still be carrying a stale HasFocus, which its own SetFocus would no-op on (#228).
        _workbench.FileOpened += (_, _) => MoveFocus(FocusRegion.Editor);
        _workbench.TabsRestored += (_, focus) => RestoreFocus(focus);
        _workbench.Sidebar.OpenFolderRequested += (_, _) => _commands.TryExecute(CommandIds.Open);
    }

    private void ApplyIconStyle() =>
        _workbench.Editor.Groups.IconStyle = _icons?.Style ?? FileIconStyle.Off;

    // Watcher events arrive on a background thread, and the marker touches views: AddTimeout's callback
    // runs on the main loop, so the debounce doubles as the hop back onto it.
    private void ScheduleFlush(TimeSpan delay, Action flush) =>
        _app.Invoke(() => _app.AddTimeout(delay, () =>
        {
            flush();
            return false;
        }));

    private void RegisterFocusRegions()
    {
        var sidebar = _workbench.Sidebar;
        var editor = _workbench.Editor;
        var sidebarBorder = new FocusBorder(sidebar);
        var groupBorders = editor.Frames.Select(frame => new FocusBorder(frame)).ToList();
        var panel = _workbench.Panel;
        var panelBorder = new FocusBorder(panel);
        var assistant = _workbench.AssistantSidebar;
        var assistantBorder = new FocusBorder(assistant);

        _focus.Register(FocusRegion.Find, () => Take(sidebar.Search, sidebar.Search.FocusQuery), focused => Owns(sidebar.Search, focused));
        _focus.Register(FocusRegion.Review, () => Take(sidebar.Review, sidebar.Review.FocusList), focused => Owns(sidebar.Review, focused));
        _focus.Register(FocusRegion.Usages, () => Take(sidebar.Usages, sidebar.Usages.FocusResults), focused => Owns(sidebar.Usages, focused));
        _focus.Register(FocusRegion.Assistant, () => _workbench.IsAssistantShowing && Take(assistant.Assistant, assistant.Assistant.FocusInput),
            focused => Owns(assistant.Assistant, focused));
        _focus.Register(FocusRegion.History, () => panel.IsOpen && Take(panel.History, panel.History.FocusList),
            focused => Owns(panel.History, focused));
        _focus.Register(FocusRegion.Explorer,
            () => sidebar.IsShowingNoFolder ? Take(sidebar.OpenFolderButton) : Take(sidebar.Explorer),
            focused => Owns(sidebar.Explorer, focused) || Owns(sidebar.OpenFolderButton, focused));
        // The find bar sits inside the active tab, so the editor regions have to let it through (#229).
        _focus.Register(FocusRegion.FindBar, () => Take(_find.Bar, _find.FocusInput), OnFindBar);
        _focus.Register(FocusRegion.Diff, () => Take(editor.Group.ActiveDiffTab),
            focused => editor.GroupOf(focused as View)?.ActiveDiffTab is { } diff && Owns(diff, focused) && !OnFindBar(focused));
        _focus.Register(FocusRegion.Walkthrough, () => Take(editor.Group.ActiveWalkthroughTab),
            focused => editor.GroupOf(focused as View)?.ActiveWalkthroughTab is { } walkthrough && Owns(walkthrough, focused) && !OnFindBar(focused));
        _focus.Register(FocusRegion.Editor, () => Take(editor.Group.Value, editor.Group.FocusActive),
            focused => editor.GroupOf(focused as View) is { ActiveDiffTab: null, ActiveWalkthroughTab: null } group
                && !OnTabStrip(group, focused) && !OnFindBar(focused));
        // Reached by ft and by TG's own navigation (#237); owning the editor pane is what keeps cycling tabs in it.
        _focus.Register(FocusRegion.Tabs, () => true, focused => Owns(editor, focused) && !OnFindBar(focused));

        void ShowBorders()
        {
            var inSidebar = InSidebar(_focus.Region);
            var inPanel = _focus.Region == FocusRegion.History;
            var inAssistant = _focus.Region == FocusRegion.Assistant;
            sidebarBorder.Show(inSidebar);
            panelBorder.Show(inPanel);
            assistantBorder.Show(inAssistant);
            for (var i = 0; i < groupBorders.Count; i++)
                groupBorders[i].Show(!inSidebar && !inPanel && !inAssistant && ReferenceEquals(editor.Groups.All[i], editor.Group));
        }

        _focus.RegionChanged += (_, region) =>
        {
            _workbench.Focus = region switch
            {
                _ when InSidebar(region) => WorkspaceFocus.Sidebar,
                FocusRegion.Assistant => WorkspaceFocus.Assistant,
                FocusRegion.History => WorkspaceFocus.History,
                _ => WorkspaceFocus.Editor,
            };
            _workbench.StatusBar.SetFocusRegion(FocusService.Label(region));
            ShowAvailableMenus();
            ShowBorders();
        };
        editor.Groups.ActiveTabChanged += (_, _) => ShowBorders();
        _workbench.StatusBar.SetFocusRegion(FocusService.Label(_focus.Region));
        ShowBorders();
    }

    private View? _lastFocused;
    private bool _restoringFocus = true;

    // The part a reopened folder had the keys in (#645), until they land there or a key is pressed.
    private FocusRegion? _restoreTo;

    private void RestoreFocus(WorkspaceFocus focus)
    {
        _restoringFocus = true;
        _restoreTo = focus switch
        {
            WorkspaceFocus.Sidebar when _workbench.IsSidebarVisible => SidebarRegion(_workbench.Sidebar.ActiveTab),
            WorkspaceFocus.Assistant when _workbench.IsAssistantShowing => FocusRegion.Assistant,
            WorkspaceFocus.History when _workbench.IsHistoryOn => FocusRegion.History,
            _ when _workbench.Editor.Group.Value is null => null,
            _ => _workbench.Editor.Group.ActiveDiffTab is null ? FocusRegion.Editor : FocusRegion.Diff,
        };
        if (_restoreTo is { } region) _focus.Focus(region);
    }

    // A click or Terminal.Gui's own navigation can take the keys into the other group; the commands follow them there.
    private void Reconcile()
    {
        var focused = FocusedView();
        if (!ReferenceEquals(focused, _lastFocused))
        {
            var restoring = _restoringFocus;
            _restoringFocus = false;
            _lastFocused = focused;
            var groups = _workbench.Editor.Groups;
            if (restoring && _restoreTo is { } region and not FocusRegion.History)
            {
                _restoreTo = null;
                _focus.Focus(region);
            }
            else if (_workbench.Editor.GroupOf(focused) is { } group && !ReferenceEquals(group, groups.Focused))
            {
                // Terminal.Gui puts the keys in the first group as restored tabs arrive; the group saved as focused wins.
                if (restoring) Take(groups.Focused.Value, groups.Focused.FocusActive);
                else groups.Focused = group;
            }
        }
        _focus.Reconcile();
    }

    private bool OnFindBar(object? focused) => Owns(_find.Bar, focused);

    private static bool Owns(View region, object? focused) =>
        focused is View view && View.IsInHierarchy(region, view, includeAdornments: true);

    /// <summary>
    /// Hands the keyboard to <paramref name="view"/>. Terminal.Gui 2.1.0 leaves <c>HasFocus</c> set on a view
    /// the keyboard has left, and its <c>SetFocus</c> is a no-op on a view that believes it still has focus —
    /// which is what made a diff unreachable for the rest of the session (#197).
    /// </summary>
    private bool Take(View? view, Func<bool>? move = null)
    {
        if (view is null) return false;
        if (view.HasFocus && !Owns(view, FocusedView())) view.HasFocus = false;
        return move is null ? view.SetFocus() : move();
    }

    // GetFocused can report an ancestor of the view holding the keyboard, so walk down to it (AGENTS.md).
    private View? FocusedView() => _app.Navigation?.GetFocused() is { } focused ? focused.MostFocused ?? focused : null;

    // TG draws each tab's header in that tab's border, so a header holding the keyboard is in the tab's hierarchy but not its content.
    private static bool OnTabStrip(EditorGroup group, object? focused) =>
        group.Value is { } tab && focused is View view && !ReferenceEquals(view, tab)
            && !View.IsInHierarchy(tab, view, includeAdornments: false);

    private void ApplyTokenTheme()
    {
        if (_workbench.Editor.Group.Syntax is not { } syntax) return;
        syntax.UseTheme(BundledThemes.TokenThemeFor(_settings.Theme));
        foreach (var diff in _workbench.Editor.Groups.DiffTabs) diff.SetNeedsDraw();
        _workbench.Sidebar.Review.SetNeedsDraw();
        // OSC 12 sets the terminal's cursor colour, which no TG scheme covers; terminals without it ignore the sequence.
        if (syntax.EditorColors.TryGetValue("editorCursor.foreground", out var hex) && Color.TryParse(hex, out Color? cursor))
        {
            _cursorColour = $"#{cursor.Value.R:X2}{cursor.Value.G:X2}{cursor.Value.B:X2}";
            WriteToTerminal($"\x1b]12;{_cursorColour}\x07");
            RefreshCursorColour(hex);
        }
    }

    private void RefreshCursorColour(string hex)
    {
        foreach (var integration in _terminalIntegrations.OfType<ITerminalCursorColour>())
        {
            integration.CursorColour = hex;
            try
            {
                integration.Refresh();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Couldn't rewrite a terminal profile with the cursor colour.");
            }
        }
    }

    private static void WriteToTerminal(string sequence)
    {
        Console.Out.Write(sequence);
        Console.Out.Flush();
    }

    public IApplication App => _app;

    internal CommandMenu Menu => _menu;
    public Workbench Workbench => _workbench;

    internal TerminalTitle Title { get; }

    internal Action<string> WriteTitle { get; set; } = WriteToTerminal;

    public void Run()
    {
        Title.Save();
        Title.Show();
        try
        {
            _app.Run(_workbench, errorHandler: null!);
        }
        finally
        {
            Title.Restore();
        }
    }

    /// <summary>
    /// Opens what the command line asked for (#263) on the first loop iteration rather than now: before
    /// the first layout a session-restored tab keeps the keyboard and there's no viewport to scroll a
    /// position into (#265).
    /// </summary>
    public void OpenWhenRunning(StartupTarget target)
    {
        _app.Iteration += Open;

        void Open(object? sender, EventArgs<IApplication?> e)
        {
            _app.Iteration -= Open;
            _workbench.OpenStartupTarget(target);
            if (_settings.SettingsFileInvalid) _workbench.StatusBar.ShowNews(SettingsErrorMessage, Severity.Error);
            if (target.PullRequest is { } pullRequest) AskBeforeSwitchingFolder(() => OpenPullRequest(pullRequest, target.Walkthrough));
            else if (target.Walkthrough) GoToWalkthrough();
        }
    }

    public async Task<object?> RunAsync(CancellationToken ct = default)
    {
        Title.Save();
        Title.Show();
        try
        {
            return await _app.RunAsync(_workbench, ct, errorHandler: null!);
        }
        finally
        {
            Title.Restore();
        }
    }

    private void OnAppKeyDown(object? sender, Key key)
    {
        // Diagnostics shows the raw key as delivered by the driver, so feed it the unnormalized key.
        _activeDiagnostics?.UpdateLastKey(key);
        _restoreTo = null;

        var shown = _workbench.StatusBar.Bar.Current;
        var chording = _keybindings.CurrentChord is not null;
        // Look the binding up under the normalized chord, but consume the original event object so
        // the Win32 LF (0x0A) never falls through to the editor when a binding claimed it.
        var result = _scopes.Handle(NormalizeLegacyCtrlSlash(NormalizeWindowsCtrlEnter(key)));
        // After handling, so a key whose command says something doesn't take its own message.
        if (!chording && _keybindings.CurrentChord is null && _workbench.StatusBar.Bar.Current == shown)
            _workbench.StatusBar.Bar.KeyPressed();
        if (result != KeyHandlingResult.Pass)
        {
            key.Handled = true;
            return;
        }

        if (TypesText(key) && _focus.Region == FocusRegion.Editor) QueueAfterTyping();

        if (TryOpenMenuByLetter(key))
        {
            key.Handled = true;
            return;
        }

        // When the tab strip is the logical focus, the active TextView still
        // has TG focus underneath. Intercept tab-navigation keys before they
        // reach the editor. (Only relevant in the workbench scope; modals
        // don't reach this path because they consume keys above.)
        if (_activeSettings is null
            && _focus.Region == FocusRegion.Tabs
            && TryHandleTabStripKey(key))
            key.Handled = true;
    }

    // TG gives the focused view the key first, and a text box types the character a terminal attaches to Alt+F (#553).
    private bool TryOpenMenuByLetter(Key key) =>
        _settings.AltOpensMenuWhileTyping
        && key is { IsAlt: true, IsCtrl: false, IsShift: false }
        && !_workbench.HasDialog
        && _menu.OpenByLetter(key.NoAlt);

    private Key NormalizeWindowsCtrlEnter(Key key) =>
        _environment.IsWindows && key.KeyCode == WindowsCtrlLineFeed ? new Key(CtrlEnter) : key;

    // Under the kitty protocol Ctrl+7 is really Ctrl+7, and a user who bound it gets it.
    private Key NormalizeLegacyCtrlSlash(Key key) =>
        key.KeyCode == LegacyCtrlSlash
        && !_userBoundLegacyCtrlSlash
        && _app.Driver?.KittyKeyboardCapabilities is not { Flags: not KittyKeyboardFlags.None }
            ? new Key(CtrlSlash)
            : key;

    private bool TryHandleTabStripKey(Key key)
    {
        if (key == Key.CursorLeft) { _commands.TryExecute(CommandIds.PreviousEditor); return true; }
        if (key == Key.CursorRight) { _commands.TryExecute(CommandIds.NextEditor); return true; }
        if (key == Key.CursorUp) return true; // explicit no-op so the textview doesn't move the cursor
        if (key == Key.CursorDown || key == Key.Enter)
        {
            _commands.TryExecute(CommandIds.FocusEditorBody);
            return true;
        }
        return false;
    }

    private void OnChordChanged(object? sender, string? chord) =>
        _workbench.StatusBar.SetChord(chord);

    private CommandScope FocusedScope()
    {
        // A mouse click lands between iterations, so re-read the region rather than reuse the last one.
        Reconcile();
        return FocusService.ScopeOf(_focus.Region);
    }

    private EditorGroup Group => _workbench.Editor.Group;

    private void RegisterDefaultCommands()
    {
        var explorer = _workbench.Sidebar.Explorer;
        var review = _workbench.Sidebar.Review;
        bool EditorOpen() => Group.ActiveTab is not null || Group.ActiveDiffTab is not null;
        bool NotPastChange() => Group.ActiveDiffTab is not { RightLabel: not null };
        bool Revertible() => NotPastChange() && Group.ActiveWalkthroughTab is null;
        bool FileOpen() => Group.ActiveTab is not null;
        bool InConflict() => Group.ActiveTab?.ConflictAtCursor is not null;
        bool HasConflicts() => Group.ActiveTab is { Conflicts.Count: > 0 };
        bool Reviewing() => review.Review is { PullRequest: not null };

        _commands.Register(CommandIds.Quit, "Quit", Quit);
        _commands.Register(CommandIds.SuspendToShell, "Suspend to shell", SuspendToShell);
        _commands.Register(CommandIds.SaveActiveEditor, "Save active editor", SaveActiveEditor, CommandScope.Global, EditorOpen);
        _commands.Register(CommandIds.SaveAll, "Save all", SaveAll);
        _commands.Register(CommandIds.CloseActiveEditor, "Close active editor", CloseActiveEditor, CommandScope.Global,
            () => Group.Value is not null);
        _commands.Register(CommandIds.CloseOtherTabs, "Close other tabs", CloseOtherTabs, CommandScope.Global,
            () => Group.Value is not null);
        _commands.Register(CommandIds.CloseAllTabs, "Close all tabs", CloseAllTabs, CommandScope.Global,
            () => Group.Value is not null);
        _commands.Register(CommandIds.ReopenClosedEditor, "Undo close tab", _workbench.ReopenClosedTab, CommandScope.Global,
            () => _workbench.Editor.Groups.CanReopen);
        _commands.Register(CommandIds.NextEditor, "Next tab", () => CycleTabs(1));
        _commands.Register(CommandIds.PreviousEditor, "Previous tab", () => CycleTabs(-1));
        _commands.Register(CommandIds.MoveToOtherGroup, "Move to other group", MoveToOtherGroup, CommandScope.Global,
            () => Group.Value is not null);
        _commands.Register(CommandIds.FocusOtherGroup, "Focus other group", FocusOtherGroup, CommandScope.Global,
            () => _workbench.Editor.Groups.IsSplit);
        _commands.Register(CommandIds.JoinGroups, "Join groups", JoinGroups, CommandScope.Global,
            () => _workbench.Editor.Groups.IsSplit);

        _commands.Register(CommandIds.ToggleSidebar, "Show or hide sidebar", ToggleSidebar, CommandScope.Global, null,
            () => _workbench.IsSidebarVisible ? "Hide sidebar" : "Show sidebar");
        _commands.Register(CommandIds.WidenPane, "Widen pane", _panes.Widen, CommandScope.Global, () => _panes.CanResize);
        _commands.Register(CommandIds.NarrowPane, "Narrow pane", _panes.Narrow, CommandScope.Global, () => _panes.CanResize);
        _commands.Register(CommandIds.ResetPaneWidth, "Reset pane width", _panes.Reset, CommandScope.Global, () => _panes.CanResize);
        _commands.Register(CommandIds.FocusSidebar, "Focus sidebar", FocusSidebar);
        _commands.Register(CommandIds.ShowExplorer, "Show explorer", () => ShowSidebarTab(SidebarTab.Explorer));
        _commands.Register(CommandIds.FindGlobally, "Find globally", () => OpenFindPane(replace: false));
        _commands.Register(CommandIds.ReplaceGlobally, "Replace globally", () => OpenFindPane(replace: true));
        // No default key (#180).
        _commands.Register(CommandIds.FocusReview, "Focus review", FocusReview);
        _commands.Register(CommandIds.FocusUsages, "Focus usages", () => ShowSidebarTab(SidebarTab.Usages));
        // Left ungated: with no tab these are Ctrl+F falling back to the Find pane and Esc's "Nothing to focus".
        _commands.Register(CommandIds.FindInFile, "Find in file", () => OpenFind(replace: false));
        // Replace belongs to the editor, so Ctrl+H in AI assistance never opens it (#664).
        _commands.Register(CommandIds.ReplaceInFile, "Replace in file", () => OpenFind(replace: true), CommandScope.Global,
            () => _focus.Region != FocusRegion.Assistant);
        _commands.Register(CommandIds.FocusEditorBody, "Focus editor", FocusEditorBody);
        _commands.Register(CommandIds.FocusEditorTabStrip, "Focus editor tab strip", FocusEditorTabStrip);
        _commands.Register(CommandIds.ToggleGutter, "Show or hide gutter", ToggleGutter, CommandScope.Global, EditorOpen,
            () => _workbench.Editor.Groups.GutterVisible ? "Hide gutter" : "Show gutter");
        _commands.Register(CommandIds.ToggleColumnSelect, "Column select on or off", ToggleColumnSelect, CommandScope.Editor, null,
            () => _workbench.Editor.Groups.ColumnSelect ? "Turn off column select" : "Turn on column select");
        _commands.Register(CommandIds.ToggleWordWrap, "Word wrap on or off", ToggleWordWrap, CommandScope.Editor, FileOpen,
            () => _workbench.Editor.Group.ActiveTab?.WordWrap == true ? "Turn off word wrap" : "Turn on word wrap");
        _commands.Register(CommandIds.OpenSettings, "Open settings", OpenSettings);
        _commands.Register(CommandIds.Open, "Open file or folder", () => AskBeforeSwitchingFolder(OpenFileOrFolder));
        // No default key (#357).
        _commands.Register(CommandIds.OpenRecentFolder, "Open recent folder", () => AskBeforeSwitchingFolder(OpenRecentFolder));
        // No default key (#358).
        _commands.Register(CommandIds.OpenFilePath, "Open file path", () => AskBeforeSwitchingFolder(OpenFilePath));
        // No default key (#184, #185, #187, #188).
        _commands.Register(CommandIds.OpenPullRequest, "Open pull request", () => AskBeforeSwitchingFolder(() => OpenPullRequest()),
            CommandScope.Global, () => GitRepository.Contains(explorer.Root));
        // Ungated, so outside a repo it can say so (#359).
        _commands.Register(CommandIds.OpenWorktree, "Open worktree", () => AskBeforeSwitchingFolder(OpenWorktree));
        _commands.Register(CommandIds.PullRequestOverview, "PR overview", ShowPullRequestOverview, CommandScope.Global, Reviewing);
        _commands.Register(CommandIds.SubmitReview, "Submit review", SubmitReview, CommandScope.Global, Reviewing);
        _commands.Register(CommandIds.CreateComment, "Create comment", CreateComment, CommandScope.Diff, Reviewing);
        // Global so that it reaches both the Review tab and a review diff (#398); disabled everywhere else, so Space still types.
        _commands.Register(CommandIds.ToggleViewed, "Mark viewed or not", ToggleViewed, CommandScope.Global, CanToggleViewed,
            () => StopToMark() is { } stop ? StopIsReviewed(stop) ? "Mark stop not reviewed" : "Mark stop reviewed"
                : ViewedTargetIsViewed() ? "Mark not viewed" : "Mark viewed");
        RegisterWalkthroughCommands();
        _commands.Register(CommandIds.New, "New file", OpenNewFile);
        _commands.Register(CommandIds.NewFolder, "New folder", OpenNewFolder);
        _commands.Register(CommandIds.DeleteFile, "Delete file or folder", ConfirmTrash, CommandScope.Explorer);
        _commands.Register(CommandIds.DeletePermanently, "Delete permanently", ConfirmDeletePermanently, CommandScope.Explorer);
        _commands.Register(CommandIds.RenameFile, "Move or rename file or folder", OpenRename, CommandScope.Explorer);
        _commands.Register(CommandIds.CutFile, "Cut file or folder", CutEntry, CommandScope.Explorer);
        _commands.Register(CommandIds.PasteFile, "Paste file or folder", PasteEntry, CommandScope.Explorer);
        _commands.Register(CommandIds.CancelCut, "Cancel cut", explorer.ClearCut, CommandScope.Explorer, () => explorer.PendingCut is not null);
        // No default key (#332).
        _commands.Register(CommandIds.RefreshExplorer, "Refresh explorer", RefreshExplorer, CommandScope.Global, () => explorer.Root is not null);
        explorer.CutCleared += (_, _) => _workbench.StatusBar.Withdraw(_cutMessage);
        var search = _workbench.Sidebar.Search;
        // Find covers the whole pane, results list included; these keys belong to the query/replace inputs only.
        _commands.Register(CommandIds.SearchFocusResults, "Focus find results", () => search.FocusResults(),
            CommandScope.Find, () => search.InputsHaveFocus);
        _commands.Register(CommandIds.SearchSwitchField, "Switch find field", search.SwitchField,
            CommandScope.Find, () => search.InputsHaveFocus);
        _commands.Register(CommandIds.SearchReplaceAll, "Replace all globally",
            () => { if (search.ReplaceVisible) search.RequestReplaceAll(); }, CommandScope.Find, () => search.InputsHaveFocus);
        _commands.Register(CommandIds.SearchStop, "Stop finding", search.StopSearch,
            CommandScope.Find, () => search.InputsHaveFocus && search.IsSearching);
        var usages = _workbench.Sidebar.Usages;
        _commands.Register(CommandIds.UsagesStop, "Stop finding usages", usages.StopLooking, CommandScope.Usages, () => usages.IsLooking);
        // Global, gated on a find box having the keys: the find bar's keys are in the Editor scope, the pane's in Find.
        bool InFindBox() => _focus.Region is FocusRegion.FindBar or FocusRegion.Find;
        bool InFindPane() => _focus.Region is FocusRegion.Find;
        MatchOptions FindBoxOptions() => InFindPane() ? search.Options : _find.Bar.Options;
        _commands.Register(CommandIds.ToggleMatchCase, "Match case on or off",
            () => { if (InFindPane()) search.ToggleMatchCase(); else _find.Bar.ToggleMatchCase(); }, CommandScope.Global, InFindBox,
            () => FindBoxOptions().MatchCase ? "Stop matching case" : "Match case");
        _commands.Register(CommandIds.ToggleWholeWord, "Match whole word on or off",
            () => { if (InFindPane()) search.ToggleWholeWord(); else _find.Bar.ToggleWholeWord(); }, CommandScope.Global, InFindBox,
            () => FindBoxOptions().WholeWord ? "Stop matching whole word" : "Match whole word");
        _commands.Register(CommandIds.ToggleIgnoredFiles, "Ignored files on or off", search.ToggleIgnoredFiles, CommandScope.Global,
            () => InFindPane() && search.IgnoredFilesAvailable,
            () => search.IncludeIgnored ? "Skip ignored files" : "Include ignored files");
        _commands.Register(CommandIds.ShowActions, "Show all commands", OpenActions);
        _commands.Register(CommandIds.ShowMnemonics, "Show mnemonics", OpenMnemonics);
        _commands.Register(CommandIds.ShowMenu, "Show menu", () => _menu.Open());
        _commands.Register(CommandIds.ShowHelp, "Show keys", OpenHelp);
        _commands.Register(CommandIds.GoToLine, "Go to line:column", OpenGoToLine, CommandScope.Editor, FileOpen);
        // No default key (#137): VS Code's Ctrl+Shift+O collapses onto Ctrl+O in Terminal.app.
        _commands.Register(CommandIds.GoToSymbol, "Go to symbol in file", OpenSymbolPicker, CommandScope.Editor);
        _commands.Register(CommandIds.GoToType, "Go to type", OpenTypePicker);
        _commands.Register(CommandIds.GoToMatchingBracket, "Go to matching bracket", GoToMatchingBracket, CommandScope.Editor, FileOpen);
        // Enabled without a ready server, so the key can say what's missing; the menu dims it (IsAvailableFrom).
        _commands.Register(CommandIds.GoToDefinition, "Go to definition", GoToDefinition, CommandScope.Editor, FileOpen);
        _commands.Register(CommandIds.GoToImplementation, "Go to implementation", GoToImplementation, CommandScope.Editor, FileOpen);
        _commands.Register(CommandIds.QuickInfo, "Quick info", ShowQuickInfo, CommandScope.Editor, FileOpen);
        _commands.Register(CommandIds.ShowCompletions, "Show completions", ShowCompletions, CommandScope.Editor, FileOpen);
        _commands.Register(CommandIds.FindUsages, "Find usages", FindUsages, CommandScope.Editor, FileOpen);
        _commands.Register(CommandIds.RenameSymbol, "Rename symbol", RenameSymbol, CommandScope.Editor, FileOpen);
        // Global and ungated, so with no agent installed it can say so (#566).
        _commands.Register(CommandIds.AiAssistance, "AI assistance", AskAssistant, CommandScope.Global, null,
            () => _workbench.IsAssistantShowing ? "Hide AI assistance" : "Show AI assistance");
        _commands.Register(CommandIds.FocusAssistant, "Focus AI assistance", FocusAssistant);
        var assistant = _workbench.Assistant;
        _commands.Register(CommandIds.AssistantSend, "Send question", SendQuestion, CommandScope.Assistant, () => assistant.InputHasFocus);
        _commands.Register(CommandIds.AssistantStop, "Stop answering", () => _assistant?.Stop(), CommandScope.Assistant,
            () => _assistant?.IsAnswering == true);
        _commands.Register(CommandIds.AssistantClear, "Clear conversation", ClearConversation, CommandScope.Assistant);
        _commands.Register(CommandIds.ToggleToolCalls, "Show tool calls in full", ToggleToolCalls, CommandScope.Assistant, null,
            () => assistant.Conversation.ToolCallsInFull ? "Fold tool calls" : "Show tool calls in full");
        // No default key (#21): rarely needed, and users can bind one in Settings.
        _commands.Register(CommandIds.ChangeGrammar, "Change grammar", OpenGrammarPicker, CommandScope.Editor, FileOpen);
        // No default key (#466).
        _commands.Register(CommandIds.FollowLink, "Follow link", FollowLink, CommandScope.Editor, () => LinkUnderCursor() is not null);
        _commands.Register(CommandIds.NavigateBack, "Previous cursor position", NavigateBack, CommandScope.Editor, FileOpen);
        _commands.Register(CommandIds.NavigateForward, "Next cursor position", NavigateForward, CommandScope.Editor, FileOpen);
        _commands.Register(CommandIds.ShowDiagnostics, "Show diagnostics", OpenDiagnostics);
        _commands.Register(CommandIds.ShowLog, "Show log", ShowLog);
        _commands.Register(CommandIds.ShowMessages, "Show messages", ShowMessages);
        _commands.Register(CommandIds.ShowAbout, "About TuiCode", OpenAbout);
        _commands.Register(CommandIds.WatchTutorials, "Watch tutorials", WatchTutorials);
        _commands.Register(CommandIds.ShowDocumentInfo, "Show document info", OpenDocumentInfo, CommandScope.Editor, FileOpen);
        // No default key (#61): users can bind one in Settings.
        _commands.Register(CommandIds.CompareToSaved, "Compare to saved", CompareToSaved, CommandScope.Editor, FileOpen);
        _commands.Register(CommandIds.NextChange, "Next change", () => MoveToChange(1), CommandScope.Diff);
        _commands.Register(CommandIds.PreviousChange, "Previous change", () => MoveToChange(-1), CommandScope.Diff);
        _commands.Register(CommandIds.GoToChangeLine, "Go to line in file", GoToChangeLine, CommandScope.Diff, NotPastChange);
        _commands.Register(CommandIds.RevertChange, "Revert change", RevertChange, CommandScope.Diff, Revertible);
        _commands.Register(CommandIds.RevertAllChanges, "Revert all changes in file", RevertAllChanges, CommandScope.Diff, Revertible);
        _commands.Register(CommandIds.ScrollDiffLeft, "Scroll diff left", () => ScrollDiff(-1), CommandScope.Diff);
        _commands.Register(CommandIds.ScrollDiffRight, "Scroll diff right", () => ScrollDiff(1), CommandScope.Diff);
        _commands.Register(CommandIds.ScrollDiffPageLeft, "Scroll diff a page left", () => ScrollDiff(-1, page: true), CommandScope.Diff);
        _commands.Register(CommandIds.ScrollDiffPageRight, "Scroll diff a page right", () => ScrollDiff(1, page: true), CommandScope.Diff);
        _commands.Register(CommandIds.SelectLineUp, "Select line up", () => ExtendLineSelection(-1), CommandScope.Diff);
        _commands.Register(CommandIds.SelectLineDown, "Select line down", () => ExtendLineSelection(1), CommandScope.Diff);
        _commands.Register(CommandIds.CopyLines, "Copy lines", CopyLines, CommandScope.Diff);
        _commands.Register(CommandIds.ClearLineSelection, "Clear line selection", ClearLineSelection, CommandScope.Diff, HasLineSelection);
        _commands.Register(CommandIds.CompareToRevision, "Compare to revision", CompareToRevision,
            CommandScope.Editor, () => GitRepository.Contains(Group.ActiveTab?.File.Directory));
        _commands.Register(CommandIds.CompareToOtherFile, "Compare to other file", CompareToOtherFile, CommandScope.Editor, FileOpen);
        _commands.Register(CommandIds.GitBlame, "Git blame", GitBlame, CommandScope.Editor, FileOpen);
        // Global, not Editor, so they also run on a diff tab (#623). No default key.
        _commands.Register(CommandIds.CopyPermalink, "Copy permalink", () => LinkLine(open: false), CommandScope.Global, CanLinkLine);
        _commands.Register(CommandIds.OpenOnGitHub, "Open on GitHub", () => LinkLine(open: true), CommandScope.Global, CanLinkLine);
        _commands.Register(CommandIds.ToggleFileHistory, "Show or hide file history", () => _fileHistory.Toggle(), CommandScope.Global,
            () => FileOpen() || _workbench.IsHistoryOn,
            () => _workbench.IsHistoryOn ? "Hide file history" : "Show file history");
        _commands.Register(CommandIds.RevealInExplorer, "Reveal in explorer", RevealInExplorer, CommandScope.Global, EditorOpen);
        // No default key (#272).
        _commands.Register(CommandIds.ReloadFromDisk, "Reload from disk", ReloadFromDisk, CommandScope.Editor, FileOpen);
        _commands.Register(CommandIds.MoveLinesUp, "Move line up", () => EditActiveTab(tab => tab.MoveLines(LineDirection.Up)), CommandScope.Editor);
        _commands.Register(CommandIds.MoveLinesDown, "Move line down", () => EditActiveTab(tab => tab.MoveLines(LineDirection.Down)), CommandScope.Editor);
        _commands.Register(CommandIds.DuplicateLinesUp, "Duplicate line up", () => EditActiveTab(tab => tab.DuplicateLines(LineDirection.Up)), CommandScope.Editor);
        _commands.Register(CommandIds.DuplicateLinesDown, "Duplicate line down", () => EditActiveTab(tab => tab.DuplicateLines(LineDirection.Down)), CommandScope.Editor);
        _commands.Register(CommandIds.IndentLines, "Indent lines", () => EditActiveTab(tab => tab.IndentLines()), CommandScope.Editor, FileOpen);
        _commands.Register(CommandIds.OutdentLines, "Outdent lines", () => EditActiveTab(tab => tab.OutdentLines()), CommandScope.Editor, FileOpen);
        _commands.Register(CommandIds.ToggleLineComment, "Toggle line comment", () => EditActiveTab(ToggleLineComment), CommandScope.Editor, FileOpen);
        _commands.Register(CommandIds.ToggleFold, "Toggle block fold", () => EditActiveTab(ToggleFold), CommandScope.Editor, FileOpen,
            () => Group.ActiveTab?.CursorOnFold == true ? "Unfold block" : "Fold block");
        // No default keys (#477).
        _commands.Register(CommandIds.FoldAll, "Fold all", () => EditActiveTab(FoldAll), CommandScope.Editor, FileOpen);
        _commands.Register(CommandIds.UnfoldAll, "Unfold all", () => EditActiveTab(UnfoldAll), CommandScope.Editor, FileOpen);
        // No default keys (#693).
        _commands.Register(CommandIds.KeepCurrentChange, "Keep current change", () => EditActiveTab(tab => tab.KeepConflict(ConflictKeep.Current)), CommandScope.Editor, InConflict);
        _commands.Register(CommandIds.KeepIncomingChange, "Keep incoming change", () => EditActiveTab(tab => tab.KeepConflict(ConflictKeep.Incoming)), CommandScope.Editor, InConflict);
        _commands.Register(CommandIds.KeepBothChanges, "Keep both changes", () => EditActiveTab(tab => tab.KeepConflict(ConflictKeep.Both)), CommandScope.Editor, InConflict);
        _commands.Register(CommandIds.NextMergeConflict, "Next merge conflict", () => EditActiveTab(tab => MoveToConflict(tab, 1)), CommandScope.Editor, HasConflicts);
        _commands.Register(CommandIds.PreviousMergeConflict, "Previous merge conflict", () => EditActiveTab(tab => MoveToConflict(tab, -1)), CommandScope.Editor, HasConflicts);
        _commands.Register(CommandIds.AddCursorAbove, "Add cursor above", () => AddCursor(LineDirection.Up), CommandScope.Editor);
        _commands.Register(CommandIds.AddCursorBelow, "Add cursor below", () => AddCursor(LineDirection.Down), CommandScope.Editor);
        _commands.Register(CommandIds.RemoveSecondaryCursors, "Remove secondary cursors", () => Group.ActiveTab?.RemoveSecondaryCursors(),
            CommandScope.Editor, () => Group.ActiveTab is { HasSecondaryCursors: true });
        _commands.Register(CommandIds.ClearSelection, "Clear selection", () => Group.ActiveTab?.ClearSelectionAndCursors(),
            CommandScope.Editor, () => Group.ActiveTab is { HasSecondaryCursors: true } or { HasSelection: true });
        // No default keys (#113).
        _commands.Register(CommandIds.SelectNextOccurrence, "Select next occurrence", () => EditActiveTab(tab => tab.SelectNextOccurrence()), CommandScope.Editor);
        _commands.Register(CommandIds.SelectPreviousOccurrence, "Select previous occurrence", () => EditActiveTab(tab => tab.SelectPreviousOccurrence()), CommandScope.Editor);
        _commands.Register(CommandIds.SelectAllOccurrences, "Select all occurrences", () => EditActiveTab(tab => tab.SelectAllOccurrences()), CommandScope.Editor);

        for (var i = 1; i <= MaxIndexedEditorBindings; i++)
        {
            var index = i;
            _commands.Register(CommandIds.FocusEditorByIndex(index), $"Focus editor tab {index}", () => FocusEditorAt(index - 1),
                CommandScope.Global, EditorOpen);
        }
    }

    /// <summary>
    /// Replace the entire workbench binding set: clear, re-apply defaults, then layer on the user's
    /// overrides, each in its command's scope. Called at startup and again when the settings UI commits a change.
    /// </summary>
    public void ApplyKeybindings(IEnumerable<KeybindingOverride> overrides)
    {
        _keybindings.Reset();
        BindDefaults(_keybindings);
        _userBoundLegacyCtrlSlash = false;

        foreach (var o in overrides)
        {
            // A hand-edited keybindings file can carry a malformed entry — an empty chord or command.
            // Bind/Unbind throw ArgumentException on those; skip the offending entry so one bad line
            // can't crash startup (#90), and log it rather than failing silently. Defaults stay strict
            // (they're hardcoded — a parse failure there is our bug, not the user's), so only
            // user-supplied overrides get this tolerance. Where these logs surface is a follow-up (#92).
            try
            {
                // Only while the key still runs that command, so a default that has since moved stays (#362).
                if (o.IsRemoval) _keybindings.Unbind(o.Keys, _commands.ScopeOf(o.EffectiveCommand), o.EffectiveCommand);
                else
                {
                    _keybindings.Bind(o.Keys, o.EffectiveCommand);
                    _userBoundLegacyCtrlSlash |= o.Keys[0].KeyCode == LegacyCtrlSlash;
                }
            }
            catch (ArgumentException ex)
            {
                _logger.LogWarning(ex, "Ignored invalid keybinding override {Chord} for command {Command}", KeyChord.Display(o.Keys), o.Command);
            }
        }

        _menu.Refresh();
        _workbench.StatusBar.SetHelpKey(KeyOf(CommandIds.ShowHelp));
        _workbench.Sidebar.Search.StopKey = KeyOf(CommandIds.SearchStop);
        _workbench.Sidebar.Usages.StopKey = KeyOf(CommandIds.UsagesStop);
    }

    private KeyColumn? PlaceHelp()
    {
        Reconcile();
        var help = _completion is not null ? HelpSheet.Place("Completions", CompletionKeys)
            : _activeQuickInfo is not null ? HelpSheet.Place("Quick info", QuickInfoKeys) : _focus.Region switch
        {
            FocusRegion.FindBar => _find.Help(FindOptionKeys()),
            FocusRegion.Diff => DiffHelp(),
            FocusRegion.Walkthrough => WalkthroughHelp(),
            FocusRegion.Explorer => ScopeHelp("Explorer", CommandScope.Explorer, ExplorerKeys),
            FocusRegion.Find => FindPaneHelp(),
            FocusRegion.Editor => _workbench.Editor.Group.Value is null ? null : ScopeHelp("Editor", CommandScope.Editor, GroupHelp()),
            FocusRegion.Review => ReviewHelp(),
            FocusRegion.Usages => HelpSheet.Place("Usages", UsagesKeys),
            FocusRegion.Assistant => ScopeHelp("AI assistance", CommandScope.Assistant, AssistantKeys),
            FocusRegion.History => HelpSheet.Place("History", HistoryKeys),
            FocusRegion.Tabs => TabsHelp(),
            _ => null,
        };
        KeyRow[] switching = _focus.Region switch
        {
            _ when InSidebar(_focus.Region) => SidebarTabKeys(),
            FocusRegion.History => [.. KeyRowOf(CommandIds.ToggleFileHistory, "Show or hide file history")],
            FocusRegion.Assistant =>
                [.. KeyRowOf(CommandIds.FocusAssistant, "Show AI assistance"), .. KeyRowOf(CommandIds.AiAssistance, "Hide AI assistance")],
            _ => [],
        };
        return help is null ? null : HelpSheet.Place(help.Heading, [.. help.Rows(), .. switching]);
    }

    private KeyRow[] SidebarTabKeys() =>
    [
        .. KeyRowOf(CommandIds.ShowExplorer, "Show explorer"),
        .. KeyRowOf(CommandIds.FindGlobally, "Show find"),
        .. KeyRowOf(CommandIds.FocusUsages, "Show usages"),
        .. KeyRowOf(CommandIds.FocusReview, "Show review"),
        .. KeyRowOf(CommandIds.FocusAssistant, "Show AI assistance"),
        .. KeyRowOf(CommandIds.NextEditor, "Next sidebar tab"),
        .. KeyRowOf(CommandIds.PreviousEditor, "Previous sidebar tab"),
    ];

    private KeyColumn ReviewHelp()
    {
        var review = _workbench.Sidebar.Review;
        var list = review.InWalkthrough ? "To the stops" : "To the files";
        KeyRow[] keys = review.OverviewHasFocus ? [new("Enter", "Open the Overview"), new("↓", list)]
            : review.WalkthroughButton.HasFocus ? [new("Enter", "Open the walkthrough"), new("↓", list)]
            : review.ExitWalkthroughButton.HasFocus ? [new("Enter", "Close the walkthrough"), new("↑", "To the stops")]
            : review.InWalkthrough ? StopsHelp()
            :
            [
                new("Enter", "Open the file's diff"),
                .. review.HasOverview ? new KeyRow[] { new("↑", "To Overview") } : [],
                .. KeyRowOf(CommandIds.ToggleViewed, "Mark viewed or not"),
            ];
        return ScopeHelp("Review", CommandScope.Review, keys);
    }

    private KeyColumn TabsHelp() => HelpSheet.Place("Tabs",
    [
        new("← →", "Switch tab"),
        new("Enter", "Go to the file"),
        .. KeyRowOf(CommandIds.NextEditor, "Next tab"),
        .. KeyRowOf(CommandIds.PreviousEditor, "Previous tab"),
        .. KeyRowOf(CommandIds.CloseActiveEditor, "Close tab"),
        .. KeyRowOf(CommandIds.CloseOtherTabs, "Close other tabs"),
        .. KeyRowOf(CommandIds.CloseAllTabs, "Close all tabs"),
        .. KeyRowOf(CommandIds.ReopenClosedEditor, "Undo close tab"),
        .. GroupHelp(),
    ]);

    private KeyRow[] GroupHelp() =>
    [
        .. KeyRowOf(CommandIds.MoveToOtherGroup, "Move to other group"),
        .. KeyRowOf(CommandIds.FocusOtherGroup, "Focus other group"),
    ];

    private IEnumerable<KeyRow> KeyRowOf(string commandId, string description) =>
        _commands.IsEnabled(commandId) && KeyOf(commandId) is { } key ? [new KeyRow(key, description)] : [];

    private static readonly KeyRow[] ExplorerKeys = [new("Enter", "Open"), new("→ ←", "Expand or collapse")];

    private KeyColumn FindPaneHelp()
    {
        if (!_workbench.Sidebar.Search.InputsHaveFocus) return ScopeHelp("Find", CommandScope.Find, FindResultKeys);
        return ScopeHelp("Find", CommandScope.Find, FindOptionKeys(), fixedFirst: false);
    }

    private KeyRow[] FindOptionKeys() =>
    [
        .. KeyRowOf(CommandIds.ToggleMatchCase, "Match case on or off"),
        .. KeyRowOf(CommandIds.ToggleWholeWord, "Match whole word on or off"),
        .. KeyRowOf(CommandIds.ToggleIgnoredFiles, "Ignored files on or off"),
    ];

    private static readonly KeyRow[] FindResultKeys = [new("Enter", "Open result")];

    private static readonly KeyRow[] HistoryKeys =
        [new("Enter", "Open the commit's change"), new("↑ ↓", "Choose a commit"), new("Type", "Filter the commits"), new("Esc", "Back to the editor")];

    private static readonly KeyRow[] AssistantKeys = [new("↑ ↓ PgUp PgDn", "Scroll the chat")];

    private static readonly KeyRow[] QuickInfoKeys =
    [
        new("Esc", "Close"), new("Enter", "Go to definition"), new("↑ ↓ PgUp PgDn", "Scroll"),
        new("Any other key", "Close, then act in the editor"),
    ];

    private static readonly KeyRow[] UsagesKeys = [new("Enter", "Go to the usage"), new("↑ ↓", "Step through usages"), new("→ ←", "Expand or collapse")];

    /// <summary>A region's keys for F1: its fixed keys, then each command in its scope that's bound and can run now.</summary>
    private KeyColumn ScopeHelp(string title, CommandScope scope, IEnumerable<KeyRow> fixedKeys, bool fixedFirst = true)
    {
        var commands = _commands.Registered
            .Where(command => command.Scope == scope && _commands.IsEnabled(command.Id))
            .Select(command => (command.Label, Keys: _keybindings.Bindings.Where(b => b.CommandId == command.Id).Select(b => b.Display).ToList()))
            .Where(command => command.Keys.Count > 0)
            .Select(command => new KeyRow(string.Join(", ", command.Keys), command.Label));
        return HelpSheet.Place(title, fixedFirst ? [.. fixedKeys, .. commands] : [.. commands, .. fixedKeys]);
    }

    /// <summary>The focused diff's keys for F1, from the live bindings, leaving out what's unbound or can't run there.</summary>
    private KeyColumn? DiffHelp()
    {
        if (_workbench.Editor.Group.ActiveDiffTab is not { } diff) return null;
        KeyRow[] rows =
        [
            .. KeyRowOf(CommandIds.NextChange, "Next change"),
            .. KeyRowOf(CommandIds.PreviousChange, "Previous change"),
            .. KeyRowOf(CommandIds.RevertChange, diff.IsDeleted ? "Restore file" : "Revert change"),
            .. KeyRowOf(CommandIds.GoToChangeLine, "Go to this line"),
            .. PairRow(CommandIds.ScrollDiffLeft, CommandIds.ScrollDiffRight, "Scroll sideways"),
            .. PairRow(CommandIds.ScrollDiffPageLeft, CommandIds.ScrollDiffPageRight, "Page sideways"),
            .. SelectionHelp(),
            .. GroupHelp(),
        ];
        return rows.Length == 0 ? null : HelpSheet.Place("Diff", rows);

        IEnumerable<KeyRow> PairRow(string backId, string forwardId, string description) =>
            KeyPair(backId, forwardId) is { } keys ? [new KeyRow(keys, description)] : [];
    }

    /// <summary>The keys that select lines in a diff or the walkthrough, and act on them.</summary>
    private IEnumerable<KeyRow> SelectionHelp() =>
    [
        .. KeyPair(CommandIds.SelectLineUp, CommandIds.SelectLineDown) is { } keys ? [new KeyRow(keys, "Select lines, as dragging does")] : Array.Empty<KeyRow>(),
        .. KeyRowOf(CommandIds.CopyLines, "Copy the selected lines, or this row"),
        .. KeyRowOf(CommandIds.ClearLineSelection, "Clear the selection"),
    ];

    /// <summary><c>Shift+← →</c>: both keys, sharing their modifiers when they have the same ones.</summary>
    private string? KeyPair(string backId, string forwardId)
    {
        var back = KeyOf(backId);
        var forward = KeyOf(forwardId);
        if (back is null || forward is null) return back ?? forward;
        var modifiers = Modifiers(back);
        return modifiers == Modifiers(forward) ? $"{back} {forward[modifiers.Length..]}" : $"{back} {forward}";

        static string Modifiers(string display) =>
            display.Length < 2 ? "" : display[..(display.LastIndexOf('+', display.Length - 2) + 1)];
    }

    private string? KeyOf(string commandId) =>
        _keybindings.Bindings.FirstOrDefault(b => b.CommandId == commandId)?.Display;

    /// <summary>
    /// Take the picker's edited binding set, compute the diff against defaults, persist as the
    /// new override list, and apply it to the live keybinding service.
    /// </summary>
    public void ApplyEditedBindings(IEnumerable<KeyBinding> editedBindings)
    {
        // Diff defaults against the edited set by scope and canonical (keycode) identity, not display string —
        // a chord whose ToString() can't round-trip (e.g. Ctrl+Alt+Shift++) must still diff cleanly (#89).
        var defaults = GetDefaultBindings().ToDictionary(b => (b.Scope, b.CanonicalId));
        var edited = editedBindings.ToDictionary(b => (b.Scope, b.CanonicalId));

        var overrides = new List<KeybindingOverride>();
        foreach (var id in defaults.Keys.Union(edited.Keys))
        {
            var hasDefault = defaults.TryGetValue(id, out var def);
            var hasEdited = edited.TryGetValue(id, out var ed);

            if (hasDefault && !hasEdited)
                overrides.Add(new KeybindingOverride(def!.Chord, "-" + def.CommandId));
            else if (hasEdited && (!hasDefault || !string.Equals(def!.CommandId, ed!.CommandId, StringComparison.Ordinal)))
                overrides.Add(new KeybindingOverride(ed!.Chord, ed.CommandId));
        }

        _settings.SetKeybindingOverrides(overrides);
        ApplyKeybindings(overrides);
    }

    /// <summary>
    /// The workbench's hard-coded default bindings, materialised against a throwaway service
    /// so the picker can compute diffs without touching the live trie.
    /// </summary>
    public IEnumerable<KeyBinding> GetDefaultBindings()
    {
        var keybindings = new KeybindingService(_commands);
        BindDefaults(keybindings);
        return keybindings.Bindings.ToArray();
    }

    private static void BindDefaults(IKeybindingService keybindings)
    {
        keybindings.Bind("Ctrl+Q", CommandIds.Quit);
        keybindings.Bind("Ctrl+S", CommandIds.SaveActiveEditor);
        keybindings.Bind("Ctrl+Shift+S", CommandIds.SaveAll);
        keybindings.Bind("Ctrl+W", CommandIds.CloseActiveEditor);
        keybindings.Bind("Ctrl+Shift+T", CommandIds.ReopenClosedEditor);
        // Not Ctrl+Tab, which Terminal.app and iTerm2 keep (#254), nor Alt+Tab, Windows' app switcher (#459).
        keybindings.Bind("Ctrl+PageDown", CommandIds.NextEditor);
        keybindings.Bind("Ctrl+PageUp", CommandIds.PreviousEditor);
        keybindings.Bind("Ctrl+\\", CommandIds.MoveToOtherGroup);
        keybindings.Bind("F6", CommandIds.FocusOtherGroup);

        // No default key for ToggleSidebar — Ctrl+0 is eaten by the terminal's own zoom-reset
        // in many emulators (#81), so it was unreliable. Reach it via the `ts` mnemonic instead.
        keybindings.Bind("Esc", CommandIds.FocusEditorBody);
        // No default key for FocusEditorTabStrip: Windows keeps Ctrl+Esc for the Start menu (#520). Reach it via `ft`.
        keybindings.Bind("Ctrl+,", CommandIds.OpenSettings);
        keybindings.Bind("Ctrl+O", CommandIds.Open);
        keybindings.Bind("Ctrl+N", CommandIds.New);
        keybindings.Bind("Ctrl+Shift+N", CommandIds.NewFolder);
        keybindings.Bind("Ctrl+E", CommandIds.ShowActions);
        // Leader key for the mnemonic launcher (issue #50). Rebindable like any shortcut;
        // the mnemonics it dispatches are fixed (CommandMnemonics).
        keybindings.Bind("Ctrl+Space", CommandIds.ShowMnemonics);
        keybindings.Bind("F1", CommandIds.ShowHelp);
        keybindings.Bind("F10", CommandIds.ShowMenu);
        // Ctrl+G is a chord family (#35): L = go-to-line, P/N = previous/next cursor location, B = blame (#330).
        keybindings.Bind("Ctrl+G L", CommandIds.GoToLine);
        keybindings.Bind("Ctrl+G M", CommandIds.GoToMatchingBracket);
        keybindings.Bind("Ctrl+G P", CommandIds.NavigateBack);
        keybindings.Bind("Ctrl+G N", CommandIds.NavigateForward);
        keybindings.Bind("Ctrl+G B", CommandIds.GitBlame);
        keybindings.Bind("Ctrl+G H", CommandIds.ToggleFileHistory);
        keybindings.Bind("Ctrl+G W", CommandIds.GoToWalkthrough);
        keybindings.Bind("Alt+PageDown", CommandIds.NextStop);
        keybindings.Bind("Ctrl+H", CommandIds.StopWritingWalkthrough);
        keybindings.Bind("Alt+PageUp", CommandIds.PreviousStop);
        keybindings.Bind("Alt+CursorDown", CommandIds.NextStop);
        keybindings.Bind("Alt+CursorUp", CommandIds.PreviousStop);
        keybindings.Bind("PageUp", CommandIds.ScrollWalkthroughUp);
        keybindings.Bind("PageDown", CommandIds.ScrollWalkthroughDown);
        keybindings.Bind("Ctrl+G F", CommandIds.RevealInExplorer);
        keybindings.Bind("Ctrl+G A", CommandIds.AiAssistance);
        keybindings.Bind("Ctrl+G D", CommandIds.GoToDefinition);
        keybindings.Bind("Ctrl+G T", CommandIds.GoToType);
        keybindings.Bind("Ctrl+G I", CommandIds.GoToImplementation);
        keybindings.Bind("Ctrl+G Q", CommandIds.QuickInfo);
        keybindings.Bind("Ctrl+G U", CommandIds.FindUsages);
        keybindings.Bind("Enter", CommandIds.AssistantSend);
        keybindings.Bind("Ctrl+H", CommandIds.AssistantStop);
        keybindings.Bind("Ctrl+L", CommandIds.AssistantClear);
        keybindings.Bind("Ctrl+T T", CommandIds.ToggleToolCalls);
        keybindings.Bind("F12", CommandIds.ShowDiagnostics);
        keybindings.Bind("Alt+CursorUp", CommandIds.MoveLinesUp);
        keybindings.Bind("Alt+CursorDown", CommandIds.MoveLinesDown);
        keybindings.Bind("Alt+Shift+CursorUp", CommandIds.DuplicateLinesUp);
        keybindings.Bind("Alt+Shift+CursorDown", CommandIds.DuplicateLinesDown);
        keybindings.Bind("Tab", CommandIds.IndentLines);
        keybindings.Bind("Shift+Tab", CommandIds.OutdentLines);
        keybindings.Bind("Ctrl+/", CommandIds.ToggleLineComment);
        keybindings.Bind("Ctrl+Alt+CursorUp", CommandIds.AddCursorAbove);
        keybindings.Bind("Ctrl+Alt+CursorDown", CommandIds.AddCursorBelow);
        keybindings.Bind("Ctrl+T C", CommandIds.ToggleColumnSelect);
        keybindings.Bind("Ctrl+T W", CommandIds.ToggleWordWrap);
        keybindings.Bind("Ctrl+T F", CommandIds.ToggleFold);
        keybindings.Bind("Ctrl+F", CommandIds.FindInFile);
        keybindings.Bind("Ctrl+H", CommandIds.ReplaceInFile);
        // Ctrl+Shift+letter needs a terminal that doesn't collapse it onto Ctrl+letter (see AGENTS.md).
        keybindings.Bind("Ctrl+Shift+F", CommandIds.FindGlobally);
        keybindings.Bind("Ctrl+Shift+H", CommandIds.ReplaceGlobally);
        keybindings.Bind("Ctrl+Shift+E", CommandIds.ShowExplorer);
        keybindings.Bind("Ctrl+Shift+R", CommandIds.FocusReview);
        keybindings.Bind("Ctrl+Shift+U", CommandIds.FocusUsages);
        keybindings.Bind("Ctrl+Shift+A", CommandIds.FocusAssistant);

        for (var i = 1; i <= MaxIndexedEditorBindings; i++)
            keybindings.Bind($"Ctrl+D{i}", CommandIds.FocusEditorByIndex(i));

        keybindings.Bind("Esc", CommandIds.ClearSelection);

        keybindings.Bind("Delete", CommandIds.DeleteFile);
        // Our iTerm2 profile sends forward-delete as ^D (Iterm2Integration).
        keybindings.Bind("Ctrl+D", CommandIds.DeleteFile);
        keybindings.Bind("Shift+Delete", CommandIds.DeletePermanently);
        keybindings.Bind("F2", CommandIds.RenameFile);
        keybindings.Bind("Ctrl+X", CommandIds.CutFile);
        keybindings.Bind("Ctrl+V", CommandIds.PasteFile);
        keybindings.Bind("Esc", CommandIds.CancelCut);

        keybindings.Bind("Space", CommandIds.ToggleViewed);

        keybindings.Bind("Alt+CursorDown", CommandIds.NextChange);
        keybindings.Bind("Alt+CursorUp", CommandIds.PreviousChange);
        keybindings.Bind("Enter", CommandIds.GoToChangeLine);
        keybindings.Bind("Ctrl+R", CommandIds.RevertChange);
        keybindings.Bind("CursorLeft", CommandIds.ScrollDiffLeft);
        keybindings.Bind("CursorRight", CommandIds.ScrollDiffRight);
        keybindings.Bind("Shift+CursorLeft", CommandIds.ScrollDiffPageLeft);
        keybindings.Bind("Shift+CursorRight", CommandIds.ScrollDiffPageRight);
        keybindings.Bind("Shift+CursorUp", CommandIds.SelectLineUp);
        keybindings.Bind("Shift+CursorDown", CommandIds.SelectLineDown);
        keybindings.Bind("Ctrl+C", CommandIds.CopyLines);
        keybindings.Bind("Esc", CommandIds.ClearLineSelection);

        keybindings.Bind("Enter", CommandIds.SearchFocusResults);
        keybindings.Bind("CursorDown", CommandIds.SearchFocusResults);
        keybindings.Bind("Alt+C", CommandIds.ToggleMatchCase);
        keybindings.Bind("Alt+W", CommandIds.ToggleWholeWord);
        keybindings.Bind("Tab", CommandIds.SearchSwitchField);
        keybindings.Bind("Shift+Tab", CommandIds.SearchSwitchField);
        keybindings.Bind("Ctrl+Enter", CommandIds.SearchReplaceAll);
        keybindings.Bind("Esc", CommandIds.SearchStop);
        keybindings.Bind("Esc", CommandIds.UsagesStop);
    }

    // Flip visibility unconditionally (works from every entry point — see #85), then settle focus
    // against the NEW state: a freshly shown sidebar takes focus so it can be used; a freshly
    // hidden one that held focus hands it back to the editor so focus never sits on an invisible
    // view. We read the focus state *before* the flip — TG doesn't clear HasFocus on hide.
    private void ToggleSidebar()
    {
        var sidebarWasFocused = InSidebar(_focus.Region);
        _workbench.ToggleSidebar();

        if (_workbench.IsSidebarVisible)
            FocusSidebar();
        else if (sidebarWasFocused)
            FocusEditorBody();
    }

    private void ToggleGutter()
    {
        var groups = _workbench.Editor.Groups;
        groups.GutterVisible = !groups.GutterVisible;
    }

    // Unlike the gutter this mode is invisible until a selection is swept, so flag it in the status bar.
    private void ToggleColumnSelect()
    {
        var groups = _workbench.Editor.Groups;
        groups.ColumnSelect = !groups.ColumnSelect;
        _workbench.StatusBar.SetMode(groups.ColumnSelect ? "Column select" : null);
        FocusEditorBody();
    }

    private void ToggleWordWrap()
    {
        if (_workbench.Editor.Group.ActiveTab is not { } tab) return;
        tab.WordWrap = !tab.WordWrap;
        _workbench.StatusBar.SetWrap(tab.WordWrap);
        FocusEditorBody();
    }

    private void AddCursor(LineDirection direction) => EditActiveTab(tab => tab.AddCursor(direction));

    private static bool InSidebar(FocusRegion region) =>
        region is FocusRegion.Explorer or FocusRegion.Find or FocusRegion.Usages or FocusRegion.Review;

    // Ctrl+PgUp/PgDn switch the tabs of whichever part has the keys: the sidebar's, or the editor's.
    // History and AI assistance each have one tab, so there they do nothing.
    private void CycleTabs(int step)
    {
        Reconcile();
        if (_focus.Region is FocusRegion.History or FocusRegion.Assistant) return;
        if (InSidebar(_focus.Region))
        {
            _workbench.Sidebar.Cycle(step);
            FocusSidebar();
        }
        else if (step > 0) _workbench.Editor.NextTab();
        else _workbench.Editor.PreviousTab();
    }

    // A sidebar item's shortcut (#33) shows its tab, revealing the sidebar if needed, and never hides it:
    // only ts does (#259). Like ToggleSidebar it decides on visibility, not focus, so it behaves the same
    // from the palette and leader (#85).
    private void ShowSidebarTab(SidebarTab tab)
    {
        _workbench.Sidebar.ShowTab(tab);
        FocusSidebar();
    }

    private void RevealInExplorer()
    {
        if ((Group.ActiveTab?.File ?? Group.ActiveDiffTab?.File) is not { } file) return;
        var explorer = _workbench.Sidebar.Explorer;
        if (explorer.Root is not { } root || !FilePaths.IsSameOrUnder(file.FullName, root.FullName))
        {
            _workbench.StatusBar.ShowMessage($"{file.Name} isn't in this folder");
            return;
        }
        if (!file.FileSystem.File.Exists(file.FullName))
        {
            _workbench.StatusBar.ShowMessage($"{file.Name} isn't on disk");
            return;
        }
        _workbench.Sidebar.ShowTab(SidebarTab.Explorer);
        _workbench.SetSidebarVisible(true);
        _workbench.Layout();
        explorer.Reveal(file.FullName);
        FocusSidebar();
    }

    private void FocusReview()
    {
        var showing = _workbench.IsSidebarVisible && _workbench.Sidebar.ActiveTab == SidebarTab.Review;
        _workbench.Sidebar.ShowTab(SidebarTab.Review);
        FocusSidebar();
        if (showing) _workbench.Sidebar.Review.Refresh();
    }

    // Ctrl+Shift+F is also how you leave a replace behind: like the bar's Ctrl+F it shows the pane with only
    // the find row.
    private void OpenFindPane(bool replace)
    {
        _workbench.Sidebar.Search.ShowReplace(replace);
        _workbench.Sidebar.ShowTab(SidebarTab.Find);
        FocusSidebar();
        if (replace) _workbench.Sidebar.Search.FocusReplacement();
    }

    /// <summary>
    /// Find in the active file or diff (#229, #413). The keys land in the bar's inputs from wherever they were;
    /// with no tab to search they go to the find pane instead, and where there's nothing to find or replace in
    /// they stay put and the status bar says why rather than the key doing nothing at all.
    /// </summary>
    private void OpenFind(bool replace)
    {
        var group = _workbench.Editor.Group;
        if (group.ActiveTab is null && (replace || group is { ActiveDiffTab: null, ActiveWalkthroughTab: null }))
        {
            if (group.Value is null)
            {
                OpenFindPane(replace);
                return;
            }
            var what = group.ActiveWalkthroughTab is not null ? "the walkthrough" : group.ActiveDiffTab is null ? "a document" : "a diff";
            _workbench.StatusBar.ShowMessage(replace
                ? $"Nothing to replace in {what} — Ctrl+H needs a file tab"
                : $"Nothing to find in {what} — Ctrl+F needs a file tab");
            return;
        }
        _find.Open(replace);
        MoveFocus(FocusRegion.FindBar);
    }

    private void MoveToOtherGroup()
    {
        if (!_workbench.Editor.Groups.MoveActiveToOther())
        {
            _workbench.StatusBar.ShowMessage("Open another file to split with");
            return;
        }
        FocusEditorBody();
    }

    private void FocusOtherGroup()
    {
        if (_workbench.Editor.Groups.FocusOther()) FocusEditorBody();
    }

    private void JoinGroups()
    {
        _workbench.Editor.Groups.Join();
        FocusEditorBody();
    }

    private void FocusEditorBody() =>
        MoveFocus(_workbench.Editor.Group.ActiveWalkthroughTab is not null ? FocusRegion.Walkthrough
            : _workbench.Editor.Group.ActiveDiffTab is null ? FocusRegion.Editor : FocusRegion.Diff);

    /// <summary>Every focus move the workbench makes; one that can't land says so rather than going quiet (#228).</summary>
    private bool MoveFocus(FocusRegion region)
    {
        if (_focus.Focus(region)) return true;
        _workbench.StatusBar.ShowMessage($"Nothing to focus in {FocusService.Label(region)}");
        return false;
    }

    /// <summary>
    /// Re-asserts the record after something moved Terminal.Gui's focus without being asked (#228). A region
    /// that still holds the keys keeps them, so a refresh doesn't drag them off the part of it they're on —
    /// unless that's the bare review pane, whose file list a rebuild takes the keys off and can't give back.
    /// </summary>
    private void SettleFocusAfterRedraw()
    {
        var review = _workbench.Sidebar.Review;
        if (_focus.Region == FocusRegion.Review && !review.ListHasFocus && !review.OverviewHasFocus)
            _focus.Focus(FocusRegion.Review);
        else if (!_focus.Holds)
            _focus.Focus(_focus.Region);
    }

    /// <summary>
    /// Where a modal was opened from: no region owns a modal, so the record still names the region that had
    /// the keys. The editor takes them when that region has gone since, and only then is there anything to say.
    /// </summary>
    private void FocusCallingRegion()
    {
        if (!_focus.Focus(_focus.Region)) FocusEditorBody();
    }

    private void EditActiveTab(Action<EditorTab> edit)
    {
        if (_workbench.Editor.Group.ActiveTab is not { } tab) return;
        edit(tab);
        FocusEditorBody();
    }

    private void ToggleLineComment(EditorTab tab)
    {
        if (!tab.ToggleLineComment())
            _workbench.StatusBar.ShowMessage($"{tab.Grammar?.Name ?? Workbench.PlainTextName} has no comment syntax");
    }

    private void ToggleFold(EditorTab tab)
    {
        if (!tab.ToggleFold()) _workbench.StatusBar.ShowMessage("No block to fold here");
    }

    private void FoldAll(EditorTab tab)
    {
        var folded = tab.FoldAll();
        _workbench.StatusBar.ShowMessage(folded == 0 ? "No blocks to fold" : $"Folded {Blocks(folded)}");
    }

    private void UnfoldAll(EditorTab tab)
    {
        var unfolded = tab.UnfoldAll();
        _workbench.StatusBar.ShowMessage(unfolded == 0 ? "Nothing is folded" : $"Unfolded {Blocks(unfolded)}");
    }

    private void MoveToConflict(EditorTab tab, int step)
    {
        if (!tab.MoveToConflict(step))
            _workbench.StatusBar.ShowMessage(step > 0 ? "Last conflict in file" : "First conflict in file");
    }

    private static string Blocks(int count) => count == 1 ? "1 block" : $"{count} blocks";

    private void FocusEditorTabStrip()
    {
        // Only meaningful from the editor body, with a file tab to cycle; from anywhere else it's a no-op.
        if (_focus.Region != FocusRegion.Editor || _workbench.Editor.Group.ActiveTab is null) return;
        MoveFocus(FocusRegion.Tabs);
    }

    private void FocusEditorAt(int zeroBasedIndex)
    {
        if (!_workbench.Editor.Group.FocusByIndex(zeroBasedIndex)) return;
        FocusEditorBody();
    }

    /// <summary>Whether a language server's command is on <c>PATH</c>, for Settings › Language Servers.</summary>
    internal Func<string, bool> CommandInstalled { get; set; }

    private void OpenSettings()
    {
        if (_activeSettings is not null) return;

        var view = new SettingsView(
            _settings, _keybindings, _commands, _scopes, ApplyEditedBindings,
            _terminalIntegrations, _environment, _workbench.Editor.Group.Syntax, ApplyGrammarAssociations, _icons, CommandInstalled);
        view.Closed += (_, _) => CloseSettings(view);
        _activeSettings = view;
        _workbench.Add(view);
        _scopes.Push(view.Scope);
        // Focus categories explicitly post-mount; pre-mount SetFocus calls in the SettingsView
        // constructor are no-ops because the view isn't yet in the focus tree.
        view.FocusCategories();
    }

    private void CloseSettings(SettingsView view)
    {
        if (!ReferenceEquals(_activeSettings, view)) return;
        _scopes.Pop(view.Scope);
        _workbench.Remove(view);
        view.Dispose();
        _activeSettings = null;
        _workbench.Editor.Groups.Settings = _settings.Editor;
        _panes.SetWidth(_workbench.Sidebar, _settings.SidebarWidth);
        _workbench.Languages?.Configure(_settings.LanguageServers);
        _assistant?.Configure(AgentPresets.Resolve(_settings.Assistant));
        ApplyToolCallsSetting();
        FocusCallingRegion();
    }

    private void ApplyGrammarAssociations()
    {
        if (_workbench.Editor.Group.Syntax is not { } syntax) return;
        syntax.Associations = _settings.GrammarAssociations;
        _workbench.Editor.Groups.InferGrammars();
    }

    private void OpenGrammarPicker()
    {
        if (_activeGrammarPicker is not null) return;
        if (_workbench.Editor.Group.ActiveTab is not { } tab) return;
        if (!tab.HasSyntax || _workbench.Editor.Group.Syntax is not { } syntax)
        {
            _workbench.StatusBar.ShowMessage($"{tab.File.Name} has no grammar");
            return;
        }

        var view = new GrammarPickerView(syntax.Languages, $"Grammar for {tab.File.Name}", tab.Grammar);
        _activeGrammarPicker = view;
        HostedDialog.Show(_workbench, _scopes, view, () =>
        {
            _activeGrammarPicker = null;
            if (view.Confirmed) tab.SetGrammar(view.Grammar);
            FocusCallingRegion();
        });
        view.FilterField.SetFocus();
    }

    private void OpenActions()
    {
        if (_activeActions is not null) return;

        var fromExplorer = _workbench.Sidebar.Explorer.HasFocus;
        var view = new ActionView(_commands, _keybindings, FocusedScope(), commandId => RunLaunched(commandId, fromExplorer));
        view.Closed += (_, _) => CloseActions(view);
        _activeActions = view;
        _workbench.Add(view);
        _scopes.Push(view.Scope);
        view.FocusSearch();
    }

    private void CloseActions(ActionView view)
    {
        if (!ReferenceEquals(_activeActions, view)) return;
        _scopes.Pop(view.Scope);
        _workbench.Remove(view);
        view.Dispose();
        _activeActions = null;
        FocusCallingRegion();
    }

    // Launchers close, handing focus to the editor, before they run their command; remember whether the
    // explorer had focus so file commands still act on its selection.
    private void RunLaunched(string commandId, bool fromExplorer)
    {
        _launchedFromExplorer = fromExplorer;
        try { _commands.TryExecute(commandId); }
        finally { _launchedFromExplorer = false; }
    }

    private PaneRegion? FocusedPane() =>
        InSidebar(_focus.Region) ? PaneWidths.Sidebar
        : _focus.Region == FocusRegion.Assistant ? PaneWidths.Assistant
        : null;

    private void OnMenuOpened()
    {
        _menuOpenedFrom = _focus.Region;
        _scopes.Push(_menuKeys);
    }

    // The palette's rule: a command is offered where its key would run, in its scope and enabled.
    private bool IsAvailableFrom(string id, FocusRegion region)
    {
        var scope = _commands.ScopeOf(id);
        return (scope == CommandScope.Global || scope == FocusService.ScopeOf(region)) && _commands.IsEnabled(id)
            && (id is not (CommandIds.GoToDefinition or CommandIds.GoToImplementation or CommandIds.QuickInfo or CommandIds.ShowCompletions or CommandIds.RenameSymbol) || ActiveLanguageServer() is { State: LanguageServerState.Ready });
    }

    private LanguageServer? ActiveLanguageServer() =>
        _workbench.Editor.Group.ActiveTab is { } tab ? _workbench.Languages?.ServerFor(tab) : null;

    private void ShowAvailableMenus()
    {
        _menuShownAt = Environment.TickCount64;
        if (!_menu.IsOpen) _menu.ShowAvailable();
    }

    private void OnMenuClosed(string? picked)
    {
        _scopes.Pop(_menuKeys);
        FocusCallingRegion();
        if (picked is null || !IsAvailableFrom(picked, _menuOpenedFrom)) return;
        RunLaunched(picked, _menuOpenedFrom == FocusRegion.Explorer);
    }

    private void OpenMnemonics()
    {
        if (_activeMnemonics is not null) return;

        var fromExplorer = _workbench.Sidebar.Explorer.HasFocus;
        var entries = MnemonicsInScope(_commands, FocusedScope());
        var view = new MnemonicView(entries, commandId => RunLaunched(commandId, fromExplorer), CommandMnemonics.All.Select(m => m.Value));
        view.Closed += (_, _) => CloseMnemonics(view);
        _activeMnemonics = view;
        _workbench.Add(view);
        _scopes.Push(view.Scope);
        view.SetFocus();
    }

    /// <summary>
    /// The leader's list: the live command set joined with the hard-coded mnemonic table, so it stays in
    /// step with whatever's registered (e.g. focus-tab-N) and skips commands with no mnemonic (Show all
    /// commands, Show mnemonics itself), narrowed to Global plus <paramref name="scope"/> less the ones
    /// disabled right now, as the palette does (#285).
    /// </summary>
    internal static IEnumerable<MnemonicEntry> MnemonicsInScope(ICommandService commands, CommandScope scope) =>
        commands.Registered
            .Where(c => (c.Scope == CommandScope.Global || c.Scope == scope) && commands.IsEnabled(c.Id))
            .Select(c => (Command: c, Mnemonic: CommandMnemonics.For(c.Id)))
            .Where(x => x.Mnemonic is not null)
            .Select(x => new MnemonicEntry(x.Command.Id, x.Mnemonic!, x.Command.Label));

    private void CloseMnemonics(MnemonicView view)
    {
        if (!ReferenceEquals(_activeMnemonics, view)) return;
        _scopes.Pop(view.Scope);
        _workbench.Remove(view);
        view.Dispose();
        _activeMnemonics = null;
        FocusCallingRegion();
    }

    private void OpenGoToLine()
    {
        if (_activeGoToLine is not null) return;
        if (_workbench.Editor.Group.ActiveTab is not { } tab) return;

        var totalLines = CountLines(tab.Content);
        var view = new GoToLineView(totalLines, tab.CursorRow + 1);
        _activeGoToLine = view;
        HostedDialog.Show(_workbench, _scopes, view, () =>
        {
            _activeGoToLine = null;
            FocusCallingRegion();
            if (!view.Confirmed) return;
            var target = view.Target;
            // Drive the move ourselves and record it as an explicit jump, so even a short
            // hop lands in history (it's a deliberate navigation) without the move event
            // overwriting the pre-jump origin we want Back to return to.
            _suppressHistory = true;
            try { tab.MoveCursor(target.Row, target.Column); }
            finally { _suppressHistory = false; }
            tab.RevealLines(target.Row, target.Row);
            _history.Visit(new CursorLocation(tab.File.FullName, target.Row, target.Column), explicitJump: true);
        });
        view.FocusInput();
    }

    // Not a stop for Back (#539): the command is its own way back.
    private void GoToMatchingBracket()
    {
        if (Group.ActiveTab is not { } tab) return;
        if (!tab.GoToMatchingBracket())
        {
            _workbench.StatusBar.ShowMessage("No matching bracket");
            return;
        }
        _history.Follow(new CursorLocation(tab.File.FullName, tab.CursorRow, tab.CursorColumn));
        FocusEditorBody();
    }

    /// <summary>
    /// Go to symbol (<c>gs</c>): the definitions in the active file. The scan is the tab's, cached against its
    /// buffer, so a second <c>gs</c> without an edit opens on a finished list; a fresh one fills in from
    /// <see cref="OnIteration"/>.
    /// </summary>
    private void OpenSymbolPicker()
    {
        if (_activeSymbolPicker is not null) return;
        if (_workbench.Editor.Group.ActiveTab is not { } tab)
        {
            _workbench.StatusBar.ShowMessage("No file open");
            return;
        }
        if (tab.ScanSymbols() is not { } scan)
        {
            _workbench.StatusBar.ShowMessage(SymbolPickerView.NoSymbols);
            return;
        }

        var view = new SymbolPickerView(tab.File.Name, scan, _icons);
        _activeSymbolPicker = view;
        HostedDialog.Show(_workbench, _scopes, view, () =>
        {
            _activeSymbolPicker = null;
            FocusCallingRegion();
            if (view.Confirmed && view.Chosen is { } symbol) JumpToLine(tab, symbol.Line);
        });
        view.FilterField.SetFocus();
    }

    /// <summary>Go to type (<c>gt</c>): the types the running language servers find in the folder, searched as the filter changes.</summary>
    private void OpenTypePicker()
    {
        if (_activeTypePicker is not null) return;
        var languages = _workbench.Languages;
        var origin = _workbench.Editor.Group.ActiveTab;
        var explorerRoot = _workbench.Sidebar.Explorer.Root;
        var fileSystem = explorerRoot?.FileSystem ?? origin?.File.FileSystem ?? new FileSystem();
        var root = explorerRoot?.FullName;
        IReadOnlyList<LanguageServer> Servers(LanguageServerState state) =>
            [.. languages?.Running.Where(s => s.State == state) ?? []];

        var loading = Servers(LanguageServerState.Loading);
        var saysLoading = Servers(LanguageServerState.Ready) is [] && loading is not [];
        var view = new TypePickerView(saysLoading ? loading[0].Spec.Loading : "Searching…", _icons?.Style ?? FileIconStyle.Off);
        // csharp-ls sends no containerName, so a C# type's namespace is read from its file.
        var namespaces = new Dictionary<string, string?>();
        string? NamespaceOf(string path)
        {
            if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return null;
            if (namespaces.TryGetValue(path, out var space)) return space;
            try { space = CSharpNamespace.Of(fileSystem.File.ReadLines(path)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { space = null; }
            return namespaces[path] = space;
        }
        var search = new TypeSearch(
            () => [.. Servers(LanguageServerState.Ready).Select(s => (Func<string, CancellationToken, Task<IReadOnlyList<TypeSymbol>>>)s.TypesAsync)],
            action => _app.Invoke(action));
        search.Found += (query, types, done) =>
        {
            var rows = types.Where(t => fileSystem.File.Exists(t.Location.Path))
                .Select(t => new TypeRow(t with { Container = t.Container ?? NamespaceOf(t.Location.Path) }, DisplayPath(t.Location.Path, root)))
                .ToList();
            if (rows.Count > 0 || done) view.ShowTypes(rows, query.Length == 0 ? "Type a type's name" : TypePickerView.NoTypes);
        };

        void Refresh()
        {
            loading = Servers(LanguageServerState.Loading);
            if (Servers(LanguageServerState.Ready) is not [])
            {
                if (saysLoading && view.State == LoadState.Loading) view.ShowTypes([], "Searching…");
                saysLoading = false;
                view.ShowStatus(loading is [var still, ..] ? still.Spec.Loading : null);
                languages!.Flush();
                search.Search(view.FilterField.Text);
            }
            else if (loading is []) view.ShowTypes([], NoTypeSearch(languages));
        }
        void OnStateChanged(object? sender, EventArgs e) => Refresh();
        void OnFilterChanged(object? sender, EventArgs e)
        {
            if (Servers(LanguageServerState.Ready) is not []) search.Search(view.FilterField.Text);
        }

        _activeTypePicker = view;
        if (languages is not null) languages.StateChanged += OnStateChanged;
        view.FilterField.TextChanged += OnFilterChanged;
        HostedDialog.Show(_workbench, _scopes, view, () =>
        {
            search.Stop();
            if (languages is not null) languages.StateChanged -= OnStateChanged;
            view.FilterField.TextChanged -= OnFilterChanged;
            _activeTypePicker = null;
            FocusCallingRegion();
            if (view.Confirmed && view.Chosen is { } chosen) JumpTo(fileSystem, origin, chosen.Type.Location);
        });
        view.FilterField.SetFocus();
        Refresh();
    }

    private static string NoTypeSearch(LanguageServers? languages)
    {
        var running = languages?.Running ?? [];
        if (running.FirstOrDefault(s => s.State == LanguageServerState.Missing) is { } missing) return missing.Spec.NotInstalled;
        if (running.FirstOrDefault(s => s.State == LanguageServerState.Stopped) is { } stopped) return $"The {stopped.Spec.Name} language server stopped";
        return languages?.CommandFor("csharp") is { } command
            ? $"No language server is running. Open a C# file to start {command}"
            : "No language server is running";
    }

    // As in Go to line: drive the move ourselves so even a short hop records as a deliberate jump.
    private void JumpToLine(EditorTab tab, int line)
    {
        _suppressHistory = true;
        try
        {
            tab.MoveCursor(line, 0);
            tab.RevealLines(line, line);
        }
        finally { _suppressHistory = false; }
        _history.Visit(new CursorLocation(tab.File.FullName, line, 0), explicitJump: true);
    }

    /// <summary>Go to definition (<c>gd</c>): where the language server says the symbol under the cursor is defined.</summary>
    private void GoToDefinition()
    {
        if (_workbench.Editor.Group.ActiveTab is not { } tab || ReadyLanguageServer(tab) is not { } server) return;
        var status = _workbench.StatusBar;
        var symbol = IdentifierAt(tab.Lines[tab.CursorRow], tab.CursorCharacter);
        var request = ++_definitionRequest;
        DefinitionsAsync(server, tab.File.FullName, tab.CursorRow, tab.CursorCharacter).ContinueWith(answer => _app.Invoke(() =>
        {
            if (_disposed || request != _definitionRequest) return;
            if (answer.Exception?.InnerException is { } error) status.ShowMessage($"Go to definition failed: {error.Message}", Severity.Error);
            else
            {
                var (locations, sources, called) = answer.Result;
                ShowLocations(tab, Overload(tab.File.FileSystem, Decompile(server, locations, sources), called),
                    symbol is null ? "Nothing to go to here" : $"No definition found for {symbol}", $"Definitions of {symbol ?? "symbol"}");
            }
        }), TaskScheduler.Default);
    }

    /// <summary>Go to implementation (<c>gi</c>): the code behind the interface, abstract member or type under the cursor.</summary>
    private void GoToImplementation()
    {
        if (_workbench.Editor.Group.ActiveTab is not { } tab || ReadyLanguageServer(tab) is not { } server) return;
        var status = _workbench.StatusBar;
        if (!server.FindsImplementations)
        {
            status.ShowMessage($"{server.Title} can't find implementations");
            return;
        }
        var symbol = IdentifierAt(tab.Lines[tab.CursorRow], tab.CursorCharacter);
        var request = ++_definitionRequest;
        ImplementationsAsync(server, tab.File.FullName, tab.CursorRow, tab.CursorCharacter, symbol).ContinueWith(answer => _app.Invoke(() =>
        {
            if (_disposed || request != _definitionRequest) return;
            if (answer.Exception?.InnerException is { } error) status.ShowMessage($"Go to implementation failed: {error.Message}", Severity.Error);
            else
            {
                var (name, locations, sources) = answer.Result;
                ShowLocations(tab, Decompile(server, locations, sources),
                    name is null ? "Nothing to go to here" : $"No implementations of {name}", $"Implementations of {name ?? "symbol"}");
            }
        }), TaskScheduler.Default);
    }

    /// <summary>
    /// The implementations, csharp-ls's decompiled source for each <c>csharp:/</c> one, and the symbol named after its type.
    /// A lone answer that is the declaration itself counts as none: csharp-ls gives it when nothing implements it.
    /// </summary>
    private static async Task<(string? Name, IReadOnlyList<SourceLocation> Locations, Dictionary<string, DecompiledSource?> Sources)> ImplementationsAsync(
        LanguageServer server, string path, int row, int character, string? symbol)
    {
        var asked = server.ImplementationAsync(path, row, character);
        var declaration = server.DefinitionAsync(path, row, character);
        var found = await asked.ConfigureAwait(false);
        IReadOnlyList<SourceLocation> definitions = [];
        try { definitions = await declaration.ConfigureAwait(false); }
        catch (Exception e) when (e is JsonRpcException or IOException) { }
        IReadOnlyList<SourceLocation> locations = found is [var only] && definitions is [var declared, ..] && only == declared ? [] : found;
        string? name = null;
        if (locations is not [_] && symbol is not null && definitions is [var definition, ..])
        {
            try { name = await server.SymbolNameAsync(definition).ConfigureAwait(false); }
            catch (Exception e) when (e is JsonRpcException or IOException) { }
        }
        var sources = new Dictionary<string, DecompiledSource?>(StringComparer.Ordinal);
        foreach (var uri in locations.Select(l => l.Path).Where(LspLocations.IsDecompiled).Distinct())
            sources[uri] = await server.DecompiledAsync(uri).ConfigureAwait(false);
        return (name ?? symbol, locations, sources);
    }

    /// <summary>The definitions, csharp-ls's decompiled source for each <c>csharp:/</c> one (#610), and which overload was called.</summary>
    private static async Task<(IReadOnlyList<SourceLocation> Locations, Dictionary<string, DecompiledSource?> Sources, string? Called)> DefinitionsAsync(
        LanguageServer server, string path, int row, int character)
    {
        var locations = await server.DefinitionAsync(path, row, character).ConfigureAwait(false);
        var sources = new Dictionary<string, DecompiledSource?>(StringComparer.Ordinal);
        foreach (var uri in locations.Select(l => l.Path).Where(LspLocations.IsDecompiled).Distinct())
            sources[uri] = await server.DecompiledAsync(uri).ConfigureAwait(false);
        string? called = null;
        if (locations is [_, _, ..] && sources.Count == 1 && locations.All(l => sources.ContainsKey(l.Path)))
        {
            try
            {
                called = DecompiledFiles.Called(await server.HoverAsync(path, row, character).ConfigureAwait(false));
            }
            catch (Exception e) when (e is JsonRpcException or IOException) { }
        }
        return (locations, sources, called);
    }

    // csharp-ls answers with every overload, so hover's signature picks one out.
    private List<SourceLocation> Overload(IFileSystem fileSystem, List<SourceLocation> locations, string? called) =>
        called is not null && locations.Where(l => LineAt(fileSystem, l).Contains(called, StringComparison.Ordinal)).ToList() is [var only]
            ? [only]
            : locations;

    private List<SourceLocation> Decompile(LanguageServer server, IReadOnlyList<SourceLocation> locations, Dictionary<string, DecompiledSource?> sources)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (uri, source) in sources)
        {
            if (source is null || _workbench.Decompiled is not { } decompiled) continue;
            files[uri] = decompiled.Write(uri, source).Path;
            server.Alias(files[uri], uri);
        }
        return [.. locations
            .Where(l => !sources.ContainsKey(l.Path) || files.ContainsKey(l.Path))
            .Select(l => files.TryGetValue(l.Path, out var file) ? l with { Path = file } : l)];
    }

    /// <summary>Quick info (<c>gi</c>): what the language server says the name under the caret is, in a box under its line.</summary>
    private void ShowQuickInfo()
    {
        if (_workbench.Editor.Group.ActiveTab is not { } tab || ReadyLanguageServer(tab) is not { } server) return;
        var status = _workbench.StatusBar;
        var (row, column) = (tab.CursorRow, tab.CursorColumn);
        var problems = tab.ProblemsAtCursor();
        var request = ++_quickInfoRequest;
        server.HoverAsync(tab.File.FullName, row, tab.CursorCharacter).ContinueWith(answer => _app.Invoke(() =>
        {
            if (_disposed || request != _quickInfoRequest) return;
            var hover = answer.IsCompletedSuccessfully ? answer.Result : [];
            if (problems is [] && answer.Exception?.InnerException is { } error) status.ShowMessage($"Quick info failed: {error.Message}", Severity.Error);
            else if (problems is [] && hover is []) status.ShowMessage("Nothing to show here");
            else if (_workbench.Editor.Group.ActiveTab == tab && (tab.CursorRow, tab.CursorColumn) == (row, column)) OpenQuickInfo(tab, problems, hover);
        }), TaskScheduler.Default);
    }

    private void OpenQuickInfo(EditorTab tab, IReadOnlyList<Problem> problems, IReadOnlyList<HoverPart> answer)
    {
        CloseQuickInfo();
        if (_workbench.HasDialog || _menu.IsOpen || _focus.Region != FocusRegion.Editor || tab.CaretOnScreen is not { } caret
            || _scopes.Top is not { } below) return;
        var text = tab.TextOnScreen;
        var info = QuickInfo.Lay(problems, answer, text.Width - QuickInfo.Frame - 1);
        var view = new QuickInfoView(info, _workbench.Editor.Group.Syntax, tab.Grammar);
        var (width, height) = view.Wanted;
        var box = QuickInfo.Place(text, caret, width, height);
        if (box.Height < height) box = QuickInfo.Place(text, caret, width + 1, height);
        view.FitButtons(box.Width);
        var origin = _workbench.ScreenToViewport(box.Location);
        (view.X, view.Y, view.Width, view.Height) = (origin.X, origin.Y, box.Width, box.Height);
        // A click on a button can come while a dialog over the box has the keys.
        view.Cancelled += (_, _) =>
        {
            if (ReferenceEquals(_scopes.Top, _quickInfoScope)) CloseQuickInfo();
        };
        view.Submitted += (_, _) =>
        {
            if (!ReferenceEquals(_scopes.Top, _quickInfoScope)) return;
            CloseQuickInfo();
            GoToDefinition();
        };
        _activeQuickInfo = view;
        _quickInfoScope = new LayeredScope(view.Scope, below, _ => true, key =>
        {
            if (!IsHelpKey(key)) CloseQuickInfo();
        });
        _quickInfoAt = (tab, caret, text);
        _workbench.Add(view);
        _scopes.Push(_quickInfoScope);
    }

    private bool IsHelpKey(Key key) =>
        _keybindings.Bindings.Any(b => b.CommandId == CommandIds.ShowHelp && b.CanonicalId == KeyChord.Canonical([key]));

    // A click, a scroll or a resize moves what the box was pointing at.
    private bool QuickInfoStillFits() =>
        _quickInfoAt.Tab == _workbench.Editor.Group.ActiveTab && _focus.Region == FocusRegion.Editor
        && _quickInfoAt.Caret == _quickInfoAt.Tab.CaretOnScreen && _quickInfoAt.Text == _quickInfoAt.Tab.TextOnScreen;

    private void CloseQuickInfo()
    {
        if (_activeQuickInfo is not { } view) return;
        _scopes.Pop(_quickInfoScope!);
        _workbench.Remove(view);
        view.Dispose();
        _activeQuickInfo = null;
        _quickInfoScope = null;
        _quickInfoAt = default;
    }

    /// <summary>The active file's language server, flushed of edits, or null once the status bar has said why there isn't one.</summary>
    private LanguageServer? ReadyLanguageServer(EditorTab tab)
    {
        var status = _workbench.StatusBar;
        if (ActiveLanguageServer() is not { } server)
        {
            status.ShowMessage(_workbench.Languages?.SpecFor(tab) is { } spec
                ? spec.NotInstalled
                : $"No language server for {(tab.HasSyntax ? tab.Grammar?.Name : null) ?? Workbench.PlainTextName}");
            return null;
        }
        switch (server.State)
        {
            case LanguageServerState.Missing:
                status.ShowMessage(server.Spec.NotInstalled);
                return null;
            case LanguageServerState.Loading:
                status.ShowMessage($"The {server.Spec.Name} language server is still loading");
                return null;
            case LanguageServerState.Stopped:
                status.ShowMessage($"The {server.Spec.Name} language server stopped");
                return null;
        }
        _workbench.Languages!.Flush();
        return server;
    }

    /// <summary>Find usages (<c>gu</c>): from the language server when it's ready, else a whole-word search (#713).</summary>
    private void FindUsages()
    {
        if (_workbench.Editor.Group.ActiveTab is not { } tab) return;
        if (IdentifierAt(tab.Lines[tab.CursorRow], tab.CursorCharacter) is not { } symbol)
        {
            _workbench.StatusBar.ShowMessage("No symbol here to find usages of");
            return;
        }
        var character = IdentifierStart(tab.Lines[tab.CursorRow], tab.CursorCharacter) ?? tab.CursorCharacter;
        var target = new UsageDefinition(symbol, symbol, new SourceLocation(tab.File.FullName, tab.CursorRow, character));
        var lookup = _workbench.Sidebar.Usages.StartLooking(symbol);
        ShowSidebarTab(SidebarTab.Usages);
        LookUpUsages(lookup, target, tab.File.FileSystem, ActiveLanguageServer() is { State: LanguageServerState.Ready } server ? server : null);
    }

    private void FollowUsage(UsageLookup lookup)
    {
        if (lookup.From?.Definition is not { } definition || _usagesFileSystem is not { } fileSystem) return;
        LookUpUsages(lookup, definition, fileSystem, ReadyServerAt(definition.At.Path));
    }

    private LanguageServer? ReadyServerAt(string path)
    {
        if (_workbench.Languages is not { } languages) return null;
        var server = _workbench.Editor.Groups.Tabs.FirstOrDefault(t => t.File.FullName == path) is { } open
            ? languages.ServerFor(open)
            : _workbench.Editor.Group.Syntax?.LanguageForFile(path) is { } language ? languages.ServerFor(language) : null;
        return server is { State: LanguageServerState.Ready } ? server : null;
    }

    private void LookUpUsages(UsageLookup lookup, UsageDefinition target, IFileSystem fileSystem, LanguageServer? server)
    {
        var pane = _workbench.Sidebar.Usages;
        void Failed(Exception error)
        {
            if (pane.ShowFailed(lookup)) _workbench.StatusBar.ShowMessage($"Find usages failed: {error.Message}", Severity.Error);
        }
        void Found(string name, IReadOnlyList<SourceLocation> usages, Func<string, FileDefinitions> definitions, Func<SourceLocation, UsageDefinition?> definitionOf)
        {
            var files = UsageTree.Build(usages, p => LinesOf(fileSystem, p), _workbench.Sidebar.Explorer.Root?.FullName, definitionOf, target.Word);
            var focused = _focus.Region == FocusRegion.Usages;
            if (lookup.From is null) _usagesFileSystem = fileSystem;
            if (pane.ShowUsages(lookup, name, files, server is null) && lookup.From is null && focused) MoveFocus(FocusRegion.Usages);
        }

        if (server is not null)
        {
            _workbench.Languages!.Flush();
            ServerUsagesAsync(server, target, fileSystem).ContinueWith(answer => _app.Invoke(() =>
            {
                if (_disposed || lookup.State != UsageLookupState.Looking) return;
                if (answer.Exception?.InnerException is { } error)
                {
                    Failed(error);
                    return;
                }
                var (name, usages, symbols) = answer.Result;
                var unnamed = symbols.Where(s => s.Value is null).Select(s => s.Key).ToList();
                DefinitionsOf(unnamed, fileSystem, lookup, definitions => Found(name, usages, definitions, usage =>
                    symbols.GetValueOrDefault(usage.Path) is { } named
                        ? LspSymbols.Enclosing(named, usage.Line) is var (qualified, word, line, character)
                            ? new UsageDefinition(qualified, word, new SourceLocation(usage.Path, line, character))
                            : null
                        : DefinitionAt(definitions(usage.Path), usage)));
            }), TaskScheduler.Default);
            return;
        }

        var options = new MatchOptions(MatchCase: true, WholeWord: true);
        var search = _workbench.Sidebar.Search.FindInFolder(target.Word, options, lookup.Token)
            ?? Task.FromResult(InOneFile(fileSystem, target.At.Path, target.Word, options));
        search.ContinueWith(answer => _app.Invoke(() =>
        {
            if (_disposed || lookup.State != UsageLookupState.Looking) return;
            if (answer.IsCanceled) return;
            if (answer.Exception?.InnerException is { } error)
            {
                Failed(error);
                return;
            }
            var matches = answer.Result.Files.SelectMany(f => f.Matches.Select(m => (f.File.FullName, m.Match.Row, m.Match.Column))).ToList();
            DefinitionsOf([.. matches.Select(m => m.FullName).Distinct()], fileSystem, lookup, definitions =>
                Found(target.Name, UsageTree.TextUsages(matches, target.Word, definitions), definitions,
                    usage => DefinitionAt(definitions(usage.Path), usage)));
        }), TaskScheduler.Default);
    }

    private WorkspaceSearchResult InOneFile(IFileSystem fileSystem, string path, string word, MatchOptions options)
    {
        if (!fileSystem.File.Exists(path)) return WorkspaceSearchResult.Empty;
        var lines = LinesOf(fileSystem, path);
        var matches = TextSearch.FindAll(lines, word, options).Select(m => new LineMatch(m, lines[m.Row])).ToArray();
        return matches.Length == 0 ? WorkspaceSearchResult.Empty : new([new FileSearchResult(fileSystem.FileInfo.New(path), matches)], false);
    }

    private static UsageDefinition? DefinitionAt(FileDefinitions definitions, SourceLocation usage) =>
        definitions.Around(usage.Line) is { } around
            ? new UsageDefinition(around.Name, around.Name, new SourceLocation(usage.Path, around.Line, around.Character))
            : null;

    // Symbols are scanned in slices on the UI thread, which owns the grammars, as sticky lines' are.
    private void DefinitionsOf(IReadOnlyList<string> paths, IFileSystem fileSystem, UsageLookup lookup, Action<Func<string, FileDefinitions>> done)
    {
        var found = new Dictionary<string, FileDefinitions>(StringComparer.Ordinal);
        FileDefinitions Of(string path) => found.GetValueOrDefault(path) ?? FileDefinitions.None;
        var scans = new Queue<(string Path, SymbolScan Scan)>();
        foreach (var path in paths)
        {
            if (!fileSystem.File.Exists(path)) continue;
            var lines = LinesOf(fileSystem, path);
            if (FileDefinitions.IsMsBuild(path)) found[path] = FileDefinitions.MsBuild(lines);
            else if (_workbench.Editor.Group.Syntax is { } syntax && syntax.CreateSymbolScan(LanguageOf(syntax, path), lines) is { } scan)
                scans.Enqueue((path, scan));
        }
        if (scans.Count == 0)
        {
            done(Of);
            return;
        }
        _app.AddTimeout(TimeSpan.Zero, () =>
        {
            if (_disposed || lookup.State != UsageLookupState.Looking) return false;
            var (path, scan) = scans.Peek();
            if (!scan.Advance(SymbolBudget)) return true;
            found[path] = FileDefinitions.FromSymbols(scan.Symbols, scan.Lines);
            scans.Dequeue();
            if (scans.Count > 0) return true;
            done(Of);
            return false;
        });
    }

    private static readonly TimeSpan SymbolBudget = TimeSpan.FromMilliseconds(15);

    private SyntaxLanguage? LanguageOf(SyntaxHighlighter syntax, string path) =>
        _workbench.Editor.Groups.Tabs.FirstOrDefault(t => t.File.FullName == path) is { HasSyntax: true, Grammar: { } grammar }
            ? grammar
            : syntax.LanguageForFile(path);

    private static async Task<(string Name, IReadOnlyList<SourceLocation> Usages, Dictionary<string, JsonNode?> Symbols)> ServerUsagesAsync(
        LanguageServer server, UsageDefinition target, IFileSystem fileSystem)
    {
        var (path, row, character) = target.At;
        var references = server.ReferencesAsync(path, row, character);
        string? name = null;
        try
        {
            if ((await server.DefinitionAsync(path, row, character).ConfigureAwait(false)) is [var definition, ..])
                name = await server.SymbolNameAsync(definition).ConfigureAwait(false);
        }
        catch (Exception e) when (e is JsonRpcException or IOException) { }
        var usages = (await references.ConfigureAwait(false)).Where(u => fileSystem.File.Exists(u.Path)).ToList();
        var symbols = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var file in usages.Select(u => u.Path).Distinct(StringComparer.Ordinal))
        {
            try { symbols[file] = await server.DocumentSymbolsAsync(file).ConfigureAwait(false); }
            catch (Exception e) when (e is JsonRpcException or IOException) { symbols[file] = null; }
        }
        return (name ?? target.Name, usages, symbols);
    }

    /// <summary>Rename symbol (<c>rs</c>, #697): asks for the new name, then makes the server's rename across the folder.</summary>
    private void RenameSymbol()
    {
        if (_activeRename is not null) return;
        if (_workbench.Editor.Group.ActiveTab is not { } tab || ReadyLanguageServer(tab) is not { } server) return;
        var status = _workbench.StatusBar;
        if (!server.CanRename)
        {
            status.ShowMessage($"Can't rename this: the {server.Spec.Name} language server doesn't rename");
            return;
        }
        var (path, row) = (tab.File.FullName, tab.CursorRow);
        var character = IdentifierStart(tab.Lines[row], tab.CursorCharacter) ?? tab.CursorCharacter;
        var word = IdentifierAt(tab.Lines[row], character);
        var request = ++_renameRequest;
        server.PrepareRenameAsync(path, row, character).ContinueWith(answer => _app.Invoke(() =>
        {
            if (_disposed || request != _renameRequest || _activeRename is not null || _workbench.Editor.Group.ActiveTab != tab) return;
            if (answer.Exception?.InnerException is { } error)
            {
                status.ShowMessage($"Can't rename this: {error.Message}");
                return;
            }
            if (answer.Result is not { } target)
            {
                status.ShowMessage(OutsideEveryProject(tab, server)
                    ? $"Can't rename this: {tab.File.Name} isn't in any C# project"
                    : "Can't rename this");
                return;
            }
            if ((target.Placeholder ?? TextIn(tab, target.Range) ?? word) is not { Length: > 0 } name)
            {
                status.ShowMessage("Nothing to rename here");
                return;
            }
            OpenRenameSymbol(tab, server, (path, row, character), name);
        }), TaskScheduler.Default);
    }

    /// <summary>Whether no folder from the file's up to the server's root holds a <c>.csproj</c>, which C# servers need to know a file.</summary>
    private static bool OutsideEveryProject(EditorTab tab, LanguageServer server)
    {
        if (server.Spec.LanguageId != "csharp") return false;
        var fileSystem = tab.File.FileSystem;
        for (var folder = tab.File.Directory; folder is not null; folder = folder.Parent)
        {
            if (fileSystem.Directory.Exists(folder.FullName) && fileSystem.Directory.EnumerateFiles(folder.FullName, "*.csproj").Any()) return false;
            if (LspLocations.PathComparer.Equals(folder.FullName.TrimEnd('/', '\\'), server.Root.TrimEnd('/', '\\'))) break;
        }
        return true;
    }

    private static string? TextIn(EditorTab tab, TextEdit? range)
    {
        if (range is not { } r || r.StartLine != r.EndLine || r.StartLine >= tab.Lines.Count) return null;
        var line = tab.Lines[r.StartLine];
        return r.StartCharacter <= r.EndCharacter && r.EndCharacter <= line.Length ? line[r.StartCharacter..r.EndCharacter] : null;
    }

    private void OpenRenameSymbol(EditorTab tab, LanguageServer server, (string Path, int Row, int Character) at, string name)
    {
        var view = new RenameSymbolView(name);
        var fileSystem = tab.File.FileSystem;
        var asking = false;
        _activeRename = view;
        view.Submitted += (_, newName) =>
        {
            if (asking) return;
            asking = true;
            _workbench.Languages!.Flush();
            var openText = _workbench.Editor.Groups.Tabs
                .GroupBy(t => t.File.FullName, LspLocations.PathComparer)
                .ToDictionary(g => g.Key, g => string.Join('\n', g.First().Lines), LspLocations.PathComparer);
            server.RenameAsync(at.Path, at.Row, at.Character, newName).ContinueWith(answer => _app.Invoke(() =>
            {
                asking = false;
                if (_disposed || !ReferenceEquals(_activeRename, view)) return;
                if (answer.Exception?.InnerException is { } error)
                {
                    view.ShowError(error.Message);
                    return;
                }
                var rename = WorkspaceRename.Plan(answer.Result, openText, fileSystem);
                if (rename.Files == 0)
                {
                    view.ShowError($"the {server.Spec.Name} language server found nothing to rename");
                    return;
                }
                view.Finish();
                if (rename.Closed.Count == 0)
                {
                    ApplyRename(server, rename, name, newName, fileSystem);
                    return;
                }
                var closed = rename.Closed.Count;
                Confirm("Rename symbol",
                    $"Rename {name} to {newName}?\n{rename.Changes} {Plural.Of(rename.Changes, "change")} in {rename.Files} {Plural.Of(rename.Files, "file")}. "
                    + (closed == 1 ? "1 file isn't open and is saved straight away." : $"{closed} files aren't open and are saved straight away."),
                    [Main("Rename", ButtonKind.Primary, () => ApplyRename(server, rename, name, newName, fileSystem))]);
            }), TaskScheduler.Default);
        };
        HostedDialog.Show(_workbench, _scopes, view, () =>
        {
            _activeRename = null;
            FocusCallingRegion();
        });
        view.FocusInput();
    }

    private void ApplyRename(LanguageServer server, WorkspaceRename rename, string oldName, string newName, IFileSystem fileSystem)
    {
        var result = rename.Apply(_workbench.Editor.Groups.Tabs, fileSystem);
        var written = result.Applied.Select(f => f.Path).Where(p => rename.Closed.Any(c => LspLocations.PathComparer.Equals(c.Path, p))).ToList();
        if (written.Count > 0) server.FilesChanged(written);

        var files = UsageTree.Build(result.ChangedLines(), p => LinesOf(fileSystem, p), _workbench.Sidebar.Explorer.Root?.FullName, word: newName);
        _usagesFileSystem = fileSystem;
        _workbench.Sidebar.Usages.ShowRenamed(oldName, newName, result.Changes, files);
        ShowSidebarTab(SidebarTab.Usages);
        if (result.Skipped.Count > 0)
            _workbench.StatusBar.ShowMessage(
                $"Renamed {oldName} to {newName}, but left {string.Join(", ", result.Skipped.Select(Path.GetFileName))} unchanged",
                Severity.Error);
        else
            _workbench.StatusBar.ShowMessage($"Renamed {oldName} to {newName}");
    }

    private IReadOnlyList<string> LinesOf(IFileSystem fileSystem, string path) =>
        _workbench.Editor.Groups.Tabs.FirstOrDefault(t => t.File.FullName == path) is { } open
            ? open.Lines
            : [.. fileSystem.File.ReadLines(path)];

    private void ShowLocations(EditorTab origin, IReadOnlyList<SourceLocation> locations, string none, string title)
    {
        var fileSystem = origin.File.FileSystem;
        locations = [.. locations.Where(l => fileSystem.File.Exists(l.Path))];
        switch (locations)
        {
            case []:
                _workbench.StatusBar.ShowMessage(none);
                return;
            case [var only]:
                JumpToDefinition(origin, only);
                return;
        }
        if (_activeDefinitionPicker is not null) return;

        var root = _workbench.Sidebar.Explorer.Root?.FullName;
        var rows = locations.Select(l => new DefinitionRow(l, $"{_workbench.Decompiled?.At(l.Path)?.Place ?? DisplayPath(l.Path, root)}:{l.Line + 1}", LineAt(fileSystem, l).Trim())).ToList();
        var view = new DefinitionPickerView(title, rows);
        _activeDefinitionPicker = view;
        HostedDialog.Show(_workbench, _scopes, view, () =>
        {
            _activeDefinitionPicker = null;
            FocusCallingRegion();
            if (view.Confirmed && view.Chosen is { } chosen) JumpToDefinition(origin, chosen.Location);
        });
        view.FilterField.SetFocus();
    }

    private static string DisplayPath(string path, string? root) =>
        root is not null && FilePaths.IsSameOrUnder(path, root) ? Path.GetRelativePath(root, path) : path;

    private string LineAt(IFileSystem fileSystem, SourceLocation location)
    {
        if (_workbench.Editor.Groups.Tabs.FirstOrDefault(t => t.File.FullName == location.Path) is { } open)
            return open.Lines.ElementAtOrDefault(location.Line) ?? "";
        return fileSystem.File.ReadLines(location.Path).Skip(location.Line).FirstOrDefault() ?? "";
    }

    private void JumpToDefinition(EditorTab origin, SourceLocation location)
    {
        JumpTo(origin.File.FileSystem, origin, location);
        if (_workbench.Decompiled?.At(location.Path) is { } decompiled) _workbench.StatusBar.ShowMessage(decompiled.Origin);
    }

    /// <summary>Opens <paramref name="location"/> with the caret on it, recorded as an explicit jump from <paramref name="origin"/>.</summary>
    private void JumpTo(IFileSystem fileSystem, EditorTab? origin, SourceLocation location)
    {
        if (origin is not null) _history.Visit(new CursorLocation(origin.File.FullName, origin.CursorRow, origin.CursorColumn));
        EditorTab tab;
        _suppressHistory = true;
        try
        {
            tab = _workbench.Editor.Open(fileSystem.FileInfo.New(location.Path));
            tab.MoveCursorToCharacter(location.Line, location.Character);
            tab.RevealLines(location.Line, location.Line);
            MoveFocus(FocusRegion.Editor);
        }
        finally { _suppressHistory = false; }
        _history.Visit(new CursorLocation(tab.File.FullName, tab.CursorRow, tab.CursorColumn), explicitJump: true);
    }

    private static bool IdentifierPart(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>Where the identifier under <paramref name="index"/>, or just before it, starts; null when there's none.</summary>
    internal static int? IdentifierStart(string line, int index)
    {
        index = Math.Min(index, line.Length);
        if (index == line.Length || !IdentifierPart(line[index])) index--;
        if (index < 0 || !IdentifierPart(line[index])) return null;
        while (index > 0 && IdentifierPart(line[index - 1])) index--;
        return index;
    }

    /// <summary>The identifier <paramref name="index"/> is in or just after, or null on whitespace and punctuation.</summary>
    internal static string? IdentifierAt(string line, int index)
    {
        if (IdentifierStart(line, index) is not { } start) return null;
        var end = start;
        while (end + 1 < line.Length && IdentifierPart(line[end + 1])) end++;
        return line[start..(end + 1)];
    }

    private void OnIteration(object? sender, EventArgs<IApplication?> e)
    {
        _workbench.ShowCursorPosition();
        // Warnings can be logged from any thread, so they're collected here rather than pushed.
        foreach (var warning in _log?.TakeWarnings() ?? [])
            _workbench.StatusBar.Bar.Record(warning, Severity.Error);
        // Picks up focus Terminal.Gui moved on its own, and any move that didn't land where it was asked to.
        Reconcile();
        _activeSymbolPicker?.Advance();
        if (_activeQuickInfo is not null && ReferenceEquals(_scopes.Top, _quickInfoScope) && !QuickInfoStillFits()) CloseQuickInfo();
        KeepCompletions();
        FollowWalkthroughWriting();
        if (_workbench.IsAssistantShowing)
        {
            ShowingAssistant();
            FollowEditor();
        }
        // Some isEnabled checks touch the disk, so not on every iteration.
        if (Environment.TickCount64 - _menuShownAt >= 250) ShowAvailableMenus();
    }

    private void OnEditorCursorMoved(object? sender, (IFileInfo File, int Row, int Column) e)
    {
        if (_suppressHistory) return;
        _history.Visit(new CursorLocation(e.File.FullName, e.Row, e.Column));
    }

    private void OnActiveTabChanged(object? sender, TuiCode.Editor.EditorTab? tab)
    {
        _find.OnActiveTabChanged();
        if (_suppressHistory || tab is null) return;
        _history.Visit(new CursorLocation(tab.File.FullName, tab.CursorRow, tab.CursorColumn));
    }

    internal IBrowser Browser { get; set; }

    private string? LinkUnderCursor() =>
        _workbench.Editor.Group.ActiveTab?.CursorLine is { } line ? Links.At(line.Text, line.Column) : null;

    private void FollowLink()
    {
        if (_workbench.Editor.Group.ActiveTab is not { } tab || LinkUnderCursor() is not { } url) return;
        if (_environment.IsOverSsh)
        {
            if (tab.CopyText(url) is CopyOutcome.Failed(var reason)) _workbench.StatusBar.ShowMessage($"Couldn't copy the link: {reason}", Severity.Error);
            else _workbench.StatusBar.ShowMessage($"Copied {url} (no browser over SSH)");
        }
        else if (Browser.Open(url) is { } failure) _workbench.StatusBar.ShowMessage($"Couldn't open the link: {failure}", Severity.Error);
        else _workbench.StatusBar.ShowMessage($"Opened {url}");
    }

    private bool CanLinkLine() => Group.ActiveTab is not null || Group.ActiveDiffTab is { Diff.Rows.Count: > 0 };

    /// <summary>Copies or opens a GitHub permalink to the lines under the cursor (#623).</summary>
    private void LinkLine(bool open)
    {
        if (LineToLink() is not var (target, fileSystem, copier)) return;
        var built = Task.Run(() => Permalinks.BuildAsync(_git, fileSystem, target));
        WhenDone(built, () =>
        {
            var link = built.Result;
            if (link.Url is not { } url)
                _workbench.StatusBar.ShowMessage(link.Message);
            else if (open && !_environment.IsOverSsh)
            {
                if (Browser.Open(url) is { } failure) _workbench.StatusBar.ShowMessage($"Couldn't open the link: {failure}", Severity.Error);
                else _workbench.StatusBar.ShowMessage($"Opened {link.Message}");
            }
            else if ((copier?.CopyText(url) ?? CopyToClipboard(url)) is CopyOutcome.Failed(var reason))
                _workbench.StatusBar.ShowMessage($"Couldn't copy the link: {reason}", Severity.Error);
            else
                _workbench.StatusBar.ShowMessage($"Copied {link.Message}{(open ? " (no browser over SSH)" : "")}");
        });
    }

    /// <summary>The active file tab's selection or cursor line; on a diff, the current row's right side, or its left on a left-only row.</summary>
    private (PermalinkTarget Target, IFileSystem FileSystem, EditorTab? Copier)? LineToLink()
    {
        if (Group.ActiveTab is { } tab)
        {
            var (first, last) = tab.SelectedRows ?? (tab.CursorRow, tab.CursorRow);
            return (new PermalinkTarget(tab.File.FullName, tab.Lines, first, last), tab.File.FileSystem, tab);
        }
        if (Group.ActiveDiffTab is not { Diff.Rows.Count: > 0 } diff) return null;

        var row = diff.Diff.Rows[Math.Clamp(diff.CurrentDiffRow, 0, diff.Diff.Rows.Count - 1)];
        var (origin, lines, line) = row switch
        {
            { Right: { } right } when !diff.IsDeleted => (diff.RightOrigin, diff.RightLines, right),
            { Left: { } left } => (diff.LeftOrigin, diff.LeftLines, left),
            _ => (null, [], -1),
        };
        if (line < 0) return null;
        origin ??= new DiffSideOrigin(diff.File.FullName);
        return (new PermalinkTarget(origin.FilePath, lines, line, line, origin.Revision, origin.RepoPath), diff.File.FileSystem, diff.Source);
    }

    internal const string TutorialsUrl = "https://www.youtube.com/playlist?list=PLGokw8JfNpWE";

    internal Func<string, CopyOutcome> CopyToClipboard { get; set; }

    private void WatchTutorials()
    {
        if (_environment.IsOverSsh)
        {
            if (CopyToClipboard(TutorialsUrl) is CopyOutcome.Failed(var reason)) _workbench.StatusBar.ShowMessage($"Couldn't copy the link: {reason}", Severity.Error);
            else _workbench.StatusBar.ShowMessage("Copied the tutorials link (no browser over SSH)");
        }
        else if (Browser.Open(TutorialsUrl) is { } failure) _workbench.StatusBar.ShowMessage($"Couldn't open the link: {failure}", Severity.Error);
        else _workbench.StatusBar.ShowMessage("Opened TuiCode tutorials in your browser");
    }

    internal const string SettingsErrorMessage = "TuiCode.settings.json has an error, so defaults are in use. sl shows the log";

    private void ShowLog()
    {
        if (_log is null) return;
        _log.Start();
        _workbench.OpenFile(_log.File);
    }

    private void ShowMessages()
    {
        if (_activeMessages is not null) return;
        var view = new MessagesDialog(_workbench.StatusBar.Bar);
        _activeMessages = view;
        HostedDialog.Show(_workbench, _scopes, view, () =>
        {
            _activeMessages = null;
            FocusCallingRegion();
        });
        view.List.SetFocus();
    }

    private void NavigateBack()
    {
        if (!_history.CanGoBack) _workbench.StatusBar.ShowMessage("No previous cursor position");
        else GoToHistory(_history.GoBack());
    }

    private void NavigateForward()
    {
        if (!_history.CanGoForward) _workbench.StatusBar.ShowMessage("No next cursor position");
        else GoToHistory(_history.GoForward());
    }

    private void GoToHistory(CursorLocation? target)
    {
        if (target is not { } loc) return;

        // Reconstruct the file from any currently-open tab's filesystem; navigating back to a
        // closed file reopens it (browser-style). A deleted file is silently skipped.
        var fileSystem = _workbench.Editor.Group.ActiveTab?.File.FileSystem;
        if (fileSystem is null) return;
        var file = fileSystem.FileInfo.New(loc.FilePath);
        if (!file.Exists) return;

        _suppressHistory = true;
        try
        {
            var tab = _workbench.Editor.Open(file);
            tab.MoveCursor(loc.Row, loc.Column);
            tab.RevealLines(loc.Row, loc.Row);
            MoveFocus(FocusRegion.Editor);
        }
        finally { _suppressHistory = false; }
    }

    private void OpenFileOrFolder()
    {
        if (_activePathPicker is not null) return;
        var start = _workbench.Sidebar.Explorer.Root ?? CurrentDirectory();
        var picker = new PathPicker("Open", PathKind.File, start.FullName, Home, useFolder: "Open this folder");
        ShowPathPicker(picker, start.FileSystem, (row, fileSystem) =>
        {
            if (row.Kind == PathRowKind.Folder)
                _workbench.OpenFolder(fileSystem.DirectoryInfo.New(row.FullPath));
            else
                _workbench.OpenFile(fileSystem.FileInfo.New(row.FullPath));
        });
    }

    // With no folder open (#451), the folder tuicode was started from.
    private IDirectoryInfo CurrentDirectory()
    {
        var fileSystem = _workbench.Editor.Group.ActiveTab?.File.FileSystem ?? new FileSystem();
        return fileSystem.DirectoryInfo.New(fileSystem.Directory.GetCurrentDirectory());
    }

    private string Home => _environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private void ShowPathPicker(PathPicker picker, IFileSystem fileSystem, Action<PathRow, IFileSystem> picked)
    {
        _activePathPicker = picker;
        void ShowIcons(object? sender, EventArgs e) => picker.Icon = _icons is { } icons ? row => Icon(icons, row)?.Glyph : null;
        ShowIcons(null, EventArgs.Empty);
        if (_icons is not null) _icons.Changed += ShowIcons;
        HostedDialog.Show(_workbench, _scopes, picker, () =>
        {
            if (_icons is not null) _icons.Changed -= ShowIcons;
            _activePathPicker = null;
            FocusCallingRegion();
            if (picker.Confirmed && picker.Chosen is { } row) picked(row, fileSystem);
        });
        picker.FilterField.SetFocus();
    }

    private static FileIcon? Icon(FileIcons icons, PathRow row) => row.Kind switch
    {
        PathRowKind.File or PathRowKind.NewFile => icons.ForFile(Path.GetFileName(row.FullPath)),
        _ => icons.ForDirectory(false),
    };

    private void OpenNewFile()
    {
        if (_activePathPicker is not null) return;
        var start = NewFileFolder();
        var picker = new PathPicker("New file", PathKind.NewFile, start.FullName, Home);
        picker.ConfirmReplace = row =>
        {
            ConfirmReplace(picker, row);
            return false;
        };
        ShowPathPicker(picker, start.FileSystem, (row, fileSystem) => CreateFile(fileSystem, row.FullPath));
    }

    // The library's own confirm needs a running shell.
    private void ConfirmReplace(PathPicker picker, PathRow row)
    {
        if (_activeConfirm is not null) return;
        var shown = HomePath.Show(row.FullPath, picker.Home);
        _activeConfirm = HostedConfirm.Show(_workbench, _scopes, "Replace file",
            $"{shown} is already there.\nReplace it? This can't be undone.", [PathPicker.ReplaceAction], chosen =>
            {
                _activeConfirm = null;
                if (chosen is not null && ReferenceEquals(_activePathPicker, picker))
                    picker.Choose(row);
                else
                    picker.FilterField.SetFocus();
            });
    }

    private IDirectoryInfo NewFileFolder()
    {
        var explorer = _workbench.Sidebar.Explorer;
        if (ExplorerIsContext && explorer.NewEntryTarget() is { } selected) return selected;
        if (_workbench.Editor.Group.ActiveTab?.File.Directory is { Exists: true } folder) return folder;
        return explorer.NewEntryTarget() ?? CurrentDirectory();
    }

    private void CreateFile(IFileSystem fileSystem, string path)
    {
        try
        {
            fileSystem.File.Create(path).Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _workbench.StatusBar.ShowMessage($"Can't create {Path.GetFileName(path)}: {ex.Message}", Severity.Error);
            return;
        }
        _workbench.Sidebar.Explorer.Refresh();
        _workbench.OpenFile(fileSystem.FileInfo.New(path));
    }

    private void OpenNewFolder()
    {
        if (_activePathPrompt is not null) return;
        var explorer = _workbench.Sidebar.Explorer;
        if (explorer.Root is null) return;

        var view = new PathPromptView("New folder", "Path (relative to root)", explorer.NewEntryPrefill(), "Create");
        view.Submitted += (_, relativePath) =>
        {
            try
            {
                explorer.Create(FilePaths.IsDirectoryPath(relativePath) ? relativePath : relativePath + "/");
                view.Finish();
                _workbench.Sidebar.ShowTab(SidebarTab.Explorer);
                FocusSidebar();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                view.ShowError(ex.Message);
            }
        };

        ShowPathPrompt(view);
    }

    private void OpenRename()
    {
        if (_activePathPrompt is not null) return;
        var fromExplorer = ExplorerIsContext;
        if (FileCommandTarget(fromExplorer, "renamed") is not { } item) return;

        var view = new PathPromptView("Move or Rename", "Path (relative to root)", _workbench.Sidebar.Explorer.RelativePath(item), "Move");
        view.SelectName(item is IDirectoryInfo);
        view.Submitted += (_, relativePath) =>
        {
            try
            {
                var moved = _workbench.Move(item, relativePath);
                _history.Rebase(item.FullName, moved.FullName);
                view.Finish();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                view.ShowError(ex.Message);
            }
        };

        ShowPathPrompt(view, () => { if (fromExplorer) FocusSidebar(); });
    }

    private void RefreshExplorer()
    {
        _workbench.Sidebar.Explorer.Refresh();
        if (ExplorerIsContext) FocusSidebar();
    }

    private void CutEntry()
    {
        var fromExplorer = ExplorerIsContext;
        if (FileCommandTarget(fromExplorer, "cut") is not { } item) return;
        _workbench.Sidebar.Explorer.Cut(item);
        _cutMessage = _workbench.StatusBar.ShowMessage(CutMessage(item));
        if (fromExplorer) FocusSidebar();
    }

    private static string CutMessage(IFileSystemInfo item) => $"Cut: {item.FullName}";

    private void PasteEntry()
    {
        var explorer = _workbench.Sidebar.Explorer;
        if (explorer.PendingCut is not { } item) return;
        var fromExplorer = ExplorerIsContext;
        var target = fromExplorer ? explorer.SelectedObject : _workbench.Editor.Group.ActiveTab?.File;
        try
        {
            var moved = _workbench.Move(item, explorer.PastePath(target)!);
            explorer.ClearCut();
            if (!ReferenceEquals(moved, item))
            {
                _history.Rebase(item.FullName, moved.FullName);
                _workbench.StatusBar.ShowMessage($"Moved: {moved.FullName}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _workbench.StatusBar.ShowMessage(ex.Message, Severity.Error);
        }
        if (fromExplorer) FocusSidebar();
    }

    private void ShowPathPrompt(PathPromptView view, Action? closed = null)
    {
        _activePathPrompt = view;
        HostedDialog.Show(_workbench, _scopes, view, () =>
        {
            _activePathPrompt = null;
            FocusCallingRegion();
            closed?.Invoke();
        });
        view.FocusInput();
    }

    // Ctrl+S never overwrites someone else's newer file without asking (#267), clean tab or not: a clean
    // buffer is still older than what's on disk, and writing it loses their work just the same. A file that
    // has gone is no such file, so a ⊘ tab writes it straight back with nothing to ask about (#271).
    private void SaveActiveEditor()
    {
        if (_workbench.Editor.Group.ActiveTab is { DiskNow: DiskState.Changed } tab)
            ConfirmOverwrite(tab);
        else
            _workbench.Editor.Save();
    }

    // Only the first file that changed on disk gets the prompt; the rest stay dirty for the next Save all.
    private void SaveAll()
    {
        EditorTab? conflict = null;
        var saved = 0;
        foreach (var tab in _workbench.Editor.Groups.Tabs.Where(t => t.IsDirty))
        {
            if (tab.DiskNow == DiskState.Changed)
            {
                conflict ??= tab;
                continue;
            }
            tab.Save();
            saved++;
        }

        if (saved > 0)
            _workbench.StatusBar.ShowMessage($"Saved {saved} {Plural.Of(saved, "file")}");
        else if (conflict is null)
            _workbench.StatusBar.ShowMessage("No unsaved changes");
        if (conflict is not null) ConfirmOverwrite(conflict);
    }

    private void CloseActiveEditor()
    {
        if (_activeConfirm is not null) return;
        var group = _workbench.Editor.Group;
        if (group.ActiveTab is not { IsDirty: true } tab)
        {
            group.CloseActive();
            return;
        }

        Confirm("Unsaved changes",
            $"Save changes to '{tab.File.Name}' before closing?\nYour changes will be lost if you don't save them.",
            [Main("Save", ButtonKind.Primary, () => SaveAndClose(tab)), DontSave(() => CloseEditor(tab))]);
    }

    private void SaveAndClose(EditorTab tab)
    {
        if (tab.DiskNow == DiskState.Changed)
        {
            ConfirmOverwrite(tab, () => CloseEditor(tab));
            return;
        }
        tab.Save();
        CloseEditor(tab);
    }

    private void CloseEditor(EditorTab tab) => _workbench.Editor.Groups.Holding(tab)?.CloseEditor(tab);

    internal ShellSuspend ShellSuspend { get; set; }

    private void SuspendToShell()
    {
        var driver = _app.Driver;
        var modes = new TerminalModes(
            driver?.KittyKeyboardCapabilities is { IsSupported: true } ? EscSeqUtils.KittyKeyboardRequestedFlags : KittyKeyboardFlags.None,
            _terminalCursors.IsSupported,
            driver?.GetCursor().Style ?? CursorStyle.Default,
            _cursorColour);
        if (ShellSuspend.Run(modes) is { } refusal)
        {
            _workbench.StatusBar.ShowMessage(refusal);
            return;
        }
        _terminalCursors.Forget();
        _app.ClearScreenNextIteration = true;
        _app.LayoutAndDraw(forceRedraw: true);
    }

    private void Quit() => AskToSaveDirtyTabs("Save them before quitting?", () =>
    {
        _workbench.UnsavedEdits?.DiscardAll();
        _app.RequestStop();
    });

    private PosixSignalRegistration[] _terminating = [];

    // The buffers can only be read on the UI thread; the signal then takes its default course and ends the process.
    internal void KeepUnsavedEdits(PosixSignalContext? context)
    {
        var kept = new ManualResetEventSlim();
        _app.Invoke(() =>
        {
            _workbench.UnsavedEdits?.Flush();
            kept.Set();
        });
        kept.Wait(TimeSpan.FromSeconds(2));
    }

    private void AskBeforeSwitchingFolder(Action open) =>
        AskToSaveDirtyTabs("Save them before opening another folder?", open);

    private void CloseOtherTabs() =>
        AskToSave(() => [.. Group.Others.OfType<EditorTab>().Where(t => t.IsDirty)], "Save them before closing?", _workbench.CloseOtherTabs);

    private void CloseAllTabs() => AskToSave(DirtyTabs, "Save them before closing?", _workbench.CloseAllTabs);

    private void AskToSaveDirtyTabs(string question, Action proceed) => AskToSave(DirtyTabs, question, proceed);

    private void AskToSave(Func<List<EditorTab>> dirtyTabs, string question, Action proceed)
    {
        if (_activeConfirm is not null) return;
        var dirty = dirtyTabs();
        if (dirty.Count == 0)
        {
            proceed();
            return;
        }

        Confirm("Unsaved changes", UnsavedChanges([.. dirty.Select(t => t.File.Name)], question),
            [Main("Save all", ButtonKind.Primary, () => SaveAllThen(dirtyTabs, proceed)), DontSave(proceed)]);
    }

    internal static string UnsavedChanges(IReadOnlyList<string> names, string question)
    {
        const int listed = 4;
        var shown = string.Join(", ", names.Take(listed));
        if (names.Count > listed) shown += $" and {names.Count - listed} more";
        return string.Join('\n',
            names.Count == 1 ? "1 open file has unsaved changes:" : $"{names.Count} open files have unsaved changes:",
            shown,
            question);
    }

    private void SaveAllThen(Func<List<EditorTab>> dirtyTabs, Action proceed)
    {
        EditorTab? conflict = null;
        foreach (var tab in dirtyTabs())
        {
            if (tab.DiskNow == DiskState.Changed)
            {
                conflict ??= tab;
                continue;
            }
            try
            {
                tab.Save();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _workbench.StatusBar.ShowMessage(ex.Message, Severity.Error);
            }
        }

        if (conflict is not null)
            ConfirmOverwrite(conflict, () => ProceedIfAllSaved(dirtyTabs, proceed));
        else
            ProceedIfAllSaved(dirtyTabs, proceed);
    }

    private static void ProceedIfAllSaved(Func<List<EditorTab>> dirtyTabs, Action proceed)
    {
        if (dirtyTabs().Count == 0) proceed();
    }

    private List<EditorTab> DirtyTabs() => [.. _workbench.Editor.Groups.Tabs.Where(t => t.IsDirty)];

    private void ConfirmOverwrite(EditorTab tab, Action? afterOverwrite = null)
    {
        if (_activeConfirm is not null) return;

        var message = string.Join('\n',
            $"'{tab.File.Name}' changed on disk since you opened it.",
            tab.IsDirty ? "This tab has unsaved changes." : "Saving puts this tab's older text back.",
            "What would you like to do?");

        // Compare leads: it's the only way out that decides nothing. Then take mine, then take theirs (#270).
        // Compare is the diff `cts` opens — the buffer against what's on disk now.
        Confirm("File changed on disk", message,
        [
            Main("Compare", ButtonKind.Primary, CompareToSaved),
            Danger("Overwrite", Key.O, () =>
            {
                tab.Save();
                afterOverwrite?.Invoke();
            }),
            Danger("Reload", Key.R, () => _diskChanges.Reload(tab)),
        ]);
    }

    private void ReloadFromDisk()
    {
        if (_activeConfirm is not null) return;
        if (_workbench.Editor.Group.ActiveTab is not { } tab) return;
        if (tab.DiskNow == DiskState.Gone)
        {
            _workbench.StatusBar.ShowMessage($"{tab.File.Name} no longer exists on disk — nothing to reload");
            return;
        }
        if (!tab.IsDirty)
        {
            Reload();
            return;
        }

        Confirm("Reload from disk",
            $"Reload '{tab.File.Name}' from disk?\nYour unsaved changes will be lost.",
            [Main("Reload", ButtonKind.Danger, Reload)]);

        void Reload() => _workbench.StatusBar.ShowMessage(_diskChanges.Reload(tab, evenIfUnchanged: true)
            ? $"⟳ Reloaded {tab.File.Name} from disk"
            : $"{tab.File.Name} no longer exists on disk — nothing to reload");
    }

    private void ConfirmTrash()
    {
        if (_activeConfirm is not null) return;
        var fromExplorer = ExplorerIsContext;
        if (FileCommandTarget(fromExplorer, "deleted") is not { } item) return;

        var message = DeleteMessage(item,
            item is IDirectoryInfo ? $"Delete '{item.Name}' and its contents?" : $"Delete '{item.Name}'?",
            $"You can restore it from the {_trash.Name}.");
        ShowDeleteConfirm("Delete", message, "Delete", fromExplorer, () =>
        {
            try
            {
                _workbench.Trash(item, _trash);
                _history.Forget(item.FullName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ConfirmDeleteAfterTrashFailed(item, ex.Message, fromExplorer);
            }
        });
    }

    private void ConfirmDeleteAfterTrashFailed(IFileSystemInfo item, string reason, bool fromExplorer)
    {
        var message = string.Join('\n',
            $"Couldn't move '{item.Name}' to the {_trash.Name}:",
            reason,
            "Delete it permanently instead? This can't be undone.");
        ShowDeleteConfirm("Delete", message, "Delete permanently", fromExplorer, () => DeletePermanently(item));
    }

    private void ConfirmDeletePermanently()
    {
        if (_activeConfirm is not null) return;
        var fromExplorer = ExplorerIsContext;
        if (FileCommandTarget(fromExplorer, "deleted") is not { } item) return;

        var message = DeleteMessage(item,
            item is IDirectoryInfo ? $"Permanently delete '{item.Name}' and its contents?" : $"Permanently delete '{item.Name}'?",
            "This action is irreversible!");
        ShowDeleteConfirm("Delete permanently", message, "Delete", fromExplorer, () => DeletePermanently(item));
    }

    private void DeletePermanently(IFileSystemInfo item)
    {
        try
        {
            _workbench.Delete(item);
            _history.Forget(item.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _workbench.StatusBar.ShowMessage(ex.Message, Severity.Error);
        }
    }

    private string DeleteMessage(IFileSystemInfo item, string question, string consequence)
    {
        var unsaved = _workbench.Editor.Groups.TabsUnder(item.FullName).Count(t => t.IsDirty);
        return string.Join('\n', new[]
        {
            question,
            unsaved switch
            {
                0 => null,
                1 => "1 open file has unsaved changes, which will be lost.",
                _ => $"{unsaved} open files have unsaved changes, which will be lost.",
            },
            consequence,
        }.OfType<string>());
    }

    private void ShowDeleteConfirm(string title, string message, string choice, bool fromExplorer, Action delete) =>
        Confirm(title, message,
            [Main(choice, ButtonKind.Danger, () =>
            {
                delete();
                if (fromExplorer && _activeConfirm is null) FocusSidebar();
            })],
            cancelled: () =>
            {
                if (fromExplorer) FocusSidebar();
            });

    private sealed record Choice(ConfirmAction Action, Action Run);

    private static Choice Main(string label, ButtonKind kind, Action run) => new(new(label, kind, HostedConfirm.MainKey), run);

    private static Choice Danger(string label, Key key, Action run) => new(new(label, ButtonKind.Danger, key), run);

    private static Choice DontSave(Action run) => Danger("Don't save", Key.D, run);

    // Every way out runs only once the modal has closed: removing a focused modal hands focus back into the
    // editor group, and a Tabs switches Value to whichever tab takes focus, so a diff opened first wouldn't
    // stay the active one (#191).
    private void Confirm(string title, string message, Choice[] choices, Action? cancelled = null, string cancel = "Cancel") =>
        _activeConfirm = HostedConfirm.Show(_workbench, _scopes, title, message, [.. choices.Select(c => c.Action)], chosen =>
        {
            _activeConfirm = null;
            FocusCallingRegion();
            if (chosen is null) cancelled?.Invoke();
            else choices.First(c => c.Action == chosen).Run();
        }, cancel);

    private bool ExplorerIsContext => _launchedFromExplorer || _workbench.Sidebar.Explorer.HasFocus;

    // The explorer's selection when it has (or the launcher came from) focus, otherwise the active tab's file.
    private IFileSystemInfo? FileCommandTarget(bool fromExplorer, string verb)
    {
        var explorer = _workbench.Sidebar.Explorer;
        var item = fromExplorer ? explorer.SelectedObject : _workbench.Editor.Group.ActiveTab?.File;
        if (item is null || explorer.Root is null) return null;
        if (!explorer.IsRoot(item)) return item;
        _workbench.StatusBar.ShowMessage($"The workspace root can't be {verb}.");
        return null;
    }

    /// <summary>AI assistance (<c>ai</c>, #566): opens the tab about the selection, or the lines around the cursor, with the question box focused; hides it if it's showing.</summary>
    private void AskAssistant()
    {
        if (_workbench.IsAssistantShowing)
        {
            _workbench.ShowAssistant(false);
            return;
        }
        OpenAssistant();
    }

    /// <summary>Focus AI assistance (<c>fi</c>, #657): like <c>ai</c>, but on a showing tab it focuses the question box rather than hiding it.</summary>
    private void FocusAssistant()
    {
        if (!_workbench.IsAssistantShowing)
        {
            OpenAssistant();
            return;
        }
        if (_workbench.Assistant.InputHasFocus) return;
        FollowEditor(reread: true);
        MoveFocus(FocusRegion.Assistant);
    }

    private void OpenAssistant()
    {
        var agent = AgentPresets.Resolve(_settings.Assistant);
        if (_assistant is null || agent is null || !CommandInstalled(agent.Program))
        {
            var missing = agent is null ? "No AI agent is set up" : $"No AI agent found: {agent.Program} isn't on PATH";
            _workbench.StatusBar.ShowMessage($"{missing}. Choose one in Settings › AI Assistance ({CommandMnemonics.For(CommandIds.OpenSettings)})");
            return;
        }
        _assistant.Configure(agent);
        FollowEditor(reread: true);
        _workbench.ShowAssistant(true);
        MoveFocus(FocusRegion.Assistant);
        StartAssistant();
    }

    /// <summary>Points the About line at the active editor's selection, or the lines around its cursor (#642).</summary>
    private void FollowEditor(bool reread = false)
    {
        if (_workbench.Editor.Group.ActiveWalkthroughTab is { } walkthrough)
        {
            FollowWalkthrough(walkthrough, reread);
            return;
        }
        if (_followedWalk != default) reread = true;
        _followedWalk = default;
        var tab = _workbench.Editor.Group.ActiveTab;
        var at = (tab, tab?.SelectedRows, tab?.CursorRow);
        if (!reread && at == _followed) return;
        _followed = at;
        _askContext = tab is null ? null : AskContext.Of(tab.File.FullName, AssistantRoot(), tab.Lines, tab.SelectedRows, tab.CursorRow);
        _workbench.Assistant.ShowContext(_askContext?.Label);
    }

    private (TuiCode.Editor.EditorTab?, (int, int)?, int?) _followed;

    private string? AssistantRoot() =>
        _workbench.Sidebar.Explorer.Root?.FullName ?? _workbench.Editor.Group.ActiveTab?.File.DirectoryName;

    // Showing the tab starts the agent once per folder and agent, so its last conversation is there to read.
    private void ShowingAssistant()
    {
        var showing = (AssistantRoot(), _assistant?.Agent);
        if (showing == _assistantShown) return;
        _assistantShown = showing;
        StartAssistant();
    }

    private (string?, AgentSpec?) _assistantShown;

    // Follows the open folder, and starts the agent there, reopening its last conversation.
    private void StartAssistant()
    {
        if (_assistant is null || AssistantRoot() is not { } root) return;
        _assistant.OpenFolder(root);
        if (_assistant.Agent is { } agent && !_assistant.IsStarting && CommandInstalled(agent.Program))
            _ = _assistant.EnsureStartedAsync().ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
    }

    private void SendQuestion()
    {
        var view = _workbench.Assistant;
        var question = view.Question.Trim();
        if (_assistant is null || question.Length == 0 || _assistant.IsAnswering) return;
        FollowEditor(reread: true);
        _assistant.Ask(question, _askContext);
        view.Question = "";
    }

    private void ToggleToolCalls()
    {
        var view = _workbench.Assistant;
        view.Chat.ShowToolCallsInFull(!view.Conversation.ToolCallsInFull);
        ShowAssistant();
    }

    // The setting is what a conversation starts with; changing it in Settings shows the chat that way too.
    private void ApplyToolCallsSetting()
    {
        var view = _workbench.Assistant;
        var inFull = _settings.Assistant.ToolCallsInFull;
        if (view.Conversation.StartsInFull == inFull) return;
        view.Conversation.StartsInFull = inFull;
        view.Chat.ShowToolCallsInFull(inFull);
        ShowAssistant();
    }

    private void ClearConversation()
    {
        _assistant?.Clear();
        FollowEditor(reread: true);
    }

    private void ShowAssistant()
    {
        var view = _workbench.Assistant;
        var agent = _assistant?.Agent;
        var root = AssistantRoot() is { } folder ? FolderPath.Shorten(folder, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) : "no folder";
        view.ShowHeader(agent is null
            ? "No agent: choose one in Settings › AI Assistance"
            : $"{(_assistant!.IsStarting ? "◌" : "●")} {agent.Name} · {root}");
        view.Refresh();
        var answering = _assistant?.IsAnswering == true;
        if (answering == _answering) return;
        _answering = answering;
        if (answering) _answeringMessage = _workbench.StatusBar.ShowNews(AnsweringMessage);
        else _workbench.StatusBar.Withdraw(_answeringMessage);
    }

    private const string AnsweringMessage = "AI assistance: answering…";

    private IReadOnlyList<string>? OpenBufferLines(string path) =>
        _workbench.Editor.Groups.Tabs.FirstOrDefault(t => t.File.FullName == path)?.Lines;

    private bool WriteAgentText(string path, string content)
    {
        if (_workbench.Editor.Groups.Tabs.FirstOrDefault(t => t.File.FullName == path) is not { } tab) return false;
        if (tab.ReadOnly) throw new UnauthorizedAccessException(DecompiledFiles.Refusal);
        tab.ReplaceLines(0, tab.Lines.Count, content.Replace("\r\n", "\n").Split('\n'));
        tab.Save();
        return true;
    }

    // Show the sidebar and focus its active tab: the explorer tree, or the search query input.
    private void FocusSidebar()
    {
        if (!_workbench.IsSidebarVisible)
            _workbench.SetSidebarVisible(true);
        MoveFocus(SidebarRegion(_workbench.Sidebar.ActiveTab));
    }

    private static FocusRegion SidebarRegion(SidebarTab tab) => tab switch
    {
        SidebarTab.Find => FocusRegion.Find,
        SidebarTab.Usages => FocusRegion.Usages,
        SidebarTab.Review => FocusRegion.Review,
        _ => FocusRegion.Explorer,
    };

    private static int CountLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return 1;
        var n = 1;
        foreach (var ch in text) if (ch == '\n') n++;
        // A trailing newline shouldn't add a phantom empty line for the user-facing range.
        if (text.EndsWith('\n')) n--;
        return Math.Max(1, n);
    }

    private void OpenHelp()
    {
        if (_activeHelp is not null) return;

        var view = new KeysDialog(HelpSheet.For(PlaceHelp(), _commands, _keybindings, CanRunNow), _workbench.Viewport.Size);
        view.Closed += (_, _) => CloseHelp(view);
        _activeHelp = view;
        _helpScope = new LibraryScope(view.Scope);
        _workbench.Add(view);
        _scopes.Push(_helpScope);
        view.SetFocus();
    }

    // With no file tab, Ctrl+F and Ctrl+H open the Find pane, which Find globally and Replace globally already list.
    private bool CanRunNow(string id) => _commands.IsEnabled(id) && id switch
    {
        CommandIds.FindInFile => Group.ActiveTab is not null || Group.ActiveDiffTab is not null,
        CommandIds.ReplaceInFile => Group.ActiveTab is not null,
        _ => true,
    };

    private void CloseHelp(KeysDialog view)
    {
        if (!ReferenceEquals(_activeHelp, view)) return;
        _scopes.Pop(_helpScope!);
        _workbench.Remove(view);
        view.Dispose();
        _activeHelp = null;
        _helpScope = null;
        FocusCallingRegion();
    }

    private void OpenAbout()
    {
        if (_activeAbout is not null) return;

        var view = new AboutView(AppVersion.Current, _aboutImage);
        view.Closed += (_, _) => CloseAbout(view);
        _activeAbout = view;
        _workbench.Add(view);
        _scopes.Push(view.Scope);
        view.SetFocus();

        PresentAbout(view);
    }

    private void PresentAbout(AboutView view)
    {
        if (_app.Driver is not { } driver || AboutImageProtocol() is not { } protocol)
        {
            view.ShowLoading();
            return;
        }

        if (protocol == ImageProtocol.None)
        {
            view.ShowAsciiArt();
            return;
        }

        view.ShowLoading();
        // Measured on every open: the window may have moved to a screen with another scale since the last one.
        SixelProbe.MeasureCell(driver, cell => _app.Invoke(() =>
        {
            if (ReferenceEquals(_activeAbout, view)) view.ShowImage(ImageProtocols.Configure(driver, protocol, cell.Pixels));
        }));
    }

    internal ImageProtocol? AboutImageProtocol() =>
        _app.Driver is { } driver
            ? ImageProtocols.Choose(driver.KittyGraphicsSupport is { IsSupported: true },
                !string.IsNullOrEmpty(_environment.GetEnvironmentVariable("TMUX")), _sixelSupported)
            : ImageProtocol.None;

    private void CloseAbout(AboutView view)
    {
        if (!ReferenceEquals(_activeAbout, view)) return;
        _scopes.Pop(view.Scope);
        _workbench.Remove(view);
        view.Dispose();
        _activeAbout = null;
        FocusCallingRegion();
    }

    private void OpenDocumentInfo()
    {
        if (_activeDocumentInfo is not null) return;
        if (_workbench.Editor.Group.ActiveTab is not { } tab)
        {
            _workbench.StatusBar.ShowMessage("No file is open.");
            return;
        }

        var file = tab.File.FileSystem.FileInfo.New(tab.File.FullName);
        var grammar = tab.Grammar?.Name ?? Workbench.PlainTextName;
        var facts = DocumentInfoView.Facts(grammar, tab.LineEnding, tab.Format, file.Exists ? file.Length : null, tab.IsDirty);
        var view = new DocumentInfoView(WorkspacePath(tab.File), facts, tab.CountDocument(), tab.CountSelection());
        view.Closed += (_, _) => CloseDocumentInfo(view);
        _activeDocumentInfo = view;
        _workbench.Add(view);
        _scopes.Push(view.Scope);
        view.SetFocus();
    }

    private void CloseDocumentInfo(DocumentInfoView view)
    {
        if (!ReferenceEquals(_activeDocumentInfo, view)) return;
        _scopes.Pop(view.Scope);
        _workbench.Remove(view);
        view.Dispose();
        _activeDocumentInfo = null;
        FocusCallingRegion();
    }

    private void CompareToSaved()
    {
        var group = _workbench.Editor.Group;
        if ((group.ActiveTab ?? group.ActiveDiffTab?.Source) is not { } tab)
        {
            _workbench.StatusBar.ShowMessage("No file is open.");
            return;
        }
        if (!tab.File.FileSystem.File.Exists(tab.File.FullName))
        {
            _workbench.StatusBar.ShowMessage($"{tab.File.Name} has never been saved.");
            return;
        }
        if (group.CompareToSaved(tab) is null)
        {
            _workbench.StatusBar.ShowMessage("No changes against saved");
            return;
        }
        FocusEditorBody();
    }

    private void GoToChangeLine()
    {
        if (_workbench.Editor.Group.ActiveWalkthroughTab is { } walkthrough)
        {
            if (walkthrough.CurrentDraft is { } walkthroughDraft) OpenWalkthroughComment(walkthroughDraft.Path, walkthroughDraft.Line, walkthroughDraft);
            else if (walkthrough.Activate() is { } target) OpenWalkthroughLine(target);
            return;
        }
        if (_workbench.Editor.Group.ActiveDiffTab is not { } diff) return;
        // On a draft row (#188) Enter edits the draft, and on a thread row (#186) it reads the thread.
        if (diff.CurrentDraft is { } draft)
        {
            OpenComment(diff, draft.Path, draft.Line, draft);
            return;
        }
        if (diff.ToggleThread()) return;
        if (diff.Source is not { } tab)
        {
            _workbench.StatusBar.ShowMessage("Deleted in this branch");
            return;
        }
        var line = diff.CurrentBufferLine;
        var (first, last) = diff.CurrentChangeLines;
        _suppressHistory = true;
        try
        {
            _workbench.Editor.Open(tab.File);
            tab.MoveCursor(line, 0);
        }
        finally { _suppressHistory = false; }
        FocusEditorBody();
        // After the cursor, so TG's own minimal scroll doesn't get the last word (#287).
        tab.RevealLines(first, last);
        _history.Visit(new CursorLocation(tab.File.FullName, line, 0), explicitJump: true);
    }

    /// <summary>
    /// Puts the current change's left-hand lines back into the buffer (#245, #246). Nothing is written
    /// to disk: the tab goes dirty and one Ctrl+Z in the editor takes the whole revert back.
    /// </summary>
    private void RevertChange()
    {
        if (_workbench.Editor.Group.ActiveDiffTab is not { } diff) return;
        if (diff.IsDeleted)
        {
            RestoreDeleted(diff);
            return;
        }
        if (diff.RevertChange() is not { } lines)
        {
            _workbench.StatusBar.ShowMessage("No changes");
            return;
        }
        var undo = lines > LargeRevert ? " — Ctrl+Z to undo" : string.Empty;
        _workbench.StatusBar.ShowMessage($"Reverted {Plural.Count(lines, "line")} from {diff.LeftLabel}{undo}");
    }

    /// <summary>
    /// Throws away every change in the focused diff's file at once (#248). It confirms first — unlike a single
    /// revert it drops work that isn't on screen — and is still one buffer edit, with nothing written to disk.
    /// </summary>
    private void RevertAllChanges()
    {
        if (_activeConfirm is not null) return;
        if (_workbench.Editor.Group.ActiveDiffTab is not { } diff) return;
        if (diff.IsDeleted)
        {
            _workbench.StatusBar.ShowMessage($"{diff.File.Name} is deleted in this branch — use rc to restore it");
            return;
        }
        var changes = diff.ChangeCount;
        if (changes == 0)
        {
            _workbench.StatusBar.ShowMessage("No changes");
            return;
        }

        Confirm("Revert all changes",
            $"Revert all {Plural.Count(changes, "change")} in {diff.File.Name}?",
            [Main("Revert", ButtonKind.Danger, () =>
            {
                if (diff.RevertAll() is not { } reverted) return;
                _workbench.StatusBar.ShowMessage(
                    $"Reverted {Plural.Count(reverted, "change")} in {diff.File.Name} — Ctrl+Z to undo");
            })]);
    }

    /// <summary>
    /// Brings back a file this branch deleted (#247): its base version as an unsaved tab at that path. There's no
    /// buffer to revert into, so this is the file-level version of the same rule — nothing is written until Ctrl+S.
    /// </summary>
    private void RestoreDeleted(DiffTab diff)
    {
        _workbench.Editor.Groups.Restore(diff.File, diff.LeftLines);
        FocusEditorBody();
        _workbench.StatusBar.ShowMessage($"{diff.File.Name} restored — Ctrl+S to write it back");
    }

    private void CompareToRevision()
    {
        if (_activeRevisionPicker is not null) return;
        var group = _workbench.Editor.Group;
        if ((group.ActiveTab ?? group.ActiveDiffTab?.Source) is not { } tab)
        {
            _workbench.StatusBar.ShowMessage("No file is open.");
            return;
        }
        if (!tab.File.FileSystem.File.Exists(tab.File.FullName))
        {
            _workbench.StatusBar.ShowMessage($"{tab.File.Name} has never been saved.");
            return;
        }

        OpenRevisionPicker(tab);
    }

    private void GitBlame()
    {
        if (_activeBlame is not null) return;
        if (_workbench.Editor.Group.ActiveTab is not { } tab)
        {
            _workbench.StatusBar.ShowMessage("No file is open.");
            return;
        }
        var name = tab.File.Name;
        if (!tab.File.FileSystem.File.Exists(tab.File.FullName))
        {
            _workbench.StatusBar.ShowMessage($"{name} has never been saved.");
            return;
        }
        var lines = tab.Lines;
        var row = tab.CursorRow;
        // The row after a final line break has no line of its own for git to blame.
        if (row > 0 && row == lines.Count - 1 && lines[row].Length == 0)
        {
            _workbench.StatusBar.ShowMessage("Nothing to blame on the empty last line.");
            return;
        }

        var path = tab.File.FullName;
        var number = row + 1;
        var contents = tab.IsDirty ? string.Join(tab.LineEnding == LineEnding.CRLF ? "\r\n" : "\n", lines) : null;
        var root = Task.Run(() => _git.GetRepoRootAsync(path));
        WhenDone(root, () =>
        {
            if (root.Result.Error is { } error)
            {
                _workbench.StatusBar.ShowMessage(error, Severity.Error);
                return;
            }
            if (root.Result.Value is null)
            {
                _workbench.StatusBar.ShowMessage($"{name} isn't in a git repository.");
                return;
            }
            var blame = Task.Run(() => _git.BlameAsync(path, number, contents));
            WhenDone(blame, () =>
            {
                if (blame.Result.Error is { } failure)
                    _workbench.StatusBar.ShowMessage(failure, Severity.Error);
                else if (blame.Result.Value is not { } line)
                    _workbench.StatusBar.ShowMessage($"{name} isn't tracked by git.");
                else
                    OpenBlame(name, number, line, tab.File.FileSystem, root.Result.Value);
            });
        });
    }

    private void OpenBlame(string name, int number, GitBlameLine line, IFileSystem fileSystem, string repoRoot)
    {
        if (_activeBlame is not null) return;
        var view = new BlameView(name, number, line, Times);
        view.Closed += (_, _) => CloseBlame(view, refocus: true);
        view.OpenChange += (_, _) =>
        {
            CloseBlame(view, refocus: true);
            OpenIntroducingChange(fileSystem, repoRoot, line);
        };
        // Deferred: TG is still moving focus when it reports the loss.
        view.FocusLeft += (_, _) => _app.Invoke(() => CloseBlame(view, refocus: false));
        _activeBlame = view;
        _workbench.Add(view);
        _scopes.Push(view.Scope);
        view.SetFocus();
    }

    private void CloseBlame(BlameView view, bool refocus)
    {
        if (!ReferenceEquals(_activeBlame, view)) return;
        _activeBlame = null;
        _scopes.Pop(view.Scope);
        _workbench.Remove(view);
        view.Dispose();
        if (refocus) FocusCallingRegion();
    }

    /// <summary>The blamed line's file as its commit changed it (#331): the parent's version against the commit's.</summary>
    private void OpenIntroducingChange(IFileSystem fileSystem, string repoRoot, GitBlameLine line)
    {
        var after = Task.Run(() => _git.ShowRepoFileAsync(repoRoot, line.Path, line.Hash));
        var before = line.Previous is { } previous
            ? Task.Run(() => _git.ShowRepoFileAsync(repoRoot, previous.Path, previous.Hash))
            : Task.FromResult(GitResult<string?>.Success(null));
        var both = Task.WhenAll(after, before);
        WhenDone(both, () =>
        {
            if ((after.Result.Error ?? before.Result.Error) is { } error)
            {
                _workbench.StatusBar.ShowMessage(error, Severity.Error);
                return;
            }
            if (after.Result.Value is not { } text)
            {
                _workbench.StatusBar.ShowMessage($"{line.Path} isn't in {line.ShortHash}");
                return;
            }
            var file = fileSystem.FileInfo.New(fileSystem.Path.Combine(repoRoot, line.Path));
            var diff = _workbench.Editor.Group.CompareRevisions(file, $"{line.ShortHash}^",
                before.Result.Value is { } old ? DiffTab.SplitLines(old) : [], line.ShortHash, DiffTab.SplitLines(text));
            diff.LeftOrigin = line.Previous is { } parent ? new DiffSideOrigin(file.FullName, parent.Hash, parent.Path) : null;
            diff.RightOrigin = new DiffSideOrigin(file.FullName, line.Hash, line.Path);
            MoveFocus(FocusRegion.Diff);
        });
    }

    private void CompareToOtherFile()
    {
        if (_activePathPicker is not null) return;
        var group = _workbench.Editor.Group;
        if ((group.ActiveTab ?? group.ActiveDiffTab?.Source) is not { } tab)
        {
            _workbench.StatusBar.ShowMessage("No file is open.");
            return;
        }
        var start = tab.File.Directory is { Exists: true } folder ? folder : _workbench.Sidebar.Explorer.Root;
        if (start is null) return;

        var picker = new PathPicker($"Compare {tab.File.Name} to…", PathKind.File, start.FullName, Home);
        ShowPathPicker(picker, start.FileSystem, (row, fileSystem) => CompareTo(tab, fileSystem.FileInfo.New(row.FullPath)));
    }

    private void CompareTo(EditorTab tab, IFileInfo other)
    {
        if (string.Equals(other.FullName, tab.File.FullName, StringComparison.Ordinal))
        {
            _workbench.StatusBar.ShowMessage($"Can't compare {tab.File.Name} with itself");
            return;
        }
        try
        {
            if (_workbench.Editor.Group.Compare(tab, other.Name, () => DiffTab.ReadLines(other), other.FullName) is not { } diff)
                _workbench.StatusBar.ShowMessage($"No changes against {other.Name}");
            else
            {
                diff.LeftOrigin = new DiffSideOrigin(other.FullName);
                FocusEditorBody();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _workbench.StatusBar.ShowMessage($"Can't read {other.Name}: {ex.Message}", Severity.Error);
        }
    }

    private void OpenRevisionPicker(EditorTab tab)
    {
        if (_activeRevisionPicker is not null) return;
        var path = tab.File.FullName;
        var view = new RevisionPickerView(tab.File.Name);
        var lookingUp = false;
        IReadOnlyList<string>? lines = null;
        view.Comparing += (_, entry) =>
        {
            if (lookingUp) return;
            if (_workbench.Editor.Group.HasDiff(tab, entry.Revision))
            {
                view.Choose(entry);
                return;
            }
            lookingUp = true;
            var content = Task.Run(() => ReadRevisionAsync(tab.File.Name, path, entry.Revision));
            WhenDone(content, () =>
            {
                lookingUp = false;
                if (!ReferenceEquals(_activeRevisionPicker, view)) return;
                if (content.Result.Error is { } error)
                {
                    view.ShowError(error);
                    return;
                }
                lines = DiffTab.SplitLines(content.Result.Value);
                view.Choose(entry);
            });
        };

        _activeRevisionPicker = view;
        // Runs once the picker has gone, so the diff it focuses stays active (#191).
        HostedDialog.Show(_workbench, _scopes, view, () =>
        {
            _activeRevisionPicker = null;
            FocusCallingRegion();
            if (!view.Confirmed || view.Chosen is not { Revision: var revision }) return;
            var group = _workbench.Editor.Group;
            if (lines is null)
            {
                group.FocusDiff(tab, revision);
                FocusEditorBody();
            }
            else if (group.Compare(tab, revision, () => lines) is not { } diff)
                _workbench.StatusBar.ShowMessage($"No changes against {revision}");
            else
            {
                diff.LeftOrigin = new DiffSideOrigin(tab.File.FullName, revision);
                FocusEditorBody();
            }
        });
        view.FilterField.SetFocus();

        void Load()
        {
            view.ShowLoading();
            var root = Task.Run(() => _git.GetRepoRootAsync(path));
            var refs = Task.Run(() => _git.GetRefsAsync(path));
            var history = Task.Run(() => _git.GetFileHistoryAsync(path));
            WhenDone(Task.WhenAll(root, refs, history), () =>
            {
                if (!ReferenceEquals(_activeRevisionPicker, view)) return;
                if (root.Result.Value is null && root.Result.Error is null)
                    view.ShowLoadFailed($"{tab.File.Name} isn't in a git repository", null);
                else if ((root.Result.Error ?? refs.Result.Error ?? history.Result.Error) is { } error)
                    view.ShowLoadFailed(error, Load);
                else
                    view.Load(refs.Result.Value ?? [], history.Result.Value ?? []);
            });
        }
        Load();
    }

    // Scoped commands, not the view's own bindings: the tab header claims Left/Right first (#193).
    private void ScrollDiff(int direction, bool page = false)
    {
        _workbench.Editor.Group.ActiveDiffTab?.ScrollSideways(direction, page);
        _workbench.Editor.Group.ActiveWalkthroughTab?.ScrollSideways(direction, page);
    }

    private void ExtendLineSelection(int direction)
    {
        _workbench.Editor.Group.ActiveDiffTab?.ExtendSelection(direction);
        _workbench.Editor.Group.ActiveWalkthroughTab?.ExtendSelection(direction);
    }

    private void CopyLines()
    {
        var text = _workbench.Editor.Group.ActiveDiffTab?.SelectedText ?? _workbench.Editor.Group.ActiveWalkthroughTab?.SelectedText;
        if (string.IsNullOrEmpty(text))
        {
            _workbench.StatusBar.ShowMessage("Nothing to copy on this row");
            return;
        }
        _workbench.ShowCopy(CopyToClipboard(text));
    }

    private bool HasLineSelection() =>
        _workbench.Editor.Group.ActiveDiffTab?.Selection is not null || _workbench.Editor.Group.ActiveWalkthroughTab?.Selection is not null;

    private void ClearLineSelection()
    {
        _workbench.Editor.Group.ActiveDiffTab?.ClearSelection();
        _workbench.Editor.Group.ActiveWalkthroughTab?.ClearSelection();
    }

    private void MoveToChange(int direction)
    {
        if (_workbench.Editor.Group.ActiveWalkthroughTab is { } walkthrough)
        {
            if (!(direction > 0 ? walkthrough.NextChange() : walkthrough.PreviousChange()))
                _workbench.StatusBar.ShowMessage(direction > 0 ? "Last change in the walkthrough" : "First change in the walkthrough");
            return;
        }
        if (_workbench.Editor.Group.ActiveDiffTab is not { } diff) return;
        if (direction > 0 ? diff.NextChange() : diff.PreviousChange()) return;
        if (diff.History is not null) StepHistory(diff, direction);
        else StepReview(diff, direction);
    }

    /// <summary><c>Enter</c> in the History panel (#534): the commit's change to the file, with the keys on it.</summary>
    private void OpenHistoryCommit(GitFileCommit commit)
    {
        var view = _workbench.History;
        if (view.FilePath is not { } path || _fileHistory.RepoRoot is not { } root) return;
        var index = view.Commits.ToList().IndexOf(commit);
        if (index < 0) return;
        ShowHistoryDiff(new HistorySpot(path, root, view.Commits, index), skipUnchanged: false, _ => MoveFocus(FocusRegion.Diff));
    }

    /// <summary>
    /// Past a history diff's last (or first) change, moves on to the next older (or newer) commit, skipping any
    /// that left the text alone, and closes the diff it leaves. The panel's selection follows.
    /// </summary>
    private void StepHistory(DiffTab from, int direction)
    {
        var spot = from.History!;
        var view = _workbench.History;
        // The panel may have finished loading the history since this diff opened.
        var commits = view.FilePath == spot.Path && view.Commits.Count > spot.Commits.Count ? view.Commits : spot.Commits;
        Step(spot.Index + direction);

        void Step(int index)
        {
            if (index < 0 || index >= commits.Count)
            {
                _workbench.StatusBar.ShowMessage(direction > 0 ? "Oldest commit in the history" : "Newest commit in the history");
                return;
            }

            var at = index;
            ShowHistoryDiff(spot with { Commits = commits, Index = at }, skipUnchanged: true, diff =>
            {
                if (diff is null)
                {
                    Step(at + direction);
                    return;
                }
                if (direction > 0) diff.FirstChange();
                else diff.LastChange();
                if (!ReferenceEquals(diff, from)) _workbench.Editor.Group.CloseDiff(from);
                MoveFocus(FocusRegion.Diff);
            });
        }
    }

    /// <summary>
    /// Opens the commit's change to the file: its parent's version against its own, read by the paths the file had
    /// in each. With <paramref name="skipUnchanged"/>, a commit that left the text alone opens nothing and hands null on.
    /// </summary>
    private void ShowHistoryDiff(HistorySpot spot, bool skipUnchanged, Action<DiffTab?> then)
    {
        var commit = spot.Commit;
        var after = Task.Run(() => _git.ShowRepoFileAsync(spot.RepoRoot, commit.Path, commit.Hash));
        var before = commit.ParentPath is { } parentPath
            ? Task.Run(() => _git.ShowRepoFileAsync(spot.RepoRoot, parentPath, $"{commit.Hash}^"))
            : Task.FromResult(GitResult<string?>.Success(null));
        WhenDone(Task.WhenAll(after, before), () =>
        {
            if ((after.Result.Error ?? before.Result.Error) is { } error)
            {
                _workbench.StatusBar.ShowMessage(error, Severity.Error);
                return;
            }
            var left = before.Result.Value is { } old ? DiffTab.SplitLines(old) : [];
            var right = after.Result.Value is { } text ? DiffTab.SplitLines(text) : [];
            if (skipUnchanged && left.SequenceEqual(right, StringComparer.Ordinal))
            {
                then(null);
                return;
            }
            var fileSystem = _workbench.Sidebar.Explorer.Root?.FileSystem ?? new FileSystem();
            var diff = _workbench.Editor.Group.CompareRevisions(
                fileSystem.FileInfo.New(spot.Path), $"{commit.ShortHash}^", left, commit.ShortHash, right);
            diff.History = spot;
            diff.LeftOrigin = commit.ParentPath is { } parent ? new DiffSideOrigin(spot.Path, $"{commit.Hash}^", parent) : null;
            diff.RightOrigin = new DiffSideOrigin(spot.Path, commit.Hash, commit.Path);
            if (_workbench.History.FilePath == spot.Path) _workbench.History.Select(commit);
            then(diff);
        });
    }

    /// <summary>
    /// Past a review diff's last (or first) change, moves on to the next file the Review tab lists,
    /// skipping any with nothing to show, and closes the diff it leaves (#181). A diff opened any other way stays put.
    /// </summary>
    private void StepReview(DiffTab from, int direction)
    {
        var view = _workbench.Sidebar.Review;
        if (from.Review is not { } spot || view.Review is not { } review || review.MergeBase != spot.Key) return;

        var files = view.ChangedFiles;
        Step(spot.Index + direction);

        void Step(int index)
        {
            if (index < 0 || index >= files.Count)
            {
                _workbench.StatusBar.ShowMessage(direction > 0 ? "Last change in the review" : "First change in the review");
                return;
            }

            var at = index;
            ShowReviewDiff(review, files[at], at, files.Count, diff =>
            {
                if (diff is null)
                {
                    Step(at + direction);
                    return;
                }
                if (direction > 0) diff.FirstChange();
                else diff.LastChange();
                if (!ReferenceEquals(diff, from)) _workbench.Editor.Group.CloseDiff(from);
            });
        }
    }

    /// <summary>
    /// PR overview (<c>pro</c>): the Review tab's Overview button from anywhere. The review loads
    /// first when that tab hasn't been shown yet, so the mnemonic works from a cold start.
    /// </summary>
    private void ShowPullRequestOverview()
    {
        var review = _workbench.Sidebar.Review;
        if (review.Review is { PullRequest: not null } loaded)
        {
            OpenOverview(loaded);
            return;
        }
        WhenDone(review.Refresh(), () =>
        {
            if (review.Review is { PullRequest: not null } reloaded) OpenOverview(reloaded);
            else _workbench.StatusBar.ShowMessage("No pull request for this branch.");
        });
    }

    /// <summary>
    /// The PR's description and conversation in a read-only Overview tab (#185). It's fetched when the
    /// tab is opened, and whatever gh says instead is shown in the tab, where it can be read in full.
    /// </summary>
    private void OpenOverview(BranchReview review)
    {
        if (review.PullRequest is not { } pullRequest) return;

        var group = _workbench.Editor.Group;
        var fileSystem = _workbench.Sidebar.Explorer.Root?.FileSystem ?? new FileSystem();
        var title = PullRequestOverview.TitleOf(pullRequest.Number);
        var file = fileSystem.FileInfo.New(fileSystem.Path.Combine(review.RepoRoot, title));
        if (group.FocusDocument(file.FullName) is not null)
        {
            FocusEditorBody();
            return;
        }

        _workbench.StatusBar.ShowMessage($"Loading #{pullRequest.Number}…");
        var loading = Task.Run(() => _gitHub.GetConversationAsync(review.RepoRoot, pullRequest.Number));
        WhenDone(loading, () =>
        {
            var text = loading.Result.Error ?? PullRequestOverview.Build(loading.Result.Value, Times);
            group.OpenDocument(file, text);
            _workbench.StatusBar.ShowMessage(title);
            FocusEditorBody();
        });
    }

    /// <summary>A file's outdated threads (#186) in a document tab, since there's no line left to show them on.</summary>
    private void OpenOutdatedThreads(BranchReview review, ReviewOutdatedNode node)
    {
        if (review.PullRequest is not { } pullRequest) return;

        var group = _workbench.Editor.Group;
        var fileSystem = _workbench.Sidebar.Explorer.Root?.FileSystem ?? new FileSystem();
        var title = PullRequestOverview.OutdatedTitleOf(pullRequest.Number, node.Change.Path);
        // The path only identifies the tab, so it takes neither the separators nor the colon of the title.
        var name = $"#{pullRequest.Number} outdated {node.Change.Path.Replace('/', ' ')}";
        var file = fileSystem.FileInfo.New(fileSystem.Path.Combine(review.RepoRoot, name));
        group.OpenDocument(file, PullRequestOverview.BuildOutdated(pullRequest.Number, node.Change.Path, node.Threads, Times), title);
        FocusEditorBody();
    }

    /// <summary>Threads arrive after the diffs they belong on (#186), so the open ones are given those and their drafts (#188) when they do.</summary>
    private void ShowCommentsInOpenDiffs(BranchReview review)
    {
        OpenDrafts(review);
        var fileSystem = _workbench.Sidebar.Explorer.Root?.FileSystem ?? new FileSystem();
        foreach (var diff in _workbench.Editor.Groups.DiffTabs)
        {
            if (diff.Review is not { } spot || spot.Key != review.MergeBase) continue;
            var path = RepoPath(fileSystem, review.RepoRoot, diff.File);
            diff.ShowThreads(review.ThreadsOn(path));
            diff.ShowDrafts(Drafts.On(path));
        }
    }

    /// <summary>The drafts (#188) on the workspace's filesystem, so a mock one keeps a test off the real home directory.</summary>
    private DraftComments Drafts =>
        _draftComments ??= DraftComments.ForUser(_workbench.Sidebar.Explorer.Root?.FileSystem ?? new FileSystem());

    private void OpenDrafts(BranchReview review)
    {
        if (review.PullRequest is { } pullRequest) OpenDrafts(review.RepoRoot, pullRequest.Number);
    }

    /// <summary>Reads back the PR's drafts, and says at the foot of the Review tab how many there are.</summary>
    private void OpenDrafts(string repoRoot, int number)
    {
        Drafts.Open(repoRoot, number);
        _workbench.Sidebar.Review.ShowDraftReview(Drafts.Line);
    }

    private static string RepoPath(IFileSystem fileSystem, string repoRoot, IFileInfo file) =>
        fileSystem.Path.GetRelativePath(repoRoot, file.FullName).Replace('\\', '/');

    private void OpenReviewDiff(BranchReview review, GitChange change)
    {
        var files = _workbench.Sidebar.Review.ChangedFiles;
        var index = 0;
        while (index < files.Count && files[index].Path != change.Path) index++;
        ShowReviewDiff(review, change, index, files.Count, diff =>
        {
            if (diff is null) _workbench.StatusBar.ShowMessage($"No changes against {review.Base}");
        });
    }

    /// <summary>
    /// Opens the file and its diff against the review's base, then hands the diff — null when the
    /// buffer matches the base — to <paramref name="done"/>. A read error reports itself and calls nothing.
    /// A deleted file (#182) gets a diff with nothing on the right and no editor tab.
    /// </summary>
    private void ShowReviewDiff(BranchReview review, GitChange change, int index, int count, Action<DiffTab?> done)
    {
        var fs = _workbench.Sidebar.Explorer.Root?.FileSystem ?? new FileSystem();
        var file = fs.FileInfo.New(fs.Path.Combine(review.RepoRoot, change.Path));
        var tab = change.Kind == GitChangeKind.Deleted ? null : _workbench.Editor.Open(file);
        var basePath = change.OldPath ?? change.Path;
        var key = $"{review.MergeBase}:{basePath}";
        foreach (var holder in _workbench.Editor.Groups.All)
        {
            if ((tab is null ? holder.FocusDeletedDiff(file, key) : holder.FocusDiff(tab, key)) is not { } open) continue;
            _workbench.Editor.Groups.Focused = holder;
            Showing(open);
            return;
        }
        var group = _workbench.Editor.Group;

        var content = change.Kind == GitChangeKind.Added
            ? Task.FromResult(GitResult<string?>.Success(null))
            : Task.Run(() => _git.ShowRepoFileAsync(review.RepoRoot, basePath, review.MergeBase));
        WhenDone(content, () =>
        {
            if (content.Result.Error is { } error)
            {
                _workbench.StatusBar.ShowMessage(error, Severity.Error);
                return;
            }
            var lines = content.Result.Value is { } text ? DiffTab.SplitLines(text) : [];
            Showing(tab is null
                ? group.CompareDeleted(file, review.Base, () => lines, key)
                : group.Compare(tab, review.Base, () => lines, key));
        });

        void Showing(DiffTab? diff)
        {
            if (diff is not null)
            {
                diff.Review = new ReviewSpot(review.MergeBase, index, count, change.Path);
                diff.LeftOrigin = new DiffSideOrigin(file.FullName, review.MergeBase, basePath);
                diff.ShowThreads(review.ThreadsOn(change.Path));
                OpenDrafts(review);
                diff.ShowDrafts(Drafts.On(change.Path));
                _workbench.Sidebar.Review.SelectFile(change.Path);
                FocusEditorBody();
            }
            done(diff);
        }
    }

    private async Task<GitResult<string>> ReadRevisionAsync(string name, string path, string revision)
    {
        var resolves = await _git.ResolvesAsync(path, revision);
        if (resolves.Error is { } resolveError) return GitResult<string>.Failure(resolveError);
        if (!resolves.Value) return GitResult<string>.Failure($"No branch, tag or commit called '{revision}'");

        var shown = await _git.ShowFileAsync(path, revision);
        if (shown.Error is { } showError) return GitResult<string>.Failure(showError);
        return shown.Value is { } content
            ? GitResult<string>.Success(content)
            : GitResult<string>.Failure($"{name} isn't in {revision}");
    }

    /// <summary>Open pull request (<c>opr</c>): the picker opens at once and lists the repo's open PRs once gh has them (#525).</summary>
    /// <summary><c>opr</c>, or <c>--pr</c> with the pull request it names already chosen and the walkthrough to open after it.</summary>
    private void OpenPullRequest(StartupPullRequest? wanted = null, bool walkthrough = false)
    {
        if (_activePullRequestPicker is not null) return;
        if (_workbench.Sidebar.Explorer.Root is not { } root)
        {
            if (wanted is not null) _workbench.StatusBar.ShowMessage("Open a folder in the pull request's repository to review it");
            return;
        }

        var fileSystem = root.FileSystem;
        var view = new PullRequestPickerView();
        string? repoRoot = null;
        string? checkedOut = null;
        var checkingOut = false;
        view.Picking += (_, picking) =>
        {
            picking.Cancel = true;
            CheckOut(picking.Row);
        };

        void CheckOut(GitHubPullRequestSummary pullRequest)
        {
            if (checkingOut || repoRoot is null) return;
            checkingOut = true;
            view.ShowBusy(pullRequest.Number);

            var checkout = Task.Run(() => PullRequestWorktreeAsync(fileSystem, repoRoot, pullRequest));
            WhenDone(checkout, () =>
            {
                checkingOut = false;
                if (!ReferenceEquals(_activePullRequestPicker, view)) return;
                if (checkout.Result.Error is { } error)
                {
                    view.ShowError(error);
                    return;
                }
                checkedOut = checkout.Result.Value;
                view.Choose(pullRequest);
            });
        }

        _activePullRequestPicker = view;
        HostedDialog.Show(_workbench, _scopes, view, () =>
        {
            _activePullRequestPicker = null;
            FocusCallingRegion();
            if (!view.Confirmed || checkedOut is null) return;
            _workbench.OpenFolder(fileSystem.DirectoryInfo.New(checkedOut));
            FocusReview();
            if (walkthrough) GoToWalkthrough();
        });
        view.FilterField.SetFocus();

        void Load()
        {
            view.ShowLoading();
            var folder = root.FullName;
            var lookup = Task.Run(() => _git.GetRepoRootAsync(folder));
            WhenDone(lookup, () =>
            {
                if (!ReferenceEquals(_activePullRequestPicker, view)) return;
                if (lookup.Result.Error is { } error)
                {
                    view.ShowLoadFailed(error, Load);
                    return;
                }
                if (lookup.Result.Value is not { } repo)
                {
                    view.ShowLoadFailed($"{folder} isn't in a git repository", null);
                    return;
                }
                var listing = Task.Run(() => ListPullRequestsAsync(repo, wanted?.Repo));
                WhenDone(listing, () =>
                {
                    if (!ReferenceEquals(_activePullRequestPicker, view)) return;
                    if (listing.Result.Mismatch is { } mismatch)
                        view.ShowLoadFailed(mismatch, null);
                    else if (listing.Result.List.Error is { } listError)
                        view.ShowLoadFailed(listError, Load);
                    else
                    {
                        repoRoot = repo;
                        view.Load(listing.Result.List.Value);
                        if (wanted is null) return;
                        if (listing.Result.List.Value.FirstOrDefault(pr => pr.Number == wanted.Number) is { } pullRequest)
                        {
                            view.FilterField.Text = $"{wanted.Number}";
                            CheckOut(pullRequest);
                        }
                        else view.ShowError($"#{wanted.Number} isn't an open pull request");
                        wanted = null;
                    }
                });
            });
        }
        Load();
    }

    /// <summary>Open worktree (<c>ow</c>): the repo's other worktrees, listed before the picker opens.</summary>
    private void OpenWorktree()
    {
        if (_activeWorktreePicker is not null) return;
        if (_workbench.Sidebar.Explorer.Root is not { } root)
        {
            _workbench.StatusBar.ShowMessage("Not in a git repository.");
            return;
        }

        var folder = root.FullName;
        var listing = Task.Run(async () =>
        {
            var repoRoot = await _git.GetRepoRootAsync(folder);
            if (repoRoot.Error is { } error) return (Error: error, Rows: (IReadOnlyList<WorktreeRow>)[]);
            if (repoRoot.Value is not { } repo) return (Error: "Not in a git repository.", Rows: []);
            var worktrees = await _git.GetWorktreesAsync(repo);
            return worktrees.Error is { } listError
                ? (Error: listError, Rows: [])
                : (Error: (string?)null, Rows: WorktreeList.Rows(worktrees.Value, repo, _environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        });
        WhenDone(listing, () =>
        {
            var (error, rows) = listing.Result;
            if (error is not null)
                _workbench.StatusBar.ShowMessage(error, Severity.Error);
            else if (rows.Count == 0)
                _workbench.StatusBar.ShowMessage("This repo has no other worktrees.");
            else
                OpenWorktreePicker(root.FileSystem, rows);
        });
    }

    private void OpenWorktreePicker(IFileSystem fileSystem, IReadOnlyList<WorktreeRow> worktrees)
    {
        if (_activeWorktreePicker is not null) return;
        var view = new WorktreePickerView(worktrees);
        _activeWorktreePicker = view;
        HostedDialog.Show(_workbench, _scopes, view, () =>
        {
            _activeWorktreePicker = null;
            FocusCallingRegion();
            if (view.Confirmed && view.Chosen is { } worktree) _workbench.OpenFolder(fileSystem.DirectoryInfo.New(worktree.Path));
        });
        view.FilterField.SetFocus();
    }

    /// <summary>The repo's open pull requests, unless <paramref name="named"/> is a repo this clone's remotes aren't.</summary>
    private async Task<(GitHubResult<IReadOnlyList<GitHubPullRequestSummary>> List, string? Mismatch)> ListPullRequestsAsync(string repoRoot, GitHubRepo? named)
    {
        if (named is not null)
        {
            var remotes = new[] { await _git.GetOriginUrlAsync(repoRoot), await _git.GetLinkRemoteUrlAsync(repoRoot) };
            var clones = remotes.Select(remote => remote.Value is { } url ? GitHubRepo.Parse(url) : null).OfType<GitHubRepo>().ToList();
            if (!clones.Any(clone => SameRepo(clone, named)))
                return (default!, $"{repoRoot} isn't a clone of {named.Owner}/{named.Name}");
        }
        return (await _gitHub.ListPullRequestsAsync(repoRoot), null);

        static bool SameRepo(GitHubRepo a, GitHubRepo b) =>
            string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.Owner, b.Owner, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The worktree to review the PR in: the one that already has its branch checked out, else a new one
    /// beside the repo with the PR checked out in it. gh creates the branch there, so forks work.
    /// </summary>
    private async Task<GitResult<string>> PullRequestWorktreeAsync(IFileSystem fileSystem, string repoRoot, GitHubPullRequestSummary pullRequest)
    {
        if (pullRequest.HeadBranch is { Length: > 0 } branch)
        {
            var existing = await _git.FindWorktreeAsync(repoRoot, branch);
            if (existing.Error is { } findError) return GitResult<string>.Failure(findError);
            if (existing.Value is { } found) return GitResult<string>.Success(found);
        }

        // Next to the repo, as the pitch decided, so the current checkout and its open tabs are left alone.
        var worktreePath = fileSystem.Path.GetFullPath(fileSystem.Path.Combine(repoRoot, "..", $"pr-{pullRequest.Number}"));
        var worktree = await _git.AddWorktreeAsync(repoRoot, worktreePath);
        if (worktree.Error is { } error) return GitResult<string>.Failure(error);

        var checkout = await _gitHub.CheckoutPullRequestAsync(worktreePath, pullRequest.Number);
        return checkout.Error is { } checkoutError
            ? GitResult<string>.Failure(checkoutError)
            : GitResult<string>.Success(worktreePath);
    }

    /// <summary>Submit review (<c>sr</c>): the dialog opens at once, and its form once gh has found the branch's PR (#525).</summary>
    private void SubmitReview()
    {
        if (_activeSubmitReview is not null) return;
        if (_workbench.Sidebar.Explorer.Root is not { } root) return;

        var view = new SubmitReviewView();
        (string Root, int Number)? found = null;
        view.Submitted += (_, review) =>
        {
            if (found is not var (repoRoot, number)) return;
            view.ShowBusy();
            var drafts = Drafts.All.ToArray();
            var submitting = Task.Run(() => _gitHub.SubmitReviewAsync(repoRoot, number, review.Verdict, review.Summary, drafts));
            WhenDone(submitting, () =>
            {
                if (!ReferenceEquals(_activeSubmitReview, view)) return;
                if (submitting.Result.Error is { } error)
                {
                    // Nothing is cleared: the drafts are all that's left of a review GitHub refused (#188).
                    view.ShowError(error);
                    return;
                }
                ClearDrafts();
                view.Finish();
                _workbench.StatusBar.ShowMessage($"Review submitted on #{number}");
            });
        };

        _activeSubmitReview = view;
        HostedDialog.Show(_workbench, _scopes, view, () =>
        {
            _activeSubmitReview = null;
            FocusCallingRegion();
        });
        view.FocusSummary();

        void Load()
        {
            view.ShowLoading();
            var folder = root.FullName;
            var lookup = Task.Run(() => _git.GetRepoRootAsync(folder));
            WhenDone(lookup, () =>
            {
                if (!ReferenceEquals(_activeSubmitReview, view)) return;
                if (lookup.Result.Error is { } error)
                {
                    view.ShowLoadFailed(error, Load);
                    return;
                }
                if (lookup.Result.Value is not { } repo)
                {
                    view.ShowLoadFailed($"{folder} isn't in a git repository", null);
                    return;
                }
                var pullRequest = Task.Run(() => _gitHub.GetPullRequestAsync(repo));
                WhenDone(pullRequest, () =>
                {
                    if (!ReferenceEquals(_activeSubmitReview, view)) return;
                    if (pullRequest.Result.Error is { } lookupError)
                        view.ShowLoadFailed(lookupError, Load);
                    else if (pullRequest.Result.Value is not { } pr)
                        view.ShowNoPullRequest();
                    else
                    {
                        found = (repo, pr.Number);
                        OpenDrafts(repo, pr.Number);
                        view.Load(pr.Number, Drafts.Count);
                    }
                });
            });
        }
        Load();
    }

    private bool CanToggleViewed() => StopToMark() is not null || _focus.Region switch
    {
        FocusRegion.Review => _workbench.Sidebar.Review.CanToggleViewed,
        FocusRegion.Diff => ViewedSpot() is not null,
        _ => false,
    };

    /// <summary>The active diff's place in the review, when it's one whose file can be marked viewed (#398).</summary>
    private ReviewSpot? ViewedSpot() =>
        _workbench.Editor.Group.ActiveDiffTab is { Review: { } spot }
        && _workbench.Sidebar.Review.Review is { Viewed: not null } review
        && review.MergeBase == spot.Key
            ? spot
            : null;

    private bool ViewedTargetIsViewed()
    {
        if (_workbench.Sidebar.Review is not { Review: { Viewed: not null } review } tab) return false;
        if (_focus.Region == FocusRegion.Diff) return ViewedSpot() is { } spot && review.IsViewed(spot.Path);
        if (tab.SelectedFolder is { } folder) return review.FilesUnder(folder).All(review.IsViewed);
        return tab.SelectedFile is { } file && review.IsViewed(file.Path);
    }

    /// <summary>
    /// Toggle viewed (<c>tv</c>, #396): GitHub's Viewed mark on the file selected in the Review tab, or on the
    /// file a review diff shows (#398). The tab shows the new mark only once GitHub has it. Without a PR the
    /// mark is kept locally (#400).
    /// </summary>
    private void ToggleViewed()
    {
        if (StopToMark() is { } stop)
        {
            ToggleReviewed(stop);
            return;
        }
        var tab = _workbench.Sidebar.Review;
        if (tab.Review is not { Viewed: not null } review) return;
        var diff = _focus.Region == FocusRegion.Diff ? _workbench.Editor.Group.ActiveDiffTab : null;
        if (diff is null && tab.SelectedFolder is { } folder)
        {
            ToggleFolderViewed(review, folder);
            return;
        }
        var spot = diff is null ? null : ViewedSpot();
        if ((spot?.Path ?? tab.SelectedFile?.Path) is not { } path) return;
        var viewed = !review.IsViewed(path);

        if (review.PullRequest is not { } pullRequest)
        {
            tab.LocalViewed?.Set(review, [path], viewed);
            Marked();
            return;
        }

        var setting = Task.Run(() => _gitHub.SetViewedAsync(review.RepoRoot, pullRequest.Id, path, viewed));
        WhenDone(setting, () =>
        {
            if (setting.Result.Error is { } error)
            {
                _workbench.StatusBar.ShowMessage(error, Severity.Error);
                return;
            }
            Marked();
        });

        void Marked()
        {
            tab.SetViewed([path], viewed);
            if (viewed && diff is not null && spot is not null) OpenNextUnviewed(diff, spot);
        }
    }

    /// <summary>Toggle viewed on a folder (#399): marks every file under it viewed, or unmarks them all when they already are.</summary>
    private void ToggleFolderViewed(BranchReview review, string folder)
    {
        var paths = review.FilesUnder(folder);
        var viewed = !paths.All(review.IsViewed);
        SetFilesViewed(review, viewed ? [.. paths.Where(p => !review.IsViewed(p))] : paths, viewed);
    }

    /// <summary>Marks <paramref name="targets"/> viewed or not, four at a time on GitHub; if it refuses any, the tab reloads to show what it holds.</summary>
    private void SetFilesViewed(BranchReview review, IReadOnlyList<string> targets, bool viewed)
    {
        var tab = _workbench.Sidebar.Review;
        if (review.PullRequest is not { } pullRequest)
        {
            tab.LocalViewed?.Set(review, targets, viewed);
            tab.SetViewed(targets, viewed);
            return;
        }
        var results = new GitHubResult<bool>[targets.Count];
        var setting = Parallel.ForEachAsync(Enumerable.Range(0, targets.Count), new ParallelOptions { MaxDegreeOfParallelism = 4 },
            async (i, ct) => results[i] = await _gitHub.SetViewedAsync(review.RepoRoot, pullRequest.Id, targets[i], viewed, ct));
        WhenDone(setting, () =>
        {
            tab.SetViewed(targets.Where((_, i) => results[i].Error is null), viewed);
            if (results.Select(r => r.Error).FirstOrDefault(e => e is not null) is not { } error) return;
            _workbench.StatusBar.ShowMessage(error, Severity.Error);
            _ = tab.Refresh();
        });
    }

    /// <summary>
    /// After <c>tv</c> marks a review diff's file viewed, opens the next file the Review tab lists that isn't,
    /// wrapping round, and closes the diff it leaves (#398).
    /// </summary>
    private void OpenNextUnviewed(DiffTab from, ReviewSpot spot)
    {
        var group = _workbench.Editor.Group;
        var view = _workbench.Sidebar.Review;
        if (view.Review is not { } review || review.MergeBase != spot.Key) return;

        var files = view.ChangedFiles;
        var unviewed = review.UnviewedAfter(files, spot.Index).ToList();
        Open(0);

        void Open(int next)
        {
            if (next >= unviewed.Count)
            {
                group.CloseDiff(from);
                _workbench.StatusBar.ShowMessage(unviewed.Count == 0 ? "All files viewed" : "No unviewed file has changes to show");
                return;
            }

            var at = unviewed[next];
            ShowReviewDiff(review, files[at], at, files.Count, diff =>
            {
                if (diff is null)
                {
                    Open(next + 1);
                    return;
                }
                diff.FirstChange();
                if (!ReferenceEquals(diff, from)) group.CloseDiff(from);
            });
        }
    }

    /// <summary>
    /// Create comment (<c>cc</c>, #188): a draft on the current row of a PR's diff. The file has to match the
    /// PR's head commit, or the comment would land on lines GitHub numbers differently. On a thread it's a
    /// reply instead (#189), which needs no such match — a reply names the thread, not a line.
    /// </summary>
    private void CreateComment()
    {
        if (_activeComment is not null) return;
        if (_focus.Region == FocusRegion.Walkthrough && OpenWalkthroughTab is { } walkthrough)
        {
            CommentFromWalkthrough(walkthrough);
            return;
        }
        var tab = _workbench.Sidebar.Review;
        if (tab.ListHasFocus && tab.SelectedThread is { } outdated)
        {
            OpenReply(outdated, fromReviewTab: true);
            return;
        }
        if (_workbench.Editor.Group.ActiveDiffTab is { CurrentThread: { } onRow })
        {
            OpenReply(onRow, fromReviewTab: false);
            return;
        }
        if (_workbench.Editor.Group.ActiveDiffTab is not { Review: { } spot } diff
            || _workbench.Sidebar.Review.Review is not { PullRequest: { } pullRequest } review
            || spot.Key != review.MergeBase)
        {
            _workbench.StatusBar.ShowMessage("Open a file from the Review tab to comment");
            return;
        }
        int? first = null;
        int line;
        if (diff.Selection is not null)
        {
            if (diff.SelectedHeadLines is not { } lines)
            {
                _workbench.StatusBar.ShowMessage("Comment on a line on the right");
                return;
            }
            if (!diff.SelectionInOneHunk)
            {
                _workbench.StatusBar.ShowMessage(OneHunk);
                return;
            }
            (first, line) = (lines.First, lines.Last);
        }
        else if (diff.CurrentHeadLine is { } at) line = at;
        else
        {
            _workbench.StatusBar.ShowMessage("Comment on a line on the right");
            return;
        }

        var fileSystem = _workbench.Sidebar.Explorer.Root?.FileSystem ?? new FileSystem();
        var path = RepoPath(fileSystem, review.RepoRoot, diff.File);
        var head = Task.Run(() => _git.ShowRepoFileAsync(review.RepoRoot, path, pullRequest.HeadSha));
        WhenDone(head, () =>
        {
            if (head.Result.Error is { } error)
            {
                _workbench.StatusBar.ShowMessage(error, Severity.Error);
                return;
            }
            if (!MatchesHead(head.Result.Value, diff))
            {
                _workbench.StatusBar.ShowMessage(
                    $"This file differs from #{pullRequest.Number}'s head: comments would land on the wrong lines");
                return;
            }
            OpenDrafts(review);
            OpenComment(diff, path, line, null, first);
        });
    }

    private const string OneHunk = "Select lines of one change: GitHub takes a comment on a change and the 3 lines either side";

    /// <summary>
    /// Replies to <paramref name="thread"/> (#189). GitHub can't hold a reply in a pending review, so it's
    /// posted as soon as the dialog is confirmed, and whatever it says back keeps the dialog and its text.
    /// </summary>
    private void OpenReply(GitHubReviewThread thread, bool fromReviewTab)
    {
        if (_workbench.Sidebar.Review.Review is not { PullRequest: { } pullRequest } review) return;
        if (thread.ReplyToId == 0)
        {
            _workbench.StatusBar.ShowMessage("GitHub didn't say what to reply to on this thread");
            return;
        }

        var view = new CommentView(thread);
        view.Added += (_, body) =>
        {
            view.ShowBusy();
            var posting = Task.Run(() => _gitHub.ReplyToThreadAsync(review.RepoRoot, pullRequest.Number, thread.ReplyToId, body));
            WhenDone(posting, () =>
            {
                if (!ReferenceEquals(_activeComment, view)) return;
                if (posting.Result.Error is { } error)
                {
                    view.ShowError(error);
                    return;
                }
                // Closed first: rebuilding the Review tab under an open modal drops TG's focus, and the
                // editor's Tabs then makes whichever tab takes it active (#191).
                view.Finish();
                ShowReply(thread, posting.Result.Value);
                _workbench.StatusBar.ShowMessage($"Replied on #{pullRequest.Number}");
            });
        };

        ShowComment(view, fromReviewTab);
    }

    /// <summary>Puts a posted reply on its thread wherever the thread is shown, rather than refetching them all.</summary>
    private void ShowReply(GitHubReviewThread thread, GitHubComment reply)
    {
        var updated = thread with { Comments = [.. thread.Comments, reply] };
        foreach (var diff in _workbench.Editor.Groups.DiffTabs) diff.ReplaceThread(thread, updated);
        OpenWalkthroughTab?.ReplaceThread(thread, updated);
        _workbench.Sidebar.Review.ReplaceThread(thread, updated);
    }

    /// <summary>Whether the buffer being commented on is line for line what GitHub has at the PR's head.</summary>
    private static bool MatchesHead(string? content, DiffTab diff) =>
        content is { } text && diff.Source is { } source && DiffTab.SplitLines(text).SequenceEqual(source.Lines);

    private void OpenComment(DiffTab diff, string path, int line, DraftComment? draft, int? first = null)
    {
        if (_activeComment is not null) return;
        var view = new CommentView(path, line, draft, firstLine: first);
        view.Added += (_, body) =>
        {
            if (draft is null) Drafts.Add(path, line, body, first);
            else Drafts.Replace(draft, body);
            diff.ClearSelection();
            view.Finish();
            ShowDrafts(diff, path);
        };
        view.Deleted += (_, _) =>
        {
            if (draft is not null) Drafts.Remove(draft);
            view.Finish();
            ShowDrafts(diff, path);
        };

        ShowComment(view, fromReviewTab: false);
    }

    /// <summary>Once a review is posted its drafts are GitHub's; they go from the diffs and the Review tab too.</summary>
    private void ClearDrafts()
    {
        Drafts.Clear();
        foreach (var diff in _workbench.Editor.Groups.DiffTabs)
            if (diff.Drafts.Count > 0)
                diff.ShowDrafts([]);
        ShowWalkthroughComments();
        _workbench.Sidebar.Review.ShowDraftReview(Drafts.Line);
    }

    private void ShowDrafts(DiffTab diff, string path)
    {
        diff.ShowDrafts(Drafts.On(path));
        _workbench.Sidebar.Review.ShowDraftReview(Drafts.Line);
    }

    private void ShowComment(CommentView view, bool fromReviewTab)
    {
        _activeComment = view;
        HostedDialog.Show(_workbench, _scopes, view, () =>
        {
            _activeComment = null;
            if (fromReviewTab) MoveFocus(FocusRegion.Review);
            else FocusEditorBody();
        });
        view.FocusBody();
    }

    private void OpenRecentFolder()
    {
        if (_activeRecentFolderPicker is not null) return;
        var fileSystem = _workbench.Sidebar.Explorer.Root?.FileSystem ?? new FileSystem();
        var folders = RecentFolderList.Rows(
            _workbench.RecentFolders,
            _workbench.Sidebar.Explorer.Root?.FullName,
            fileSystem.Directory.Exists,
            _environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (folders.Count == 0)
        {
            _workbench.StatusBar.ShowMessage("No other folders in your history yet.");
            return;
        }

        var view = new RecentFolderPickerView(folders);
        _activeRecentFolderPicker = view;
        HostedDialog.Show(_workbench, _scopes, view, () =>
        {
            _activeRecentFolderPicker = null;
            FocusCallingRegion();
            if (view.Confirmed && view.Chosen is { } folder) _workbench.OpenFolder(fileSystem.DirectoryInfo.New(folder.Path));
        });
        view.FilterField.SetFocus();
    }

    private void OpenFilePath()
    {
        if (_activePathPicker is not null) return;
        var fileSystem = _workbench.Sidebar.Explorer.Root?.FileSystem ?? new FileSystem();
        var picker = new PathPicker("Open file path", PathKind.Folder, Home, Home);
        ShowPathPicker(picker, fileSystem, (row, fs) => _workbench.OpenFolder(fs.DirectoryInfo.New(row.FullPath)));
    }

    private void ShowPlace(string folder)
    {
        var origin = Task.Run(() => _git.GetOriginUrlAsync(folder));
        WhenDone(origin, () =>
        {
            if (_workbench.Sidebar.Explorer.Root?.FullName == folder)
                Title.Place = TerminalPlace.For(folder, origin.Result.Value);
        });
    }

    /// <summary>Runs <paramref name="then"/> on the UI thread once <paramref name="task"/> has succeeded.</summary>
    private void WhenDone(Task task, Action then) =>
        task.ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully) _app.Invoke(then);
        }, TaskScheduler.Default);

    private string WorkspacePath(IFileInfo file)
    {
        var explorer = _workbench.Sidebar.Explorer;
        if (explorer.Root is null) return file.FullName;
        var relative = explorer.RelativePath(file);
        return relative.StartsWith("..", StringComparison.Ordinal) ? file.FullName : relative;
    }

    private void OpenDiagnostics()
    {
        if (_activeDiagnostics is not null) return;

        var driverName = _app.Driver?.GetName() ?? "Unknown";
        var kittyNegotiationStatus = GetKittyNegotiationStatus();
        var view = new DiagnosticsView(driverName, kittyNegotiationStatus, _cursorColour, ImageProtocols.Describe(AboutImageProtocol()));
        view.Closed += (_, _) => CloseDiagnostics(view);
        _activeDiagnostics = view;
        _workbench.Add(view);
        _scopes.Push(view.Scope);
        view.SetFocus();

        if (_app.Driver is not { } driver) return;

        if (_cursorColour is not null)
            CursorColourProbe.Read(driver, reported => _app.Invoke(() =>
            {
                if (ReferenceEquals(_activeDiagnostics, view)) view.ShowTerminalCursorColour(reported);
            }));

        SixelProbe.MeasureCell(driver, cell => _app.Invoke(() =>
        {
            if (ReferenceEquals(_activeDiagnostics, view)) view.ShowCellSize(cell);
        }));
    }

    private string GetKittyNegotiationStatus()
    {
        var flags = _app.Driver?.KittyKeyboardCapabilities?.Flags;
        if (flags is null)
            return "Unavailable";

        if (TryConvertToUInt64(flags, out var value))
            return value == 0 ? $"No ({flags})" : $"Yes ({flags})";

        return flags.ToString() ?? "Unavailable";
    }

    private static bool TryConvertToUInt64(object value, out ulong converted)
    {
        try
        {
            converted = Convert.ToUInt64(value);
            return true;
        }
        catch
        {
            converted = 0;
            return false;
        }
    }

    private void CloseDiagnostics(DiagnosticsView view)
    {
        if (!ReferenceEquals(_activeDiagnostics, view)) return;
        _scopes.Pop(view.Scope);
        _workbench.Remove(view);
        view.Dispose();
        _activeDiagnostics = null;
        FocusCallingRegion();
    }

    private static void NeutralizeBuiltinQuitKey()
    {
        // Reassign TG's default Quit binding away from Esc onto Ctrl+Q.
        // Our IKeybindingService also binds Ctrl+Q to CommandIds.Quit and
        // wins via the app-level KeyDown intercept (Handled = true), but
        // TG's binding stays in place as a fallback.
        if (Key.TryParse("Ctrl+Q", out var ctrlQ))
        {
            Application.SetDefaultKeyBinding(
                Command.Quit,
                new PlatformKeyBinding { All = [ctrlQ] });
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var registration in _terminating) registration.Dispose();
        _app.Keyboard.KeyDown -= OnAppKeyDown;
        _app.Iteration -= OnIteration;
        _keybindings.ChordChanged -= OnChordChanged;
        _workbench.Editor.Groups.CursorMoved -= OnEditorCursorMoved;
        _workbench.Editor.Groups.ActiveTabChanged -= OnActiveTabChanged;
        _workbench.Languages?.Dispose();
        _assistant?.Dispose();
        _diskChanges.Dispose();
        _baselines.Dispose();
        _folderWatcher.Dispose();
        _find.Dispose();
        _terminalCursors.Dispose();
        _titleTakeOver.Dispose();
        _workbench.Dispose();
        _aboutImage.Dispose();
        _app.Dispose();
        // Tell WezTerm and kitty to stop remapping keys; matches the startup activation.
        // Emitted post-Dispose so it reaches the live terminal after TG restores it.
        WriteToTerminal(TerminalModes.Inactive);
        // OSC 112 restores the terminal's own cursor colour.
        WriteToTerminal(TerminalModes.DefaultCursorColour);
        _flowControl.Dispose();
    }
}
