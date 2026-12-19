using Terminal.Gui.Text;
using TuiCode.Workbench.Languages;
using TuiCode.Workbench.Usages;

namespace TuiCode.Tests;

public class UsageTreeTests
{
    private static readonly string Root = Path.GetFullPath("/work");

    private static readonly Dictionary<string, string[]> Text = new()
    {
        [Full("src/Editor.cs")] = [.. Enumerable.Range(1, 120).Select(i => i == 112 ? "\t_markers = LineDiff.Hunks(_baseline);  " : "")],
        [Full("src/History.cs")] = ["", "", "    var hunks = LineDiff.Hunks(a, b);", "", "", "    foreach (var h in LineDiff.Hunks(a, b))"],
        [Full("tests/History.cs")] = ["", "LineDiff.Hunks();"],
        [Full("src/ReviewView.cs")] = ["            tail.AddRange([.. CellsOf(\"  \", row), new Cell { Grapheme = check.Glyph, Attribute = IconDrawing.AttributeFor(check, row) }]);"],
    };

    private static readonly SourceLocation Drawn = new(Full("src/ReviewView.cs"), 0, 97);

    [Fact]
    public void Build_groups_by_file_in_path_order_and_lines_in_order_with_the_numbers_aligned()
    {
        SourceLocation[] usages =
        [
            new(Full("src/History.cs"), 5, 22),
            new(Full("src/Editor.cs"), 111, 24),
            new(Full("src/History.cs"), 2, 25),
        ];

        var files = UsageTree.Build(usages, path => Text[path], Root);

        Assert.Equal(["Editor.cs", "History.cs"], files.Select(f => f.Name));
        Assert.Equal([1, 2], files.Select(f => f.Count));
        Assert.Equal(
            ["112  _markers = LineDiff.Hunks(_baseline);", "  3  var hunks = LineDiff.Hunks(a, b);", "  6  foreach (var h in LineDiff.Hunks(a, b))"],
            files.SelectMany(f => f.Children).Select(u => u.ToString()));
        Assert.Equal(new SourceLocation(Full("src/History.cs"), 2, 25), ((UsageLineNode)files[1].Children[0]).Location);
    }

    [Fact]
    public void Files_that_share_a_name_are_told_apart_by_their_path()
    {
        SourceLocation[] usages = [new(Full("tests/History.cs"), 1, 9), new(Full("src/History.cs"), 2, 25), new(Full("src/Editor.cs"), 111, 24)];

        var files = UsageTree.Build(usages, path => Text[path], Root);

        Assert.Equal(["Editor.cs", Path.Combine("src", "History.cs"), Path.Combine("tests", "History.cs")], files.Select(f => f.Name));
    }

    [Fact]
    public void Each_file_is_read_once()
    {
        var reads = new List<string>();
        SourceLocation[] usages = [new(Full("src/History.cs"), 2, 25), new(Full("src/History.cs"), 5, 22)];

        UsageTree.Build(usages, path => { reads.Add(path); return Text[path]; }, Root);

        Assert.Equal([Full("src/History.cs")], reads);
    }

    [Fact]
    public void Count_counts_the_usages_and_files()
    {
        var files = UsageTree.Build([new(Full("src/History.cs"), 2, 25), new(Full("src/History.cs"), 5, 22), new(Full("src/Editor.cs"), 111, 24)], path => Text[path], Root);
        var one = UsageTree.Build([new(Full("src/History.cs"), 2, 25)], path => Text[path], Root);

        Assert.Equal("3 in 2 files", UsageTree.Count(files));
        Assert.Equal("1 in 1 file", UsageTree.Count(one));
    }

    [Fact]
    public void Text_usages_are_whole_word_and_match_case_one_per_line_without_the_line_that_defines_the_name()
    {
        string[] lines =
        [
            "<ItemGroup><Foo Include=\"a\" /></ItemGroup>",
            "<Message Text=\"$(Foo) @(Foo)\" />",
            "<Target Name=\"B\" DependsOnTargets=\"A;Foo\" />",
            "<FooBar>foo</FooBar>",
            "<Exec Command=\"Foo.exe\" />",
        ];
        var path = Full("build/Foo.targets");
        var matches = TuiCode.Search.TextSearch.FindAll(lines, "Foo", new(MatchCase: true, WholeWord: true)).Select(m => (path, m.Row, m.Column));

        var usages = UsageTree.TextUsages(matches, "Foo", _ => FileDefinitions.MsBuild(lines));

        Assert.Equal([new(path, 1, 17), new(path, 2, 37), new(path, 4, 15)], usages);
    }

    [Fact]
    public void With_definitions_each_row_says_what_it_is_in_or_that_it_is_at_the_top_level()
    {
        SourceLocation[] usages = [new(Full("src/History.cs"), 2, 25), new(Full("src/History.cs"), 5, 22)];
        var history = new UsageDefinition("History.Load", "Load", new(Full("src/History.cs"), 1, 9));

        var files = UsageTree.Build(usages, path => Text[path], Root, u => u.Line == 2 ? history : null);

        Assert.Equal(
            ["3  in History.Load  var hunks = LineDiff.Hunks(a, b);", "6  (top level)  foreach (var h in LineDiff.Hunks(a, b))"],
            files.SelectMany(f => f.Children).Select(u => u.ToString()));
        Assert.Equal([true, false], files.SelectMany(f => f.Children).Cast<UsageLineNode>().Select(u => u.CanFollow));
    }

    [Fact]
    public void A_row_that_fits_is_split_around_its_usage()
    {
        var row = Row(new UsageDefinition("DrawFile", "DrawFile", Drawn), "IconDrawing");

        var (before, usage, after) = row.Lay(200);

        Assert.Equal(row.Text, before + usage + after);
        Assert.Equal("IconDrawing", usage);
        Assert.EndsWith("Attribute = ", before, StringComparison.Ordinal);
    }

    [Fact]
    public void A_row_too_long_for_the_pane_starts_its_code_just_before_the_usage()
    {
        var row = Row(new UsageDefinition("DrawFile", "DrawFile", Drawn), "IconDrawing");

        var (before, usage, after) = row.Lay(45);

        Assert.Equal(("1  in DrawFile  …e = ", "IconDrawing", ".AttributeFo…"), (before, usage, after));
        Assert.Equal(45, (before + usage + after).GetColumns());
    }

    [Fact]
    public void A_long_label_gives_way_to_the_members_own_name_then_is_cut_so_the_usage_shows()
    {
        var qualified = Row(new UsageDefinition("ReviewView.DrawFile", "DrawFile", Drawn), "IconDrawing");
        var test = Row(new UsageDefinition("ReviewRowDrawingTests.With_nerd_font_icons_the_mark_is_coloured", "With_nerd_font_icons_the_mark_is_coloured", Drawn), "IconDrawing");

        Assert.Equal(("1  in ReviewView.DrawFile  … ", "IconDrawing", ".Att…"), qualified.Lay(45));
        Assert.Equal(("1  in DrawFile  …", "IconDrawing", ".At…"), qualified.Lay(32));
        Assert.Equal(("1  in With_nerd_font_icon…  …", "IconDrawing", ".Att…"), test.Lay(45));
    }

    [Fact]
    public void Where_the_label_and_the_usage_cant_both_fit_the_label_keeps_half_and_the_usage_the_rest()
    {
        var row = (UsageLineNode)UsageTree.Build([new SourceLocation(Full("Sentry.Native.targets"), 0, 20)],
            _ => ["          Inputs=\"@(SentryNativeBuildInputs)\""], Root,
            _ => new UsageDefinition("_BuildSentryNativeSDK", "_BuildSentryNativeSDK", Drawn), "SentryNativeBuildInputs").Single().Children.Single();

        Assert.Equal(("1  in _BuildSentryNativeS…  ", "SentryNativeBuildInputs", "…"), row.Lay(52));
        Assert.Equal(("1  in _BuildSentryNa…  ", "SentryNativeBuildI…", ""), row.Lay(42));
    }

    [Fact]
    public void The_usage_is_the_word_where_its_written_else_the_identifier_the_server_points_at()
    {
        var word = Row(null, "IconDrawing");
        var constructor = Row(null, "IconDrawings");

        Assert.Equal("IconDrawing", word.Usage);
        Assert.Equal("IconDrawing", constructor.Usage);
    }

    private static UsageLineNode Row(UsageDefinition? definition, string word) =>
        (UsageLineNode)UsageTree.Build([Drawn], path => Text[path], Root, _ => definition, word).Single().Children.Single();

    private static string Full(string relative) => Path.GetFullPath(Path.Combine(Root, relative));
}
