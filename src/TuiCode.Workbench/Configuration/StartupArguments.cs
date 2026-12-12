using System.Globalization;
using TuiCode.Abstractions;
using TuiCode.Workbench.Git;

namespace TuiCode.Workbench.Configuration;

/// <summary>A file the command line named, and where in it the cursor goes (#265).</summary>
public sealed record StartupFile(IFileInfo File, FilePosition? Position = null);

/// <summary>The pull request <c>--pr</c> named; a URL also names the repo it's in.</summary>
public sealed record StartupPullRequest(int Number, GitHubRepo? Repo = null);

/// <summary>What the command line asks the workbench to open (#263).</summary>
/// <param name="Workspace">The folder the explorer roots at; the current directory when nothing else applies, and null when a file outside it opens on its own (#451).</param>
/// <param name="Files">The files to open as tabs, in the order given, the first one active (#266).</param>
/// <param name="Error">A message to print to stderr instead of booting, or null.</param>
/// <param name="Declined">A path wasn't there and the user said not to create it: exit quietly, don't boot.</param>
/// <param name="RememberTabs">Whether the workspace's remembered tabs come back and what's open is remembered (#475).</param>
/// <param name="PullRequest">The pull request to check out and review, as <c>opr</c> does, or null.</param>
/// <param name="Walkthrough">Whether to open the branch's walkthrough, as <c>gw</c> does, once anything else has opened.</param>
public sealed record StartupTarget(
    IDirectoryInfo? Workspace,
    IReadOnlyList<StartupFile> Files,
    string? Error = null,
    bool Declined = false,
    bool RememberTabs = true,
    StartupPullRequest? PullRequest = null,
    bool Walkthrough = false);

/// <summary>Asked before <c>tuicode &lt;path&gt;</c> creates a path that isn't there (#263).</summary>
public delegate bool ConfirmCreate(string fullPath, bool directory);

/// <summary>
/// Resolves <c>tuicode &lt;path&gt;...</c> (#263, #266) into the folder to root at and the files to open.
/// Every positional argument is a path; a missing one is only created once the user agrees, by the rule
/// <c>Ctrl+N</c> uses (<see cref="FilePaths.IsDirectoryPath"/>): a trailing slash means a folder, anything
/// else a file, and intermediate folders are created. The first path decides the workspace: a folder
/// is it, and a file leaves the folder you ran from as it when it's under there, otherwise no folder at all (#451).
/// A file git hands its editor, under a <c>.git</c> folder, opens on its own in the folder you ran from (#475).
/// The rest just open as tabs, wherever they live; a folder among them opens nothing and doesn't re-root.
/// Each file may carry a position (<see cref="PathPosition"/>), which neither a folder argument nor a path
/// that had to be created does: the first has no cursor to place, and the second is created as typed,
/// position and all.
/// </summary>
/// <remarks>
/// Nothing opens unless every path resolves: each is asked about and created before any becomes a tab, so a
/// list with one bad path in it leaves you at the shell rather than in a half-opened session. The same path
/// twice is one path: it opens one tab, and you're only asked once about creating it.
/// Flags are never paths. <c>--driver</c> and <c>--pr</c> take a value, so the argument after each is skipped with
/// it; anything else starting with <c>--</c> belongs to another parser (<see cref="DriverSelection"/>,
/// <c>TerminalIntegrationCli</c>, <c>--smoke</c>) and is passed over.
/// </remarks>
public static class StartupArguments
{
    private const string ProgramName = "tuicode";

    public const string PullRequestFlag = "--pr";
    public const string WalkthroughFlag = "--walkthrough";

    public static IReadOnlyList<string> Flags { get; } = [PullRequestFlag, WalkthroughFlag];

    // The flags whose value is a separate argument, and so could be mistaken for a path.
    private static readonly string[] ValueFlags = ["--driver", PullRequestFlag];

    public static StartupTarget Resolve(
        IReadOnlyList<string> args,
        IFileSystem fileSystem,
        string currentDirectory,
        ConfirmCreate confirmCreate)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(currentDirectory);
        ArgumentNullException.ThrowIfNull(confirmCreate);

        StartupPullRequest? pullRequest = null;
        if (Value(args, PullRequestFlag) is var (given, value) && given)
        {
            pullRequest = ParsePullRequest(value);
            if (pullRequest is null)
                return new StartupTarget(null, [], $"{ProgramName}: {PullRequestFlag} takes a pull request number or URL" + (value is null ? "" : $", not {value}"));
        }

        var target = OpenPaths(args, fileSystem, currentDirectory, confirmCreate);
        return target.Error is null && !target.Declined
            ? target with { PullRequest = pullRequest, Walkthrough = args.Contains(WalkthroughFlag) }
            : target;
    }

    /// <summary><c>6109</c>, <c>#6109</c>, or the pull request's URL, <c>https://github.com/owner/repo/pull/6109</c>; null for anything else.</summary>
    public static StartupPullRequest? ParsePullRequest(string? value)
    {
        if (value is null) return null;
        if (int.TryParse(value.Trim().TrimStart('#'), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return number > 0 ? new StartupPullRequest(number) : null;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) return null;
        return uri.AbsolutePath.Trim('/').Split('/') is [{ Length: > 0 } owner, { Length: > 0 } name, "pull", var digits, ..]
            && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0
            ? new StartupPullRequest(number, new GitHubRepo(uri.Host.ToLowerInvariant(), owner, name))
            : null;
    }

    private static (bool Given, string? Value) Value(IReadOnlyList<string> args, string flag)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == flag) return (true, i + 1 < args.Count ? args[i + 1] : null);
            if (args[i].StartsWith(flag + "=", StringComparison.Ordinal)) return (true, args[i][(flag.Length + 1)..]);
        }
        return (false, null);
    }

    private static StartupTarget OpenPaths(
        IReadOnlyList<string> args,
        IFileSystem fileSystem,
        string currentDirectory,
        ConfirmCreate confirmCreate)
    {
        var workspace = fileSystem.DirectoryInfo.New(currentDirectory);
        var paths = Paths(args);
        if (paths.Count == 0) return new StartupTarget(workspace, []);

        var requests = paths
            .Select(path => Classify(path, fileSystem, currentDirectory))
            .DistinctBy(request => request.FullPath, StringComparer.Ordinal)
            .ToList();

        // Ask about all of them before creating any, so declining the last leaves the earlier ones uncreated.
        if (requests.Any(request => request.Missing && !confirmCreate(request.FullPath, request.Directory)))
            return new StartupTarget(null, [], Declined: true);

        foreach (var request in requests.Where(request => request.Missing))
            if (Create(fileSystem, request) is { } error)
                return new StartupTarget(null, [], error);

        if (IsInGitDir(requests[0]))
            return new StartupTarget(workspace, Tabs(fileSystem, requests), RememberTabs: false);
        return new StartupTarget(Root(fileSystem, workspace, requests[0]), Tabs(fileSystem, requests));
    }

    private static bool IsInGitDir(Request request) => !request.Directory && FilePaths.IsInGitDir(request.FullPath);

    private static List<string> Paths(IReadOnlyList<string> args)
    {
        var paths = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal)) paths.Add(arg.Trim());
            else if (ValueFlags.Contains(arg)) i++;
        }
        return paths;
    }

    private sealed record Request(string FullPath, bool Directory, FilePosition? Position, bool Missing);

    private static Request Classify(string argument, IFileSystem fileSystem, string currentDirectory)
    {
        var (requested, position) = PathPosition.Split(argument, fileSystem, currentDirectory);
        var fullPath = Full(fileSystem, currentDirectory, requested);

        if (fileSystem.Directory.Exists(fullPath))
            return new Request(fullPath, Directory: true, Position: null, Missing: false);
        if (fileSystem.File.Exists(fullPath))
            return new Request(fullPath, Directory: false, position, Missing: false);

        // Nothing is there to put a cursor in, so what gets created is what was typed, colon and all (#265).
        return new Request(
            Full(fileSystem, currentDirectory, argument),
            FilePaths.IsDirectoryPath(argument),
            Position: null,
            Missing: true);
    }

    private static string? Create(IFileSystem fileSystem, Request request)
    {
        try
        {
            if (request.Directory)
            {
                fileSystem.Directory.CreateDirectory(request.FullPath);
                return null;
            }

            if (fileSystem.Path.GetDirectoryName(request.FullPath) is { Length: > 0 } parent)
                fileSystem.Directory.CreateDirectory(parent);
            fileSystem.File.Create(request.FullPath).Dispose();
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Describe(e, request.FullPath);
        }
    }

    private static IDirectoryInfo? Root(IFileSystem fileSystem, IDirectoryInfo workspace, Request first)
    {
        if (first.Directory) return fileSystem.DirectoryInfo.New(first.FullPath);
        return FilePaths.IsSameOrUnder(first.FullPath, workspace.FullName) ? workspace : null;
    }

    private static List<StartupFile> Tabs(IFileSystem fileSystem, IEnumerable<Request> requests) => requests
        .Where(request => !request.Directory)
        .Select(request => new StartupFile(fileSystem.FileInfo.New(request.FullPath), request.Position))
        .ToList();

    private static string Full(IFileSystem fileSystem, string currentDirectory, string path) =>
        fileSystem.Path.GetFullPath(fileSystem.Path.Combine(currentDirectory, path));

    private static string Describe(Exception e, string path) => e is UnauthorizedAccessException
        ? $"{ProgramName}: permission denied: {path}"
        : $"{ProgramName}: cannot create {path}: {e.Message}";
}
