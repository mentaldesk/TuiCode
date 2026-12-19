using System.Globalization;
using System.Text;
using Terminal.Gui.Text;
using TuiCode.Abstractions;
using TuiCode.Workbench.Languages;

namespace TuiCode.Workbench.Usages;

/// <summary>A row in the Usages tab: a file, a usage in it, or what a lookup under a usage is doing.</summary>
public abstract class UsageNode
{
    public List<UsageNode> Children { get; } = [];
}

public sealed class UsageFileNode(string path, string name) : UsageNode
{
    public string Path { get; } = path;
    public string Name { get; } = name;
    public int Count => Children.Count;
    public override string ToString() => Name;
}

/// <summary>What a usage sits in: <paramref name="Name"/> as shown, <paramref name="Word"/> as written, and where that is.</summary>
public sealed record UsageDefinition(string Name, string Word, SourceLocation At);

/// <summary>A usage on its line: <paramref name="line"/> is trimmed, and the usage is <paramref name="usageLength"/> chars from <paramref name="usageStart"/> in it.</summary>
public sealed class UsageLineNode(
    SourceLocation location, string number, string line, UsageDefinition? definition, bool labelled, int usageStart = 0, int usageLength = 0) : UsageNode
{
    private const int UsageContext = 6;

    public SourceLocation Location { get; } = location;

    public UsageDefinition? Definition { get; } = definition;

    public UsageLineNode? Above { get; internal set; }

    public bool Loops { get; internal set; }

    public UsageLookup? Lookup { get; internal set; }

    public bool CanFollow => Definition is not null && !Loops;

    public string Text => labelled ? $"{number}  {Label}  {line}" : $"{number}  {line}";

    public string Usage => line.Substring(usageStart, usageLength);

    private string Label => Definition is { } d ? $"{(Loops ? "↺ " : "")}in {d.Name}" : "(top level)";

    private string ShortLabel => Definition is { } d ? $"{(Loops ? "↺ " : "")}in {d.Word}" : "(top level)";

    public override string ToString() => Text;

    /// <summary>The row in <paramref name="columns"/>, split around the usage so it can be marked: the code starts just before it, and a long label gives way so it shows.</summary>
    public (string Before, string Usage, string After) Lay(int columns)
    {
        var head = $"{number}  ";
        if (Text.GetColumns() <= columns)
            return (head + (labelled ? $"{Label}  " : "") + line[..usageStart], Usage, line[(usageStart + usageLength)..]);

        var prefix = head;
        if (labelled)
        {
            var room = columns - head.GetColumns() - 2;
            var code = Math.Min(line.GetColumns(), Usage.GetColumns() + UsageContext);
            var labelRoom = Math.Max(room - code, Math.Min(ShortLabel.GetColumns(), room / 2));
            prefix += (Label.GetColumns() <= labelRoom ? Label
                : ShortLabel.GetColumns() <= labelRoom ? ShortLabel
                : UsageTree.Cut(ShortLabel, labelRoom)) + "  ";
        }
        var left = columns - prefix.GetColumns();
        if (left < 1) return (UsageTree.Cut(prefix, columns), "", "");

        var (before, usage, after) = Window(left);
        return (prefix + before, usage, after);
    }

    /// <summary>The code in <paramref name="room"/> columns: the usage whole where it fits, with up to a third of what it leaves before it.</summary>
    private (string Before, string Usage, string After) Window(int room)
    {
        var usage = Usage;
        var before = line[..usageStart];
        var after = line[(usageStart + usageLength)..];
        if (line.GetColumns() <= room) return (before, usage, after);
        if (usage.GetColumns() >= room) return ("", usage.GetColumns() == room ? usage : UsageTree.Cut(usage, room), "");

        var lead = (room - usage.GetColumns() - 1) / 3;
        if (before.GetColumns() > lead) before = lead > 0 ? "…" + Last(before, lead - 1) : "";
        var left = room - before.GetColumns() - usage.GetColumns();
        return (before, usage, after.GetColumns() <= left ? after : left > 0 ? UsageTree.Cut(after, left) : "");
    }

    private static string Last(string text, int columns)
    {
        var elements = new List<string>();
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext()) elements.Add(enumerator.GetTextElement());
        var kept = new StringBuilder();
        for (var i = elements.Count - 1; i >= 0 && kept.ToString().GetColumns() + elements[i].GetColumns() <= columns; i--)
            kept.Insert(0, elements[i]);
        return kept.ToString();
    }
}

public sealed class UsageNoteNode(Func<string> text) : UsageNode
{
    public override string ToString() => text();
}

public static class UsageTree
{
    /// <summary>The usages by file, in path then line order; <paramref name="lines"/> is asked once per file, and each usage of <paramref name="word"/> is marked.</summary>
    public static IReadOnlyList<UsageFileNode> Build(
        IEnumerable<SourceLocation> usages, Func<string, IReadOnlyList<string>> lines, string? root,
        Func<SourceLocation, UsageDefinition?>? definitionOf = null, string? word = null)
    {
        var byFile = usages
            .GroupBy(u => u.Path, StringComparer.Ordinal)
            .OrderBy(g => DisplayPath(g.Key, root), StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (Path: g.Key, Usages: g.OrderBy(u => u.Line).ThenBy(u => u.Character).ToList()))
            .ToList();
        var width = byFile.SelectMany(f => f.Usages).Select(u => (u.Line + 1).ToString().Length).DefaultIfEmpty(1).Max();
        var names = byFile.GroupBy(f => System.IO.Path.GetFileName(f.Path), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var files = new List<UsageFileNode>();
        foreach (var (path, fileUsages) in byFile)
        {
            var name = System.IO.Path.GetFileName(path);
            var file = new UsageFileNode(path, names[name] > 1 ? DisplayPath(path, root) : name);
            var text = lines(path);
            foreach (var usage in fileUsages)
            {
                var raw = usage.Line < text.Count ? text[usage.Line] : "";
                var line = raw.Trim().Replace('\t', ' ');
                var start = Math.Clamp(usage.Character - (raw.Length - raw.TrimStart().Length), 0, line.Length);
                file.Children.Add(new UsageLineNode(usage, (usage.Line + 1).ToString().PadLeft(width), line, definitionOf?.Invoke(usage),
                    definitionOf is not null, start, UsageLength(line, start, word)));
            }
            files.Add(file);
        }
        return files;
    }

    /// <summary>One usage per line, leaving out each line that defines <paramref name="name"/>.</summary>
    public static IReadOnlyList<SourceLocation> TextUsages(
        IEnumerable<(string Path, int Row, int Column)> matches, string name, Func<string, FileDefinitions> definitions) =>
        [.. matches
            .GroupBy(m => (m.Path, m.Row))
            .Select(g => g.MinBy(m => m.Column))
            .Where(m => !definitions(m.Path).Defines(name, m.Row))
            .Select(m => new SourceLocation(m.Path, m.Row, m.Column))];

    public static string Count(IReadOnlyList<UsageFileNode> files) =>
        $"{files.Sum(f => f.Count)} in {files.Count} {Plural.Of(files.Count, "file")}";

    /// <summary><paramref name="text"/> cut with an ellipsis to <paramref name="columns"/>.</summary>
    internal static string Cut(string text, int columns)
    {
        var kept = new StringBuilder();
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext() && kept.ToString().GetColumns() + enumerator.GetTextElement().GetColumns() <= columns - 1)
            kept.Append(enumerator.GetTextElement());
        return kept.Append('…').ToString();
    }

    // The word itself where it's written there, else the identifier a server pointed at, such as a constructor's type.
    private static int UsageLength(string line, int start, string? word)
    {
        if (word is { Length: > 0 } && line.AsSpan(start).StartsWith(word, StringComparison.Ordinal)) return word.Length;
        var end = start;
        while (end < line.Length && (char.IsLetterOrDigit(line[end]) || line[end] == '_')) end++;
        return end - start;
    }

    private static string DisplayPath(string path, string? root) =>
        root is not null && FilePaths.IsSameOrUnder(path, root) ? System.IO.Path.GetRelativePath(root, path) : path;
}
