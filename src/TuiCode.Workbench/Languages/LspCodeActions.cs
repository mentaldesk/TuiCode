using System.Text.Json;
using System.Text.Json.Nodes;

namespace TuiCode.Workbench.Languages;

/// <summary>A fix or refactoring the server offers, with the code action or bare command it sent for it.</summary>
public sealed record CodeFix(string Title, bool IsQuickFix, bool IsPreferred, JsonObject Action)
{
    /// <summary>Whether the server sent a bare <c>Command</c> rather than a <c>CodeAction</c>.</summary>
    public bool IsCommand => Action["command"] is JsonValue;
}

public static class LspCodeActions
{
    /// <summary>The kinds TuiCode tells servers it takes; fix-all isn't among them.</summary>
    public static readonly string[] Kinds = ["", "quickfix", "refactor", "refactor.extract", "refactor.inline", "refactor.rewrite", "source", "source.organizeImports"];

    /// <summary>
    /// The fixes in a <c>textDocument/codeAction</c> answer: quick fixes first, the preferred ones at their top, then the rest,
    /// each group in the server's order. Disabled ones, fix-alls and ones that only run a command the server doesn't run are left out.
    /// An action with no kind counts as a fix when it names problems, or when it was asked about some, as csharp-ls kinds none but its <c>using</c>.
    /// </summary>
    public static IReadOnlyList<CodeFix> Parse(JsonNode? result, IReadOnlySet<string> serverCommands, bool resolves, bool atProblem = false)
    {
        var fixes = new List<CodeFix>();
        foreach (var node in result as JsonArray ?? [])
        {
            if (node is not JsonObject action || Text(action["title"]) is not { Length: > 0 } title) continue;
            if (action["command"] is JsonValue)
            {
                if (Text(action["command"]) is { } name && serverCommands.Contains(name)) fixes.Add(new CodeFix(title, false, false, action));
                continue;
            }
            var kind = Text(action["kind"]);
            if (action["disabled"] is not null || kind?.StartsWith("source.fixAll", StringComparison.Ordinal) == true) continue;
            var hasEdit = action["edit"] is JsonObject;
            if (action["command"] is JsonObject && ServerCommand(action, serverCommands) is null && !hasEdit) continue;
            if (!hasEdit && action["command"] is null && !resolves) continue;
            var quickFix = kind is null
                ? atProblem || action["diagnostics"] is JsonArray { Count: > 0 }
                : kind == "quickfix" || kind.StartsWith("quickfix.", StringComparison.Ordinal);
            var preferred = quickFix && action["isPreferred"]?.GetValueKind() == JsonValueKind.True;
            fixes.Add(new CodeFix(title, quickFix, preferred, action));
        }
        return [.. fixes.Where(f => f.IsQuickFix).OrderBy(f => !f.IsPreferred), .. fixes.Where(f => !f.IsQuickFix)];
    }

    /// <summary>The command a code action or bare command runs, when it's one of the server's own; null otherwise.</summary>
    public static JsonObject? ServerCommand(JsonObject action, IReadOnlySet<string> serverCommands)
    {
        var command = action["command"] is JsonValue ? action : action["command"] as JsonObject;
        return command is not null && Text(command["command"]) is { } name && serverCommands.Contains(name) ? command : null;
    }

    /// <summary>The diagnostics, as the server sent them, whose ranges touch the range from start to end.</summary>
    public static JsonArray Overlapping(JsonArray? diagnostics, int startLine, int startCharacter, int endLine, int endCharacter)
    {
        var overlapping = new JsonArray();
        foreach (var node in diagnostics ?? [])
        {
            if (node?["range"] is not JsonObject range) continue;
            var start = Position(range["start"]);
            var end = Position(range["end"]);
            if (start.CompareTo((endLine, endCharacter)) <= 0 && (startLine, startCharacter).CompareTo(end) <= 0)
                overlapping.Add(node.DeepClone());
        }
        return overlapping;
    }

    private static (int Line, int Character) Position(JsonNode? position) => (Int(position?["line"]), Int(position?["character"]));

    private static int Int(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<int>(out var number) ? number : 0;

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
}
