using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TuiCode.Editor;

namespace TuiCode.Workbench.Review;

/// <summary>
/// A branch's walkthrough (#719) and the stops marked reviewed in it, kept under <c>~/.tui/walkthroughs</c> per
/// checkout and branch, as <see cref="LocalViewedFiles"/> keeps viewed files.
/// </summary>
public sealed class WalkthroughStore(IFileSystem fs, string folder)
{
    public static WalkthroughStore ForUser(IFileSystem fs) =>
        new(fs, fs.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tui", "walkthroughs"));

    /// <summary>Where the branch's walkthrough is read from.</summary>
    public string PathFor(BranchReview review) => fs.Path.Combine(folder, $"{Key(review)}.json");

    public bool Exists(BranchReview review) => fs.File.Exists(PathFor(review));

    /// <summary>The branch's walkthrough; null when there's none or it can't be read.</summary>
    public Walkthrough? Read(BranchReview review) => ReadText(review) is { } text ? Walkthrough.Parse(text) : null;

    /// <summary>The walkthrough's file as it is now, which an agent may be halfway through writing; null when there's none.</summary>
    public string? ReadText(BranchReview review)
    {
        try
        {
            var path = PathFor(review);
            return fs.File.Exists(path) ? fs.File.ReadAllText(path) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Clears the way for a new walkthrough: the old one and its reviewed marks go, and the folder is there to write into.</summary>
    public void Clear(BranchReview review)
    {
        try
        {
            foreach (var path in new[] { PathFor(review), ReviewedPath(review) })
                if (fs.File.Exists(path)) fs.File.Delete(path);
            fs.Directory.CreateDirectory(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The stops marked reviewed, each with the fingerprint its code had then (<see cref="WalkthroughPage.Fingerprint"/>).</summary>
    public IReadOnlyDictionary<int, string> Reviewed(BranchReview review)
    {
        var stops = new Dictionary<int, string>();
        try
        {
            var path = ReviewedPath(review);
            if (!fs.File.Exists(path) || JsonNode.Parse(fs.File.ReadAllText(path)) is not JsonObject marks) return stops;
            foreach (var (key, value) in marks)
                if (int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var stop)
                    && value is JsonValue fingerprint && fingerprint.TryGetValue<string>(out var text))
                    stops[stop] = text;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            stops.Clear();
        }
        return stops;
    }

    /// <summary>Marks <paramref name="stop"/> reviewed as its code is now, or not reviewed when <paramref name="fingerprint"/> is null.</summary>
    public void SetReviewed(BranchReview review, int stop, string? fingerprint)
    {
        var stops = new Dictionary<int, string>(Reviewed(review));
        if (fingerprint is null) stops.Remove(stop);
        else stops[stop] = fingerprint;
        var path = ReviewedPath(review);
        try
        {
            if (stops.Count == 0)
            {
                if (fs.File.Exists(path)) fs.File.Delete(path);
                return;
            }
            var marks = new JsonObject();
            foreach (var (number, mark) in stops.OrderBy(m => m.Key)) marks[number.ToString(CultureInfo.InvariantCulture)] = mark;
            fs.Directory.CreateDirectory(folder);
            fs.File.WriteAllText(path, marks.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string ReviewedPath(BranchReview review) => fs.Path.Combine(folder, $"{Key(review)}.reviewed.json");

    private string Key(BranchReview review)
    {
        var name = fs.Path.GetFileName(review.RepoRoot.TrimEnd('/', '\\'));
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{review.RepoRoot}\n{review.Branch}")))[..8];
        return $"{string.Concat(name.Split(fs.Path.GetInvalidFileNameChars()))}-{hash}";
    }
}
