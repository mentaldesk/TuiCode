using System.Text;
using System.Text.Json.Nodes;
using MentalDesk.Tui;
using MentalDesk.Tui.Dialogs;
using TuiCode.Abstractions;
using TuiCode.Editor;
using TuiCode.Workbench.Focus;
using TuiCode.Workbench.Languages;
using TuiCode.Workbench.Navigation;
using TuiCode.Workbench.Rename;
using TuiCode.Workbench.Services;

namespace TuiCode.Workbench;

public sealed partial class WorkbenchHost
{
    private int _quickFixRequest;
    private MentalDesk.Tui.Working.Work? _quickFixLookup;

    /// <summary>The Quick fix menu while it's open.</summary>
    internal PopoverMenu? QuickFixMenu { get; private set; }

    private sealed class FixRun(string title, IFileSystem fileSystem, Dictionary<string, string> openText)
    {
        public string Title { get; } = $"\"{title}\"";
        public IFileSystem FileSystem { get; } = fileSystem;
        public Dictionary<string, string> OpenText { get; } = openText;
        public HashSet<string> Changed { get; } = new(LspLocations.PathComparer);
        public List<string> Skipped { get; } = [];
        public bool ChangesFiles { get; set; }
    }

    /// <summary>Quick fix (<c>qf</c>, #732): the language server's fixes and refactorings for the caret or the selection, in a menu there.</summary>
    private void ShowQuickFixes()
    {
        if (_workbench.Editor.Group.ActiveTab is not { } tab || ReadyLanguageServer(tab) is not { } server) return;
        var status = _workbench.StatusBar;
        if (!server.OffersFixes)
        {
            status.ShowMessage($"{server.Title} doesn't offer fixes");
            return;
        }
        var (start, end) = tab.SelectionSpan;
        var caret = (tab.CursorRow, tab.CursorColumn);
        var openText = OpenText();
        var request = ++_quickFixRequest;
        _quickFixLookup?.Done();
        var lookup = _quickFixLookup = status.Bar.ShowWork("Looking for fixes…");
        server.FixesAsync(tab.File.FullName, start.Row, start.Character, end.Row, end.Character).ContinueWith(answer => _app.Invoke(() =>
        {
            if (_disposed || request != _quickFixRequest) return;
            _quickFixLookup = null;
            if (answer.Exception?.InnerException is { } error)
            {
                lookup?.Done();
                status.ShowMessage($"Quick fix failed: {error.Message}", Severity.Error);
            }
            else if (answer.Result is []) lookup?.Done("No fixes here");
            else
            {
                lookup?.Done();
                if (_workbench.Editor.Group.ActiveTab == tab && (tab.CursorRow, tab.CursorColumn) == caret)
                    OpenQuickFixes(tab, server, answer.Result, openText);
            }
        }), TaskScheduler.Default);
    }

    private Dictionary<string, string> OpenText() => _workbench.Editor.Groups.Tabs
        .GroupBy(t => t.File.FullName, LspLocations.PathComparer)
        .ToDictionary(g => g.Key, g => string.Join('\n', g.First().Lines), LspLocations.PathComparer);

    private void OpenQuickFixes(EditorTab tab, LanguageServer server, IReadOnlyList<CodeFix> fixes, Dictionary<string, string> openText)
    {
        if (QuickFixMenu is not null || _workbench.HasDialog || _menu.IsOpen || _focus.Region != FocusRegion.Editor
            || tab.CaretOnScreen is not { } caret || _app.Popovers is not { } popovers) return;
        var text = tab.TextOnScreen;
        var (rows, more) = QuickFixes.Rows(fixes, text.Height);
        var titles = QuickFixes.Titles([.. rows.OfType<CodeFix>().Select(f => f.Title)], Math.Max(text.Width - 6, 10));
        var shown = 0;
        CodeFix? chosen = null;
        List<View?> items = [.. rows.Select(fix => fix is null ? null : Item(fix, titles[shown++]))];
        if (more > 0) items.Add(new MenuItem { HotKeySpecifier = (Rune)0xFFFF, Title = $"{more} more", Enabled = false });
        var menu = new PopoverMenu(items);
        // NeutralizeBuiltinQuitKey took Esc off TG's Quit command, and the menu's close with it.
        menu.KeyBindings.Add(Key.Esc, Command.Quit);
        popovers.Register(menu);
        QuickFixMenu = menu;
        // Terminal.Gui gives the menu its keys; any other key would reach the editor under it.
        var keys = new KeyCaptureScope(_ => { }, key => key == Key.CursorUp || key == Key.CursorDown || key == Key.Enter || key == Key.Esc);
        _scopes.Push(keys);
        menu.VisibleChanged += (_, _) =>
        {
            if (menu.Visible) return;
            // TG is still moving focus as the menu shuts.
            _app.AddTimeout(TimeSpan.Zero, () =>
            {
                tab.Covered = null;
                CloseQuickFixes(menu, keys);
                if (chosen is { } fix) ApplyQuickFix(server, fix, new FixRun(fix.Title, tab.File.FileSystem, openText));
                return false;
            });
        };
        menu.MakeVisible(new System.Drawing.Point(caret.X, caret.Y + 1));
        var size = menu.Root!.Frame.Size;
        var placed = QuickFixes.Place(text, caret, size.Width, size.Height);
        menu.SetPosition(placed.Location);
        tab.Covered = placed;

        MenuItem Item(CodeFix fix, string title) => new()
        {
            HotKeySpecifier = (Rune)0xFFFF,
            Title = title,
            Action = () => chosen = fix,
        };
    }

    private void CloseQuickFixes(PopoverMenu menu, KeyCaptureScope keys)
    {
        _scopes.Pop(keys);
        _app.Popovers?.DeRegister(menu);
        menu.Dispose();
        if (ReferenceEquals(QuickFixMenu, menu)) QuickFixMenu = null;
        FocusCallingRegion();
    }

    private void ApplyQuickFix(LanguageServer server, CodeFix fix, FixRun run)
    {
        var work = _workbench.StatusBar.Bar.ShowWork($"Applying {run.Title}…");
        server.ApplyFixAsync(fix, edit => OnUi(() => ApplyFixEdit(server, edit, run))).ContinueWith(done => _app.Invoke(() =>
        {
            if (_disposed) return;
            work?.Done();
            if (Report(run, done.Exception?.InnerException) is { } report) _workbench.StatusBar.ShowMessage(report.Text, report.Severity);
        }), TaskScheduler.Default);
    }

    private Task<EditAnswer> OnUi(Func<Task<EditAnswer>> run)
    {
        var answer = new TaskCompletionSource<EditAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        _app.Invoke(() => run().ContinueWith(t => answer.TrySetResult(t.Result), TaskScheduler.Default));
        return answer.Task;
    }

    private Task<EditAnswer> ApplyFixEdit(LanguageServer server, JsonNode? edit, FixRun run)
    {
        if (_disposed) return Task.FromResult(new EditAnswer(false, "TuiCode is closing"));
        var files = LspRename.ParseWorkspaceEdit(edit);
        // csharp-ls makes a new file by editing one that isn't there.
        if (LspRename.ChangesFiles(edit) || files.Any(f => !run.OpenText.ContainsKey(f.Path) && !run.FileSystem.File.Exists(f.Path)))
        {
            run.ChangesFiles = true;
            return Task.FromResult(new EditAnswer(false, "TuiCode can't create, rename or delete files"));
        }
        var plan = WorkspaceRename.Plan(files, run.OpenText, run.FileSystem);
        if (plan.Closed.Count == 0) return Task.FromResult(Apply());
        var answer = new TaskCompletionSource<EditAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = plan.Closed.Count;
        Confirm("Quick fix",
            $"Apply {run.Title}?\n{plan.Changes} {Plural.Of(plan.Changes, "change")} in {plan.Files} {Plural.Of(plan.Files, "file")}. "
            + (closed == 1 ? "1 file isn't open and is saved straight away." : $"{closed} files aren't open and are saved straight away."),
            [Main("Apply", ButtonKind.Primary, () => answer.TrySetResult(Apply()))],
            () => answer.TrySetResult(new EditAnswer(false, "Cancelled")));
        return answer.Task;

        EditAnswer Apply()
        {
            var result = plan.Apply(_workbench.Editor.Groups.Tabs, run.FileSystem);
            var written = result.Applied.Select(f => f.Path).Where(p => plan.Closed.Any(c => LspLocations.PathComparer.Equals(c.Path, p))).ToList();
            if (written.Count > 0) server.FilesChanged(written);
            // The fix's command, or its next edit, comes against the text as this edit left it.
            _workbench.Languages?.Flush();
            var now = OpenText();
            foreach (var path in result.Applied.Select(f => f.Path).Where(run.OpenText.ContainsKey)) run.OpenText[path] = now[path];
            run.Changed.UnionWith(result.Applied.Select(f => f.Path));
            run.Skipped.AddRange(result.Skipped);
            return result.Skipped.Count == 0
                ? new EditAnswer(true)
                : new EditAnswer(false, $"{string.Join(", ", result.Skipped.Select(Path.GetFileName))} changed since");
        }
    }

    private static (string Text, Severity Severity)? Report(FixRun run, Exception? error)
    {
        if (error is not null) return ($"Quick fix failed: {error.Message}", Severity.Error);
        if (run.ChangesFiles) return ($"Can't apply {run.Title}: it creates, renames or deletes files", Severity.Info);
        if (run.Skipped.Count > 0)
        {
            var names = string.Join(", ", run.Skipped.Select(Path.GetFileName));
            return (run.Changed.Count > 0 ? $"Applied {run.Title}, but left {names} unchanged" : $"Didn't apply {run.Title}: {names} changed since it was offered",
                Severity.Error);
        }
        return run.Changed.Count > 1 ? ($"Applied {run.Title} in {run.Changed.Count} files", Severity.Info) : null;
    }
}
