using System.Text;
using TuiCode.Workbench.Assistant;
using TuiCode.Abstractions;

namespace TuiCode.Workbench.Review;

/// <summary>What AI assistance's agent is told when it's asked to write a branch's walkthrough (#719).</summary>
public static class WalkthroughInstructions
{
    public const string Question = "Write a walkthrough of this branch's changes.";

    private const int MaxFilesListed = 200;

    public static Instructions For(BranchReview review, string path)
    {
        var text = new StringBuilder();
        text.AppendLine($"""
            Write a walkthrough of the changes on this branch, for someone about to review them.

            ## The changes

            - Repository: {review.RepoRoot}
            - Branch: {review.Branch}{(review.PullRequest is { } pr ? $", pull request #{pr.Number}: {pr.Title}" : "")}
            - The changes are the working copy against the merge base with {review.Base}: `git diff {review.MergeBase}` in the
              repository, plus the files git doesn't track and doesn't ignore (`git ls-files --others --exclude-standard`).
            """);
        text.AppendLine($"- {review.Changes.Count} {(review.Changes.Count == 1 ? "file" : "files")} changed:");
        foreach (var change in review.Changes.Take(MaxFilesListed))
            text.AppendLine($"  - {Letter(change.Kind)} {(change.OldPath is { } old ? $"{old} → " : "")}{change.Path}");
        if (review.Changes.Count > MaxFilesListed) text.AppendLine($"  - and {review.Changes.Count - MaxFilesListed} more");
        text.Append($$"""

            ## What a walkthrough is

            The changes in the order that explains them: foundations first, then what builds on them. Each stop is a group of
            changes that belong together, with a few notes the reader sees above its code. The code itself is read from git,
            never from your copy of it, so name the lines a stop takes and don't quote them.

            - Order the stops by what depends on what: a stop comes after every stop it relies on. Group them into parts, such
              as "Model", "Views", "Wiring" and "Tests".
            - Every changed line belongs to exactly one stop, in its `changes` or its `more`. Use `more` for changes that repeat
              a pattern the stop already shows, such as a rename or the same edit in many files: they're folded away.
            - Notes are a few short paragraphs on what the change does and why. Leave out how the language works: the reader
              can ask about that. Put identifiers in backticks; there's no other formatting.
            - Each flag points at one line, for something the reviewer should look at there:
              - `question`, shown as "Worth a look": something that may be wrong, or deserves a second look.
              - `fix`: something that is wrong.
              - `note`: something the reader should know at that line.
              - `checked`: something that looks wrong but isn't; say how you know.
            - Check every claim against the code. Don't flag what you haven't checked.
            - The introduction says what the branch does, in a few paragraphs.

            ## The file

            Write the walkthrough as JSON to this file, creating it if it isn't there:

                {{path}}

            Write only that file: change nothing in the repository, and don't commit.

            ```json
            {
              "head": "the commit HEAD is at",
              "intro": ["A paragraph.", "Another."],
              "stops": [
                {
                  "title": "A short title",
                  "part": "Model",
                  "builds": [1, 2],
                  "why": "Why it comes here, only when the order needs explaining.",
                  "notes": ["A paragraph.", "Another."],
                  "flags": [{ "kind": "question", "path": "src/a.cs", "line": 42, "text": "What to look at, and why." }],
                  "changes": [{ "path": "src/a.cs", "from": 10, "to": 58 }],
                  "more": [{ "path": "src/b.cs", "from": 1, "to": 20 }],
                  "written": true
                }
              ]
            }
            ```

            - Paths are relative to the repository's root, with `/`.
            - `from` and `to` are 1-based and inclusive, in the branch's version of the file. A removed line counts as the line
              it sat before. A deleted file's lines keep the numbers they had. Leave both out to take the whole file.
            - `builds` names earlier stops by number, counting from 1.
            - A flag's `line` is in the branch's version of the file.

            ## How to write it

            The reader starts reading as soon as the outline is saved, so:

            1. Write the outline first: `head`, `intro`, and every stop with its `title`, `part`, `builds`, `changes`, `more`
               and `"written": false`. Save it.
            2. Then, stop by stop in order, add its `why`, `notes` and `flags`, check them against the code, set
               `"written": true` and save the whole file again.

            Keep the file valid JSON every time you save it. When you're done, reply in one line with how many stops there are.
            """);
        return new Instructions("tuicode:walkthrough-instructions", text.ToString());
    }

    private static char Letter(GitChangeKind kind) => kind switch
    {
        GitChangeKind.Added => 'A',
        GitChangeKind.Deleted => 'D',
        GitChangeKind.Renamed => 'R',
        _ => 'M',
    };
}
