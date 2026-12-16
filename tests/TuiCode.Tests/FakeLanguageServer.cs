using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TuiCode.Workbench.Languages;

namespace TuiCode.Tests;

/// <summary>
/// Launches in-process fake language servers. Each keeps the documents it's told about, and answers a definition
/// with every declaration (<c>class X</c>, <c>void X</c>, ...) of the word at the position, in those documents and
/// in <see cref="Files"/>. References are every other whole-word use of it, and document symbols the file's first class
/// with its methods. Implementations of a type are the classes naming it after their <c>:</c>, and of a member its
/// declarations with a body; with none, it answers with the declaration, as csharp-ls does.
/// </summary>
internal sealed partial class FakeLanguageServer : ILanguageServerLauncher
{
    private readonly ConcurrentQueue<(string Method, JsonNode? Params)> _received = new();

    /// <summary>Whether initialize says it answers <c>textDocument/implementation</c>.</summary>
    public bool FindsImplementations { get; set; } = true;

    /// <summary>The <c>serverInfo.name</c> initialize gives, if any.</summary>
    public string? ServerName { get; set; }

    /// <summary>Answers implementations as LocationLinks rather than Locations.</summary>
    public bool ImplementationLinks { get; set; }

    /// <summary>Not installed: every launch fails.</summary>
    public bool Missing { get; set; }

    /// <summary>Whether it reports loading the solution as work-done progress, as csharp-ls does.</summary>
    public bool ReportsProgress { get; set; } = true;

    /// <summary>Leaves the server loading until <see cref="FinishLoading"/>.</summary>
    public bool HoldLoading { get; set; }

    /// <summary>Answers initialize with this error.</summary>
    public string? InitializeError { get; set; }

    /// <summary>Holds the answer to initialize until it's set.</summary>
    public ManualResetEventSlim? HoldInitialize { get; set; }

    /// <summary>Reports loading, start to finish, before it has answered initialize.</summary>
    public bool LoadsWhileInitializing { get; set; }

    /// <summary>Holds every references request until it's set.</summary>
    public ManualResetEventSlim? HoldReferences { get; set; }

    /// <summary>Holds hover requests on <see cref="HoldHoverOf"/> until it's set, while answering the rest.</summary>
    public ManualResetEventSlim? HoldHover { get; set; }

    public string? HoldHoverOf { get; set; }

    /// <summary>Holds every implementation request until it's set, while answering the rest.</summary>
    public ManualResetEventSlim? HoldImplementation { get; set; }

    /// <summary>Answers workspace/symbol as WorkspaceSymbol[] rather than SymbolInformation[].</summary>
    public bool WorkspaceSymbols { get; set; }

    /// <summary>Leaves out containerName, as csharp-ls does.</summary>
    public bool NoContainerNames { get; set; }

    /// <summary>Holds workspace/symbol requests until it's set.</summary>
    public ManualResetEventSlim? HoldWorkspaceSymbol { get; set; }

    /// <summary>Answers workspace/symbol with an error.</summary>
    public bool FailWorkspaceSymbol { get; set; }

    /// <summary>The <c>renameProvider</c> capability it answers initialize with; null leaves it out.</summary>
    public JsonNode? RenameProvider { get; set; } = new JsonObject { ["prepareProvider"] = true };

    /// <summary>Answers rename with <c>documentChanges</c>, a file creation among them, rather than <c>changes</c>.</summary>
    public bool RenamesAsDocumentChanges { get; set; }

    /// <summary>Answers prepareRename with this error.</summary>
    public string? PrepareRenameError { get; set; }

    /// <summary>Answers every prepareRename with null, as csharp-ls does for a file outside its projects.</summary>
    public bool PrepareRenameRefuses { get; set; }

    /// <summary>Answers rename with this error.</summary>
    public string? RenameError { get; set; }

    /// <summary>Runs as rename is answered, after the edits are worked out.</summary>
    public Action? Renaming { get; set; }

    /// <summary>What completion answers, given its params; null answers null.</summary>
    public Func<JsonNode, JsonNode?>? Complete { get; set; }

    /// <summary>The <c>completionProvider.triggerCharacters</c> initialize gives.</summary>
    public string[] TriggerCharacters { get; set; } = ["."];

    /// <summary>Holds the first completion request until it's set, while answering the rest.</summary>
    public ManualResetEventSlim? HoldFirstCompletion { get; set; }

    /// <summary>The <c>codeActionProvider</c> capability it answers initialize with; null leaves it out.</summary>
    public JsonNode? CodeActionProvider { get; set; } = new JsonObject();

    /// <summary>The commands it lists in <c>executeCommandProvider</c>.</summary>
    public string[] Commands { get; set; } = [];

    /// <summary>What textDocument/codeAction answers, given its params; null answers null.</summary>
    public Func<JsonNode, JsonNode?>? CodeActions { get; set; }

    /// <summary>What codeAction/resolve answers, given the action.</summary>
    public Func<JsonNode, JsonNode?>? ResolveCodeAction { get; set; }

    /// <summary>Runs workspace/executeCommand, given the server, so it can ask the client to apply edits; answers what it returns.</summary>
    public Func<InProcessServer, JsonNode, Task<JsonNode?>>? ExecuteCommand { get; set; }

    /// <summary>Holds the first codeAction request until it's set, while answering the rest.</summary>
    public ManualResetEventSlim? HoldFirstCodeActions { get; set; }

    /// <summary>Every workspace/symbol query asked, in order.</summary>
    public ConcurrentQueue<string> SymbolQueries { get; } = new();

    /// <summary>What hover answers for a word; by default its declaration as C# and a line about it, or null for no declaration.</summary>
    public Func<string, string?, JsonNode?>? Hover { get; set; }

    /// <summary>Files the server has loaded from the solution, by path.</summary>
    public ConcurrentDictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, string> Documents { get; } = new(StringComparer.Ordinal);

    /// <summary>Library types, by csharp-ls's <c>csharp:/…/decompiled/…</c> URI: definitions reach their declarations, and <c>csharp/metadata</c> gives their source.</summary>
    public ConcurrentDictionary<string, DecompiledSource> Library { get; } = new(StringComparer.Ordinal);

    /// <summary>Library URIs whose <c>csharp/metadata</c> answers null, as when csharp-ls can't decompile them.</summary>
    public HashSet<string> Undecompilable { get; } = new(StringComparer.Ordinal);

    public List<(string Command, string Directory)> Launches { get; } = [];

    public List<InProcessServer> Servers { get; } = [];

    public InProcessServer Current => Servers[^1];

    public IReadOnlyList<string> Methods => [.. _received.Select(m => m.Method)];

    public IEnumerable<JsonNode?> Received(string method) => _received.Where(m => m.Method == method).Select(m => m.Params);

    public ILanguageServerProcess? Launch(string command, IReadOnlyList<string> arguments, string directory)
    {
        Launches.Add((command, directory));
        if (Missing) return null;
        var server = new InProcessServer();
        var extension = command == KnownLanguageServers.CSharpLs.Command ? ".cs" : ".ts";
        server.Connection.RequestHandler = (method, parameters) => method == "workspace/symbol"
            ? WorkspaceSymbol(extension, parameters!)
            : Answer(server, method, parameters);
        if (HoldHover is { } hold)
            server.Connection.AsyncRequestHandler = (method, parameters) =>
                method == "textDocument/hover" && WordAt(parameters!) == HoldHoverOf
                    ? Task.Run(() =>
                    {
                        hold.Wait(TimeSpan.FromSeconds(30));
                        return Answer(server, method, parameters);
                    })
                    : Task.FromResult(Answer(server, method, parameters));
        if (HoldImplementation is { } holdImplementation)
            server.Connection.AsyncRequestHandler = (method, parameters) => method == "textDocument/implementation"
                ? Task.Run(() =>
                {
                    holdImplementation.Wait(TimeSpan.FromSeconds(30));
                    return Answer(server, method, parameters);
                })
                : Task.FromResult(Answer(server, method, parameters));
        if (HoldWorkspaceSymbol is { } held)
            server.Connection.AsyncRequestHandler = (method, parameters) => method == "workspace/symbol"
                ? Task.Run(() =>
                {
                    held.Wait(TimeSpan.FromSeconds(30));
                    return WorkspaceSymbol(extension, parameters!);
                })
                : Task.FromResult(Answer(server, method, parameters));
        if (HoldFirstCompletion is { } holdCompletion)
        {
            var first = 0;
            server.Connection.AsyncRequestHandler = (method, parameters) =>
                method == "textDocument/completion" && Interlocked.Exchange(ref first, 1) == 0
                    ? Task.Run(() =>
                    {
                        holdCompletion.Wait(TimeSpan.FromSeconds(30));
                        return Answer(server, method, parameters);
                    })
                    : Task.FromResult(Answer(server, method, parameters));
        }
        if (ExecuteCommand is { } execute || HoldFirstCodeActions is not null)
        {
            var first = 0;
            server.Connection.AsyncRequestHandler = (method, parameters) => method switch
            {
                "workspace/executeCommand" when ExecuteCommand is { } run => Executed(run, server, parameters!),
                "textDocument/codeAction" when HoldFirstCodeActions is { } hold && Interlocked.Exchange(ref first, 1) == 0 => Task.Run(() =>
                {
                    hold.Wait(TimeSpan.FromSeconds(30));
                    return Answer(server, method, parameters);
                }),
                _ => Task.FromResult(Answer(server, method, parameters)),
            };
        }
        server.Connection.NotificationReceived += (method, parameters) => OnNotification(server, method, parameters);
        server.Connection.Start();
        Servers.Add(server);
        return server;
    }

    public void FinishLoading() => Progress(Current, "end");

    private Task<JsonNode?> Executed(Func<InProcessServer, JsonNode, Task<JsonNode?>> run, InProcessServer server, JsonNode parameters)
    {
        _received.Enqueue(("workspace/executeCommand", parameters.DeepClone()));
        return run(server, parameters);
    }

    /// <summary>The server reports <paramref name="diagnostics"/> for <paramref name="path"/>, replacing what it said before.</summary>
    public void Publish(string path, params JsonObject[] diagnostics) => PublishUri(LspLocations.ToUri(path), diagnostics);

    /// <summary>As <see cref="Publish"/>, naming the file by <paramref name="uri"/> spelt as the server spells it.</summary>
    public void PublishUri(string uri, params JsonObject[] diagnostics) =>
        Current.Connection.Notify("textDocument/publishDiagnostics", new JsonObject
        {
            ["uri"] = uri,
            ["diagnostics"] = new JsonArray([.. diagnostics.Cast<JsonNode>()]),
        });

    /// <summary>The server process dies.</summary>
    public void Crash() => Current.Exit();

    private void Progress(InProcessServer server, string kind) =>
        server.Connection.Notify("$/progress", new JsonObject { ["token"] = "load", ["value"] = new JsonObject { ["kind"] = kind } });

    private JsonNode? Answer(InProcessServer server, string method, JsonNode? parameters)
    {
        _received.Enqueue((method, parameters?.DeepClone()));
        if (method == "initialize")
        {
            HoldInitialize?.Wait(TimeSpan.FromSeconds(30));
            if (LoadsWhileInitializing)
            {
                Progress(server, "begin");
                Progress(server, "end");
            }
        }
        return method switch
        {
            "initialize" when InitializeError is { } error => throw new JsonRpcException(-32603, error),
            "initialize" => Initialized(),
            "textDocument/implementation" => Implementations(parameters!),
            "textDocument/prepareRename" when PrepareRenameError is { } error => throw new JsonRpcException(-32603, error),
            "textDocument/prepareRename" => PrepareRenameRefuses ? null : PrepareRename(parameters!),
            "textDocument/rename" when RenameError is { } error => throw new JsonRpcException(-32603, error),
            "textDocument/rename" => Rename(parameters!),
            "textDocument/definition" => Definitions(parameters!),
            "textDocument/references" => References(parameters!),
            "textDocument/documentSymbol" => Symbols(parameters!),
            "textDocument/hover" => HoverAt(parameters!),
            "csharp/metadata" => Metadata(parameters!),
            "textDocument/completion" => Complete?.Invoke(parameters!),
            "textDocument/codeAction" => CodeActions?.Invoke(parameters!),
            "codeAction/resolve" => ResolveCodeAction?.Invoke(parameters!),
            _ => null,
        };
    }

    // Like csharp-ls, which says a place just past a name can't be renamed.
    private JsonObject? PrepareRename(JsonNode parameters)
    {
        if (WordAt(parameters) is not { } word) return null;
        var line = parameters["position"]!["line"]!.GetValue<int>();
        var character = parameters["position"]!["character"]!.GetValue<int>();
        var text = Lines(Sources()[Path(parameters["textDocument"]!)])[line];
        var match = WordPattern().Matches(text).First(m => m.Index <= character && character <= m.Index + m.Length);
        if (character == match.Index + match.Length) return null;
        return new JsonObject { ["range"] = Range(line, match.Index, line, match.Index + word.Length), ["placeholder"] = word };
    }

    // Every whole-word use outside comments and strings, in every file it knows.
    private JsonObject? Rename(JsonNode parameters)
    {
        if (WordAt(parameters) is not { } word) return null;
        var newName = parameters["newName"]!.GetValue<string>();
        var byFile = new List<(string File, JsonArray Edits)>();
        foreach (var (file, text) in Sources().Where(s => !LspLocations.IsDecompiled(s.Key)).OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            var edits = new JsonArray();
            var fileLines = Lines(text);
            for (var row = 0; row < fileLines.Length; row++)
            {
                var code = CodeOnly(fileLines[row]);
                foreach (Match match in Regex.Matches(code, $@"\b{Regex.Escape(word)}\b"))
                    edits.Add(new JsonObject { ["range"] = Range(row, match.Index, row, match.Index + word.Length), ["newText"] = newName });
            }
            if (edits.Count > 0) byFile.Add((file, edits));
        }
        Renaming?.Invoke();
        if (!RenamesAsDocumentChanges)
        {
            var changes = new JsonObject();
            foreach (var (file, edits) in byFile) changes[LspLocations.ToUri(file)] = edits;
            return new JsonObject { ["changes"] = changes };
        }
        var documentChanges = new JsonArray(new JsonObject { ["kind"] = "create", ["uri"] = LspLocations.ToUri(System.IO.Path.GetFullPath("/work/New.cs")) });
        foreach (var (file, edits) in byFile)
            documentChanges.Add(new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = LspLocations.ToUri(file), ["version"] = null },
                ["edits"] = edits,
            });
        return new JsonObject { ["documentChanges"] = documentChanges };
    }

    // The line with its comment and the insides of its strings blanked out, keeping every column where it was.
    private static string CodeOnly(string line)
    {
        var comment = line.IndexOf("//", StringComparison.Ordinal);
        var code = comment < 0 ? line : line[..comment] + new string(' ', line.Length - comment);
        return Regex.Replace(code, "\"[^\"]*\"", m => new string(' ', m.Length));
    }

    private void OnNotification(InProcessServer server, string method, JsonNode? parameters)
    {
        var document = parameters?["textDocument"];
        switch (method)
        {
            case "initialized" when ReportsProgress:
                Progress(server, "begin");
                if (!HoldLoading) Progress(server, "end");
                break;
            case "textDocument/didOpen":
                Documents[Path(document!)] = document!["text"]!.GetValue<string>();
                break;
            case "textDocument/didChange":
                Documents[Path(document!)] = parameters!["contentChanges"]![0]!["text"]!.GetValue<string>();
                break;
            case "textDocument/didClose":
                Documents.TryRemove(Path(document!), out _);
                break;
            case "exit":
                server.Exit();
                break;
        }
        // Recorded once handled, so a test that has seen it can rely on what it did.
        _received.Enqueue((method, parameters?.DeepClone()));
    }

    private JsonObject Initialized()
    {
        var capabilities = new JsonObject
        {
            ["definitionProvider"] = true,
            ["completionProvider"] = new JsonObject { ["triggerCharacters"] = new JsonArray([.. TriggerCharacters.Select(c => (JsonNode)c)]) },
        };
        if (FindsImplementations) capabilities["implementationProvider"] = new JsonObject();
        if (RenameProvider is { } rename) capabilities["renameProvider"] = rename.DeepClone();
        if (CodeActionProvider is { } codeActions) capabilities["codeActionProvider"] = codeActions.DeepClone();
        if (Commands.Length > 0)
            capabilities["executeCommandProvider"] = new JsonObject { ["commands"] = new JsonArray([.. Commands.Select(c => (JsonNode)c)]) };
        var result = new JsonObject { ["capabilities"] = capabilities };
        if (ServerName is not null) result["serverInfo"] = new JsonObject { ["name"] = ServerName };
        return result;
    }

    private JsonArray Implementations(JsonNode parameters)
    {
        if (WordAt(parameters) is not { } word) return [];
        var name = Regex.Escape(word);
        var found = new JsonArray();
        foreach (var (file, text) in Sources().OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            var fileLines = Lines(text);
            for (var row = 0; row < fileLines.Length; row++)
            {
                var match = Regex.Match(fileLines[row], $@"\bclass\s+(\w+)\s*:[^{{]*\b{name}\b");
                var at = match.Success ? match.Groups[1] : null;
                if (at is null && Regex.Match(fileLines[row], $@"\b(?:void|int|string)\s+({name})\s*\([^;]*(?:=>|\{{)") is { Success: true } member)
                    at = member.Groups[1];
                if (at is null) continue;
                var location = Location(file, row, at.Index, at.Length);
                found.Add(ImplementationLinks
                    ? new JsonObject
                    {
                        ["targetUri"] = location["uri"]!.DeepClone(),
                        ["targetRange"] = location["range"]!.DeepClone(),
                        ["targetSelectionRange"] = location["range"]!.DeepClone(),
                    }
                    : location);
            }
        }
        return found.Count > 0 ? found : Definitions(parameters);
    }

    private JsonArray Definitions(JsonNode parameters)
    {
        var path = Path(parameters["textDocument"]!);
        var line = parameters["position"]!["line"]!.GetValue<int>();
        var character = parameters["position"]!["character"]!.GetValue<int>();
        var lines = Lines(Sources().GetValueOrDefault(path) ?? "");
        if (line >= lines.Length || Word(lines[line], character) is not { } word) return [];

        var found = new JsonArray();
        foreach (var (file, text) in Sources().OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            var fileLines = Lines(text);
            for (var row = 0; row < fileLines.Length; row++)
                foreach (Match match in Regex.Matches(fileLines[row], $@"\b(?:class|struct|interface|void|int|string|var)\s+({Regex.Escape(word)})\b"))
                    found.Add(new JsonObject
                    {
                        ["uri"] = LspLocations.ToUri(file),
                        ["range"] = new JsonObject
                        {
                            ["start"] = new JsonObject { ["line"] = row, ["character"] = match.Groups[1].Index },
                            ["end"] = new JsonObject { ["line"] = row, ["character"] = match.Groups[1].Index + word.Length },
                        },
                    });
        }
        return found;
    }

    // Every type and method declared in the server's language, whose name has the query's letters in order, as csharp-ls matches.
    private JsonNode? WorkspaceSymbol(string extension, JsonNode parameters)
    {
        var query = parameters["query"]!.GetValue<string>();
        _received.Enqueue(("workspace/symbol", parameters.DeepClone()));
        SymbolQueries.Enqueue(query);
        if (FailWorkspaceSymbol) throw new JsonRpcException(-32603, "workspace/symbol failed");
        var found = new JsonArray();
        foreach (var (file, text) in Sources().Where(s => s.Key.EndsWith(extension, StringComparison.Ordinal)).OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            var fileLines = Lines(text);
            var space = fileLines.Select(l => Regex.Match(l, @"^namespace\s+([\w.]+)")).FirstOrDefault(m => m.Success)?.Groups[1].Value;
            for (var row = 0; row < fileLines.Length; row++)
                foreach (Match match in Regex.Matches(fileLines[row], @"\b(class|interface|struct|enum|record|void)\s+(\w+)"))
                {
                    var name = match.Groups[2].Value;
                    if (!Subsequence(query, name)) continue;
                    var kind = match.Groups[1].Value switch { "interface" => 11, "struct" => 23, "enum" => 10, "void" => 6, _ => 5 };
                    var location = Location(file, row, match.Groups[2].Index, name.Length);
                    if (WorkspaceSymbols) location = new JsonObject { ["uri"] = location["uri"]!.DeepClone() };
                    var symbol = new JsonObject { ["name"] = name, ["kind"] = kind, ["location"] = location };
                    if (space is not null && !NoContainerNames) symbol["containerName"] = space;
                    found.Add(symbol);
                }
        }
        return found;
    }

    private static bool Subsequence(string query, string name)
    {
        var at = 0;
        foreach (var c in name)
            if (at < query.Length && char.ToLowerInvariant(c) == char.ToLowerInvariant(query[at])) at++;
        return at == query.Length;
    }

    private JsonObject? Metadata(JsonNode parameters)
    {
        var uri = parameters["textDocument"]!["uri"]!.GetValue<string>();
        if (Undecompilable.Contains(uri) || !Library.TryGetValue(uri, out var source)) return null;
        return new JsonObject
        {
            ["projectName"] = "work",
            ["assemblyName"] = source.AssemblyName,
            ["symbolName"] = source.SymbolName,
            ["source"] = source.Source,
        };
    }

    private JsonArray References(JsonNode parameters)
    {
        HoldReferences?.Wait(TimeSpan.FromSeconds(30));
        if (WordAt(parameters) is not { } word) return [];
        var found = new JsonArray();
        foreach (var (file, text) in Sources().OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            var fileLines = Lines(text);
            for (var row = 0; row < fileLines.Length; row++)
            {
                var declared = Regex.Matches(fileLines[row], $@"\b(?:class|struct|interface|void|int|string|var)\s+({Regex.Escape(word)})\b")
                    .Select(m => m.Groups[1].Index).ToHashSet();
                foreach (Match match in Regex.Matches(fileLines[row], $@"\b{Regex.Escape(word)}\b"))
                    if (!declared.Contains(match.Index)) found.Add(Location(file, row, match.Index, word.Length));
            }
        }
        return found;
    }

    private JsonNode? HoverAt(JsonNode parameters)
    {
        if (WordAt(parameters) is not { } word) return null;
        var declaration = Sources().Values.SelectMany(Lines).Select(l => l.Trim())
            .FirstOrDefault(l => Regex.IsMatch(l, $@"\b(?:class|struct|interface|void|int|string)\s+{Regex.Escape(word)}\b"));
        if (Hover is { } hover) return hover(word, declaration);
        if (declaration is null) return null;
        return new JsonObject
        {
            ["contents"] = new JsonObject { ["kind"] = "markdown", ["value"] = $"```csharp\n{declaration}\n```\n\nAbout {word}." },
        };
    }

    private JsonArray Symbols(JsonNode parameters)
    {
        var lines = Lines(Sources().GetValueOrDefault(Path(parameters["textDocument"]!)) ?? "");
        JsonObject? type = null;
        var members = new JsonArray();
        for (var row = 0; row < lines.Length; row++)
        {
            if (type is null && Regex.Match(lines[row], @"\b(?:class|interface)\s+(\w+)") is { Success: true } declaration)
                type = Symbol(declaration.Groups[1].Value, 5, Range(0, 0, lines.Length, 0), Range(row, declaration.Groups[1].Index, row, declaration.Groups[1].Index + declaration.Groups[1].Length));
            else if (type is not null && Regex.Match(lines[row], @"\b(?:void|int|string)\s+(\w+)\(") is { Success: true } member)
                members.Add(Symbol($"{member.Groups[1].Value}()", 6, Range(row, 0, row + 1, 0), Range(row, member.Groups[1].Index, row, member.Groups[1].Index + member.Groups[1].Length)));
        }
        if (type is null) return [];
        type["children"] = members;
        return [type];
    }

    private static JsonObject Symbol(string name, int kind, JsonObject range, JsonObject selection) =>
        new() { ["name"] = name, ["kind"] = kind, ["range"] = range, ["selectionRange"] = selection };

    private static JsonObject Range(int startLine, int startCharacter, int endLine, int endCharacter) => new()
    {
        ["start"] = new JsonObject { ["line"] = startLine, ["character"] = startCharacter },
        ["end"] = new JsonObject { ["line"] = endLine, ["character"] = endCharacter },
    };

    private static JsonObject Location(string file, int row, int character, int length) =>
        new() { ["uri"] = LspLocations.ToUri(file), ["range"] = Range(row, character, row, character + length) };

    private string? WordAt(JsonNode parameters)
    {
        var line = parameters["position"]!["line"]!.GetValue<int>();
        var character = parameters["position"]!["character"]!.GetValue<int>();
        var lines = Lines(Sources().GetValueOrDefault(Path(parameters["textDocument"]!)) ?? "");
        return line < lines.Length ? Word(lines[line], character) : null;
    }

    private Dictionary<string, string> Sources()
    {
        var sources = Files.ToDictionary();
        foreach (var (uri, library) in Library) sources[uri] = library.Source;
        foreach (var (open, text) in Documents) sources[open] = text;
        return sources;
    }

    private static string[] Lines(string text) => text.ReplaceLineEndings("\n").Split('\n');

    private static string? Word(string line, int character)
    {
        var match = WordPattern().Matches(line).FirstOrDefault(m => m.Index <= character && character <= m.Index + m.Length);
        return match?.Value is { } word && !Keywords.Contains(word) ? word : null;
    }

    private static readonly HashSet<string> Keywords = ["public", "class", "void", "int", "string", "var", "return", "new", "partial"];

    private static string Path(JsonNode document) =>
        document["uri"]!.GetValue<string>() is var uri && LspLocations.IsDecompiled(uri) ? uri : LspLocations.ToPath(uri)!;

    [GeneratedRegex(@"\w+")]
    private static partial Regex WordPattern();
}
