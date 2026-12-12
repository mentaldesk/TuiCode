using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TuiCode.Abstractions;

namespace TuiCode.Workbench.Git;

public sealed class GitHubCli(string executable = "gh", TimeSpan? timeout = null) : IGitHubCli
{
    /// <summary>gh's exit code when there's no token for the host.</summary>
    private const int AuthExitCode = 4;

    /// <summary>How many open PRs the <c>opr</c> picker lists.</summary>
    internal const int ListLimit = 100;

    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(10);

    /// <summary>A checkout fetches the PR, so it gets far longer than a query.</summary>
    private static readonly TimeSpan CheckoutTimeout = TimeSpan.FromMinutes(2);

    public async Task<GitHubResult<GitHubPullRequest?>> GetPullRequestAsync(string repoRoot, CancellationToken cancellationToken = default) =>
        Interpret(await RunAsync(repoRoot, ["pr", "view", "--json", "id,number,title,baseRefName,headRefName,headRefOid,statusCheckRollup"], _timeout, cancellationToken));

    public async Task<GitHubResult<GitHubConversation>> GetConversationAsync(string repoRoot, int number, CancellationToken cancellationToken = default)
    {
        var run = await RunAsync(repoRoot, ["pr", "view", $"{number}", "--json", "number,title,author,createdAt,body,comments"], _timeout, cancellationToken);
        if (Unavailable<GitHubConversation>(run) is { } failed) return failed;
        return run.ExitCode == 0 ? ParseConversation(run.Output) : GitHubResult<GitHubConversation>.Failure(ErrorMessage(run));
    }

    /// <summary>
    /// Review threads and viewed files come from GraphQL: the REST API knows nothing about whether a thread is resolved,
    /// or a file viewed. <c>{owner}</c> and <c>{repo}</c> are gh's own placeholders for the repo the command runs in.
    /// </summary>
    public async Task<GitHubResult<GitHubReviewState>> GetReviewStateAsync(string repoRoot, int number, CancellationToken cancellationToken = default)
    {
        var run = await RunAsync(repoRoot,
            ["api", "graphql", "-F", "owner={owner}", "-F", "name={repo}", "-F", $"number={number}", "-f", $"query={ReviewQuery}"],
            _timeout, cancellationToken);
        if (Unavailable<GitHubReviewState>(run) is { } failed) return failed;
        return run.ExitCode == 0 ? ParseReview(run.Output) : GitHubResult<GitHubReviewState>.Failure(ErrorMessage(run));
    }

    private const string ReviewQuery =
        "query($owner:String!,$name:String!,$number:Int!){repository(owner:$owner,name:$name)" +
        "{pullRequest(number:$number){reviewThreads(first:100){nodes{isResolved isOutdated path line diffSide " +
        "comments(first:100){nodes{databaseId author{login} body createdAt}}}} " +
        "files(first:100){nodes{path viewerViewedState}}}}}";

    internal static GitHubResult<GitHubReviewState> ParseReview(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var pullRequest = document.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest");
            IReadOnlyList<GitHubReviewThread> threads = [.. pullRequest.GetProperty("reviewThreads").GetProperty("nodes").EnumerateArray().Select(thread =>
            {
                // A thread on the base side names a line of the base file, which is no line of the head: outdated here too.
                var onHead = Text(thread, "diffSide") is null or "RIGHT";
                var line = onHead && thread.TryGetProperty("line", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetInt32() : (int?)null;
                return new GitHubReviewThread(
                    Text(thread, "path") ?? string.Empty,
                    line,
                    Flag(thread, "isResolved"),
                    line is null || Flag(thread, "isOutdated"),
                    Comments(thread),
                    ReplyToId(thread));
            })];
            return GitHubResult<GitHubReviewState>.Success(new GitHubReviewState(threads, ViewedFiles(pullRequest)));
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return GitHubResult<GitHubReviewState>.Failure("gh answered with something we couldn't read");
        }
    }

    private static Dictionary<string, GitHubViewedState> ViewedFiles(JsonElement pullRequest)
    {
        var viewed = new Dictionary<string, GitHubViewedState>(StringComparer.Ordinal);
        if (!pullRequest.TryGetProperty("files", out var files) || !files.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
            return viewed;
        foreach (var file in nodes.EnumerateArray())
            if (Text(file, "path") is { } path)
                viewed[path] = Text(file, "viewerViewedState") switch
                {
                    "VIEWED" => GitHubViewedState.Viewed,
                    "DISMISSED" => GitHubViewedState.Dismissed,
                    _ => GitHubViewedState.Unviewed,
                };
        return viewed;
    }

    public async Task<GitHubResult<bool>> SetViewedAsync(
        string repoRoot, string pullRequestId, string path, bool viewed, CancellationToken cancellationToken = default)
    {
        var run = await RunAsync(repoRoot, ViewedArguments(pullRequestId, path, viewed), _timeout, cancellationToken);
        if (Unavailable<bool>(run) is { } failed) return failed;
        return run.ExitCode == 0 ? GitHubResult<bool>.Success(true) : GitHubResult<bool>.Failure(ErrorMessage(run));
    }

    internal static string[] ViewedArguments(string pullRequestId, string path, bool viewed)
    {
        var mutation = viewed ? "markFileAsViewed" : "unmarkFileAsViewed";
        return ["api", "graphql", "-f", $"id={pullRequestId}", "-f", $"path={path}", "-f",
            $"query=mutation($id:ID!,$path:String!){{{mutation}(input:{{pullRequestId:$id,path:$path}}){{clientMutationId}}}}"];
    }

    /// <summary>The thread's first comment as REST numbers it: replies are posted under that one (#189).</summary>
    private static long ReplyToId(JsonElement thread) =>
        thread.TryGetProperty("comments", out var comments)
        && comments.TryGetProperty("nodes", out var nodes)
        && nodes.ValueKind == JsonValueKind.Array
        && nodes.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } first
        && first.TryGetProperty("databaseId", out var id)
        && id.ValueKind == JsonValueKind.Number
            ? id.GetInt64()
            : 0;

    private static bool Flag(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    private static IReadOnlyList<GitHubComment> Comments(JsonElement element)
    {
        if (!element.TryGetProperty("comments", out var comments)
            || !comments.TryGetProperty("nodes", out var nodes)
            || nodes.ValueKind != JsonValueKind.Array)
            return [];
        return [.. nodes.EnumerateArray().Select(c => new GitHubComment(Login(c), Date(c), Text(c, "body") ?? string.Empty))];
    }

    public async Task<GitHubResult<IReadOnlyList<GitHubPullRequestSummary>>> ListPullRequestsAsync(string repoRoot, CancellationToken cancellationToken = default)
    {
        var listed = await RunAsync(repoRoot,
            ["pr", "list", "--state", "open", "--limit", $"{ListLimit}", "--json", "number,title,author,headRefName,isCrossRepository"],
            _timeout, cancellationToken);
        if (Unavailable<IReadOnlyList<GitHubPullRequestSummary>>(listed) is { } failed) return failed;
        if (listed.ExitCode != 0) return GitHubResult<IReadOnlyList<GitHubPullRequestSummary>>.Failure(ErrorMessage(listed));

        // `@me` in a search is resolved by gh itself, so a review requested of a team the user is in counts too.
        var requested = await RunAsync(repoRoot,
            ["pr", "list", "--state", "open", "--limit", $"{ListLimit}", "--search", "review-requested:@me", "--json", "number"],
            _timeout, cancellationToken);
        if (Unavailable<IReadOnlyList<GitHubPullRequestSummary>>(requested) is { } searchFailed) return searchFailed;
        if (requested.ExitCode != 0) return GitHubResult<IReadOnlyList<GitHubPullRequestSummary>>.Failure(ErrorMessage(requested));

        return ParseList(listed.Output, requested.Output);
    }

    public async Task<GitHubResult<bool>> CheckoutPullRequestAsync(string worktreePath, int number, CancellationToken cancellationToken = default)
    {
        var run = await RunAsync(worktreePath, ["pr", "checkout", $"{number}"], CheckoutTimeout, cancellationToken);
        if (Unavailable<bool>(run) is { } failed) return failed;
        return run.ExitCode == 0 ? GitHubResult<bool>.Success(true) : GitHubResult<bool>.Failure(ErrorMessage(run));
    }

    public async Task<GitHubResult<GitHubComment>> ReplyToThreadAsync(
        string repoRoot, int number, long replyToId, string body, CancellationToken cancellationToken = default)
    {
        var run = await RunAsync(repoRoot,
            ["api", "--method", "POST", $"repos/{{owner}}/{{repo}}/pulls/{number}/comments/{replyToId}/replies", "--input", "-"],
            _timeout, cancellationToken, ReplyBody(body));
        if (Unavailable<GitHubComment>(run) is { } failed) return failed;
        return run.ExitCode == 0 ? ParseReply(run.Output) : GitHubResult<GitHubComment>.Failure(ErrorMessage(run));
    }

    internal static string ReplyBody(string body) => new JsonObject { ["body"] = body }.ToJsonString();

    /// <summary>The posted reply, so the thread can show it without being refetched. REST calls the author <c>user</c>.</summary>
    internal static GitHubResult<GitHubComment> ParseReply(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var author = root.TryGetProperty("user", out var user) ? Text(user, "login") : null;
            var posted = Text(root, "created_at") is { } text
                && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    ? date
                    : default;
            return GitHubResult<GitHubComment>.Success(new GitHubComment(author ?? string.Empty, posted, Text(root, "body") ?? string.Empty));
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return GitHubResult<GitHubComment>.Failure("gh answered with something we couldn't read");
        }
    }

    public async Task<GitHubResult<bool>> SubmitReviewAsync(
        string repoRoot, int number, GitHubReviewVerdict verdict, string summary, IReadOnlyList<DraftComment> comments,
        CancellationToken cancellationToken = default)
    {
        // `gh pr review` can't carry line comments, so a review with drafts (#188) goes through the endpoint that can.
        var run = comments.Count == 0
            ? await RunAsync(repoRoot, ReviewArguments(number, verdict, summary), _timeout, cancellationToken)
            : await RunAsync(repoRoot, ["api", "--method", "POST", $"repos/{{owner}}/{{repo}}/pulls/{number}/reviews", "--input", "-"],
                _timeout, cancellationToken, ReviewBody(verdict, summary, comments));
        if (Unavailable<bool>(run) is { } failed) return failed;
        return run.ExitCode == 0 ? GitHubResult<bool>.Success(true) : GitHubResult<bool>.Failure(ErrorMessage(run));
    }

    /// <summary>The review and its line comments as one request body, all on the head side, a range as <c>start_line</c> to <c>line</c>.</summary>
    internal static string ReviewBody(GitHubReviewVerdict verdict, string summary, IReadOnlyList<DraftComment> comments)
    {
        var onLines = new JsonArray();
        foreach (var comment in comments)
        {
            var onLine = new JsonObject
            {
                ["path"] = comment.Path,
                ["line"] = comment.Line,
                ["side"] = "RIGHT",
                ["body"] = comment.Body,
            };
            if (comment.StartLine is { } start && start < comment.Line)
            {
                onLine["start_line"] = start;
                onLine["start_side"] = "RIGHT";
            }
            onLines.Add((JsonNode)onLine);
        }
        var body = new JsonObject
        {
            ["event"] = verdict switch
            {
                GitHubReviewVerdict.Approve => "APPROVE",
                GitHubReviewVerdict.RequestChanges => "REQUEST_CHANGES",
                _ => "COMMENT",
            },
            ["comments"] = (JsonNode)onLines,
        };
        if (summary.Length > 0) body["body"] = summary;
        return body.ToJsonString();
    }

    /// <summary>An empty summary is left out rather than sent as one, which gh rejects.</summary>
    internal static string[] ReviewArguments(int number, GitHubReviewVerdict verdict, string summary)
    {
        var flag = verdict switch
        {
            GitHubReviewVerdict.Approve => "--approve",
            GitHubReviewVerdict.RequestChanges => "--request-changes",
            _ => "--comment",
        };
        string[] review = ["pr", "review", $"{number}", flag];
        return summary.Length == 0 ? review : [.. review, "--body", summary];
    }

    private Task<CliRun> RunAsync(
        string workingDirectory, string[] arguments, TimeSpan timeout, CancellationToken cancellationToken, string? input = null)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = input is not null,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        // Nothing here can answer a prompt, and an unanswered one would sit until the timeout.
        info.Environment["GH_PROMPT_DISABLED"] = "1";

        return CliProcess.RunAsync("gh", info, timeout, cancellationToken, input);
    }

    /// <summary>The result for a run that never reached GitHub, or null when it did.</summary>
    private static GitHubResult<T>? Unavailable<T>(CliRun run) =>
        run.Missing || run.ExitCode == AuthExitCode ? GitHubResult<T>.NoCli()
        : run.Failure is { } failure ? GitHubResult<T>.Failure(failure)
        : null;

    /// <summary>Open PRs as <c>gh pr list</c> gives them, flagged by the numbers the review-requested search returned.</summary>
    internal static GitHubResult<IReadOnlyList<GitHubPullRequestSummary>> ParseList(string json, string requestedJson)
    {
        try
        {
            using var requestedDocument = JsonDocument.Parse(requestedJson);
            var requested = requestedDocument.RootElement.EnumerateArray()
                .Select(pr => pr.GetProperty("number").GetInt32())
                .ToHashSet();

            using var document = JsonDocument.Parse(json);
            IReadOnlyList<GitHubPullRequestSummary> summaries = [.. document.RootElement.EnumerateArray().Select(pr =>
            {
                var number = pr.GetProperty("number").GetInt32();
                var author = pr.TryGetProperty("author", out var a) ? Text(a, "login") : null;
                return new GitHubPullRequestSummary(number, pr.GetProperty("title").GetString() ?? string.Empty, author ?? "",
                    HeadBranch(pr), requested.Contains(number));
            })];
            return GitHubResult<IReadOnlyList<GitHubPullRequestSummary>>.Success(summaries);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return GitHubResult<IReadOnlyList<GitHubPullRequestSummary>>.Failure("gh answered with something we couldn't read");
        }
    }

    /// <summary>The PR's branch, or null when it comes from a fork and so names nothing in this repo.</summary>
    private static string? HeadBranch(JsonElement pullRequest) =>
        pullRequest.TryGetProperty("isCrossRepository", out var fork) && fork.GetBoolean() ? null
        : pullRequest.TryGetProperty("headRefName", out var head) ? head.GetString()
        : null;

    /// <summary>gh's answer as a result: no PR, no <c>gh</c> to ask, or the PR.</summary>
    internal static GitHubResult<GitHubPullRequest?> Interpret(CliRun run)
    {
        if (Unavailable<GitHubPullRequest?>(run) is { } failed)
            return failed;
        if (run.ExitCode == 0)
            return Parse(run.Output);
        // A branch with no PR, and a repo GitHub doesn't host, both mean "nothing to review against".
        foreach (var quiet in (string[])["no pull requests found", "no git remotes found", "known GitHub host"])
            if (run.Error.Contains(quiet, StringComparison.Ordinal))
                return GitHubResult<GitHubPullRequest?>.Success(null);
        return GitHubResult<GitHubPullRequest?>.Failure(ErrorMessage(run));
    }

    internal static GitHubResult<GitHubPullRequest?> Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return GitHubResult<GitHubPullRequest?>.Success(new GitHubPullRequest(
                root.GetProperty("number").GetInt32(),
                root.GetProperty("title").GetString() ?? string.Empty,
                root.GetProperty("baseRefName").GetString() ?? string.Empty,
                root.GetProperty("headRefName").GetString() ?? string.Empty,
                CountChecks(root),
                Text(root, "headRefOid") ?? string.Empty,
                Text(root, "id") ?? string.Empty));
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return GitHubResult<GitHubPullRequest?>.Failure("gh answered with something we couldn't read");
        }
    }

    internal static GitHubResult<GitHubConversation> ParseConversation(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            IReadOnlyList<GitHubComment> comments = root.TryGetProperty("comments", out var listed) && listed.ValueKind == JsonValueKind.Array
                ? [.. listed.EnumerateArray().Select(c => new GitHubComment(Login(c), Date(c), Text(c, "body") ?? string.Empty))]
                : [];
            return GitHubResult<GitHubConversation>.Success(new GitHubConversation(
                root.GetProperty("number").GetInt32(),
                Text(root, "title") ?? string.Empty,
                Login(root),
                Date(root),
                Text(root, "body") ?? string.Empty,
                comments));
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return GitHubResult<GitHubConversation>.Failure("gh answered with something we couldn't read");
        }
    }

    /// <summary>Who wrote it; gh reports a deleted account as a null author.</summary>
    private static string Login(JsonElement element) =>
        (element.TryGetProperty("author", out var author) && author.ValueKind == JsonValueKind.Object
            ? Text(author, "login")
            : null) ?? string.Empty;

    private static DateTimeOffset Date(JsonElement element) =>
        Text(element, "createdAt") is { } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : default;

    private static GitHubChecks CountChecks(JsonElement pullRequest)
    {
        if (!pullRequest.TryGetProperty("statusCheckRollup", out var rollup) || rollup.ValueKind != JsonValueKind.Array)
            return default;

        int passed = 0, failed = 0, pending = 0;
        foreach (var check in rollup.EnumerateArray())
        {
            // A CheckRun reports a conclusion only once it's COMPLETED; a StatusContext has a state throughout.
            var state = Text(check, "status") is "COMPLETED" or null ? Text(check, "conclusion") ?? Text(check, "state") : null;
            switch (state)
            {
                case "SUCCESS" or "NEUTRAL" or "SKIPPED": passed++; break;
                case null or "" or "PENDING" or "EXPECTED" or "QUEUED" or "IN_PROGRESS" or "WAITING" or "REQUESTED": pending++; break;
                default: failed++; break;
            }
        }
        return new GitHubChecks(passed, failed, pending);
    }

    private static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string ErrorMessage(CliRun run)
    {
        var line = run.Error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return line ?? $"gh exited with code {run.ExitCode}";
    }
}
