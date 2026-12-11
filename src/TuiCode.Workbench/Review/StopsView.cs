using System.Globalization;
using TuiCode.Abstractions;
using TuiCode.Editor;
using Terminal.Gui.Configuration;
using Terminal.Gui.Text;
using TuiCode.Icons;

namespace TuiCode.Workbench.Review;

/// <summary>What the stops list says beside each stop's title.</summary>
/// <param name="Changed">Stops marked reviewed whose code has changed since.</param>
/// <param name="Threads">The review threads on each stop's lines.</param>
public sealed record StopMarks(IReadOnlySet<int> Reviewed, IReadOnlySet<int> Changed, IReadOnlyDictionary<int, IReadOnlyList<GitHubReviewThread>> Threads)
{
    public static readonly StopMarks None = new(new HashSet<int>(), new HashSet<int>(), new Dictionary<int, IReadOnlyList<GitHubReviewThread>>());
}

/// <summary>The Review tab's list in walkthrough mode (#719): the introduction, then each stop under its part.</summary>
public sealed class StopsView : View
{
    private sealed record Row(int? Stop, string Part);

    private List<Row> _rows = [];
    private StopMarks _marks = StopMarks.None;
    private int _selected;
    private int _top;

    public StopsView()
    {
        CanFocus = true;
        AddCommand(Command.Up, () => Step(-1));
        AddCommand(Command.Down, () => Step(1));
        AddCommand(Command.PageUp, () => Step(-Math.Max(1, Viewport.Height - 1)));
        AddCommand(Command.PageDown, () => Step(Math.Max(1, Viewport.Height - 1)));
        AddCommand(Command.Start, () => Select(0));
        AddCommand(Command.End, () => Select(Walkthrough?.Stops.Count ?? 0));
        AddCommand(Command.Accept, () =>
        {
            Chosen?.Invoke(this, _selected);
            return true;
        });
        KeyBindings.Add(Key.CursorUp, Command.Up);
        KeyBindings.Add(Key.CursorDown, Command.Down);
        KeyBindings.Add(Key.PageUp, Command.PageUp);
        KeyBindings.Add(Key.PageDown, Command.PageDown);
        KeyBindings.Add(Key.Home, Command.Start);
        KeyBindings.Add(Key.End, Command.End);
        ViewportChanged += (_, _) => ScrollToSelected();
    }

    public Walkthrough? Walkthrough { get; private set; }

    public FileIcons? Icons { get; init; }

    public StopMarks Marks => _marks;

    /// <summary>While the agent writes the walkthrough, a stop it has only outlined is marked <c>◌</c>.</summary>
    public bool Writing
    {
        get;
        set
        {
            field = value;
            SetNeedsDraw();
        }
    }

    /// <summary>The selected stop; 0 is the introduction.</summary>
    public int Selected => _selected;

    /// <summary>Enter, or a click, on a stop.</summary>
    public event EventHandler<int>? Chosen;

    /// <summary>Up from the introduction, for the Review tab to move to its buttons.</summary>
    public event EventHandler? LeftTop;

    /// <summary>Down from the last stop, for the Review tab to move to Exit walkthrough.</summary>
    public event EventHandler? LeftBottom;

    /// <summary>The rows as drawn, for tests: the mark, number and title of a stop, or a part's name.</summary>
    public IReadOnlyList<string> Lines => [.. _rows.Select(r => RowText(r, int.MaxValue))];

    public void Show(Walkthrough walkthrough, StopMarks marks)
    {
        Walkthrough = walkthrough;
        _marks = marks;
        _rows = [new Row(0, string.Empty)];
        var part = string.Empty;
        foreach (var stop in walkthrough.Stops)
        {
            if (stop.Part.Length > 0 && stop.Part != part) _rows.Add(new Row(null, stop.Part));
            part = stop.Part;
            _rows.Add(new Row(stop.Number, part));
        }
        Select(Math.Min(_selected, walkthrough.Stops.Count));
    }

    public bool IsReviewed(int stop) => _marks.Reviewed.Contains(stop);

    public void SetMarks(StopMarks marks)
    {
        _marks = marks;
        SetNeedsDraw();
    }

    public bool Select(int stop)
    {
        _selected = Math.Clamp(stop, 0, Walkthrough?.Stops.Count ?? 0);
        ScrollToSelected();
        SetNeedsDraw();
        return true;
    }

    private bool Step(int by)
    {
        if (by < 0 && _selected == 0)
        {
            LeftTop?.Invoke(this, EventArgs.Empty);
            return true;
        }
        if (by > 0 && _selected == (Walkthrough?.Stops.Count ?? 0))
        {
            LeftBottom?.Invoke(this, EventArgs.Empty);
            return true;
        }
        return Select(_selected + by);
    }

    private int RowOf(int stop) => Math.Max(0, _rows.FindIndex(r => r.Stop == stop));

    private void ScrollToSelected()
    {
        var row = RowOf(_selected);
        var height = Math.Max(1, Viewport.Height);
        // Keep a stop's part heading in view above it.
        var top = row > 0 && _rows[row - 1].Stop is null ? row - 1 : row;
        if (top < _top) _top = top;
        else if (row >= _top + height) _top = row - height + 1;
        _top = Math.Clamp(_top, 0, Math.Max(0, _rows.Count - height));
    }

    protected override bool OnMouseEvent(Mouse mouse)
    {
        if (!mouse.Flags.HasFlag(MouseFlags.LeftButtonClicked) || mouse.Position is not { } point) return base.OnMouseEvent(mouse);
        var index = _top + point.Y;
        if (index >= _rows.Count || _rows[index].Stop is not { } stop) return base.OnMouseEvent(mouse);
        SetFocus();
        Select(stop);
        Chosen?.Invoke(this, stop);
        return true;
    }

    protected override bool OnDrawingContent(DrawContext? context)
    {
        var normal = GetAttributeForRole(VisualRole.Normal);
        var faint = normal with { Style = normal.Style | TextStyle.Faint };
        var selected = GetAttributeForRole(HasFocus ? VisualRole.Focus : VisualRole.Active);
        for (var y = 0; y < Viewport.Height; y++)
        {
            var index = _top + y;
            var row = index < _rows.Count ? _rows[index] : null;
            var attribute = row is null ? normal
                : row.Stop is null ? faint with { Style = faint.Style | TextStyle.Bold }
                : row.Stop == _selected ? selected
                : IsReviewed(row.Stop.Value) || !IsWritten(row.Stop.Value) ? faint
                : normal;
            SetAttribute(attribute);
            Move(0, y);
            AddStr(new string(' ', Viewport.Width));
            if (row is null) continue;
            var badges = row.Stop is > 0 and var stop ? Badges(stop, row.Stop == _selected ? attribute : normal) : [];
            var width = badges.Sum(b => b.Text.GetColumns() + 1);
            Move(0, y);
            AddStr(RowText(row, Viewport.Width - width));
            var x = Viewport.Width - width;
            foreach (var (text, color) in badges)
            {
                Move(++x, y);
                SetAttribute(color);
                AddStr(text);
                x += text.GetColumns();
            }
        }
        return true;
    }

    private bool IsWritten(int stop) => !Writing || stop == 0 || Walkthrough!.Stops[stop - 1].Written;

    /// <summary>What follows a stop's title: <c>changed</c>, its threads, then its Worth a look and Fix flags.</summary>
    private List<(string Text, Terminal.Gui.Drawing.Attribute Color)> Badges(int stop, Terminal.Gui.Drawing.Attribute row)
    {
        var badges = new List<(string, Terminal.Gui.Drawing.Attribute)>();
        if (_marks.Changed.Contains(stop))
            badges.Add((ReviewRow.ChangedMark, SchemeManager.TryGetScheme("Accent", out var accent) ? row with { Foreground = accent.HotNormal.Foreground } : row));
        if (_marks.Threads.TryGetValue(stop, out var threads) && threads.Count > 0)
        {
            var open = threads.Count(t => !t.Resolved);
            var style = row with { Style = row.Style | (open > 0 ? TextStyle.Bold : TextStyle.Faint) };
            var count = (open > 0 ? open : threads.Count).ToString(CultureInfo.InvariantCulture);
            badges.Add((Icons?.ForThreads(open > 0) is { } icon ? $"{icon.Glyph} {count}" : $"{(open > 0 ? "●" : "○")} {count}", style));
        }
        if (Walkthrough!.Stops[stop - 1].Asks is > 0 and var asks) badges.Add(($"●{asks}", stop == _selected ? row : WarningColour.On(row)));
        return badges;
    }

    private string RowText(Row row, int width)
    {
        if (Walkthrough is not { } walkthrough) return string.Empty;
        if (row.Stop is not { } stop) return BranchReview.Truncate(row.Part, width);
        if (stop == 0) return BranchReview.Truncate("  Introduction", width);
        var digits = walkthrough.Stops.Count.ToString(CultureInfo.InvariantCulture).Length;
        var mark = IsReviewed(stop) ? "✓" : !IsWritten(stop) ? "◌" : " ";
        var title = walkthrough.Stops[stop - 1].Title;
        return BranchReview.Truncate($"{mark} {stop.ToString(CultureInfo.InvariantCulture).PadLeft(digits)} {title}", width);
    }
}
