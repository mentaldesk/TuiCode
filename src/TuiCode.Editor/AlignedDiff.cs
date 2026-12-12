namespace TuiCode.Editor;

public enum DiffRowKind
{
    Both,
    Modified,
    LeftOnly,
    RightOnly,
}

/// <summary>One side-by-side row; <see cref="Left"/> and <see cref="Right"/> are line indexes, null where that side has a gap.</summary>
public readonly record struct DiffRow(DiffRowKind Kind, int? Left, int? Right);

/// <summary>A change block's rows, and the lines each side has in it; the right side's start is where to write when it has none.</summary>
public readonly record struct ChangeBlock(int FirstRow, int LastRow, int LeftStart, int LeftCount, int RightStart, int RightCount);

/// <summary>A line diff of another version (left) against the buffer (right), laid out as aligned side-by-side rows (#162).</summary>
public sealed class AlignedDiff
{
    private readonly int _rightCount;

    private AlignedDiff(List<DiffRow> rows, List<int> changeBlocks, int rightCount, int addedLines, int removedLines)
    {
        Rows = rows;
        ChangeBlocks = changeBlocks;
        _rightCount = rightCount;
        AddedLines = addedLines;
        RemovedLines = removedLines;
    }

    public IReadOnlyList<DiffRow> Rows { get; }

    /// <summary>The index of each change block's first row, in order.</summary>
    public IReadOnlyList<int> ChangeBlocks { get; }

    /// <summary>The lines drawn as added: right-only and modified rows.</summary>
    public int AddedLines { get; }

    /// <summary>The lines drawn as removed: left-only and modified rows.</summary>
    public int RemovedLines { get; }

    public static AlignedDiff Compute(IReadOnlyList<string> left, IReadOnlyList<string> right, int maxEdits = LineDiff.MaxEdits)
    {
        var rightCount = right.Count;
        // Against a missing side, the empty line after a file's final newline isn't one of its lines.
        if (left.Count == 0) right = WithoutFinalNewline(right);
        if (right.Count == 0) left = WithoutFinalNewline(left);

        var rows = new List<DiffRow>();
        var changeBlocks = new List<int>();
        int l = 0, r = 0, added = 0, removed = 0;
        foreach (var hunk in LineDiff.Hunks(left, right, maxEdits))
        {
            while (l < hunk.OldStart)
                rows.Add(new DiffRow(DiffRowKind.Both, l++, r++));

            changeBlocks.Add(rows.Count);
            added += hunk.NewCount;
            removed += hunk.OldCount;
            var paired = Math.Min(hunk.OldCount, hunk.NewCount);
            for (var i = 0; i < paired; i++)
                rows.Add(new DiffRow(DiffRowKind.Modified, l++, r++));
            while (l < hunk.OldStart + hunk.OldCount)
                rows.Add(new DiffRow(DiffRowKind.LeftOnly, l++, null));
            while (r < hunk.NewStart + hunk.NewCount)
                rows.Add(new DiffRow(DiffRowKind.RightOnly, null, r++));
        }
        while (l < left.Count)
            rows.Add(new DiffRow(DiffRowKind.Both, l++, r++));

        return new AlignedDiff(rows, changeBlocks, rightCount, added, removed);
    }

    private static IReadOnlyList<string> WithoutFinalNewline(IReadOnlyList<string> lines) =>
        lines is [.., ""] ? lines.Take(lines.Count - 1).ToArray() : lines;

    /// <summary>The block of changed rows starting at <paramref name="start"/>, one of <see cref="ChangeBlocks"/>.</summary>
    public ChangeBlock Block(int start)
    {
        var last = start;
        while (last + 1 < Rows.Count && Rows[last + 1].Kind != DiffRowKind.Both)
            last++;

        int leftStart = -1, leftCount = 0, rightStart = -1, rightCount = 0;
        for (var row = start; row <= last; row++)
        {
            if (Rows[row].Left is { } left)
            {
                if (leftStart < 0) leftStart = left;
                leftCount++;
            }
            if (Rows[row].Right is not { } right) continue;
            if (rightStart < 0) rightStart = right;
            rightCount++;
        }
        return new ChangeBlock(start, last, Math.Max(leftStart, 0), leftCount, rightStart < 0 ? RightAfter(last) : rightStart, rightCount);
    }

    // Where a block with nothing on the right sits in the buffer: the next right line below it, or the end.
    private int RightAfter(int lastRow)
    {
        for (var row = lastRow + 1; row < Rows.Count; row++)
        {
            if (Rows[row].Right is { } right) return right;
        }
        return _rightCount;
    }

    /// <summary>Whether rows <paramref name="first"/> to <paramref name="last"/> fall in one hunk as git prints the diff.</summary>
    public bool InOneHunk(int first, int last, int context = 3)
    {
        var (start, end) = (-1, -1);
        foreach (var block in ChangeBlocks.Select(Block))
        {
            var (from, to) = (Math.Max(0, block.FirstRow - context), Math.Min(Rows.Count - 1, block.LastRow + context));
            if (start >= 0 && from > end + 1)
            {
                if (first >= start && last <= end) return true;
                start = -1;
            }
            if (start < 0) start = from;
            end = to;
        }
        return start >= 0 && first >= start && last <= end;
    }

    /// <summary>The buffer line a row maps to: its right line, or for a gap on the right the next right line below it.</summary>
    public int BufferLine(int row)
    {
        for (var i = row; i < Rows.Count; i++)
        {
            if (Rows[i].Right is { } right)
                return right;
        }
        return Math.Max(0, _rightCount - 1);
    }
}
