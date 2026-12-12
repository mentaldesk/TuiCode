namespace TuiCode.Editor;

public enum DiffLineKind { Context, Added, Removed }

/// <summary>
/// One line of a unified diff, numbered 1-based on each side it's on. <paramref name="Place"/> is the line of the new
/// file it sits at, which for a removed line is the line it sat before; in a deleted file it's the old line.
/// </summary>
public readonly record struct DiffLine(DiffLineKind Kind, int? Old, int? New, int Place, string Text)
{
    public bool IsChange => Kind != DiffLineKind.Context;
}

/// <summary>A file's changes as <c>git diff</c> prints them, with <see cref="Context"/> lines around each (#719).</summary>
public sealed class FileDiff
{
    public const int Context = 3;

    private const int MaxEdits = 5_000;

    private readonly List<int> _hunks;

    public FileDiff(string path, IReadOnlyList<string> before, IReadOnlyList<string> after, bool deleted = false)
    {
        Path = path;
        Before = before;
        After = after;
        IsDeleted = deleted;
        (Lines, _hunks) = Compute(before, after, deleted);
        Added = Lines.Count(l => l.Kind == DiffLineKind.Added);
        Removed = Lines.Count(l => l.Kind == DiffLineKind.Removed);
    }

    public string Path { get; }

    public IReadOnlyList<string> Before { get; }

    public IReadOnlyList<string> After { get; }

    public bool IsDeleted { get; }

    public bool IsNew => Before.Count == 0 && After.Count > 0;

    public IReadOnlyList<DiffLine> Lines { get; }

    public int Added { get; }

    public int Removed { get; }

    /// <summary>The indexes into <see cref="Lines"/> whose place is from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public IReadOnlyList<int> Select(int from, int to) =>
        [.. Enumerable.Range(0, Lines.Count).Where(i => Lines[i].Place >= from && Lines[i].Place <= to)];

    /// <summary>Which hunk, as git prints the diff, the line at <paramref name="index"/> of <see cref="Lines"/> is in.</summary>
    public int HunkOf(int index) => _hunks[index];

    private static (List<DiffLine> Lines, List<int> Hunks) Compute(IReadOnlyList<string> before, IReadOnlyList<string> after, bool deleted)
    {
        var hunks = LineDiff.Hunks(before, after, MaxEdits);
        var lines = new List<DiffLine>();
        var hunkOf = new List<int>();
        var hunkNumber = 0;
        var shown = 0;
        for (var h = 0; h < hunks.Count; h++)
        {
            var hunk = hunks[h];
            var offset = hunk.NewStart - hunk.OldStart;
            if (lines.Count > 0 && hunk.OldStart - Context > shown) hunkNumber++;
            for (var old = Math.Max(shown, hunk.OldStart - Context); old < hunk.OldStart; old++)
                lines.Add(new DiffLine(DiffLineKind.Context, old + 1, old + offset + 1, old + offset + 1, before[old]));
            for (var old = hunk.OldStart; old < hunk.OldStart + hunk.OldCount; old++)
                lines.Add(new DiffLine(DiffLineKind.Removed, old + 1, null, deleted ? old + 1 : hunk.NewStart + 1, before[old]));
            for (var line = hunk.NewStart; line < hunk.NewStart + hunk.NewCount; line++)
                lines.Add(new DiffLine(DiffLineKind.Added, null, line + 1, line + 1, after[line]));

            var end = hunk.OldStart + hunk.OldCount;
            var next = h + 1 < hunks.Count ? hunks[h + 1].OldStart : before.Count;
            var shift = hunk.NewStart + hunk.NewCount - end;
            for (var old = end; old < Math.Min(end + Context, next); old++)
                lines.Add(new DiffLine(DiffLineKind.Context, old + 1, old + shift + 1, old + shift + 1, before[old]));
            shown = Math.Min(end + Context, next);
            hunkOf.AddRange(Enumerable.Repeat(hunkNumber, lines.Count - hunkOf.Count));
        }
        return (lines, hunkOf);
    }
}
