using TuiCode.Workbench.Languages;

namespace TuiCode.Workbench.Navigation;

/// <summary>What the Quick fix menu lists: its rows, a null one being the line between the fixes and the rest.</summary>
public static class QuickFixes
{
    /// <summary>The fixes, then a separator and the rest, as many as fit in <paramref name="maxRows"/>, dropping from the end.</summary>
    public static IReadOnlyList<CodeFix?> Rows(IReadOnlyList<CodeFix> fixes, int maxRows)
    {
        var rows = new List<CodeFix?>();
        foreach (var fix in fixes)
        {
            if (rows.Count > 0 && rows[^1] is { IsQuickFix: true } && !fix.IsQuickFix) rows.Add(null);
            rows.Add(fix);
        }
        var fit = Math.Max(maxRows, 1);
        if (rows.Count > fit) rows.RemoveRange(fit, rows.Count - fit);
        if (rows is [.., null]) rows.RemoveAt(rows.Count - 1);
        return rows;
    }

    /// <summary>The title on one line, cut with an ellipsis to <paramref name="width"/> characters.</summary>
    public static string Title(string title, int width)
    {
        title = title.ReplaceLineEndings(" ");
        return title.Length <= width ? title : title[..Math.Max(width - 1, 0)] + "…";
    }
}
