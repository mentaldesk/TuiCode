using System.Text.Json;
using System.Text.Json.Nodes;

namespace TuiCode.Editor;

/// <summary>
/// A walkthrough of a branch's changes (#719): an introduction, then stops in the order that explains the change.
/// The stops name their changes by file and line; the code itself is always read from git.
/// </summary>
public sealed record Walkthrough(string? Head, IReadOnlyList<string> Intro, IReadOnlyList<WalkthroughStop> Stops)
{
    /// <summary>Reads a walkthrough's JSON; null when it isn't one.</summary>
    public static Walkthrough? Parse(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root || root["stops"] is not JsonArray stops) return null;
            var parsed = new List<WalkthroughStop>();
            foreach (var node in stops)
            {
                if (node is not JsonObject stop || Text(stop["title"]) is not { Length: > 0 } title) continue;
                parsed.Add(new WalkthroughStop(parsed.Count + 1, title, Text(stop["part"]) ?? string.Empty,
                    [.. Items(stop["builds"]).Select(Number).OfType<int>()], Text(stop["why"]) ?? string.Empty,
                    Texts(stop["notes"]), [.. Items(stop["flags"]).Select(Flag).OfType<WalkthroughFlag>()],
                    Ranges(stop["changes"]), Ranges(stop["more"]))
                {
                    Written = stop["written"] is not JsonValue written || !written.TryGetValue<bool>(out var done) || done,
                });
            }
            return new Walkthrough(Text(root["head"]), Texts(root["intro"]), parsed);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The files the stops' changes are in, each once, in the order they're first named.</summary>
    public IReadOnlyList<string> Paths =>
        [.. Stops.SelectMany(s => s.Changes.Concat(s.More)).Select(r => r.Path).Concat(Stops.SelectMany(s => s.Flags).Select(f => f.Path)).Distinct(StringComparer.Ordinal)];

    private static IEnumerable<JsonNode?> Items(JsonNode? node) => node as JsonArray ?? [];

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static int? Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    private static IReadOnlyList<string> Texts(JsonNode? node) => [.. Items(node).Select(Text).OfType<string>().Where(t => t.Length > 0)];

    private static WalkthroughFlag? Flag(JsonNode? node)
    {
        if (node is not JsonObject flag || Text(flag["text"]) is not { Length: > 0 } text) return null;
        var kind = Text(flag["kind"]) switch
        {
            "question" => FlagKind.Question,
            "fix" => FlagKind.Fix,
            "checked" => FlagKind.Checked,
            _ => FlagKind.Note,
        };
        return new WalkthroughFlag(kind, Text(flag["path"]) ?? string.Empty, Number(flag["line"]) ?? 0, text);
    }

    private static IReadOnlyList<WalkthroughRange> Ranges(JsonNode? node) =>
    [
        .. Items(node).OfType<JsonObject>()
            .Where(range => Text(range["path"]) is { Length: > 0 })
            .Select(range => new WalkthroughRange(Text(range["path"])!, Number(range["from"]) ?? 1, Number(range["to"]) ?? int.MaxValue)),
    ];
}

/// <param name="Number">1-based; the introduction is stop 0.</param>
/// <param name="Builds">The stops this one depends on.</param>
/// <param name="Why">Why it's in this place, when the order needs explaining.</param>
/// <param name="More">Changes that repeat this stop's pattern, folded under it.</param>
public sealed record WalkthroughStop(
    int Number,
    string Title,
    string Part,
    IReadOnlyList<int> Builds,
    string Why,
    IReadOnlyList<string> Notes,
    IReadOnlyList<WalkthroughFlag> Flags,
    IReadOnlyList<WalkthroughRange> Changes,
    IReadOnlyList<WalkthroughRange> More)
{
    /// <summary>False while the agent writing the walkthrough has only outlined this stop.</summary>
    public bool Written { get; init; } = true;

    /// <summary>The flags the Review tab counts beside the stop: those that ask the reviewer for something.</summary>
    public int Asks => Flags.Count(f => f.Kind is FlagKind.Question or FlagKind.Fix);
}

public enum FlagKind { Question, Fix, Note, Checked }

/// <param name="Line">1-based, in the branch's version of the file.</param>
public sealed record WalkthroughFlag(FlagKind Kind, string Path, int Line, string Text)
{
    public string Label => Kind switch
    {
        FlagKind.Question => "Worth a look",
        FlagKind.Fix => "Fix",
        FlagKind.Checked => "Checked",
        _ => "Note",
    };

    /// <summary>Where it is, as <c>a.cs:12</c>; empty when it names no file.</summary>
    public string Place => Path.Length > 0 ? $"{Path[(Path.LastIndexOf('/') + 1)..]}:{Line}" : string.Empty;
}

/// <summary>The lines of a file a stop takes, 1-based and inclusive, in the branch's version of it (the old one, for a deleted file).</summary>
public sealed record WalkthroughRange(string Path, int From, int To);
