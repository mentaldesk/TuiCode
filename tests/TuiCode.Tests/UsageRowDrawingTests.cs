using System.Text;
using Terminal.Gui.Drawing;
using Terminal.Gui.Text;
using Terminal.Gui.ViewBase;
using TuiCode.Workbench.Languages;
using TuiCode.Workbench.Usages;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace TuiCode.Tests;

// The Usages tab's rows, through a TG driver — serialised (#77).
public class UsageRowDrawingTests : StaticConfigurationTest
{
    private const int Columns = 50;
    private static readonly string File = Path.GetFullPath("/work/ReviewView.cs");
    private static readonly string[] Lines =
    [
        "            tail.AddRange([.. CellsOf(\"  \", row), new Cell { Grapheme = check.Glyph, Attribute = IconDrawing.AttributeFor(check, row) }]);",
        "            if (chat is { } glyph) tail.AddRange([new Cell { Grapheme = glyph.Glyph, Attribute = Styled(IconDrawing.AttributeFor(glyph, row), style) }]);",
    ];

    private readonly IApplication _app = Application.Create().Init(DriverRegistry.Names.ANSI);

    public UsageRowDrawingTests() => _app.Driver!.SetScreenSize(Columns, 8);

    public override void Dispose()
    {
        _app.Dispose();
        base.Dispose();
    }

    [Fact]
    public void Each_row_shows_its_usage_in_the_highlight_colour_and_the_selected_one_underlined()
    {
        using var view = Usages();

        var rows = Render(view);

        var selected = Array.FindIndex(rows, r => r.Contains("1  in ", StringComparison.Ordinal));
        var other = Array.FindIndex(rows, r => r.Contains("2  in ", StringComparison.Ordinal));
        Assert.All(new[] { rows[selected], rows[other] }, row => Assert.Contains("IconDrawing", row, StringComparison.Ordinal));
        Assert.Equal(view.Tree.GetAttributeForRole(VisualRole.Highlight), CellOf(other, "I"));
        Assert.NotEqual(CellOf(other, "I"), CellOf(other, "i"));
        Assert.True(CellOf(selected, "I").Style.HasFlag(TextStyle.Underline));
    }

    private UsagesView Usages()
    {
        var definition = new UsageDefinition("ReviewView.DrawFile", "DrawFile", new(File, 0, 0));
        var files = UsageTree.Build(
            [new SourceLocation(File, 0, Lines[0].IndexOf("IconDrawing", StringComparison.Ordinal)), new SourceLocation(File, 1, Lines[1].IndexOf("IconDrawing", StringComparison.Ordinal))],
            _ => Lines, Path.GetFullPath("/work"), _ => definition, "IconDrawing");
        var view = new UsagesView { Width = Columns, Height = 8 };
        view.ShowUsages(view.StartLooking("IconDrawing"), "IconDrawing", files, textMatches: false);
        view.App = _app;
        view.BeginInit();
        view.EndInit();
        view.Layout();
        return view;
    }

    // Past the tree's lead and the row's number.
    private Attribute CellOf(int row, string grapheme)
    {
        var contents = _app.Driver!.Contents!;
        var col = Enumerable.Range(8, Columns - 8).First(c => contents[row, c].Grapheme == grapheme);
        return contents[row, col].Attribute!.Value;
    }

    private string[] Render(View view)
    {
        var driver = _app.Driver!;
        driver.ClearContents();
        driver.Clip = new Region(driver.Screen);
        view.SetNeedsDraw();
        view.Draw();
        return Enumerable.Range(0, view.Frame.Height).Select(row =>
        {
            var line = new StringBuilder();
            for (var col = 0; col < Columns; col += Math.Max(1, driver.Contents![row, col].Grapheme.GetColumns()))
                line.Append(driver.Contents![row, col].Grapheme);
            return line.ToString();
        }).ToArray();
    }
}
