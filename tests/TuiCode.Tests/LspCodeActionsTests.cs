using System.Text.Json.Nodes;
using TuiCode.Workbench.Languages;
using TuiCode.Workbench.Navigation;

namespace TuiCode.Tests;

public class LspCodeActionsTests
{
    private static readonly HashSet<string> ServerCommands = ["server.fix"];

    [Fact]
    public void Quick_fixes_come_first_the_preferred_at_their_top_then_the_rest_each_in_the_servers_order()
    {
        var answer = new JsonArray(
            Action("Extract method", "refactor.extract"),
            Action("System.Text.Json.JsonSerializer", "quickfix"),
            Action("Generate class 'JsonSerializer'", "quickfix"),
            Action("using System.Text.Json;", "quickfix", preferred: true),
            Action("Introduce local", "refactor.introduce"),
            Action("Unkinded fix", null, diagnostics: true),
            Action("Unkinded refactor", null));

        var fixes = LspCodeActions.Parse(answer, ServerCommands, resolves: false);

        Assert.Equal(
            ["using System.Text.Json;", "System.Text.Json.JsonSerializer", "Generate class 'JsonSerializer'", "Unkinded fix",
                "Extract method", "Introduce local", "Unkinded refactor"],
            fixes.Select(f => f.Title));
        Assert.Equal([true, true, true, true, false, false, false], fixes.Select(f => f.IsQuickFix));
        Assert.True(fixes[0].IsPreferred);
    }

    [Fact]
    public void Asked_about_a_problem_an_action_with_no_kind_counts_as_a_fix()
    {
        var answer = new JsonArray(Action("Generate variable", null), Action("Extract method", "refactor.extract"), Action("using System.Text.Json;", "quickfix", preferred: true));

        var fixes = LspCodeActions.Parse(answer, ServerCommands, resolves: false, atProblem: true);

        Assert.Equal(["using System.Text.Json;", "Generate variable", "Extract method"], fixes.Select(f => f.Title));
        Assert.Equal([true, true, false], fixes.Select(f => f.IsQuickFix));
    }

    [Fact]
    public void Disabled_actions_and_fix_alls_are_left_out()
    {
        var disabled = Action("Disabled", "quickfix");
        disabled["disabled"] = new JsonObject { ["reason"] = "No" };

        var fixes = LspCodeActions.Parse(new JsonArray(disabled, Action("Fix all", "source.fixAll"), Action("Kept", "quickfix")), ServerCommands, false);

        Assert.Equal(["Kept"], fixes.Select(f => f.Title));
    }

    [Fact]
    public void A_bare_command_is_offered_only_when_the_server_runs_it()
    {
        var answer = new JsonArray(
            new JsonObject { ["title"] = "Server's", ["command"] = "server.fix" },
            new JsonObject { ["title"] = "Open the docs", ["command"] = "editor.openLink" });

        var fix = Assert.Single(LspCodeActions.Parse(answer, ServerCommands, false));

        Assert.Equal("Server's", fix.Title);
        Assert.True(fix.IsCommand);
        Assert.False(fix.IsQuickFix);
    }

    [Fact]
    public void An_action_that_only_runs_a_command_the_client_would_run_is_left_out()
    {
        var clientOnly = Action("Run in terminal", "quickfix", edit: false);
        clientOnly["command"] = new JsonObject { ["title"] = "Run", ["command"] = "terminal.run" };
        var withEdit = Action("Edit then client command", "quickfix");
        withEdit["command"] = new JsonObject { ["title"] = "Run", ["command"] = "terminal.run" };
        var server = Action("Server command", "quickfix", edit: false);
        server["command"] = new JsonObject { ["title"] = "Fix", ["command"] = "server.fix" };

        var fixes = LspCodeActions.Parse(new JsonArray(clientOnly, withEdit, server), ServerCommands, false);

        Assert.Equal(["Edit then client command", "Server command"], fixes.Select(f => f.Title));
        Assert.Null(LspCodeActions.ServerCommand(fixes[0].Action, ServerCommands));
        Assert.Equal("server.fix", LspCodeActions.ServerCommand(fixes[1].Action, ServerCommands)!["command"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void An_action_with_nothing_to_apply_is_offered_only_by_a_server_that_resolves_it(bool resolves, int offered)
    {
        var bare = Action("Fill me in", "quickfix", edit: false);
        bare["data"] = new JsonObject { ["id"] = 7 };

        Assert.Equal(offered, LspCodeActions.Parse(new JsonArray(bare), ServerCommands, resolves).Count);
    }

    [Fact]
    public void The_problems_touching_the_range_are_passed_as_the_server_sent_them()
    {
        var under = Diagnostic(4, 15, 4, 29);
        under["data"] = new JsonObject { ["fixes"] = new JsonArray("a", "b") };
        var diagnostics = new JsonArray(under, Diagnostic(2, 0, 2, 5), Diagnostic(4, 29, 4, 33), Diagnostic(4, 0, 4, 14));

        var caret = LspCodeActions.Overlapping(diagnostics, 4, 29, 4, 29);
        var selection = LspCodeActions.Overlapping(diagnostics, 1, 0, 4, 10);

        Assert.Equal([under.ToJsonString(), Diagnostic(4, 29, 4, 33).ToJsonString()], caret.Select(d => d!.ToJsonString()));
        Assert.Equal([Diagnostic(2, 0, 2, 5).ToJsonString(), Diagnostic(4, 0, 4, 14).ToJsonString()], selection.Select(d => d!.ToJsonString()));
    }

    [Fact]
    public void The_menu_lists_the_fixes_then_a_line_then_the_rest_and_ends_with_how_many_more_when_they_dont_fit()
    {
        var fixes = LspCodeActions.Parse(new JsonArray(Action("A", "quickfix"), Action("B", "quickfix"), Action("C", "refactor"), Action("D", "refactor")), ServerCommands, false);

        var (all, none) = QuickFixes.Rows(fixes, 5);
        var (cut, more) = QuickFixes.Rows(fixes, 4);
        var (one, rest) = QuickFixes.Rows(fixes, 0);

        Assert.Equal(["A", "B", null, "C", "D"], all.Select(f => f?.Title));
        Assert.Equal(0, none);
        Assert.Equal(["A", "B"], cut.Select(f => f?.Title));
        Assert.Equal(2, more);
        Assert.Equal(["A"], one.Select(f => f?.Title));
        Assert.Equal(3, rest);
        Assert.Equal(["C"], QuickFixes.Rows([fixes[2]], 10).Rows.Select(f => f?.Title));
    }

    [Fact]
    public void The_menu_goes_under_the_line_else_above_it_else_over_it_from_the_side_with_more_room()
    {
        var editor = new System.Drawing.Rectangle(0, 1, 80, 20);
        var high = new System.Drawing.Point(10, 6);
        var low = new System.Drawing.Point(10, 16);

        Assert.Equal(new System.Drawing.Rectangle(10, 7, 30, 14), QuickFixes.Place(editor, high, 30, 14));
        Assert.Equal(new System.Drawing.Rectangle(10, 1, 30, 15), QuickFixes.Place(editor, low, 30, 15));
        Assert.Equal(new System.Drawing.Rectangle(10, 6, 30, 15), QuickFixes.Place(editor, high, 30, 15));
        Assert.Equal(new System.Drawing.Rectangle(10, 1, 30, 18), QuickFixes.Place(editor, low, 30, 18));
        Assert.Equal(new System.Drawing.Rectangle(10, 1, 30, 20), QuickFixes.Place(editor, high, 30, 25));
    }

    [Fact]
    public void A_long_title_is_cut_at_its_end_and_a_nested_one_in_its_parent()
    {
        Assert.Equal(["Introduce local for 'Json…", "Short"], QuickFixes.Titles(["Introduce local for 'JsonSerializer.Deserialize'", "Short"], 26));
        Assert.Equal(
            ["Generate va… - Generate property 'JsonSerializer'", "Generate varia… - Generate field 'JsonSerializer'",
                "Gene… - Generate read-only field 'JsonSerializer'", "Generate varia… - Generate local 'JsonSerializer'",
                "Generate v… - Generate parameter 'JsonSerializer'"],
            QuickFixes.Titles(GenerateVariable, 49));
    }

    [Fact]
    public void Titles_that_would_read_the_same_once_cut_drop_the_words_they_share()
    {
        var titles = QuickFixes.Titles(GenerateVariable, 30);

        Assert.Equal(GenerateVariable.Length, titles.Distinct().Count());
        Assert.Equal("…property 'JsonSerializer'", titles[0]);
        Assert.All(titles, t => Assert.True(t.Length <= 30, t));
    }

    private static readonly string[] GenerateVariable =
        [.. new[] { "property", "field", "read-only field", "local", "parameter" }.Select(k => $"Generate variable 'JsonSerializer' - Generate {k} 'JsonSerializer'")];

    private static JsonObject Action(string title, string? kind, bool preferred = false, bool diagnostics = false, bool edit = true)
    {
        var action = new JsonObject { ["title"] = title };
        if (kind is not null) action["kind"] = kind;
        if (preferred) action["isPreferred"] = true;
        if (diagnostics) action["diagnostics"] = new JsonArray(Diagnostic(0, 0, 0, 1));
        if (edit) action["edit"] = new JsonObject { ["changes"] = new JsonObject() };
        return action;
    }

    private static JsonObject Diagnostic(int startLine, int startCharacter, int endLine, int endCharacter) => new()
    {
        ["range"] = new JsonObject
        {
            ["start"] = new JsonObject { ["line"] = startLine, ["character"] = startCharacter },
            ["end"] = new JsonObject { ["line"] = endLine, ["character"] = endCharacter },
        },
        ["message"] = "m",
    };
}
