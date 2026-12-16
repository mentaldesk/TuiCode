using System.Text.Json;
using System.Text.Json.Nodes;

namespace TuiCode.Workbench.Languages;

/// <summary>The server a language runs, keyed by the grammar's language id. <see cref="Install"/> is null for a custom command.</summary>
public sealed record LanguageServerSpec(string LanguageId, string Name, string Command, IReadOnlyList<string> Arguments, string? Install)
{
    public static readonly LanguageServerSpec CSharp = new(
        "csharp", "C#", KnownLanguageServers.CSharpLs.Command, KnownLanguageServers.CSharpLs.Arguments, KnownLanguageServers.CSharpLs.Install);

    /// <summary>The server's name in a sentence: <c>Pyright</c> for <c>pyright-langserver</c>.</summary>
    public string Title => KnownLanguageServers.WithCommand(LanguageId, Command) is { } known ? known.Title ?? known.Name : Command;

    public string Loading => $"{Command} is loading the {(LanguageId == "csharp" ? "solution" : "folder")}…";

    public string NotInstalled => Install is null
        ? $"No {Name} language server: {Command} isn't on PATH"
        : $"No {Name} language server. Install: {Install}";
}

/// <summary>What TuiCode answers a server's <c>workspace/applyEdit</c>: whether it made the edit, and why not.</summary>
public readonly record struct EditAnswer(bool Applied, string? Reason = null);

public enum LanguageServerState
{
    Loading,
    Ready,
    Missing,
    Stopped,
}

/// <summary>One server for one language and folder, never restarted once it stops. <see cref="StateChanged"/> is raised through <c>post</c>.</summary>
public sealed class LanguageServer : IDisposable
{
    private readonly ILanguageServerLauncher _launcher;
    private readonly Action<Action> _post;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Document> _documents = new(LspLocations.PathComparer);
    private readonly HashSet<string> _progress = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _aliases = new(LspLocations.PathComparer);
    private ILanguageServerProcess? _process;
    private JsonRpcConnection? _connection;
    private bool _initialized;
    private bool _loaded;
    private bool _stopping;
    private JsonNode? _renameProvider;
    private IReadOnlySet<string> _triggerCharacters = new HashSet<string>();
    private bool _resolvesCompletions;
    private JsonNode? _codeActionProvider;
    private IReadOnlySet<string> _commands = new HashSet<string>();
    private readonly Dictionary<string, JsonArray> _diagnostics = new(LspLocations.PathComparer);
    private Func<JsonNode?, Task<EditAnswer>>? _applyEdit;

    public LanguageServer(LanguageServerSpec spec, string root, ILanguageServerLauncher launcher, Action<Action> post)
    {
        Spec = spec;
        Root = root;
        _launcher = launcher;
        _post = post;
        Title = spec.Title;
    }

    public LanguageServerSpec Spec { get; }
    public string Root { get; }
    public LanguageServerState State { get; private set; } = LanguageServerState.Loading;

    /// <summary>Why it stopped, when it didn't stop because it was asked to.</summary>
    public string? Failure { get; private set; }

    /// <summary>How long after start-up a server that reports no loading progress counts as ready.</summary>
    public TimeSpan QuietLoad { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How long stopping waits for the server to answer shutdown, and then to exit, before ending it.</summary>
    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Whether the server answers <c>textDocument/implementation</c>, as its initialize result says.</summary>
    public bool FindsImplementations { get; private set; }

    /// <summary>What TuiCode knows the server as, or else what it calls itself.</summary>
    public string Title { get; private set; }

    public event EventHandler? StateChanged;

    /// <summary>The server's problems for an open file, replacing any it reported before. Raised through <c>post</c>.</summary>
    public event EventHandler<FileProblems>? ProblemsReported;

    public void Start()
    {
        var process = _launcher.Launch(Spec.Command, Spec.Arguments, Root);
        if (process is null)
        {
            SetState(LanguageServerState.Missing);
            return;
        }
        var connection = new JsonRpcConnection(process.Output, process.Input)
        {
            AsyncRequestHandler = (method, parameters) =>
                method == "workspace/applyEdit" ? ApplyEditAsync(parameters) : Task.FromResult(AnswerServer(method, parameters)),
        };
        connection.NotificationReceived += OnNotification;
        lock (_gate)
        {
            _process = process;
            _connection = connection;
        }
        connection.Start();
        _ = Task.WhenAny(process.Exited, connection.Completion).ContinueWith(_ => Stopped(null), TaskScheduler.Default);
        _ = InitializeAsync(connection);
    }

    private async Task InitializeAsync(JsonRpcConnection connection)
    {
        try
        {
            var initialized = await connection.RequestAsync("initialize", InitializeParams()).ConfigureAwait(false);
            FindsImplementations = initialized?["capabilities"]?["implementationProvider"]?.GetValueKind() is JsonValueKind.Object or JsonValueKind.True;
            lock (_gate)
            {
                _renameProvider = initialized?["capabilities"]?["renameProvider"]?.DeepClone();
                _triggerCharacters = LspCompletion.TriggerCharacters(initialized?["capabilities"]);
                _resolvesCompletions = initialized?["capabilities"]?["completionProvider"]?["resolveProvider"]?.GetValueKind() == JsonValueKind.True;
                _codeActionProvider = initialized?["capabilities"]?["codeActionProvider"]?.DeepClone();
                _commands = (initialized?["capabilities"]?["executeCommandProvider"]?["commands"] as JsonArray ?? [])
                    .Select(c => c is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null)
                    .OfType<string>().ToHashSet(StringComparer.Ordinal);
            }
            if (KnownLanguageServers.WithCommand(Spec.LanguageId, Spec.Command) is null
                && initialized?["serverInfo"]?["name"]?.GetValue<string>() is { Length: > 0 } name)
                Title = name;
        }
        catch (Exception e) when (e is JsonRpcException or IOException)
        {
            Stopped(e.Message);
            return;
        }
        connection.Notify("initialized", new JsonObject());
        lock (_gate)
        {
            _initialized = true;
            foreach (var (uri, document) in _documents)
                connection.Notify("textDocument/didOpen", DidOpen(uri, document.Version, document.Text!));
            foreach (var document in _documents.Values) document.Text = null;
        }
        UpdateReadiness();
        _ = Task.Delay(QuietLoad).ContinueWith(_ =>
        {
            lock (_gate)
                if (_progress.Count == 0) _loaded = true;
            UpdateReadiness();
        }, TaskScheduler.Default);
    }

    private JsonObject InitializeParams()
    {
        var uri = LspLocations.ToUri(Root);
        return new JsonObject
        {
            ["processId"] = Environment.ProcessId,
            ["clientInfo"] = new JsonObject { ["name"] = "TuiCode" },
            ["rootPath"] = Root,
            ["rootUri"] = uri,
            ["workspaceFolders"] = Folders(),
            ["capabilities"] = new JsonObject
            {
                ["window"] = new JsonObject { ["workDoneProgress"] = true },
                ["workspace"] = new JsonObject
                {
                    ["workspaceFolders"] = true,
                    ["applyEdit"] = true,
                    ["workspaceEdit"] = new JsonObject { ["documentChanges"] = true, ["resourceOperations"] = new JsonArray() },
                    ["executeCommand"] = new JsonObject(),
                    ["configuration"] = true,
                    ["symbol"] = new JsonObject
                    {
                        ["symbolKind"] = new JsonObject { ["valueSet"] = new JsonArray([.. Enumerable.Range(1, 26).Select(k => (JsonNode)k)]) },
                    },
                },
                ["textDocument"] = new JsonObject
                {
                    ["publishDiagnostics"] = new JsonObject(),
                    ["synchronization"] = new JsonObject { ["didSave"] = true },
                    ["definition"] = new JsonObject { ["linkSupport"] = true },
                    ["implementation"] = new JsonObject { ["linkSupport"] = true },
                    ["documentSymbol"] = new JsonObject { ["hierarchicalDocumentSymbolSupport"] = true },
                    ["hover"] = new JsonObject { ["contentFormat"] = new JsonArray("markdown", "plaintext") },
                    ["rename"] = new JsonObject { ["prepareSupport"] = true },
                    ["codeAction"] = new JsonObject
                    {
                        ["codeActionLiteralSupport"] = new JsonObject
                        {
                            ["codeActionKind"] = new JsonObject { ["valueSet"] = new JsonArray([.. LspCodeActions.Kinds.Select(k => (JsonNode)k)]) },
                        },
                        ["isPreferredSupport"] = true,
                        ["dataSupport"] = true,
                        ["resolveSupport"] = new JsonObject { ["properties"] = new JsonArray("edit") },
                    },
                    ["completion"] = new JsonObject
                    {
                        ["completionItem"] = new JsonObject { ["snippetSupport"] = false, ["insertReplaceSupport"] = true },
                        ["contextSupport"] = true,
                    },
                },
                ["experimental"] = new JsonObject { ["csharp"] = new JsonObject { ["metadataUris"] = true } },
            },
        };
    }

    private JsonArray Folders() =>
        new(new JsonObject { ["uri"] = LspLocations.ToUri(Root), ["name"] = Path.GetFileName(Root.TrimEnd('/', '\\')) });

    private JsonNode? AnswerServer(string method, JsonNode? parameters) => method switch
    {
        "workspace/configuration" => new JsonArray([.. (parameters?["items"] as JsonArray ?? []).Select(_ => (JsonNode?)null)]),
        "workspace/workspaceFolders" => Folders(),
        "window/workDoneProgress/create" or "client/registerCapability" or "client/unregisterCapability"
            or "window/showMessageRequest" or "window/showDocument" => null,
        _ => throw new JsonRpcException(JsonRpcConnection.MethodNotFound, $"Method not found: {method}"),
    };

    private void OnNotification(string method, JsonNode? parameters)
    {
        if (method == "textDocument/publishDiagnostics")
        {
            Reported(LspDiagnostics.Parse(parameters), parameters?["diagnostics"] as JsonArray);
            return;
        }
        if (method != "$/progress" || parameters?["token"] is not { } token) return;
        var kind = parameters["value"]?["kind"]?.GetValue<string>();
        lock (_gate)
        {
            if (kind == "begin") _progress.Add(token.ToJsonString());
            else if (kind == "end" && _progress.Remove(token.ToJsonString()) && _progress.Count == 0) _loaded = true;
            else return;
        }
        UpdateReadiness();
    }

    private void Reported(FileProblems? problems, JsonArray? diagnostics)
    {
        if (problems is null || !IsOpen(problems.Path)) return;
        lock (_gate) _diagnostics[problems.Path] = (JsonArray?)diagnostics?.DeepClone() ?? [];
        _post(() => ProblemsReported?.Invoke(this, problems));
    }

    // Decided and set under one lock, so a check that read the flags earlier can't overwrite a later one.
    private void UpdateReadiness()
    {
        lock (_gate)
        {
            if (State is LanguageServerState.Stopped or LanguageServerState.Missing) return;
            var state = _initialized && _loaded && _progress.Count == 0 ? LanguageServerState.Ready : LanguageServerState.Loading;
            if (State == state) return;
            State = state;
        }
        _post(() => StateChanged?.Invoke(this, EventArgs.Empty));
    }

    public void Open(string path, string text)
    {
        var uri = LspLocations.ToUri(path);
        lock (_gate)
        {
            if (_aliases.ContainsKey(path)) return;
            if (_documents.ContainsKey(uri)) return;
            var document = new Document { Version = 1 };
            _documents[uri] = document;
            if (_initialized) _connection?.Notify("textDocument/didOpen", DidOpen(uri, document.Version, text));
            else document.Text = text;
        }
    }

    public void Change(string path, string text)
    {
        var uri = LspLocations.ToUri(path);
        lock (_gate)
        {
            if (_aliases.ContainsKey(path)) return;
            if (!_documents.TryGetValue(uri, out var document)) return;
            document.Version++;
            if (!_initialized)
            {
                document.Text = text;
                return;
            }
            _connection?.Notify("textDocument/didChange", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri, ["version"] = document.Version },
                ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = text }),
            });
        }
    }

    public void Save(string path, string text)
    {
        var uri = LspLocations.ToUri(path);
        lock (_gate)
        {
            if (!_initialized || !_documents.ContainsKey(uri)) return;
            _connection?.Notify("textDocument/didSave", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri },
                ["text"] = text,
            });
        }
    }

    public void Close(string path)
    {
        var uri = LspLocations.ToUri(path);
        lock (_gate)
        {
            if (_aliases.ContainsKey(path)) return;
            _diagnostics.Remove(path);
            if (!_documents.Remove(uri) || !_initialized) return;
            _connection?.Notify("textDocument/didClose", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri },
            });
        }
    }

    public bool IsOpen(string path)
    {
        lock (_gate) return _documents.ContainsKey(LspLocations.ToUri(path));
    }

    /// <summary>Asks about <paramref name="path"/> as the server's own <paramref name="uri"/>, which the server already has open.</summary>
    public void Alias(string path, string uri)
    {
        lock (_gate) _aliases[path] = uri;
    }

    private string UriOf(string path)
    {
        lock (_gate) return _aliases.GetValueOrDefault(path) ?? LspLocations.ToUri(path);
    }

    /// <summary>csharp-ls's decompiled source for a <c>csharp:/</c> <paramref name="uri"/>, or null when it can't give it.</summary>
    public async Task<DecompiledSource?> DecompiledAsync(string uri) =>
        DecompiledSource.Parse(await RequestAsync("csharp/metadata", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri },
        }).ConfigureAwait(false));

    /// <summary>Where the symbol at <paramref name="line"/> and UTF-16 <paramref name="character"/> is defined.</summary>
    public async Task<IReadOnlyList<SourceLocation>> DefinitionAsync(string path, int line, int character) =>
        LspLocations.Parse(await RequestAsync("textDocument/definition", Position(path, line, character)).ConfigureAwait(false));

    /// <summary>What implements the interface, abstract member or type at <paramref name="line"/> and UTF-16 <paramref name="character"/>; nothing from a server that can't say.</summary>
    public async Task<IReadOnlyList<SourceLocation>> ImplementationAsync(string path, int line, int character) =>
        FindsImplementations
            ? LspLocations.Parse(await RequestAsync("textDocument/implementation", Position(path, line, character)).ConfigureAwait(false))
            : [];

    /// <summary>What the server says the symbol at <paramref name="line"/> and UTF-16 <paramref name="character"/> is.</summary>
    public async Task<IReadOnlyList<HoverPart>> HoverAsync(string path, int line, int character) =>
        LspHover.Parse(await RequestAsync("textDocument/hover", Position(path, line, character)).ConfigureAwait(false));

    /// <summary>Where the symbol at <paramref name="line"/> and UTF-16 <paramref name="character"/> is used, leaving out its declaration.</summary>
    public async Task<IReadOnlyList<SourceLocation>> ReferencesAsync(string path, int line, int character)
    {
        var parameters = Position(path, line, character);
        parameters["context"] = new JsonObject { ["includeDeclaration"] = false };
        return LspLocations.Parse(await RequestAsync("textDocument/references", parameters).ConfigureAwait(false));
    }

    /// <summary>The symbol declared at <paramref name="location"/>, named after its type (<c>LineDiff.Hunks</c>), or null.</summary>
    public async Task<string?> SymbolNameAsync(SourceLocation location)
    {
        var symbols = await RequestAsync("textDocument/documentSymbol", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = UriOf(location.Path) },
        }).ConfigureAwait(false);
        return LspSymbols.QualifiedName(symbols, location.Line, location.Character);
    }

    /// <summary>The characters the server says start completion, such as <c>.</c>.</summary>
    public IReadOnlySet<string> TriggerCharacters
    {
        get { lock (_gate) return _triggerCharacters; }
    }

    /// <summary>
    /// What fits at <paramref name="line"/> and UTF-16 <paramref name="character"/>: asked for there (<paramref name="trigger"/> null),
    /// after typing <paramref name="trigger"/>, or again as the user types into an incomplete list.
    /// </summary>
    public async Task<CompletionList> CompletionAsync(string path, int line, int character, string? trigger = null, bool again = false)
    {
        var parameters = Position(path, line, character);
        var context = new JsonObject { ["triggerKind"] = again ? 3 : trigger is null ? 1 : 2 };
        if (trigger is not null && !again) context["triggerCharacter"] = trigger;
        parameters["context"] = context;
        return LspCompletion.Parse(await RequestAsync("textDocument/completion", parameters).ConfigureAwait(false));
    }

    /// <summary>The detail the server gives <paramref name="item"/> when asked for more, or null when it has none or can't say.</summary>
    public async Task<ResolvedCompletion?> CompletionDetailAsync(JsonObject item)
    {
        bool resolves;
        lock (_gate) resolves = _resolvesCompletions;
        return resolves
            ? LspCompletion.Resolved(await RequestAsync("completionItem/resolve", (JsonObject)item.DeepClone()).ConfigureAwait(false))
            : null;
    }

    /// <summary>Whether the server said it can rename.</summary>
    public bool CanRename
    {
        get { lock (_gate) return _renameProvider is JsonObject || _renameProvider?.GetValueKind() == System.Text.Json.JsonValueKind.True; }
    }

    private bool CanPrepareRename
    {
        get { lock (_gate) return (_renameProvider as JsonObject)?["prepareProvider"]?.GetValueKind() == System.Text.Json.JsonValueKind.True; }
    }

    /// <summary>What can be renamed at <paramref name="line"/> and UTF-16 <paramref name="character"/>: the default when the server doesn't say, null when it says nothing can.</summary>
    public async Task<RenameTarget?> PrepareRenameAsync(string path, int line, int character) =>
        CanPrepareRename
            ? LspRename.ParsePrepare(await RequestAsync("textDocument/prepareRename", Position(path, line, character)).ConfigureAwait(false))
            : new RenameTarget(null, null);

    /// <summary>The edits that rename the symbol at <paramref name="line"/> and UTF-16 <paramref name="character"/> to <paramref name="newName"/>.</summary>
    public async Task<IReadOnlyList<FileEdit>> RenameAsync(string path, int line, int character, string newName)
    {
        var parameters = Position(path, line, character);
        parameters["newName"] = newName;
        return LspRename.ParseWorkspaceEdit(await RequestAsync("textDocument/rename", parameters).ConfigureAwait(false));
    }

    /// <summary>Whether the server said it offers code actions.</summary>
    public bool OffersFixes
    {
        get { lock (_gate) return _codeActionProvider is JsonObject || _codeActionProvider?.GetValueKind() == JsonValueKind.True; }
    }

    private bool ResolvesFixes
    {
        get { lock (_gate) return (_codeActionProvider as JsonObject)?["resolveProvider"]?.GetValueKind() == JsonValueKind.True; }
    }

    private IReadOnlySet<string> Commands
    {
        get { lock (_gate) return _commands; }
    }

    /// <summary>The fixes and refactorings for the range, in UTF-16 columns, passing the problems that touch it as the server sent them.</summary>
    public async Task<IReadOnlyList<CodeFix>> FixesAsync(string path, int startLine, int startCharacter, int endLine, int endCharacter)
    {
        JsonArray? known;
        lock (_gate) known = _diagnostics.GetValueOrDefault(path);
        var diagnostics = LspCodeActions.Overlapping(known, startLine, startCharacter, endLine, endCharacter);
        var atProblem = diagnostics.Count > 0;
        var result = await RequestAsync("textDocument/codeAction", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = UriOf(path) },
            ["range"] = new JsonObject
            {
                ["start"] = new JsonObject { ["line"] = startLine, ["character"] = startCharacter },
                ["end"] = new JsonObject { ["line"] = endLine, ["character"] = endCharacter },
            },
            ["context"] = new JsonObject
            {
                ["diagnostics"] = diagnostics,
                ["triggerKind"] = 1,
            },
        }).ConfigureAwait(false);
        return LspCodeActions.Parse(result, Commands, ResolvesFixes, atProblem);
    }

    /// <summary>
    /// Applies <paramref name="fix"/>: its edit, else the one <c>codeAction/resolve</c> fills in, through <paramref name="applyEdit"/>,
    /// then its command if the server runs it, during which the server's own <c>workspace/applyEdit</c>s go through <paramref name="applyEdit"/> too.
    /// </summary>
    public async Task ApplyFixAsync(CodeFix fix, Func<JsonNode?, Task<EditAnswer>> applyEdit)
    {
        var action = fix.Action;
        if (!fix.IsCommand && action["edit"] is null && ResolvesFixes
            && await RequestAsync("codeAction/resolve", (JsonObject)action.DeepClone()).ConfigureAwait(false) is JsonObject resolved)
            action = resolved;
        if (action["edit"] is JsonObject edit && !(await applyEdit(edit).ConfigureAwait(false)).Applied) return;
        if (LspCodeActions.ServerCommand(action, Commands) is not { } command) return;
        lock (_gate) _applyEdit = applyEdit;
        try
        {
            var parameters = new JsonObject { ["command"] = command["command"]!.DeepClone() };
            if (command["arguments"] is JsonArray arguments) parameters["arguments"] = arguments.DeepClone();
            await RequestAsync("workspace/executeCommand", parameters).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate) _applyEdit = null;
        }
    }

    private async Task<JsonNode?> ApplyEditAsync(JsonNode? parameters)
    {
        Func<JsonNode?, Task<EditAnswer>>? apply;
        lock (_gate) apply = _applyEdit;
        var answer = apply is null
            ? new EditAnswer(false, "TuiCode applies a server's edits only for a fix chosen from Quick fix")
            : await apply(parameters?["edit"]).ConfigureAwait(false);
        var result = new JsonObject { ["applied"] = answer.Applied };
        if (!answer.Applied) result["failureReason"] = answer.Reason ?? "Not applied";
        return result;
    }

    /// <summary>Tells the server that files it doesn't have open changed on disk.</summary>
    public void FilesChanged(IEnumerable<string> paths)
    {
        lock (_gate)
        {
            if (!_initialized) return;
            _connection?.Notify("workspace/didChangeWatchedFiles", new JsonObject
            {
                ["changes"] = new JsonArray([.. paths.Select(p => (JsonNode)new JsonObject { ["uri"] = LspLocations.ToUri(p), ["type"] = 2 })]),
            });
        }
    }

    /// <summary>The types in the folder whose names match <paramref name="query"/>, as the server matches them.</summary>
    public async Task<IReadOnlyList<TypeSymbol>> TypesAsync(string query, CancellationToken cancellationToken = default) =>
        LspTypes.Parse(await RequestAsync("workspace/symbol", new JsonObject { ["query"] = query }, cancellationToken).ConfigureAwait(false));

    private async Task<JsonNode?> RequestAsync(string method, JsonObject parameters, CancellationToken cancellationToken = default)
    {
        JsonRpcConnection? connection;
        lock (_gate) connection = State == LanguageServerState.Ready ? _connection : null;
        return connection is null ? null : await connection.RequestAsync(method, parameters, cancellationToken).ConfigureAwait(false);
    }

    private JsonObject Position(string path, int line, int character) => new()
    {
        ["textDocument"] = new JsonObject { ["uri"] = UriOf(path) },
        ["position"] = new JsonObject { ["line"] = line, ["character"] = character },
    };

    private JsonObject DidOpen(string uri, int version, string text) => new()
    {
        ["textDocument"] = new JsonObject
        {
            ["uri"] = uri,
            ["languageId"] = Spec.LanguageId,
            ["version"] = version,
            ["text"] = text,
        },
    };

    private void Stopped(string? reason)
    {
        ILanguageServerProcess? process;
        lock (_gate)
        {
            if (_stopping || State == LanguageServerState.Stopped) return;
            Failure = reason;
            process = _process;
            _connection = null;
            // Stopped before the kill, whose exit calls back in here, so that call can't replace the reason.
            State = LanguageServerState.Stopped;
        }
        process?.Kill();
        _post(() => StateChanged?.Invoke(this, EventArgs.Empty));
    }

    private void SetState(LanguageServerState state)
    {
        lock (_gate)
        {
            if (State == state) return;
            State = state;
        }
        _post(() => StateChanged?.Invoke(this, EventArgs.Empty));
    }

    /// <summary>Asks the server to shut down, and ends it if it hasn't within a second.</summary>
    public async Task StopAsync()
    {
        JsonRpcConnection? connection;
        ILanguageServerProcess? process;
        lock (_gate)
        {
            if (_stopping) return;
            _stopping = true;
            connection = _connection;
            process = _process;
        }
        if (process is null) return;
        try
        {
            if (connection is not null && _initialized)
            {
                await connection.RequestAsync("shutdown").WaitAsync(StopTimeout).ConfigureAwait(false);
                connection.Notify("exit");
                await process.Exited.WaitAsync(StopTimeout).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is TimeoutException or IOException or JsonRpcException)
        {
        }
        finally
        {
            process.Kill();
            connection?.Dispose();
            process.Dispose();
        }
    }

    public void Dispose() => StopAsync().GetAwaiter().GetResult();

    private sealed class Document
    {
        public int Version { get; set; }

        /// <summary>The text to open it with, held until the server has initialized.</summary>
        public string? Text { get; set; }
    }
}
