using System.Drawing;
using TuiCode.Workbench.Languages;

namespace TuiCode.Workbench.Navigation;

/// <summary>What the Quick fix menu lists: its rows, a null one being the line between the fixes and the rest.</summary>
public static class QuickFixes
{
    /// <summary>The fixes, then a separator and the rest, in at most <paramref name="maxRows"/> rows, the last left for how many more there are when they don't fit.</summary>
    public static (IReadOnlyList<CodeFix?> Rows, int More) Rows(IReadOnlyList<CodeFix> fixes, int maxRows)
    {
        var rows = new List<CodeFix?>();
        foreach (var fix in fixes)
        {
            if (rows.Count > 0 && rows[^1] is { IsQuickFix: true } && !fix.IsQuickFix) rows.Add(null);
            rows.Add(fix);
        }
        if (rows.Count <= Math.Max(maxRows, 1)) return (rows, 0);
        rows.RemoveRange(Math.Max(maxRows - 1, 1), rows.Count - Math.Max(maxRows - 1, 1));
        if (rows is [.., null]) rows.RemoveAt(rows.Count - 1);
        return (rows, fixes.Count - rows.Count(r => r is not null));
    }

    /// <summary>Under the caret's row if the menu fits there, else above it if it fits there, else over the row from whichever side has more room.</summary>
    public static Rectangle Place(Rectangle editor, Point caret, int width, int height)
    {
        height = Math.Min(height, editor.Height);
        var below = editor.Bottom - caret.Y - 1;
        var above = caret.Y - editor.Top;
        var top = height <= below ? caret.Y + 1
            : height <= above ? caret.Y - height
            : below >= above ? editor.Bottom - height : editor.Top;
        width = Math.Min(width, editor.Width);
        var left = Math.Clamp(caret.X, editor.Left, Math.Max(editor.Right - width, editor.Left));
        return new Rectangle(left, top, width, height);
    }

    /// <summary>
    /// Each title on one line, cut to <paramref name="width"/> characters: a <c>Parent - Child</c> title, as csharp-ls names its nested
    /// fixes, in its parent, any other at its end. Titles that would then read the same drop the words they share.
    /// </summary>
    public static IReadOnlyList<string> Titles(IReadOnlyList<string> titles, int width)
    {
        var lines = titles.Select(t => t.ReplaceLineEndings(" ")).ToList();
        var cut = lines.Select(t => Cut(t, width)).ToList();
        foreach (var same in Enumerable.Range(0, cut.Count).GroupBy(i => cut[i]).Where(g => g.Select(i => lines[i]).Distinct().Count() > 1))
        {
            var shared = SharedWords([.. same.Select(i => lines[i])]);
            foreach (var i in same) cut[i] = End("…" + lines[i][shared..], width);
        }
        return cut;
    }

    private static string Cut(string title, int width)
    {
        if (title.Length <= width) return title;
        var split = title.LastIndexOf(" - ", StringComparison.Ordinal);
        if (split < 0) return End(title, width);
        var child = title[split..];
        var parent = width - child.Length - 1;
        return parent > 0 ? title[..parent].TrimEnd() + "…" + child : End(title, width);
    }

    private static string End(string title, int width) => title.Length <= width ? title : title[..Math.Max(width - 1, 0)] + "…";

    private static int SharedWords(IReadOnlyList<string> titles)
    {
        var shortest = titles.Min(t => t.Length);
        var shared = 0;
        while (shared < shortest && titles.All(t => t[shared] == titles[0][shared])) shared++;
        while (shared > 0 && titles[0][shared - 1] != ' ') shared--;
        return shared;
    }
}
