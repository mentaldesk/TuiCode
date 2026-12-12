using TuiCode.Abstractions;
using TuiCode.Syntax;

namespace TuiCode.Editor;

public sealed class EditorGroup : PaneTabs
{
    private readonly Dictionary<string, EditorTab> _byPath = new(StringComparer.Ordinal);
    private readonly List<DiffTab> _diffs = [];
    private readonly Dictionary<string, DocumentTab> _documents = new(StringComparer.Ordinal);
    private readonly Dictionary<EditorTab, Action> _unwire = [];
    private readonly SyntaxHighlighter? _syntax;

    public event EventHandler<IFileInfo>? FileSaved;
    public event EventHandler<CopyOutcome>? Copied;
    public event EventHandler<EditorTab>? EditRefused;
    public event EventHandler<EditorTab?>? ActiveTabChanged;

    /// <summary>Raised whenever tabs are opened, closed or moved, so what to watch can be re-read (#268).</summary>
    public event EventHandler? TabsChanged;

    public event EventHandler<EditorTab>? BaselineReset;

    /// <summary>Raised when a file's tab is created, before it's added or shown, so its place in the file can be put back (#502).</summary>
    public event EventHandler<EditorTab>? EditorOpening;

    /// <summary>Raised before a file's tab closes, while it can still say where its cursor is.</summary>
    public event EventHandler<EditorTab>? EditorClosing;

    /// <summary>Raised as a file's tab closes, so a diff of it in another group can close too.</summary>
    public event EventHandler<EditorTab>? EditorClosed;

    /// <summary>Raised when any tab's grammar changes, e.g. from the grammar picker or new associations.</summary>
    public event EventHandler<EditorTab>? GrammarChanged;

    /// <summary>Raised when the cursor moves in any tab, tagged with the owning file (#35).</summary>
    public event EventHandler<(IFileInfo File, int Row, int Column)>? CursorMoved;

    /// <summary>Raised when a pinned definition is clicked, with the tab and its line.</summary>
    public event EventHandler<(EditorTab Tab, int Line)>? PinnedLineClicked;

    /// <summary>The active editor tab; null while a diff tab is active, so editor commands leave it alone.</summary>
    public EditorTab? ActiveTab => Value as EditorTab;

    public DiffTab? ActiveDiffTab => Value as DiffTab;

    /// <summary>The active read-only document (#185), or null while another kind of tab is active.</summary>
    public DocumentTab? ActiveDocumentTab => Value as DocumentTab;

    public WalkthroughTab? ActiveWalkthroughTab => Value as WalkthroughTab;

    /// <summary>The walkthrough (#719) open in this group, active or not.</summary>
    public WalkthroughTab? WalkthroughTab => TabCollection.OfType<WalkthroughTab>().FirstOrDefault();

    public SyntaxHighlighter? Syntax => _syntax;

    public IReadOnlyList<EditorTab> Tabs => _byPath.Values.ToArray();

    public IReadOnlyList<DiffTab> DiffTabs => _diffs.ToArray();

    /// <summary>Whether tabs show the line-number gutter (#23); applies to open and future tabs alike.</summary>
    public bool GutterVisible
    {
        get;
        set
        {
            field = value;
            foreach (var tab in _byPath.Values) tab.GutterVisible = value;
        }
    } = true;

    /// <summary>Whether selections sweep a rectangle (#114); applies to open and future tabs alike.</summary>
    public bool ColumnSelect
    {
        get;
        set
        {
            field = value;
            foreach (var tab in _byPath.Values) tab.ColumnSelect = value;
        }
    }

    /// <summary>The icon style the disk-change marker follows (#268); applies to open and future tabs alike.</summary>
    public FileIconStyle IconStyle
    {
        get;
        set
        {
            field = value;
            foreach (var tab in _byPath.Values) tab.IconStyle = value;
        }
    } = FileIconStyle.Off;

    /// <summary>Indentation and line endings (#14); applies to open and future tabs alike.</summary>
    public EditorSettings Settings
    {
        get;
        set
        {
            field = value;
            foreach (var tab in _byPath.Values) tab.Settings = value;
            foreach (var diff in _diffs) diff.Settings = value;
        }
    } = EditorSettings.Default;

    public EditorGroup(SyntaxHighlighter? syntax = null)
    {
        _syntax = syntax;
        ValueChanged += (_, _) =>
        {
            ActiveDiffTab?.Refresh();
            ActiveTabChanged?.Invoke(this, ActiveTab);
        };
    }

    public EditorTab OpenOrFocus(IFileInfo file) =>
        Focus(file.FullName) ?? Track(Opening(Recovery?.Invoke(file) is { } edits
            ? EditorTab.Recovered(file, edits, _syntax)
            : new EditorTab(file, _syntax)));

    /// <summary>Unsaved edits a session that ended unexpectedly left for a file, which it opens with (#579); null opens it from disk.</summary>
    public Func<IFileInfo, RecoveredEdits?>? Recovery { get; set; }

    private EditorTab Opening(EditorTab tab)
    {
        EditorOpening?.Invoke(this, tab);
        return tab;
    }

    /// <summary>Opens <paramref name="closed"/>'s file at <paramref name="index"/>, or last, with its cursor and, while the file is unchanged, its undo (#578).</summary>
    internal EditorTab Reopen(ClosedTab closed, int? index)
    {
        var tab = Opening(new EditorTab(closed.File, _syntax));
        closed.History.RestoreTo(tab.Code);
        tab.RestoreViewPosition(closed.Position);
        return Track(tab, index);
    }

    /// <summary>Opens a read-only Markdown document that isn't on disk (#185), like a PR's Overview.</summary>
    public DocumentTab OpenDocument(IFileInfo file, string content, string? title = null)
    {
        if (FocusDocument(file.FullName) is { } open) return open;

        var tab = new DocumentTab(file, content, title);
        _documents[file.FullName] = tab;
        Add(tab);
        Value = tab;
        return tab;
    }

    public void OpenWalkthrough(WalkthroughTab tab)
    {
        Add(tab);
        Value = tab;
    }

    /// <summary>Focuses the open document for <paramref name="path"/>; null when there is none.</summary>
    public DocumentTab? FocusDocument(string path)
    {
        if (!_documents.TryGetValue(path, out var tab)) return null;
        Value = tab;
        return tab;
    }

    /// <summary>Focuses the open tab for <paramref name="path"/>; null when nothing is open for it.</summary>
    public EditorTab? Focus(string path)
    {
        if (!_byPath.TryGetValue(path, out var tab)) return null;
        Value = tab;
        return tab;
    }

    private EditorTab Track(EditorTab tab, int? index = null)
    {
        tab.GutterVisible = GutterVisible;
        tab.ColumnSelect = ColumnSelect;
        tab.IconStyle = IconStyle;
        tab.Settings = Settings;
        tab.WordWrap = Settings.WrapsLanguage(tab.HasSyntax ? tab.Grammar?.Id ?? SyntaxHighlighter.PlainText : null);
        Wire(tab);
        // Tabs selects the first tab it's given during Add, so register it first for ActiveTabChanged listeners to
        // see — and announce it before that, so the file is being watched by the time anything reacts to it (#269).
        _byPath[tab.File.FullName] = tab;
        TabsChanged?.Invoke(this, EventArgs.Empty);
        if (index is { } at) InsertTab(at, tab);
        else Add(tab);
        Value = tab;
        return tab;
    }

    private void Wire(EditorTab tab)
    {
        EventHandler saved = (_, _) => FileSaved?.Invoke(this, tab.File);
        EventHandler baseline = (_, _) => BaselineReset?.Invoke(this, tab);
        EventHandler<CopyOutcome> copied = (_, outcome) => Copied?.Invoke(this, outcome);
        EventHandler refused = (_, _) => EditRefused?.Invoke(this, tab);
        EventHandler<(int Row, int Column)> moved = (_, p) => CursorMoved?.Invoke(this, (tab.File, p.Row, p.Column));
        EventHandler grammar = (_, _) => GrammarChanged?.Invoke(this, tab);
        EventHandler<int> pinned = (_, line) => PinnedLineClicked?.Invoke(this, (tab, line));
        tab.Saved += saved;
        tab.BaselineReset += baseline;
        tab.Copied += copied;
        tab.EditRefused += refused;
        tab.CursorMoved += moved;
        tab.GrammarChanged += grammar;
        tab.PinnedLineClicked += pinned;
        _unwire[tab] = () =>
        {
            tab.Saved -= saved;
            tab.BaselineReset -= baseline;
            tab.Copied -= copied;
            tab.EditRefused -= refused;
            tab.CursorMoved -= moved;
            tab.GrammarChanged -= grammar;
            tab.PinnedLineClicked -= pinned;
        };
    }

    /// <summary>Moves <paramref name="tab"/> into <paramref name="other"/> and makes it active there.</summary>
    public void MoveTo(EditorGroup other, View tab)
    {
        var strip = TabCollection.ToList();
        if (!strip.Contains(tab)) return;
        var before = strip.IndexOf(tab);

        if (tab is EditorTab editor)
        {
            _byPath.Remove(editor.File.FullName);
            if (_unwire.Remove(editor, out var unwire)) unwire();
        }
        if (tab is DiffTab diff) _diffs.Remove(diff);
        if (tab is DocumentTab document) _documents.Remove(document.File.FullName);
        Remove(tab);

        var remaining = TabCollection.ToList();
        if (remaining.Count == 0) ClearValue();
        else if (Value is null || ReferenceEquals(Value, tab)) Value = remaining[Math.Min(before, remaining.Count - 1)];

        other.Adopt(tab);
        TabsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Adopt(View tab)
    {
        switch (tab)
        {
            case EditorTab editor:
                Wire(editor);
                _byPath[editor.File.FullName] = editor;
                break;
            case DiffTab diff:
                _diffs.Add(diff);
                break;
            case DocumentTab document:
                _documents[document.File.FullName] = document;
                break;
        }
        TabsChanged?.Invoke(this, EventArgs.Empty);
        Add(tab);
        Value = tab;
    }

    /// <summary>Returns null, opening nothing, when the buffer matches the file on disk.</summary>
    public DiffTab? CompareToSaved(EditorTab source) =>
        Compare(source, "saved", () => DiffTab.ReadLines(source.File));

    /// <summary>Opens or focuses the diff of <paramref name="readLeft"/> against the buffer; null, opening nothing, when they match.</summary>
    public DiffTab? Compare(EditorTab source, string label, Func<IReadOnlyList<string>> readLeft, string? key = null)
    {
        if (readLeft().SequenceEqual(source.SnapshotLines, StringComparer.Ordinal)) return null;

        var tab = FindDiff(source, key ?? label);
        if (tab is null)
        {
            tab = new DiffTab(source, label, readLeft, _syntax, key);
            _diffs.Add(tab);
            Add(tab);
        }
        // Refreshes it, via ValueChanged, unless it's already showing.
        if (ReferenceEquals(Value, tab)) tab.Refresh();
        else Value = tab;
        return tab;
    }

    /// <summary>Opens or focuses the diff of a file deleted in this branch (#182); there's no editor tab and nothing on the right.</summary>
    public DiffTab CompareDeleted(IFileInfo file, string label, Func<IReadOnlyList<string>> readLeft, string key)
    {
        if (FocusDeletedDiff(file, key) is { } open) return open;

        var tab = new DiffTab(file, label, readLeft, _syntax, key) { Settings = Settings };
        _diffs.Add(tab);
        Add(tab);
        Value = tab;
        return tab;
    }

    /// <summary>Opens or focuses the diff of a file between two revisions (#331); there's no editor tab.</summary>
    public DiffTab CompareRevisions(IFileInfo file, string leftLabel, IReadOnlyList<string> left, string rightLabel, IReadOnlyList<string> right)
    {
        var tab = _diffs.FirstOrDefault(d => d.RightLabel == rightLabel && d.LeftLabel == leftLabel && d.File.FullName == file.FullName);
        if (tab is null)
        {
            tab = new DiffTab(file, leftLabel, left, rightLabel, right, _syntax) { Settings = Settings };
            _diffs.Add(tab);
            Add(tab);
        }
        if (ReferenceEquals(Value, tab)) tab.Refresh();
        else Value = tab;
        return tab;
    }

    /// <summary>
    /// Opens <paramref name="lines"/> as an unsaved tab at <paramref name="file"/>'s path — the base version of a
    /// file this branch deleted (#247). Nothing is written; Ctrl+S is what puts the file back. An open tab for
    /// that path is focused instead.
    /// </summary>
    public EditorTab Restore(IFileInfo file, IReadOnlyList<string> lines) =>
        Focus(file.FullName) ?? Track(EditorTab.Unsaved(file, string.Join('\n', lines), _syntax));

    /// <summary>Focuses an open deleted-file diff (#182); null when there is none.</summary>
    public DiffTab? FocusDeletedDiff(IFileInfo file, string key)
    {
        if (_diffs.FirstOrDefault(d => d.IsDeleted && d.LeftKey == key && d.File.FullName == file.FullName) is not { } tab) return null;
        if (ReferenceEquals(Value, tab)) tab.Refresh();
        else Value = tab;
        return tab;
    }

    public bool HasDiff(EditorTab source, string label) => FindDiff(source, label) is not null;

    /// <summary>Focuses an open diff of <paramref name="source"/> against <paramref name="label"/>; null when there is none.</summary>
    public DiffTab? FocusDiff(EditorTab source, string label)
    {
        if (FindDiff(source, label) is not { } tab) return null;
        if (ReferenceEquals(Value, tab)) tab.Refresh();
        else Value = tab;
        return tab;
    }

    private DiffTab? FindDiff(EditorTab source, string key) =>
        _diffs.FirstOrDefault(d => d.Source == source && d.LeftKey == key);

    public void CloseActive()
    {
        if (Value is { } tab) Close(tab);
    }

    /// <summary>Closes a file's tab and its diffs, discarding unsaved changes.</summary>
    public void CloseEditor(EditorTab tab) => Close(tab);

    /// <summary>Closes a diff tab, leaving the file's own tab open.</summary>
    public void CloseDiff(DiffTab diff) => Close(diff);

    /// <summary>Every tab but the active one and, when that's a diff, its file's tab.</summary>
    public IReadOnlyList<View> Others =>
        Value is not { } active ? [] : [.. TabCollection.Where(t => t != active && t != (active as DiffTab)?.Source)];

    /// <summary>Closes <paramref name="tabs"/>, discarding unsaved changes.</summary>
    public void Close(IReadOnlyList<View> tabs)
    {
        foreach (var tab in tabs.Where(t => TabCollection.Contains(t)))
            Close(tab);
    }

    public IEnumerable<EditorTab> TabsUnder(string path) =>
        _byPath.Values.Where(t => FilePaths.IsSameOrUnder(t.File.FullName, path));

    /// <summary>Discards unsaved changes.</summary>
    public void CloseUnder(string path)
    {
        foreach (var tab in TabsUnder(path).ToList())
            Close(tab);
    }

    public void Relocate(string from, string to)
    {
        var tabs = _byPath.Values.ToList();
        foreach (var tab in tabs.Where(t => FilePaths.IsSameOrUnder(t.File.FullName, from)))
            tab.Relocate(tab.File.FileSystem.FileInfo.New(FilePaths.Rebase(tab.File.FullName, from, to)));
        foreach (var diff in _diffs)
            diff.UpdateTitle();

        _byPath.Clear();
        foreach (var tab in tabs)
            _byPath[tab.File.FullName] = tab;
        TabsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Close(View tab)
    {
        if (tab is EditorTab closingEditor) EditorClosing?.Invoke(this, closingEditor);
        List<View> closing = tab is EditorTab editor ? [.. _diffs.Where(d => d.Source == editor), tab] : [tab];
        var strip = TabCollection.ToList();
        var before = strip.Take(strip.IndexOf(tab)).Count(t => !closing.Contains(t));
        var wasActive = Value is not null && closing.Contains(Value);

        foreach (var closed in closing)
        {
            if (closed is EditorTab e)
            {
                _byPath.Remove(e.File.FullName);
                if (_unwire.Remove(e, out var unwire)) unwire();
            }
            if (closed is DiffTab d) _diffs.Remove(d);
            if (closed is DocumentTab doc) _documents.Remove(doc.File.FullName);
            Remove(closed);
            closed.Dispose();
        }

        var remaining = strip.Where(t => !closing.Contains(t)).ToList();
        if (tab is EditorTab closedEditor) EditorClosed?.Invoke(this, closedEditor);
        if (remaining.Count == 0) ClearValue();
        else if (wasActive) Value = remaining[Math.Min(before, remaining.Count - 1)];
        TabsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Close every open tab — used when switching workspace folders.</summary>
    public void CloseAll()
    {
        foreach (var tab in TabCollection.ToList())
        {
            Remove(tab);
            tab.Dispose();
        }
        _byPath.Clear();
        _unwire.Clear();
        _diffs.Clear();
        _documents.Clear();
        TabsChanged?.Invoke(this, EventArgs.Empty);
        ClearValue();
    }

    // Removing the selected tab when it's the last one makes TG's Tabs null its value silently — no
    // ValueChanged — so raise ActiveTabChanged ourselves; listeners (find bar, history) must see "no editor".
    private void ClearValue()
    {
        if (Value is null) ActiveTabChanged?.Invoke(this, null);
        else Value = null;
    }

    public void SaveActive() => ActiveTab?.Save();

    /// <summary>Re-pick every tab's grammar after the associations change; tabs with a chosen grammar keep it.</summary>
    public void InferGrammars()
    {
        foreach (var tab in _byPath.Values)
            tab.InferGrammar();
    }

    public void NextTab() => CycleTab(forward: true);
    public void PreviousTab() => CycleTab(forward: false);

    public bool FocusByIndex(int index)
    {
        var tabs = TabCollection.ToList();
        if (index < 0 || index >= tabs.Count) return false;
        Value = tabs[index];
        return true;
    }

    public bool FocusActive() => Value switch
    {
        EditorTab tab => tab.FocusContent(),
        DiffTab diff => diff.SetFocus(),
        DocumentTab document => document.FocusContent(),
        WalkthroughTab walkthrough => walkthrough.SetFocus(),
        _ => false,
    };

    private void CycleTab(bool forward)
    {
        var tabs = TabCollection.ToList();
        if (tabs.Count < 2 || Value is null) return;
        var i = tabs.IndexOf(Value);
        var n = tabs.Count;
        var next = forward ? (i + 1) % n : (i - 1 + n) % n;
        Value = tabs[next];
    }
}
