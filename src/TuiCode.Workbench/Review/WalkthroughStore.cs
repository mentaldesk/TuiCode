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
    public Walkthrough? Read(BranchReview review)
    {
        try
        {
            var path = PathFor(review);
            return fs.File.Exists(path) ? Walkthrough.Parse(fs.File.ReadAllText(path)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public IReadOnlySet<int> Reviewed(BranchReview review)
    {
        var stops = new HashSet<int>();
        try
        {
            var path = ReviewedPath(review);
            if (!fs.File.Exists(path) || JsonNode.Parse(fs.File.ReadAllText(path)) is not JsonArray numbers) return stops;
            foreach (var number in numbers)
                if (number is JsonValue value && value.TryGetValue<int>(out var stop)) stops.Add(stop);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            stops.Clear();
        }
        return stops;
    }

    public void SetReviewed(BranchReview review, int stop, bool reviewed)
    {
        var stops = new HashSet<int>(Reviewed(review));
        if (!(reviewed ? stops.Add(stop) : stops.Remove(stop))) return;
        var path = ReviewedPath(review);
        try
        {
            if (stops.Count == 0)
            {
                if (fs.File.Exists(path)) fs.File.Delete(path);
                return;
            }
            var numbers = new JsonArray();
            foreach (var number in stops.Order()) numbers.Add((JsonNode)number);
            fs.Directory.CreateDirectory(folder);
            fs.File.WriteAllText(path, numbers.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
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
