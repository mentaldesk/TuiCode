using System.Diagnostics;
using MentalDesk.Tui;
using System.Globalization;
using Terminal.Gui.Text;
using TuiCode.Abstractions;
using TuiCode.Syntax;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace TuiCode.Editor;

/// <summary>Where <c>Enter</c> on a walkthrough row goes: a 1-based line of a file in the branch.</summary>
public readonly record struct WalkthroughTarget(string Path, int Line);

/// <summary>A find match (#719): <see cref="Column"/> and <see cref="Length"/> are UTF-16 chars of the row's text.</summary>
public readonly record struct WalkthroughMatch(int Stop, int Row, int Column, int Length);

/// <summary>The lines of a file around the current row, 0-based and inclusive, in the side of it the walkthrough shows.</summary>
public sealed record WalkthroughBlock(FileDiff File, int First, int Last)
{
    public IReadOnlyList<string> Text => File.IsDeleted ? File.Before : File.After;
}

/// <summary>
/// A walkthrough (#719) in the editor group, one stop at a time: its notes and flags, then its code from the
/// branch's diff, unified, with the diff's tints and syntax colours. The introduction is stop 0.
/// </summary>
public sealed class WalkthroughTab : FrameView
{
    private readonly SyntaxHighlighter? _syntax;
    private readonly string _introTitle;
    private readonly TokenPalette _palette = new();
    private readonly ScrollBar _scrollBar;
    private readonly Dictionary<string, (LineTokenCache? Before, LineTokenCache? After)> _tokens = new(StringComparer.Ordinal);
    private readonly Dictionary<int, (int Current, int Top)> _places = [];
    private readonly HashSet<int> _moreOpen = [];
    private readonly HashSet<GitHubReviewThread> _expanded = [];
    private IReadOnlyList<GitHubReviewThread> _threads = [];
    private IReadOnlyList<DraftComment> _drafts = [];
    private IReadOnlyList<WalkthroughMatch> _found = [];
    private WalkthroughMatch? _currentMatch;
    private View? _header;
    private IReadOnlyList<PageRow> _rows = [];
    private IReadOnlyList<int> _changes = [];
    private int _laidWidth = -1;
    private int _top;
    private int _current;
    private (string Path, DiffLine Line)? _anchor;
    private int? _pressed;
    private int _column;
    private bool _syncingScrollBar;

    public WalkthroughTab(Walkthrough walkthrough, IReadOnlyDictionary<string, FileDiff> files, string title, string introTitle, SyntaxHighlighter? syntax = null)
    {
        Walkthrough = walkthrough;
        Files = files;
        Title = title;
        _introTitle = introTitle;
        _syntax = syntax;
        BorderStyle = LineStyle.None;
        CanFocus = true;

        _scrollBar = new ScrollBar
        {
            Orientation = Orientation.Vertical,
            X = Pos.AnchorEnd(),
            Height = Dim.Fill(),
            VisibilityMode = ScrollBarVisibilityMode.Auto,
        };
        _scrollBar.VisibleChanged += (_, _) => Padding!.Thickness = Padding.Thickness with { Right = _scrollBar.Visible ? 1 : 0 };
        _scrollBar.ValueChanged += (_, e) =>
        {
            if (!_syncingScrollBar) ScrollTo(e.NewValue);
        };
        Padding!.GetOrCreateView().Add(_scrollBar);
        ViewportChanged += (_, _) => Relayout();

        AddCommand(Command.Up, () => Go(_current - 1));
        AddCommand(Command.Down, () => Go(_current + 1));
        AddCommand(Command.PageUp, () => Page(-1));
        AddCommand(Command.PageDown, () => Page(1));
        AddCommand(Command.Start, () => Go(0));
        AddCommand(Command.End, () => Go(int.MaxValue));
        AddCommand(Command.ScrollUp, () => ScrollTo(_top - 1));
        AddCommand(Command.ScrollDown, () => ScrollTo(_top + 1));
        KeyBindings.Add(Key.CursorUp, Command.Up);
        KeyBindings.Add(Key.CursorDown, Command.Down);
        KeyBindings.Add(Key.PageUp, Command.PageUp);
        KeyBindings.Add(Key.PageDown, Command.PageDown);
        KeyBindings.Add(Key.Home, Command.Start);
        KeyBindings.Add(Key.End, Command.End);
        MouseBindings.Add(MouseFlags.WheeledUp, Command.ScrollUp);
        MouseBindings.Add(MouseFlags.WheeledDown, Command.ScrollDown);
        Relayout();
    }

    protected override bool OnMouseEvent(Mouse mouse)
    {
        const MouseFlags buttons = MouseFlags.LeftButtonPressed | MouseFlags.LeftButtonReleased | MouseFlags.LeftButtonClicked;
        var flags = mouse.Flags;
        if ((flags & buttons) == 0 || mouse.Position is not { } point) return base.OnMouseEvent(mouse);
        if (flags.HasFlag(MouseFlags.LeftButtonReleased))
        {
            _pressed = null;
            App?.Mouse.UngrabMouse();
            return true;
        }

        var dragging = flags.HasFlag(MouseFlags.LeftButtonPressed) && flags.HasFlag(MouseFlags.PositionReport);
        if (dragging && point.Y < HeaderHeight) ScrollTo(_top - 1);
        else if (dragging && point.Y >= Viewport.Height) ScrollTo(_top + 1);
        if (!dragging && point.Y < HeaderHeight) return base.OnMouseEvent(mouse);
        var row = Math.Min(_rows.Count - 1, _top + Math.Clamp(point.Y, HeaderHeight, Math.Max(HeaderHeight, Viewport.Height - 1)) - HeaderHeight);
        if (row < 0) return true;

        if (dragging)
        {
            if (_pressed is { } pressed) SelectTo(CodeRow(pressed), CodeRow(row));
            return true;
        }
        if (flags.HasFlag(MouseFlags.LeftButtonPressed))
        {
            SetFocus();
            if (!flags.HasFlag(MouseFlags.Shift) || !SelectTo(CodeRow(_current), CodeRow(row))) Go(row);
            _pressed = row;
            if (App is { } app && !app.Mouse.IsGrabbed(this)) app.Mouse.GrabMouse(this);
            return true;
        }
        SetFocus();
        if (Selection is null) Go(row);
        return true;
    }

    /// <summary>The code rows selected with <c>Shift+↑ ↓</c> or a drag, all in one run of one file's code; null while nothing is.</summary>
    public (int First, int Last)? Selection
    {
        get
        {
            if (_anchor is not { } anchor) return null;
            var from = IndexOf(r => r.Kind == PageRowKind.Code && r.File?.Path == anchor.Path && r.Line == anchor.Line);
            var to = CodeRow(_current);
            return from >= 0 && to >= 0 && SameRun(from, to) ? (Math.Min(from, to), Math.Max(from, to)) : null;
        }
    }

    public void ClearSelection()
    {
        _anchor = null;
        SetNeedsDraw();
    }

    /// <summary>Moves to the next code row up (-1) or down (1) in this run, selecting from where it was; off code it just moves.</summary>
    public bool ExtendSelection(int direction)
    {
        var from = CodeRow(_current);
        if (from < 0) return Go(_current + direction);
        var to = from + direction;
        while (to >= 0 && to < _rows.Count && _rows[to].Kind == PageRowKind.Comment) to += direction;
        return to >= 0 && to < _rows.Count && SelectTo(from, to);
    }

    /// <summary>The file the selection is in.</summary>
    public FileDiff? SelectedFile => Selection is { } s ? _rows[s.First].File : null;

    /// <summary>The branch's 1-based lines the selection covers, first to last; null when it covers only removed lines.</summary>
    public (int First, int Last)? SelectedNewLines =>
        SelectedCode().Select(r => r.Line.New).OfType<int>().ToList() is { Count: > 0 } lines ? (lines.Min(), lines.Max()) : null;

    /// <summary>The first flag on a selected line.</summary>
    public WalkthroughFlag? SelectedFlag => SelectedCode().Select(r => r.Flag).FirstOrDefault(f => f is not null);

    /// <summary>What <c>Ctrl+C</c> copies: the selected lines as the page shows them, or the current row's text.</summary>
    public string SelectedText => Selection is null
        ? Current is { } row ? TextOf(row) : string.Empty
        : string.Join('\n', SelectedCode().Select(r => r.Line.Text));

    private IEnumerable<PageRow> SelectedCode() => Selection is { } s
        ? Enumerable.Range(s.First, s.Last - s.First + 1).Select(i => _rows[i]).Where(r => r.Kind == PageRowKind.Code)
        : [];

    private bool SelectTo(int from, int to)
    {
        if (from < 0 || to < 0 || !SameRun(from, to)) return false;
        _anchor ??= (_rows[from].File!.Path, _rows[from].Line);
        return MoveTo(to);
    }

    // The code row a row is, or the one a comment row sits under; -1 elsewhere.
    private int CodeRow(int index)
    {
        while (index >= 0 && index < _rows.Count && _rows[index].Kind == PageRowKind.Comment) index--;
        return index >= 0 && index < _rows.Count && _rows[index].Kind == PageRowKind.Code ? index : -1;
    }

    // Nothing but one file's code and its comments between the two rows.
    private bool SameRun(int a, int b)
    {
        var file = _rows[a].File;
        for (var i = Math.Min(a, b); i <= Math.Max(a, b); i++)
            if (_rows[i] is not { Kind: PageRowKind.Code or PageRowKind.Comment } row || row.File != file) return false;
        return true;
    }

    /// <summary>Raised when what find searches has changed: the walkthrough, its comments, a fold, or the width it's laid out at.</summary>
    public event EventHandler? ContentChanged;

    public IEnumerable<(int Stop, int Row, string Text)> SearchRows()
    {
        for (var stop = 0; stop <= Walkthrough.Stops.Count; stop++)
        {
            var rows = stop == Stop ? _rows : LayStop(stop, Math.Max(1, _laidWidth));
            for (var i = 0; i < rows.Count; i++)
                if (TextOf(rows[i]) is { Length: > 0 } text) yield return (stop, i, text);
        }
    }

    public void SetHighlights(IReadOnlyList<WalkthroughMatch> matches)
    {
        _found = matches;
        if (_currentMatch is { } current && !matches.Contains(current)) _currentMatch = null;
        SetNeedsDraw();
    }

    /// <summary>Shows <paramref name="match"/>'s stop, moves to its row and scrolls it into view, sideways too on a code row.</summary>
    public void ShowMatch(WalkthroughMatch match)
    {
        if (match.Stop != Stop) ShowStop(match.Stop, atTitle: true);
        _currentMatch = match;
        Go(match.Row);
        if (match.Row < _top + 1 || match.Row >= _top + PageHeight - 1) ScrollTo(match.Row - 2);
        if (_rows.ElementAtOrDefault(match.Row) is { Kind: PageRowKind.Code } row)
        {
            var start = Cells(row.Line.Text, match.Column);
            var end = Cells(row.Line.Text, match.Column + match.Length);
            if (start < _column || end > _column + CodeWidth) _column = Math.Clamp(start - 4, 0, MaxColumn);
        }
        SetNeedsDraw();
    }

    public void ClearCurrentMatch()
    {
        _currentMatch = null;
        SetNeedsDraw();
    }

    public (int Stop, int Row) Origin => (Stop, _current);

    /// <summary>Docks <paramref name="header"/> (the find bar) above the page; null removes it without disposing it.</summary>
    public void SetHeader(View? header)
    {
        if (ReferenceEquals(_header, header)) return;
        if (_header is not null) Remove(_header);
        _header = header;
        if (header is not null)
        {
            header.X = 0;
            header.Y = 0;
            header.Width = Dim.Fill();
            Add(header);
        }
        SetNeedsLayout();
        MoveTo(_current);
    }

    private int HeaderHeight => _header?.Height is DimAbsolute { Size: var height } ? height : 0;

    private static string TextOf(PageRow row) => row.Kind switch
    {
        PageRowKind.Code => row.Line.Text,
        PageRowKind.Gap or PageRowKind.Blank => string.Empty,
        _ => string.Concat(row.Spans.Select(s => s.Text)),
    };

    // The cells before the first `chars` UTF-16 chars, with tabs to the next multiple of 4, as DrawText lays them out.
    private static int Cells(string text, int chars)
    {
        var col = 0;
        var read = 0;
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (read < chars && elements.MoveNext())
        {
            var grapheme = elements.GetTextElement();
            col += grapheme == "\t" ? 4 - col % 4 : Math.Max(1, grapheme.GetColumns(false));
            read += grapheme.Length;
        }
        return col;
    }

    public Walkthrough Walkthrough { get; private set; }

    internal Times Times { get; set; } = new();

    public DraftComment? CurrentDraft => Current?.Draft;

    public GitHubReviewThread? CurrentThread => Current?.Thread;

    public void ShowComments(IReadOnlyList<GitHubReviewThread> threads, IReadOnlyList<DraftComment> drafts)
    {
        _threads = threads;
        _drafts = drafts;
        _expanded.RemoveWhere(thread => !threads.Contains(thread));
        Relayout(force: true, changed: true);
    }

    public void ReplaceThread(GitHubReviewThread thread, GitHubReviewThread updated)
    {
        if (_expanded.Remove(thread)) _expanded.Add(updated);
        ShowComments([.. _threads.Select(t => t == thread ? updated : t)], _drafts);
    }

    public IReadOnlyDictionary<string, FileDiff> Files { get; private set; }

    /// <summary>While the agent is writing the walkthrough: the tab says so, and which stops it has only outlined.</summary>
    public bool Writing
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Relayout(force: true);
            Spin();
        }
    }

    private static readonly SpinnerStyle Spinner = new SpinnerStyle.Dots();
    private int _frame;
    private bool _spinning;
    private bool _disposed;

    private void Spin()
    {
        if (_spinning || !Writing || App is not { } app) return;
        _spinning = true;
        app.AddTimeout(TimeSpan.FromMilliseconds(Spinner.SpinDelay), () =>
        {
            _frame++;
            _spinning = Writing && !_disposed;
            if (_rows.Skip(_top).Take(PageHeight).Any(r => r.Busy)) SetNeedsDraw();
            return _spinning;
        });
    }


    /// <summary>Takes up a newer copy of the walkthrough, staying on the stop and row it was on.</summary>
    public void Update(Walkthrough walkthrough, IReadOnlyDictionary<string, FileDiff> files)
    {
        Walkthrough = walkthrough;
        Files = files;
        if (Stop > walkthrough.Stops.Count)
        {
            ShowStop(walkthrough.Stops.Count, atTitle: true);
            return;
        }
        Relayout(force: true, changed: true);
        SetNeedsDraw();
    }

    /// <summary>The run of code the current row is in, or the first under a file's heading; null elsewhere.</summary>
    public WalkthroughBlock? Block
    {
        get
        {
            var at = _current;
            if (Current is { Kind: PageRowKind.File }) at++;
            if (at >= _rows.Count || _rows[at] is not { Kind: PageRowKind.Code or PageRowKind.Comment, File: { } file }) return null;
            bool Inside(int i) => _rows[i] is { Kind: PageRowKind.Code or PageRowKind.Comment } row && row.File == file;
            var (first, last) = (at, at);
            while (first > 0 && Inside(first - 1)) first--;
            while (last < _rows.Count - 1 && Inside(last + 1)) last++;
            var places = Enumerable.Range(first, last - first + 1).Where(i => _rows[i].Kind == PageRowKind.Code).Select(i => _rows[i].Line.Place).ToList();
            var count = (file.IsDeleted ? file.Before : file.After).Count;
            var top = Math.Clamp(places.Min() - 1, 0, Math.Max(0, count - 1));
            return new WalkthroughBlock(file, top, Math.Clamp(places.Max() - 1, top, Math.Max(0, count - 1)));
        }
    }

    /// <summary>The stop showing; 0 is the introduction.</summary>
    public int Stop { get; private set; }

    public event EventHandler<int>? StopChanged;

    /// <summary>Raised as the tab is closed, however that happens, so the Review tab can leave walkthrough mode.</summary>
    public event EventHandler? Closed;

    public IReadOnlyList<PageRow> Rows => _rows;

    public int CurrentRow => _current;

    public int TopRow => _top;

    public PageRow? Current => _current < _rows.Count ? _rows[_current] : null;

    public bool IsFocused => App?.Navigation?.GetFocused() is { } focused && IsInHierarchy(this, focused, includeAdornments: true);

    /// <summary>The 1-based change the current row is in or below; 0 above the first.</summary>
    public int CurrentChange => _changes.Count(start => start <= _current);

    public string Status
    {
        get
        {
            if (Stop == 0) return $"Introduction  •  {Walkthrough.Stops.Count} stops";
            var (added, removed) = Counts(Walkthrough.Stops[Stop - 1]);
            var change = (_changes.Count, CurrentChange) switch
            {
                (0, _) => "No changes",
                (var count, 0) => $"{count} {Plural.Of(count, "change")}",
                var (count, current) => $"Change {current} of {count}",
            };
            var selected = Selection is null ? string.Empty : $"  •  {Plural.Count(SelectedCode().Count(), "line")} selected";
            return $"Stop {Stop} of {Walkthrough.Stops.Count}  •  +{added} −{removed}  •  {change}{selected}";
        }
    }

    /// <summary>Shows <paramref name="stop"/> where it was left, or at its title the first time.</summary>
    public void ShowStop(int stop, bool atTitle = false)
    {
        stop = Math.Clamp(stop, 0, Walkthrough.Stops.Count);
        _places[Stop] = (_current, _top);
        Stop = stop;
        _anchor = null;
        (_current, _top) = atTitle ? (0, 0) : _places.GetValueOrDefault(stop);
        _column = 0;
        Relayout(force: true);
        StopChanged?.Invoke(this, stop);
    }

    /// <summary>The next change in this stop, or the next stop's title; false at the walkthrough's last change.</summary>
    public bool NextChange()
    {
        if (_changes.FirstOrDefault(c => c > _current, -1) is var next and >= 0)
        {
            ShowChange(next);
            return true;
        }
        if (Stop >= Walkthrough.Stops.Count) return false;
        ShowStop(Stop + 1, atTitle: true);
        return true;
    }

    /// <summary>The previous change, the stop's title, or the previous stop's last change; false at the introduction's top.</summary>
    public bool PreviousChange()
    {
        if (_changes.LastOrDefault(c => c < _current, -1) is var previous and >= 0)
        {
            ShowChange(previous);
            return true;
        }
        if (_current > 0)
        {
            Go(0);
            return true;
        }
        if (Stop == 0) return false;
        ShowStop(Stop - 1, atTitle: true);
        if (_changes.Count > 0) ShowChange(_changes[^1]);
        return true;
    }

    /// <summary>
    /// <c>Enter</c>: the line of the file a code row shows, or of a flag that isn't on this page. A flag on the page
    /// moves to its line, a gap or the meta row to the stop it names, and the fold of similar changes opens or shuts.
    /// </summary>
    public WalkthroughTarget? Activate()
    {
        switch (Current)
        {
            case { Kind: PageRowKind.Code, File: { } file } row:
                return new WalkthroughTarget(file.Path, row.Line.New ?? row.Line.Place);
            case { Kind: PageRowKind.File, File: { } file }:
                return new WalkthroughTarget(file.Path, file.Lines.FirstOrDefault(l => l.IsChange).Place);
            case { Kind: PageRowKind.Flag, Flag: { } flag }:
                var at = IndexOf(r => r.Kind == PageRowKind.Code && r.File?.Path == flag.Path && r.Line.New == flag.Line);
                if (at < 0) return flag.Path.Length > 0 ? new WalkthroughTarget(flag.Path, flag.Line) : null;
                ShowChange(at);
                return null;
            case { Kind: PageRowKind.Comment, Thread: { } thread }:
                if (!_expanded.Add(thread)) _expanded.Remove(thread);
                Relayout(force: true, changed: true);
                return null;
            case { Kind: PageRowKind.More }:
                if (!_moreOpen.Remove(Stop)) _moreOpen.Add(Stop);
                Relayout(force: true, changed: true);
                return null;
            case { Kind: PageRowKind.Gap or PageRowKind.Meta, Stop: { } stop }:
                ShowStop(stop, atTitle: true);
                return null;
            default:
                return null;
        }
    }

    public void ScrollSideways(int direction, bool page = false)
    {
        var step = page ? Math.Max(1, CodeWidth - 2) : 1;
        _column = Math.Clamp(_column + direction * step, 0, MaxColumn);
        SetNeedsDraw();
    }

    private int PageHeight => Math.Max(1, Viewport.Height - HeaderHeight);

    private int Digits => Math.Max(3, Files.Values.Select(f => Math.Max(f.Before.Count, f.After.Count)).DefaultIfEmpty().Max().ToString(CultureInfo.InvariantCulture).Length);

    private int CodeX => 1 + Digits + 1 + Digits + 1 + 2;

    private int CodeWidth => Math.Max(1, Viewport.Width - CodeX);

    private int MaxColumn => Math.Max(0, _rows.Where(r => r.Kind == PageRowKind.Code).Select(r => r.Line.Text.GetColumns()).DefaultIfEmpty().Max() - CodeWidth);

    private (int Added, int Removed) Counts(WalkthroughStop stop)
    {
        var lines = stop.Changes.Concat(stop.More)
            .Where(r => Files.ContainsKey(r.Path))
            .SelectMany(r => Files[r.Path].Select(r.From, r.To).Select(i => (r.Path, i)))
            .Distinct()
            .Select(p => Files[p.Path].Lines[p.i])
            .ToList();
        return (lines.Count(l => l.Kind == DiffLineKind.Added), lines.Count(l => l.Kind == DiffLineKind.Removed));
    }

    private int IndexOf(Func<PageRow, bool> match)
    {
        for (var i = 0; i < _rows.Count; i++)
            if (match(_rows[i])) return i;
        return -1;
    }

    private void ShowChange(int row)
    {
        Go(row);
        ScrollTo(row - 2);
    }

    private void Relayout(bool force = false, bool changed = false)
    {
        var width = Viewport.Width;
        if (!force && width == _laidWidth) return;
        changed |= width != _laidWidth;
        _laidWidth = width;
        _rows = LayStop(Stop, width);
        _changes = WalkthroughPage.ChangeStarts(_rows);
        _current = Math.Clamp(_current, 0, Math.Max(0, _rows.Count - 1));
        ScrollTo(_top);
        if (changed) ContentChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Scrolls a page up (-1) or down (1), taking the current row with it.</summary>
    public bool Page(int direction)
    {
        ScrollTo(_top + direction * PageHeight);
        return Go(_current + direction * PageHeight);
    }

    private IReadOnlyList<PageRow> LayStop(int stop, int width) =>
        WalkthroughPage.Lay(Walkthrough, stop, Files, width, _moreOpen.Contains(stop), _introTitle, Writing,
            new PageComments(_threads, _drafts, _expanded.Contains, Times));

    private bool Go(int row)
    {
        _anchor = null;
        return MoveTo(row);
    }

    private bool MoveTo(int row)
    {
        _current = Math.Clamp(row, 0, Math.Max(0, _rows.Count - 1));
        if (_current < _top) ScrollTo(_current);
        else if (_current >= _top + PageHeight) ScrollTo(_current - PageHeight + 1);
        SetNeedsDraw();
        return true;
    }

    private bool ScrollTo(int top)
    {
        _top = Math.Clamp(top, 0, Math.Max(0, _rows.Count - PageHeight));
        _syncingScrollBar = true;
        try
        {
            _scrollBar.VisibleContentSize = PageHeight;
            _scrollBar.ScrollableContentSize = _rows.Count;
            _scrollBar.Value = _top;
        }
        finally { _syncingScrollBar = false; }
        SetNeedsDraw();
        return true;
    }

    protected override bool OnDrawingContent(DrawContext? context)
    {
        Spin();
        var normal = GetAttributeForRole(VisualRole.Editable);
        var faint = normal with { Style = normal.Style | TextStyle.Faint };
        var styles = new Styles(
            normal,
            faint,
            normal with { Style = normal.Style | TextStyle.Bold },
            GetAttributeForRole(VisualRole.HotNormal) with { Background = normal.Background, Style = TextStyle.Underline },
            GetAttributeForRole(VisualRole.Focus),
            normal with { Background = ThemeColor("diffEditor.removedLineBackground") ?? DiffTab.DefaultRemoved },
            normal with { Background = ThemeColor("diffEditor.insertedLineBackground") ?? DiffTab.DefaultInserted });
        PrepareSyntax();
        var selection = Selection;
        var selected = GetAttributeForRole(VisualRole.Active);

        var header = HeaderHeight;
        for (var y = header; y < Viewport.Height; y++)
        {
            var index = _top + y - header;
            Fill(0, y, Viewport.Width, normal);
            if (index >= _rows.Count) continue;
            var row = _rows[index];
            switch (row.Kind)
            {
                case PageRowKind.Code:
                    DrawCode(y, row, styles, index == _current, selection is { } s && index >= s.First && index <= s.Last ? selected : null);
                    break;
                case PageRowKind.Comment:
                    DrawComment(y, row, normal, index == _current);
                    break;
                case PageRowKind.File:
                    DrawFile(y, row, styles);
                    break;
                case PageRowKind.Gap:
                    DrawGap(y, row, styles);
                    break;
                case PageRowKind.Flag:
                    var colour = FlagColour(row.Flag!.Kind, faint);
                    Write(2, y, "▌", colour);
                    DrawSpans(4, y, Viewport.Width - 4, row.Spans, styles, normal, colour with { Style = TextStyle.Bold });
                    break;
                case PageRowKind.Title:
                    DrawSpans(2, y, Viewport.Width - 2, row.Spans, styles, styles.Strong);
                    break;
                case var _ when row.Busy && Writing:
                    Write(2, y, Spinner.Sequence[_frame % Spinner.Sequence.Length], normal);
                    DrawSpans(4, y, Viewport.Width - 4, row.Spans, styles, normal);
                    break;
                default:
                    DrawSpans(2, y, Viewport.Width - 2, row.Spans, styles, normal);
                    break;
            }
            DrawFound(y, index, row);
            if (index == _current) Write(0, y, "▌", styles.Current with { Background = normal.Background, Foreground = styles.Current.Background });
        }
        return true;
    }

    private void DrawFound(int y, int index, PageRow row)
    {
        if (_found.Count == 0) return;
        var text = TextOf(row);
        foreach (var match in _found)
        {
            if (match.Stop != Stop || match.Row != index || match.Column + match.Length > text.Length) continue;
            var attribute = GetAttributeForRole(match == _currentMatch ? VisualRole.Active : VisualRole.Highlight);
            var found = text.Substring(match.Column, match.Length);
            if (row.Kind == PageRowKind.Code)
            {
                var start = Cells(text, match.Column) - _column;
                if (start >= 0 && start < CodeWidth) Write(CodeX + start, y, Cut(found, CodeWidth - start), attribute);
                continue;
            }
            var x = row.Kind switch
            {
                PageRowKind.Flag => 4,
                PageRowKind.File => 5,
                PageRowKind.Comment => CodeX,
                _ when row.Busy && Writing => 4,
                _ => 2,
            };
            Write(x + text[..match.Column].GetColumns(), y, found, attribute);
        }
    }

    private readonly record struct Styles(Attribute Normal, Attribute Faint, Attribute Strong, Attribute Link, Attribute Current, Attribute Removed, Attribute Inserted);

    private void DrawCode(int y, PageRow row, Styles styles, bool current, Attribute? selected)
    {
        var line = row.Line;
        var tint = line.Kind switch
        {
            DiffLineKind.Added => styles.Inserted,
            DiffLineKind.Removed => styles.Removed,
            _ => styles.Normal,
        };
        if (current) tint = DiffTab.Lift(tint);
        Fill(1, y, Viewport.Width - 1, tint);
        var digits = Digits;
        var numbers = current ? styles.Current : tint with { Style = tint.Style | TextStyle.Faint };
        var old = line.Old?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        var @new = line.New?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        Write(1, y, $"{old.PadLeft(digits)} {@new.PadLeft(digits)}", numbers);
        var x = 1 + digits * 2 + 1;
        if (row.Flag is { } flag) Write(x, y, "●", FlagColour(flag.Kind, styles.Faint) with { Background = tint.Background });
        Write(x + 1, y, line.Kind switch { DiffLineKind.Added => "+", DiffLineKind.Removed => "−", _ => " " }, tint);
        var file = row.File!;
        var tokens = _tokens.GetValueOrDefault(file.Path);
        var cache = line.New is null ? tokens.Before : tokens.After;
        var source = line.New is { } n ? n - 1 : line.Old!.Value - 1;
        if (selected is { } s)
        {
            Fill(CodeX, y, CodeWidth, s);
            DrawText(CodeX, y, CodeWidth, line.Text, s, null);
        }
        else DrawText(CodeX, y, CodeWidth, line.Text, tint, cache?.TokensFor(source));
    }

    private void DrawComment(int y, PageRow row, Attribute normal, bool current)
    {
        var tint = normal with { Background = ThemeColor("editorCommentsWidget.rangeBackground") ?? DiffTab.DefaultComment };
        if (current) tint = DiffTab.Lift(tint);
        if (row.Thread is { Resolved: true }) tint = tint with { Style = tint.Style | TextStyle.Faint };
        Fill(1, y, Viewport.Width - 1, tint);
        var trailing = row.Trailing is { Length: > 0 } t ? $" {t}" : string.Empty;
        var width = Math.Max(0, Viewport.Width - CodeX - trailing.GetColumns());
        Write(CodeX, y, Cut(row.Spans[0].Text, width), tint);
        if (trailing.Length > 0) Write(Viewport.Width - trailing.GetColumns(), y, trailing, tint);
    }

    private void DrawFile(int y, PageRow row, Styles styles)
    {
        var width = Viewport.Width - 2;
        var path = row.Spans.Count > 0 ? row.Spans[0].Text : string.Empty;
        var counts = row.File is { } f ? $" {(f.IsNew ? "new file  " : f.IsDeleted ? "deleted  " : "")}+{f.Added} −{f.Removed} ──" : " ──";
        Write(2, y, new string('─', Math.Max(0, width)), styles.Faint);
        var room = Math.Max(0, width - counts.Length - 4);
        Write(2, y, "── ", styles.Faint);
        Write(5, y, Cut(path, room) + " ", styles.Strong);
        Write(2 + Math.Max(3, width - counts.Length), y, counts, styles.Faint);
    }

    private void DrawGap(int y, PageRow row, Styles styles)
    {
        var x = 1 + Digits + 1;
        Write(x, y, "⋯", styles.Faint);
        if (row.Stop is { } stop)
        {
            Write(x + 2, y, "changed in ", styles.Faint);
            Write(x + 13, y, $"stop {stop}", styles.Link);
        }
    }

    private void DrawSpans(int x, int y, int width, IReadOnlyList<Span> spans, Styles styles, Attribute plain, Attribute? label = null)
    {
        var used = 0;
        foreach (var span in spans)
        {
            if (used >= width) break;
            var attribute = span.Style switch
            {
                SpanStyle.Code => styles.Strong,
                SpanStyle.Faint => styles.Faint,
                SpanStyle.Link => styles.Link,
                SpanStyle.Label => label ?? styles.Strong,
                _ => plain,
            };
            var text = Cut(span.Text, width - used);
            Write(x + used, y, text, attribute);
            used += text.GetColumns();
        }
    }

    // Token offsets are UTF-16 chars, not cells; the first _column cells are scrolled off to the left.
    private void DrawText(int x, int y, int width, string text, Attribute attribute, int[]? tokens)
    {
        SetAttribute(attribute);
        var col = 0;
        var chars = 0;
        var token = -1;
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext() && col - _column < width)
        {
            var grapheme = elements.GetTextElement();
            if (tokens is { Length: > 0 })
            {
                var next = Math.Max(token, 0);
                while (next + 2 < tokens.Length && tokens[next + 2] <= chars) next += 2;
                if (next != token)
                {
                    SetAttribute(_palette.Apply(attribute, tokens[next + 1]));
                    token = next;
                }
            }
            chars += grapheme.Length;
            var cols = grapheme == "\t" ? 4 - col % 4 : Math.Max(1, grapheme.GetColumns(false));
            if (grapheme == "\t" || col < _column)
            {
                for (var end = col + cols; col < end && col - _column < width; col++)
                    if (col >= _column) AddStr(x + col - _column, y, " ");
                continue;
            }
            if (col - _column + cols > width) break;
            AddStr(x + col - _column, y, grapheme);
            col += cols;
        }
    }

    private void PrepareSyntax()
    {
        if (_syntax is null) return;
        _palette.Sync(_syntax);
        var last = new Dictionary<string, (int Before, int After)>(StringComparer.Ordinal);
        for (var i = _top; i < Math.Min(_rows.Count, _top + PageHeight); i++)
        {
            if (_rows[i] is not { Kind: PageRowKind.Code, File: { } file } row) continue;
            var (before, after) = last.GetValueOrDefault(file.Path, (-1, -1));
            last[file.Path] = (Math.Max(before, (row.Line.Old ?? 0) - 1), Math.Max(after, (row.Line.New ?? 0) - 1));
        }
        var clock = Stopwatch.StartNew();
        var done = true;
        foreach (var (path, (before, after)) in last)
        {
            var tokens = Tokens(path);
            var budget = SyntaxBudget - clock.Elapsed;
            if (before >= 0) done &= tokens.Before?.TokenizeThrough(before, budget) ?? true;
            if (after >= 0) done &= tokens.After?.TokenizeThrough(after, SyntaxBudget - clock.Elapsed) ?? true;
        }
        if (!done) DrawAgainSoon();
    }

    // Invoke would run inline, inside this draw, which clears the request.
    private void DrawAgainSoon() => App?.AddTimeout(TimeSpan.Zero, () =>
    {
        SetNeedsDraw();
        return false;
    });

    internal TimeSpan SyntaxBudget { get; set; } = TimeSpan.FromMilliseconds(15);

    private (LineTokenCache? Before, LineTokenCache? After) Tokens(string path)
    {
        if (_tokens.TryGetValue(path, out var tokens)) return tokens;
        var grammar = _syntax?.LanguageForFile(path[(path.LastIndexOf('/') + 1)..]);
        var before = _syntax?.CreateCache(grammar);
        var after = _syntax?.CreateCache(grammar);
        before?.Update(Files[path].Before);
        after?.Update(Files[path].After);
        return _tokens[path] = (before, after);
    }

    private Attribute FlagColour(FlagKind kind, Attribute faint) => kind switch
    {
        FlagKind.Question => faint with { Foreground = ThemeColor("editorWarning.foreground") ?? Color.Yellow, Style = TextStyle.None },
        FlagKind.Fix => faint with { Foreground = ThemeColor("editorError.foreground") ?? Color.Red, Style = TextStyle.None },
        _ => faint,
    };

    private void Fill(int x, int y, int width, Attribute attribute)
    {
        if (width <= 0) return;
        Write(x, y, new string(' ', width), attribute);
    }

    private void Write(int x, int y, string text, Attribute attribute)
    {
        if (x >= Viewport.Width || text.Length == 0) return;
        SetAttribute(attribute);
        AddStr(x, y, Cut(text, Viewport.Width - x));
    }

    private static string Cut(string text, int columns)
    {
        if (columns <= 0) return string.Empty;
        if (text.GetColumns() <= columns) return text;
        var kept = new System.Text.StringBuilder();
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext() && (kept + elements.GetTextElement()).GetColumns() <= columns - 1)
            kept.Append(elements.GetTextElement());
        return kept.Append('…').ToString();
    }

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        if (disposing) Closed?.Invoke(this, EventArgs.Empty);
        base.Dispose(disposing);
    }

    private Color? ThemeColor(string key) =>
        _syntax?.EditorColors.TryGetValue(key, out var hex) == true && Color.TryParse(hex, out Color? color) ? color : null;
}
