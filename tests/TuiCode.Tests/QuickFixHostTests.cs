using System.Text.Json.Nodes;
using Terminal.Gui.Views;
using MentalDesk.Tui.Dialogs;
using MentalDesk.Tui.Keys;
using TuiCode.Abstractions;
using TuiCode.Explorer;
using TuiCode.Syntax;
using TuiCode.Workbench;
using TuiCode.Workbench.Help;
using TuiCode.Workbench.Languages;
using TuiCode.Workbench.Parts;
using TuiCode.Workbench.Services;
using TuiCode.Workbench.Settings;

namespace TuiCode.Tests;

// Drives `qf` / Ctrl+. (#732) through the host against a fake language server. Boots a TG Application — serialised (#77).
public class QuickFixHostTests : StaticConfigurationTest
{
    private const string Reader = "using System;\n\nclass Reader\n{\n    object Read(string json) => JsonSerializer.Deserialize(json);\n}\n";

    private static readonly SyntaxHighlighter Syntax = new(GrammarBundle.Load());

    private readonly MockFileSystem _fs = new();
    private readonly FakeLanguageServer _server = new();
    private readonly InMemorySettingsService _settings = new();

    public QuickFixHostTests()
    {
        Add("/work/Reader.cs", Reader);
        Add("/work/Writer.cs", "class Writer\n{\n    void Write() => JsonSerializer.Serialize(1);\n}\n");
        Add("/work/Closed.cs", "class Closed\r\n{\r\n    void Save() => JsonSerializer.Serialize(2);\r\n}\r\n");
        _fs.AddFile("/work/README.md", new MockFileData("# Read me"));
        _server.CodeActions = parameters => new JsonArray(
            Action("Extract method", "refactor.extract", Edit("/work/Reader.cs", 4, 4, 4, 4, "// extracted\n    ")),
            Action("System.Text.Json.JsonSerializer", "quickfix", Edit("/work/Reader.cs", 4, 32, 4, 46, "System.Text.Json.JsonSerializer")),
            Action("using System.Text.Json;", "quickfix", Edit("/work/Reader.cs", 1, 0, 1, 0, "using System.Text.Json;\n"), preferred: true));
    }

    [Fact]
    public async Task Ctrl_dot_on_a_marked_error_lists_the_fixes_under_the_line_the_preferred_first_and_selected()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench);
        var problem = Problem(4, 32, 4, 46);
        problem["data"] = new JsonObject { ["id"] = "CS0103" };
        IReadOnlyList<string> rows = [];
        string? selected = null;
        int caretY = 0, menuY = 0;

        await HostSteps.Run(host,
            () => OpenFile(workbench, "Reader.cs"),
            () => Ready(workbench),
            () => _server.Publish(Full("/work/Reader.cs"), problem),
            () => Tab(workbench).Problems.Count == 1,
            () => { Tab(workbench).MoveCursor(4, 36); caretY = Tab(workbench).CaretOnScreen!.Value.Y; QuickFix(host); },
            () => host.QuickFixMenu is { Visible: true },
            () => { rows = Rows(host); selected = Selected(host); menuY = host.QuickFixMenu!.Root!.FrameToScreen().Y; host.App.InjectKey(Key.Esc); },
            () => host.QuickFixMenu is null);

        Assert.Equal(["using System.Text.Json;", "System.Text.Json.JsonSerializer", "─", "Extract method"], rows);
        Assert.Equal("using System.Text.Json;", selected);
        Assert.Equal(caretY + 1, menuY);
        Assert.Equal(Reader, string.Join('\n', Tab(workbench).Lines));
        Assert.False(Tab(workbench).IsDirty);
        Assert.Equal((4, 36), (Tab(workbench).CursorRow, Tab(workbench).CursorColumn));
        var asked = _server.Received("textDocument/codeAction").Single()!;
        Assert.Equal(36, asked["range"]!["start"]!["character"]!.GetValue<int>());
        Assert.Equal(36, asked["range"]!["end"]!["character"]!.GetValue<int>());
        Assert.Equal(new JsonArray(problem.DeepClone()).ToJsonString(), asked["context"]!["diagnostics"]!.ToJsonString());
    }

    [Fact]
    public async Task Enter_adds_the_using_keeping_the_caret_on_the_same_code_and_one_Ctrl_Z_takes_it_back()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench);
        IReadOnlyList<string> fixedLines = [];
        (int, int) caret = default;

        await HostSteps.Run(host,
            () => OpenFile(workbench, "Reader.cs"),
            () => Ready(workbench),
            () => { Tab(workbench).MoveCursor(4, 36); QuickFix(host); },
            () => host.QuickFixMenu is { Visible: true },
            () => host.App.InjectKey(Key.Enter),
            () => host.QuickFixMenu is null && Tab(workbench).IsDirty,
            () => { fixedLines = Tab(workbench).Lines; caret = (Tab(workbench).CursorRow, Tab(workbench).CursorColumn); host.App.InjectKey(Key.Z.WithCtrl); },
            () => !Tab(workbench).IsDirty);

        Assert.Equal("using System.Text.Json;", fixedLines[1]);
        Assert.Equal((5, 36), caret);
        Assert.Equal(Reader, string.Join('\n', Tab(workbench).Lines));
        Assert.Equal((4, 36), (Tab(workbench).CursorRow, Tab(workbench).CursorColumn));
        Assert.Equal(Reader, _fs.File.ReadAllText("/work/Reader.cs"));
    }

    [Fact]
    public async Task Down_then_Enter_applies_the_next_fix_and_typing_while_the_menu_is_open_changes_nothing()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench);
        IReadOnlyList<string> typed = [];

        await HostSteps.Run(host,
            () => OpenFile(workbench, "Reader.cs"),
            () => Ready(workbench),
            () => { Tab(workbench).MoveCursor(4, 36); QuickFix(host); },
            () => host.QuickFixMenu is { Visible: true },
            () => host.App.InjectKey(Key.X),
            () => { typed = Tab(workbench).Lines; host.App.InjectKey(Key.CursorDown); },
            () => Selected(host) == "System.Text.Json.JsonSerializer",
            () => host.App.InjectKey(Key.Enter),
            () => host.QuickFixMenu is null && Tab(workbench).IsDirty);

        Assert.Equal(Reader, string.Join('\n', typed));
        Assert.Equal("    object Read(string json) => System.Text.Json.JsonSerializer.Deserialize(json);", Tab(workbench).Lines[4]);
    }

    [Fact]
    public async Task With_a_selection_it_asks_about_the_selection()
    {
        _server.CodeActions = parameters => parameters["range"]!["start"]!.ToJsonString() == parameters["range"]!["end"]!.ToJsonString()
            ? new JsonArray()
            : new JsonArray(Action("Extract method", "refactor.extract", Edit("/work/Reader.cs", 4, 4, 4, 4, "// extracted\n    ")));
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench);
        IReadOnlyList<string> rows = [];

        await HostSteps.Run(host,
            () => OpenFile(workbench, "Reader.cs"),
            () => Ready(workbench),
            () => { Tab(workbench).Select(new TextMatch(4, 32, 14)); QuickFix(host); },
            () => host.QuickFixMenu is { Visible: true },
            () => { rows = Rows(host); host.App.InjectKey(Key.Esc); },
            () => host.QuickFixMenu is null);

        Assert.Equal(["Extract method"], rows);
        var range = _server.Received("textDocument/codeAction").Single()!["range"]!;
        Assert.Equal((4, 32, 4, 46), (range["start"]!["line"]!.GetValue<int>(), range["start"]!["character"]!.GetValue<int>(),
            range["end"]!["line"]!.GetValue<int>(), range["end"]!["character"]!.GetValue<int>()));
    }

    [Fact]
    public async Task Where_the_server_has_nothing_it_says_No_fixes_here_and_opens_nothing()
    {
        _server.CodeActions = _ => new JsonArray();
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench);

        await HostSteps.Run(host,
            () => OpenFile(workbench, "Reader.cs"),
            () => Ready(workbench),
            () => { Tab(workbench).MoveCursor(2, 0); QuickFix(host); },
            () => workbench.StatusBar.Message == "No fixes here");

        Assert.Null(host.QuickFixMenu);
    }

    [Fact]
    public async Task While_loading_it_says_so_as_gd_does_and_the_Edit_menu_item_is_dimmed()
    {
        _server.HoldLoading = true;
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench);
        var pressed = "";
        var dimmed = false;

        await HostSteps.Run(host,
            () => OpenFile(workbench, "Reader.cs"),
            () => workbench.StatusBar.DisplayedState.Contains("C# ◌ loading", StringComparison.Ordinal),
            () => QuickFix(host),
            () => { pressed = workbench.StatusBar.Message; host.App.InjectKey(Key.E.WithAlt); },
            () => workbench.MenuBar.IsOpen(),
            () => { dimmed = host.Menu.Items.Single(i => i.Id == CommandIds.QuickFix).Item.Dimmed; host.App.InjectKey(Key.Esc); },
            () => !workbench.MenuBar.IsOpen());

        Assert.Equal("The C# language server is still loading", pressed);
        Assert.True(dimmed);
        Assert.Empty(_server.Received("textDocument/codeAction"));
    }

    [Fact]
    public async Task Without_a_server_it_says_so_as_gd_does()
    {
        _server.Missing = true;
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench);
        string missing = "", none = "";

        await HostSteps.Run(host,
            () => OpenFile(workbench, "Reader.cs"),
            () => { workbench.StatusBar.ShowMessage("elsewhere"); QuickFix(host); },
            () => { missing = workbench.StatusBar.Message; OpenFile(workbench, "README.md"); },
            () => Tab(workbench).File.Name == "README.md",
            () => QuickFix(host),
            () => { none = workbench.StatusBar.Message; });

        Assert.Equal("No C# language server. Install: dotnet tool install -g csharp-ls", missing);
        Assert.Equal("No language server for Markdown", none);
    }

    [Fact]
    public async Task While_the_server_is_slow_a_spinner_says_it_is_looking_and_only_the_latest_press_opens_a_menu()
    {
        _server.HoldFirstCodeActions = new ManualResetEventSlim();
        _server.CodeActions = parameters =>
        {
            var line = parameters["range"]!["start"]!["line"]!.GetValue<int>();
            return new JsonArray(Action($"Fix line {line}", "quickfix", Edit("/work/Reader.cs", line, 0, line, 0, "// fixed\n")));
        };
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench);
        string looking = "";
        IReadOnlyList<string> rows = [], later = [];
        var waited = 0;

        await HostSteps.Run(host,
            () => OpenFile(workbench, "Reader.cs"),
            () => Ready(workbench),
            () => { Tab(workbench).MoveCursor(4, 36); QuickFix(host); },
            () => workbench.StatusBar.Bar.Spinning,
            () => { looking = workbench.StatusBar.Bar.Working!.Text; Tab(workbench).MoveCursor(2, 0); QuickFix(host); },
            () => host.QuickFixMenu is { Visible: true },
            () => { rows = Rows(host); _server.HoldFirstCodeActions.Set(); },
            () => ++waited > 30,
            () => { later = Rows(host); host.App.InjectKey(Key.Esc); },
            () => host.QuickFixMenu is null);

        Assert.Equal("Looking for fixes…", looking);
        Assert.Equal(["Fix line 2"], rows);
        Assert.Equal(rows, later);
        Assert.False(workbench.StatusBar.Bar.Spinning);
    }

    [Fact]
    public async Task A_fix_across_files_edits_the_open_tabs_and_confirms_before_writing_one_that_isnt_open_and_Cancel_changes_nothing()
    {
        _server.CodeActions = _ => new JsonArray(Action("Use System.Text.Json everywhere", "quickfix", Edits(
            ("/work/Reader.cs", 1, 0, 1, 0, "using System.Text.Json;\n"),
            ("/work/Writer.cs", 0, 0, 0, 0, "using System.Text.Json;\n"),
            ("/work/Closed.cs", 0, 0, 0, 0, "using System.Text.Json;\n"))));
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench);
        ConfirmDialog? confirm = null;
        string message = "", cancelled = "", applied = "";

        await HostSteps.Run(host,
            () => OpenFile(workbench, "Writer.cs"),
            () => OpenFile(workbench, "Reader.cs"),
            () => Ready(workbench) && Tab(workbench).File.Name == "Reader.cs",
            () => { Tab(workbench).MoveCursor(4, 36); QuickFix(host); },
            () => host.QuickFixMenu is { Visible: true },
            () => host.App.InjectKey(Key.Enter),
            () => (confirm = ConfirmDialogs.Of(workbench)) is not null,
            () => { message = confirm!.Message(); host.App.InjectKey(Key.Esc); },
            () => ConfirmDialogs.Of(workbench) is null,
            () => { cancelled = string.Join("|", Tab(workbench, "Reader.cs").IsDirty, Tab(workbench, "Writer.cs").IsDirty, _fs.File.ReadAllText("/work/Closed.cs").StartsWith("using", StringComparison.Ordinal)); QuickFix(host); },
            () => host.QuickFixMenu is { Visible: true },
            () => host.App.InjectKey(Key.Enter),
            () => ConfirmDialogs.Of(workbench) is not null,
            ConfirmDialogs.Choose(host, workbench, "Apply"),
            () => _fs.File.ReadAllText("/work/Closed.cs").StartsWith("using", StringComparison.Ordinal),
            () => workbench.StatusBar.Message.StartsWith("Applied", StringComparison.Ordinal),
            () => { applied = workbench.StatusBar.Message; });

        Assert.Equal("Apply \"Use System.Text.Json everywhere\"?\n3 changes in 3 files. 1 file isn't open and is saved straight away.", message);
        Assert.Equal("False|False|False", cancelled);
        Assert.Equal("using System.Text.Json;", Tab(workbench, "Reader.cs").Lines[1]);
        Assert.Equal("using System.Text.Json;", Tab(workbench, "Writer.cs").Lines[0]);
        Assert.True(Tab(workbench, "Reader.cs").IsDirty);
        Assert.True(Tab(workbench, "Writer.cs").IsDirty);
        Assert.Equal("using System.Text.Json;\nclass Closed\r\n{\r\n    void Save() => JsonSerializer.Serialize(2);\r\n}\r\n", _fs.File.ReadAllText("/work/Closed.cs"));
        Assert.Equal("Applied \"Use System.Text.Json everywhere\" in 3 files", applied);
    }

    [Fact]
    public async Task A_fix_that_would_create_a_file_is_refused_and_changes_nothing()
    {
        var edit = Edit("/work/Reader.cs", 1, 0, 1, 0, "using Json;\n");
        edit["documentChanges"] = new JsonArray(
            new JsonObject { ["kind"] = "create", ["uri"] = LspLocations.ToUri(Full("/work/Json.cs")) },
            new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = LspLocations.ToUri(Full("/work/Reader.cs")), ["version"] = null },
                ["edits"] = edit["changes"]![LspLocations.ToUri(Full("/work/Reader.cs"))]!.DeepClone(),
            });
        edit.Remove("changes");
        _server.CodeActions = _ => new JsonArray(Action("Move type to Json.cs", "refactor", edit));
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench);

        await HostSteps.Run(host,
            () => OpenFile(workbench, "Reader.cs"),
            () => Ready(workbench),
            () => { Tab(workbench).MoveCursor(4, 36); QuickFix(host); },
            () => host.QuickFixMenu is { Visible: true },
            () => host.App.InjectKey(Key.Enter),
            () => workbench.StatusBar.Message.StartsWith("Can't apply", StringComparison.Ordinal));

        Assert.Equal("Can't apply \"Move type to Json.cs\": it creates, renames or deletes files", workbench.StatusBar.Message);
        Assert.False(Tab(workbench).IsDirty);
        Assert.False(_fs.File.Exists("/work/Json.cs"));
    }

    [Fact]
    public async Task A_fix_that_edits_a_file_that_isnt_there_is_refused_and_changes_nothing()
    {
        _server.CodeActions = _ => new JsonArray(Action("Generate class 'JsonSerializer' in new file", "quickfix", Edits(
            ("/work/Reader.cs", 1, 0, 1, 0, "using Sample;\n"),
            ("/work/JsonSerializer.cs", 0, 0, 0, 0, "class JsonSerializer { }"))));
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench);

        await HostSteps.Run(host,
            () => OpenFile(workbench, "Reader.cs"),
            () => Ready(workbench),
            () => { Tab(workbench).MoveCursor(4, 36); QuickFix(host); },
            () => host.QuickFixMenu is { Visible: true },
            () => host.App.InjectKey(Key.Enter),
            () => workbench.StatusBar.Message.StartsWith("Can't apply", StringComparison.Ordinal));

        Assert.Equal("Can't apply \"Generate class 'JsonSerializer' in new file\": it creates, renames or deletes files", workbench.StatusBar.Message);
        Assert.False(Tab(workbench).IsDirty);
        Assert.False(_fs.File.Exists("/work/JsonSerializer.cs"));
    }

    [Fact]
    public async Task A_fix_the_server_makes_through_its_own_command_is_applied_when_it_sends_the_edit_back()
    {
        _server.CodeActionProvider = new JsonObject { ["resolveProvider"] = true };
        _server.Commands = ["fake.implement"];
        _server.CodeActions = _ => new JsonArray(new JsonObject { ["title"] = "Implement interface", ["kind"] = "quickfix", ["data"] = 1 });
        _server.ResolveCodeAction = action =>
        {
            var resolved = action.DeepClone().AsObject();
            resolved["command"] = new JsonObject { ["title"] = "Implement", ["command"] = "fake.implement" };
            return resolved;
        };
        JsonNode? answered = null;
        IReadOnlyList<string> implemented = [];
        _server.ExecuteCommand = async (process, _) =>
        {
            answered = await process.Connection.RequestAsync("workspace/applyEdit", new JsonObject
            {
                ["edit"] = Edit("/work/Reader.cs", 4, 65, 4, 65, "\n    public void Dispose() { }\n    public ValueTask DisposeAsync() => default;"),
            });
            return null;
        };
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench);

        await HostSteps.Run(host,
            () => OpenFile(workbench, "Reader.cs"),
            () => Ready(workbench),
            () => { Tab(workbench).MoveCursor(4, 36); QuickFix(host); },
            () => host.QuickFixMenu is { Visible: true },
            () => host.App.InjectKey(Key.Enter),
            () => answered is not null,
            () => { implemented = Tab(workbench).Lines; host.App.InjectKey(Key.Z.WithCtrl); },
            () => !Tab(workbench).IsDirty);

        Assert.True(answered!["applied"]!.GetValue<bool>());
        Assert.Equal(["    public void Dispose() { }", "    public ValueTask DisposeAsync() => default;"], implemented.Skip(5).Take(2));
        Assert.Equal(Reader, string.Join('\n', Tab(workbench).Lines));
        Assert.Single(_server.Received("codeAction/resolve"));
    }

    [Fact]
    public async Task A_fix_whose_edit_and_command_both_change_the_file_applies_both_and_the_command_runs_against_the_edited_text()
    {
        _server.Commands = ["fake.implement"];
        _server.CodeActions = _ => new JsonArray(new JsonObject
        {
            ["title"] = "Implement interface",
            ["kind"] = "quickfix",
            ["edit"] = Edit("/work/Reader.cs", 1, 0, 1, 0, "using System.Text.Json;\n"),
            ["command"] = new JsonObject { ["title"] = "Implement", ["command"] = "fake.implement" },
        });
        string? seen = null;
        JsonNode? answered = null;
        _server.ExecuteCommand = async (process, _) =>
        {
            seen = _server.Documents[Full("/work/Reader.cs")];
            answered = await process.Connection.RequestAsync("workspace/applyEdit", new JsonObject
            {
                ["edit"] = Edit("/work/Reader.cs", 5, 65, 5, 65, "\n    public void Dispose() { }"),
            });
            return null;
        };
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench);

        await HostSteps.Run(host,
            () => OpenFile(workbench, "Reader.cs"),
            () => Ready(workbench),
            () => { Tab(workbench).MoveCursor(4, 36); QuickFix(host); },
            () => host.QuickFixMenu is { Visible: true },
            () => host.App.InjectKey(Key.Enter),
            () => answered is not null && !workbench.StatusBar.Bar.Spinning);

        Assert.Equal("using System.Text.Json;", seen!.ReplaceLineEndings("\n").Split('\n')[1]);
        Assert.True(answered!["applied"]!.GetValue<bool>());
        Assert.Equal("using System.Text.Json;", Tab(workbench).Lines[1]);
        Assert.Equal("    public void Dispose() { }", Tab(workbench).Lines[6]);
        Assert.False(workbench.StatusBar.ShowsError);
    }

    [Fact]
    public async Task A_tab_edited_since_the_server_was_asked_is_left_alone_and_named()
    {
        _server.HoldFirstCodeActions = new ManualResetEventSlim();
        _server.CodeActions = _ => new JsonArray(Action("Use System.Text.Json", "quickfix", Edits(
            ("/work/Reader.cs", 1, 0, 1, 0, "using System.Text.Json;\n"),
            ("/work/Writer.cs", 0, 0, 0, 0, "using System.Text.Json;\n"))));
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench);

        await HostSteps.Run(host,
            () => OpenFile(workbench, "Writer.cs"),
            () => OpenFile(workbench, "Reader.cs"),
            () => Ready(workbench) && Tab(workbench).File.Name == "Reader.cs",
            () => { Tab(workbench).MoveCursor(4, 36); QuickFix(host); },
            () => workbench.StatusBar.Bar.Spinning,
            () => { Tab(workbench, "Writer.cs").ReplaceLines(0, 1, ["sealed class Writer"]); _server.HoldFirstCodeActions.Set(); },
            () => host.QuickFixMenu is { Visible: true },
            () => host.App.InjectKey(Key.Enter),
            () => workbench.StatusBar.ShowsError);

        Assert.Equal("Applied \"Use System.Text.Json\", but left Writer.cs unchanged", workbench.StatusBar.Message);
        Assert.Equal("using System.Text.Json;", Tab(workbench, "Reader.cs").Lines[1]);
        Assert.Equal("sealed class Writer", Tab(workbench, "Writer.cs").Lines[0]);
    }

    [Fact]
    public async Task Near_the_bottom_of_the_editor_it_opens_above_the_line()
    {
        _server.CodeActions = _ => new JsonArray(
            Action("System.Text.Json.JsonSerializer", "quickfix", Edit("/work/Reader.cs", 4, 32, 4, 46, "System.Text.Json.JsonSerializer")),
            Action("using System.Text.Json;", "quickfix", Edit("/work/Reader.cs", 1, 0, 1, 0, "using System.Text.Json;\n"), preferred: true));
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, rows: 12);
        int caretY = 0, menuBottom = 0;

        await HostSteps.Run(host,
            () => OpenFile(workbench, "Reader.cs"),
            () => Ready(workbench),
            () => { Tab(workbench).MoveCursor(4, 36); caretY = Tab(workbench).CaretOnScreen!.Value.Y; QuickFix(host); },
            () => host.QuickFixMenu is { Visible: true },
            () => { menuBottom = host.QuickFixMenu!.Root!.FrameToScreen().Bottom; host.App.InjectKey(Key.Esc); },
            () => host.QuickFixMenu is null);

        Assert.Equal(caretY, menuBottom);
    }

    [Fact]
    public async Task A_list_taller_than_the_room_either_side_covers_the_line_hiding_the_cursor_and_ends_with_how_many_more()
    {
        _server.CodeActions = _ => new JsonArray([.. Enumerable.Range(1, 20).Select(n => (JsonNode)Action($"Fix {n}", "quickfix", Edit("/work/Reader.cs", 1, 0, 1, 0, "// fixed\n")))]);
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench, rows: 12);
        IReadOnlyList<string> rows = [];
        var caretY = 0;
        System.Drawing.Rectangle menu = default, text = default;

        await HostSteps.Run(host,
            () => OpenFile(workbench, "Reader.cs"),
            () => Ready(workbench),
            () => { Tab(workbench).MoveCursor(4, 36); caretY = Tab(workbench).CaretOnScreen!.Value.Y; text = Tab(workbench).TextOnScreen; QuickFix(host); },
            () => host.QuickFixMenu is { Visible: true },
            () => Tab(workbench).Code.Cursor.Position is null,
            () => { rows = Rows(host); menu = host.QuickFixMenu!.Root!.FrameToScreen(); host.App.InjectKey(Key.Esc); },
            () => host.QuickFixMenu is null,
            () => Tab(workbench).Code.Cursor.Position is not null);

        Assert.Equal(text.Height, rows.Count);
        Assert.Equal($"{20 - text.Height + 1} more", rows[^1]);
        Assert.InRange(caretY, menu.Top, menu.Bottom - 1);
    }

    [Theory]
    [InlineData("typescript", "typescript-language-server", "reader.ts")]
    [InlineData("go", "gopls", "reader.go")]
    public async Task It_works_the_same_with_another_languages_server(string language, string command, string file)
    {
        _settings.LanguageServers = new Dictionary<string, LanguageServerSetting> { [language] = new(command, []) };
        Add($"/work/{file}", "const x = 1;\nreader.read(json);\n");
        _server.ReportsProgress = false;
        _server.CodeActions = _ => new JsonArray(Action("Declare reader", "quickfix", Edit($"/work/{file}", 1, 0, 1, 0, "// declared\n")));
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench);

        await HostSteps.Run(host,
            () => OpenFile(workbench, file),
            () => workbench.Languages!.Running.Any(s => s.State == LanguageServerState.Ready),
            () => { Tab(workbench).MoveCursor(1, 2); QuickFix(host); },
            () => host.QuickFixMenu is { Visible: true },
            () => host.App.InjectKey(Key.Enter),
            () => Tab(workbench).IsDirty);

        Assert.Equal("// declared", Tab(workbench).Lines[1]);
        Assert.Equal(command, _server.Launches.Single().Command);
    }

    [Fact]
    public async Task F1_in_the_editor_lists_Quick_fix_with_its_key()
    {
        using var workbench = BuildWorkbench();
        using var host = BuildHost(workbench);
        KeysDialog? help = null;

        await HostSteps.Run(host,
            () => OpenFile(workbench, "Reader.cs"),
            () => host.App.InjectKey(Key.F1),
            () => (help = workbench.SubViews.OfType<KeysDialog>().SingleOrDefault()) is not null,
            () => host.App.InjectKey(Key.Esc),
            () => !workbench.SubViews.OfType<KeysDialog>().Any());

        Assert.Contains(help!.Sheet.Here!.Rows(), row => row.Label == "Quick fix" && row.Keys == "Ctrl+.");
    }

    [Fact]
    public void Qf_is_on_Ctrl_dot_in_the_editor_after_Rename_symbol_in_the_Edit_menu_with_hotkey_Q()
    {
        using var workbench = BuildWorkbench();
        var commands = new CommandService();
        var keybindings = new KeybindingService(commands);
        using var host = new WorkbenchHost(workbench, commands, keybindings, new InputScopeStack(),
            new InMemorySettingsService(), driverName: DriverRegistry.Names.ANSI);

        Assert.Equal("Quick fix", commands.Registered.Single(c => c.Id == CommandIds.QuickFix).Label);
        Assert.Equal(CommandScope.Editor, commands.ScopeOf(CommandIds.QuickFix));
        Assert.Equal("qf", CommandMnemonics.For(CommandIds.QuickFix));
        Assert.Equal("Ctrl+.", keybindings.Bindings.Single(b => b.CommandId == CommandIds.QuickFix).Display);
        var items = host.Menu.Items.Select(i => i.Id).ToList();
        Assert.Equal(items.IndexOf(CommandIds.RenameSymbol) + 1, items.IndexOf(CommandIds.QuickFix));
        Assert.Equal('q', TuiCode.Workbench.Menus.CommandMenu.Letters[CommandIds.QuickFix]);
    }

    private static JsonObject Action(string title, string kind, JsonObject edit, bool preferred = false)
    {
        var action = new JsonObject { ["title"] = title, ["kind"] = kind, ["edit"] = edit };
        if (preferred) action["isPreferred"] = true;
        return action;
    }

    private JsonObject Edit(string path, int startLine, int startCharacter, int endLine, int endCharacter, string text) =>
        Edits((path, startLine, startCharacter, endLine, endCharacter, text));

    private JsonObject Edits(params (string Path, int StartLine, int StartCharacter, int EndLine, int EndCharacter, string Text)[] edits)
    {
        var changes = new JsonObject();
        foreach (var edit in edits)
            changes[LspLocations.ToUri(Full(edit.Path))] = new JsonArray(new JsonObject
            {
                ["range"] = Range(edit.StartLine, edit.StartCharacter, edit.EndLine, edit.EndCharacter),
                ["newText"] = edit.Text,
            });
        return new JsonObject { ["changes"] = changes };
    }

    private static JsonObject Problem(int startLine, int startCharacter, int endLine, int endCharacter) => new()
    {
        ["range"] = Range(startLine, startCharacter, endLine, endCharacter),
        ["severity"] = 1,
        ["code"] = "CS0103",
        ["message"] = "The name 'JsonSerializer' does not exist in the current context",
    };

    private static JsonObject Range(int startLine, int startCharacter, int endLine, int endCharacter) => new()
    {
        ["start"] = new JsonObject { ["line"] = startLine, ["character"] = startCharacter },
        ["end"] = new JsonObject { ["line"] = endLine, ["character"] = endCharacter },
    };

    private static IReadOnlyList<string> Rows(WorkbenchHost host) =>
        [.. host.QuickFixMenu!.Root!.SubViews.Where(v => v is MenuItem or Line).Select(v => v is MenuItem item ? item.Title : "─")];

    private static string? Selected(WorkbenchHost host) => host.QuickFixMenu?.Root?.SelectedMenuItem?.Title;

    private string Full(string path) => _fs.Path.GetFullPath(path);

    private void Add(string path, string content)
    {
        _fs.AddFile(path, new MockFileData(content));
        _server.Files[Full(path)] = content;
    }

    private static bool Ready(Workbench.Workbench workbench) =>
        workbench.StatusBar.DisplayedState.Contains("C# ● ready", StringComparison.Ordinal);

    private static void QuickFix(WorkbenchHost host) => host.App.InjectKey(new Key('.').WithCtrl);

    private void OpenFile(Workbench.Workbench workbench, string name) =>
        workbench.OpenFile(_fs.FileInfo.New($"/work/{name}"));

    private static TuiCode.Editor.EditorTab Tab(Workbench.Workbench workbench) => workbench.Editor.Group.ActiveTab!;

    private static TuiCode.Editor.EditorTab Tab(Workbench.Workbench workbench, string name) =>
        workbench.Editor.Groups.Tabs.Single(t => t.File.Name == name);

    private Workbench.Workbench BuildWorkbench()
    {
        var workbench = new Workbench.Workbench(new SidebarPart(new FileExplorerView()), new EditorPart(Syntax), new StatusBarPart());
        workbench.Sidebar.Explorer.Open(_fs.DirectoryInfo.New("/work"));
        return workbench;
    }

    private WorkbenchHost BuildHost(Workbench.Workbench workbench, int rows = 30)
    {
        var commands = new CommandService();
        var host = new WorkbenchHost(workbench, commands, new KeybindingService(commands), new InputScopeStack(),
            _settings, driverName: DriverRegistry.Names.ANSI, languageServers: _server);
        HostSteps.PinScreenSize(host, 100, rows);
        return host;
    }
}
