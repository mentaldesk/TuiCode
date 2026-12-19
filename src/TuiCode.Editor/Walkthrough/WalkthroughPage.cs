using System.Security.Cryptography;
using System.Text;
using MentalDesk.Tui;
using Terminal.Gui.Text;
using TuiCode.Abstractions;

namespace TuiCode.Editor;

public enum PageRowKind { Title, Meta, Blank, Prose, Flag, File, Code, Comment, Gap, More }

public enum SpanStyle { Text, Code, Faint, Label, Link }

public readonly record struct Span(string Text, SpanStyle Style = SpanStyle.Text);

public sealed record PageRow(PageRowKind Kind)
{
    public IReadOnlyList<Span> Spans { get; init; } = [];

    /// <summary>Says something is under way, so it's drawn after a spinner.</summary>
    public bool Busy { get; init; }

    /// <summary>The flag a <see cref="PageRowKind.Flag"/> row shows, or the one on a code row's line.</summary>
    public WalkthroughFlag? Flag { get; init; }

    public FileDiff? File { get; init; }

    public DiffLine Line { get; init; }

    /// <summary>On a gap, the stop whose changes it leaves out; on the meta row, the first stop this one builds on.</summary>
    public int? Stop { get; init; }

    /// <summary>On a comment row, the review thread it shows a row of, or the draft.</summary>
    public GitHubReviewThread? Thread { get; init; }

    public DraftComment? Draft { get; init; }

    public string? Trailing { get; init; }

    /// <summary>On a row of a note or the introduction, the whole paragraph as the walkthrough wrote it.</summary>
    public string? Paragraph { get; init; }

    public bool IsChange => Kind == PageRowKind.Code && Line.IsChange;

    /// <summary>The row's text as the page shows it; empty on a gap or a blank row.</summary>
    public string Text => Kind switch
    {
        PageRowKind.Code => Line.Text,
        PageRowKind.Gap or PageRowKind.Blank => string.Empty,
        _ => string.Concat(Spans.Select(s => s.Text)),
    };
}

public enum PageCopyKind { Lines, Flag, Note, Title }

/// <summary>What <c>Ctrl+C</c> takes from the walkthrough (#735), and what it is.</summary>
public sealed record PageCopy(string Text, PageCopyKind Kind);

/// <summary>The PR's review threads and the draft comments to show under the code lines they're on.</summary>
public sealed record PageComments(
    IReadOnlyList<GitHubReviewThread> Threads, IReadOnlyList<DraftComment> Drafts, Func<GitHubReviewThread, bool> Expanded, Times Times);

/// <summary>Lays a walkthrough's stop out as rows at a width (#719): its words wrapped, then its code from the branch's diff.</summary>
public static class WalkthroughPage
{
    public const int MaxProseWidth = 100;

    /// <param name="stop">0 for the introduction.</param>
    public static IReadOnlyList<PageRow> Lay(
        Walkthrough walkthrough, int stop, IReadOnlyDictionary<string, FileDiff> files, int width, bool moreOpen, string introTitle,
        bool writing = false, PageComments? comments = null)
    {
        var rows = new List<PageRow>();
        var prose = Math.Clamp(width - 4, 10, MaxProseWidth);
        if (stop == 0)
        {
            rows.Add(Row(PageRowKind.Title, new Span(introTitle)));
            var head = walkthrough.Head is { Length: >= 7 } h ? $"  •  written for {h[..7]}" : string.Empty;
            var written = walkthrough.Stops.Count(s => s.Written);
            rows.Add(Row(PageRowKind.Meta, new Span(writing switch
            {
                true when walkthrough.Stops.Count == 0 => "Writing the outline…",
                true => $"Writing… {written} of {walkthrough.Stops.Count} stops written",
                _ => $"{walkthrough.Stops.Count} stops{head}",
            }, SpanStyle.Faint)) with { Busy = writing });
            rows.Add(new PageRow(PageRowKind.Blank));
            foreach (var paragraph in walkthrough.Intro) AddProse(rows, paragraph, prose, SpanStyle.Text);
            return rows;
        }

        var s = walkthrough.Stops[stop - 1];
        rows.Add(Row(PageRowKind.Title, new Span(s.Title)));
        var meta = new List<Span> { new(s.Part, SpanStyle.Faint) };
        if (s.Builds.Count > 0)
            meta.AddRange([new Span($"{(s.Part.Length > 0 ? "  •  " : "")}builds on ", SpanStyle.Faint), new Span(string.Join(", ", s.Builds.Select(b => $"stop {b}")), SpanStyle.Link)]);
        rows.Add(new PageRow(PageRowKind.Meta) { Spans = meta, Stop = s.Builds.Count > 0 ? s.Builds[0] : null });
        rows.Add(new PageRow(PageRowKind.Blank));
        if (!s.Written && writing) rows.AddRange([new PageRow(PageRowKind.Prose) { Spans = [new Span("Being written…", SpanStyle.Faint)], Busy = true }, new PageRow(PageRowKind.Blank)]);
        else if (!s.Written) AddProse(rows, "Not written: the writing stopped before this stop.", prose, SpanStyle.Faint);
        if (s.Why.Length > 0) AddProse(rows, s.Why, prose, SpanStyle.Faint);
        foreach (var note in s.Notes) AddProse(rows, note, prose, SpanStyle.Text);
        foreach (var flag in s.Flags)
        {
            var place = flag.Place.Length > 0 ? $"   {flag.Place}" : string.Empty;
            rows.Add(new PageRow(PageRowKind.Flag) { Flag = flag, Spans = [new Span(flag.Label, SpanStyle.Label), new Span(place, SpanStyle.Faint)] });
            foreach (var line in Wrap(Inline(flag.Text, SpanStyle.Text), prose - 2))
                rows.Add(new PageRow(PageRowKind.Flag) { Flag = flag, Spans = line });
            rows.Add(new PageRow(PageRowKind.Blank));
        }

        var owners = Owners(walkthrough, files);
        AddBlocks(rows, s, s.Changes, files, owners, comments);
        if (s.More.Count > 0)
        {
            var lines = s.More.Sum(r => files.TryGetValue(r.Path, out var f) ? f.Select(r.From, r.To).Count(i => f.Lines[i].IsChange) : 0);
            var names = string.Join(" and ", s.More.Select(r => Name(r.Path)).Distinct());
            rows.Add(Row(PageRowKind.More, new Span($"{(moreOpen ? "▾" : "▸")} More changes like these: {lines} lines in {names}", SpanStyle.Link)));
            rows.Add(new PageRow(PageRowKind.Blank));
            if (moreOpen) AddBlocks(rows, s, s.More, files, owners, comments);
        }
        return rows;
    }

    /// <summary>What a stop's code is now, so a mark made before a push can tell the code has changed since.</summary>
    public static string Fingerprint(WalkthroughStop stop, IReadOnlyDictionary<string, FileDiff> files)
    {
        var text = new StringBuilder();
        foreach (var range in stop.Changes.Concat(stop.More))
        {
            text.Append(range.Path).Append('\n');
            if (!files.TryGetValue(range.Path, out var file)) continue;
            foreach (var i in file.Select(range.From, range.To))
                text.Append((int)file.Lines[i].Kind).Append(file.Lines[i].Text).Append('\n');
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16];
    }

    /// <summary>What <c>Ctrl+C</c> takes from a row with nothing selected (#735): the whole flag, paragraph or title, as written, or else the row.</summary>
    public static PageCopy Copy(PageRow row) => row switch
    {
        { Kind: PageRowKind.Flag, Flag: { } flag } =>
            new($"{flag.Label}{(flag.Place.Length > 0 ? $" · {flag.Place}" : "")}\n{flag.Text}", PageCopyKind.Flag),
        { Kind: PageRowKind.Prose, Paragraph: { } paragraph } => new(paragraph, PageCopyKind.Note),
        { Kind: PageRowKind.Title } => new(row.Text, PageCopyKind.Title),
        _ => new(row.Text, PageCopyKind.Lines),
    };

    /// <summary>The rows where a run of changed code lines starts, for next and previous change.</summary>
    public static IReadOnlyList<int> ChangeStarts(IReadOnlyList<PageRow> rows) =>
        [.. Enumerable.Range(0, rows.Count).Where(i => rows[i].IsChange && !FollowsChange(rows, i))];

    private static bool FollowsChange(IReadOnlyList<PageRow> rows, int i)
    {
        while (--i >= 0 && rows[i].Kind == PageRowKind.Comment) { }
        return i >= 0 && rows[i].IsChange;
    }

    /// <summary>Splits text on backticks into plain and code spans, the only Markdown a walkthrough uses.</summary>
    public static IReadOnlyList<Span> Inline(string text, SpanStyle style)
    {
        var parts = text.Split('`');
        return [.. parts.Select((part, i) => new Span(part, i % 2 == 1 ? SpanStyle.Code : style)).Where(span => span.Text.Length > 0)];
    }

    /// <summary>Wraps spans at spaces to <paramref name="width"/> columns, breaking a word only when it's wider than that.</summary>
    public static IReadOnlyList<IReadOnlyList<Span>> Wrap(IReadOnlyList<Span> spans, int width)
    {
        width = Math.Max(1, width);
        var lines = new List<IReadOnlyList<Span>>();
        var line = new List<Span>();
        var used = 0;
        foreach (var (word, style, space) in Words(spans))
        {
            var columns = word.GetColumns();
            var gap = line.Count > 0 && space ? 1 : 0;
            if (used + gap + columns > width && used > 0)
            {
                lines.Add(Merge(line));
                line = [];
                used = 0;
                gap = 0;
            }
            if (gap > 0) line.Add(new Span(" ", style));
            var rest = word;
            while (rest.GetColumns() > width - used && used == 0 && rest.Length > 1)
            {
                var cut = Fit(rest, width);
                lines.Add(Merge([new Span(rest[..cut], style)]));
                rest = rest[cut..];
            }
            line.Add(new Span(rest, style));
            used += gap + rest.GetColumns();
        }
        if (line.Count > 0) lines.Add(Merge(line));
        return lines;
    }

    private static void AddProse(List<PageRow> rows, string text, int width, SpanStyle style)
    {
        foreach (var line in Wrap(Inline(text, style), width))
            rows.Add(new PageRow(PageRowKind.Prose) { Spans = line, Paragraph = text });
        rows.Add(new PageRow(PageRowKind.Blank));
    }

    private static void AddBlocks(List<PageRow> rows, WalkthroughStop stop, IReadOnlyList<WalkthroughRange> ranges,
        IReadOnlyDictionary<string, FileDiff> files, IReadOnlyDictionary<(string Path, int Index), int> owners, PageComments? comments)
    {
        foreach (var run in Runs(ranges))
        {
            var path = run[0].Path;
            if (!files.TryGetValue(path, out var file))
            {
                rows.Add(Row(PageRowKind.File, new Span(path)));
                rows.Add(Row(PageRowKind.Prose, new Span("Not changed in this branch", SpanStyle.Faint)));
                rows.Add(new PageRow(PageRowKind.Blank));
                continue;
            }
            rows.Add(new PageRow(PageRowKind.File) { File = file, Spans = [new Span(path)] });
            var picked = run.SelectMany(r => file.Select(r.From, r.To)).Distinct().Order().ToList();
            for (var k = 0; k < picked.Count; k++)
            {
                if (k > 0 && (picked[k] != picked[k - 1] + 1 || file.HunkOf(picked[k]) != file.HunkOf(picked[k - 1])))
                {
                    var left = Enumerable.Range(picked[k - 1] + 1, picked[k] - picked[k - 1] - 1)
                        .Select(i => owners.TryGetValue((path, i), out var owner) && owner != stop.Number ? owner : (int?)null)
                        .FirstOrDefault(owner => owner is not null);
                    rows.Add(new PageRow(PageRowKind.Gap) { File = file, Stop = left });
                }
                var line = file.Lines[picked[k]];
                var flag = line.New is { } n ? stop.Flags.FirstOrDefault(f => f.Path == path && f.Line == n) : null;
                rows.Add(new PageRow(PageRowKind.Code) { File = file, Line = line, Flag = flag });
                if (comments is not null && line.New is { } at && !file.IsDeleted) AddComments(rows, comments, file, line, at);
            }
            if (picked.Count == 0) rows.Add(Row(PageRowKind.Prose, new Span("No changes in these lines", SpanStyle.Faint)));
            rows.Add(new PageRow(PageRowKind.Blank));
        }
    }

    private static void AddComments(List<PageRow> rows, PageComments comments, FileDiff file, DiffLine line, int at)
    {
        foreach (var thread in comments.Threads.Where(t => t.Path == file.Path && t.Line == at))
        foreach (var row in ReviewThreadRows.For(thread, comments.Expanded(thread), comments.Times))
            rows.Add(new PageRow(PageRowKind.Comment) { File = file, Line = line, Thread = thread, Spans = [new Span(row.Text)], Trailing = row.Trailing });
        foreach (var draft in comments.Drafts.Where(d => d.Path == file.Path && d.Line == at))
            rows.Add(new PageRow(PageRowKind.Comment) { File = file, Line = line, Draft = draft, Spans = [new Span(ReviewThreadRows.ForDraft(draft).Text)] });
    }

    private static List<List<WalkthroughRange>> Runs(IReadOnlyList<WalkthroughRange> ranges)
    {
        var runs = new List<List<WalkthroughRange>>();
        foreach (var range in ranges)
        {
            if (runs.Count > 0 && runs[^1][0].Path == range.Path) runs[^1].Add(range);
            else runs.Add([range]);
        }
        return runs;
    }

    private static Dictionary<(string Path, int Index), int> Owners(Walkthrough walkthrough, IReadOnlyDictionary<string, FileDiff> files)
    {
        var owners = new Dictionary<(string Path, int Index), int>();
        foreach (var stop in walkthrough.Stops)
        foreach (var range in stop.Changes.Concat(stop.More))
        {
            if (!files.TryGetValue(range.Path, out var file)) continue;
            foreach (var i in file.Select(range.From, range.To).Where(i => file.Lines[i].IsChange))
                owners.TryAdd((range.Path, i), stop.Number);
        }
        return owners;
    }

    internal static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static PageRow Row(PageRowKind kind, Span span) => new(kind) { Spans = [span] };

    private static IEnumerable<(string Word, SpanStyle Style, bool SpaceBefore)> Words(IReadOnlyList<Span> spans)
    {
        var space = false;
        foreach (var span in spans)
        {
            var text = span.Text;
            var i = 0;
            while (i < text.Length)
            {
                if (text[i] == ' ')
                {
                    space = true;
                    i++;
                    continue;
                }
                var end = text.IndexOf(' ', i);
                if (end < 0) end = text.Length;
                yield return (text[i..end], span.Style, space);
                space = false;
                i = end;
            }
        }
    }

    private static int Fit(string word, int width)
    {
        var cut = 1;
        while (cut < word.Length && word[..(cut + 1)].GetColumns() <= width) cut++;
        return cut;
    }

    private static IReadOnlyList<Span> Merge(List<Span> spans)
    {
        var merged = new List<Span>();
        foreach (var span in spans)
        {
            if (merged.Count > 0 && merged[^1].Style == span.Style) merged[^1] = merged[^1] with { Text = merged[^1].Text + span.Text };
            else merged.Add(span);
        }
        return merged;
    }
}
