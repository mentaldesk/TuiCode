namespace TuiCode.Abstractions;

/// <summary>
/// The hard-coded mnemonic for each command, surfaced by the mnemonic leader dialog
/// (issue #50). Unlike keybindings these are <b>not</b> user-configurable — only the
/// leader key that opens the dialog is. They are fixed design decisions so the dialog
/// can show stable hints and so muscle memory carries across machines.
///
/// A mnemonic is the command label's initials (<c>fg</c> for "Find globally", <c>nt</c> for
/// "Next tab"); a label that doesn't give usable initials is the thing to change.
///
/// The dialog runs a mnemonic the instant it's typed, unless a longer one starts with it
/// (<c>q</c> under <c>qi</c>): that one waits for Enter. Mnemonics come in families under a shared first key
/// (<c>c</c>lose, <c>o</c>pen, <c>f</c>ocus, <c>t</c>oggle, …) that have room to
/// grow: <c>cf</c> close file leaves <c>co</c>/<c>ca</c>/<c>cs</c> free for future
/// close-other/all/sidebar commands. <c>q</c> (quit) and <c>?</c> (help) are the only
/// single-key mnemonics — common enough to be exceptions and unlikely to spawn a family.
/// </summary>
public static class CommandMnemonics
{
    private static readonly IReadOnlyDictionary<string, string> Map = Build();

    /// <summary>The mnemonic for <paramref name="commandId"/>, or null if it has none.</summary>
    public static string? For(string commandId) =>
        Map.TryGetValue(commandId, out var mnemonic) ? mnemonic : null;

    /// <summary>All (command id, mnemonic) pairs that have a mnemonic.</summary>
    public static IEnumerable<KeyValuePair<string, string>> All => Map;

    private static IReadOnlyDictionary<string, string> Build()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CommandIds.Quit] = "q",
            [CommandIds.SuspendToShell] = "sts",
            [CommandIds.ShowHelp] = "?",
            [CommandIds.SaveActiveEditor] = "sf",
            [CommandIds.SaveAll] = "saf",
            [CommandIds.ShowDiagnostics] = "sd",
            [CommandIds.ShowLog] = "sl",
            [CommandIds.ShowMessages] = "sm",
            [CommandIds.ShowAbout] = "tui",
            [CommandIds.WatchTutorials] = "wt",
            [CommandIds.New] = "nf",
            [CommandIds.NewFolder] = "nd",
            [CommandIds.DeleteFile] = "df",
            [CommandIds.DeletePermanently] = "dp",
            [CommandIds.ShowDocumentInfo] = "di",
            [CommandIds.RenameFile] = "mf",
            [CommandIds.CutFile] = "xf",
            [CommandIds.PasteFile] = "pf",
            [CommandIds.NextEditor] = "nt",
            [CommandIds.MoveToOtherGroup] = "mg",
            [CommandIds.FocusOtherGroup] = "fo",
            [CommandIds.JoinGroups] = "jg",
            [CommandIds.PreviousEditor] = "pt",
            [CommandIds.Open] = "of",
            [CommandIds.OpenSettings] = "os",
            [CommandIds.OpenPullRequest] = "opr",
            [CommandIds.OpenRecentFolder] = "or",
            [CommandIds.OpenWorktree] = "ow",
            [CommandIds.OpenFilePath] = "opa",
            [CommandIds.PullRequestOverview] = "pro",
            [CommandIds.SubmitReview] = "sr",
            [CommandIds.CreateComment] = "cc",
            [CommandIds.ToggleViewed] = "tv",
            [CommandIds.GoToWalkthrough] = "gw",
            [CommandIds.CloseWalkthrough] = "cw",
            [CommandIds.NextStop] = "ns",
            [CommandIds.PreviousStop] = "ps",
            [CommandIds.RewriteWalkthrough] = "rw",
            [CommandIds.StopWritingWalkthrough] = "sww",
            [CommandIds.CloseActiveEditor] = "cf",
            [CommandIds.CloseOtherTabs] = "cot",
            [CommandIds.CloseAllTabs] = "cat",
            [CommandIds.ReopenClosedEditor] = "uct",
            [CommandIds.ChangeGrammar] = "cg",
            [CommandIds.CompareToSaved] = "cts",
            [CommandIds.NextChange] = "nc",
            [CommandIds.PreviousChange] = "pc",
            [CommandIds.RevertChange] = "rc",
            [CommandIds.RevertAllChanges] = "ra",
            [CommandIds.CompareToRevision] = "ctr",
            [CommandIds.CompareToOtherFile] = "cto",
            [CommandIds.ReloadFromDisk] = "rd",
            [CommandIds.RefreshExplorer] = "re",
            [CommandIds.ToggleSidebar] = "ts",
            [CommandIds.WidenPane] = "wp",
            [CommandIds.NarrowPane] = "np",
            [CommandIds.ResetPaneWidth] = "rp",
            [CommandIds.ToggleGutter] = "tg",
            [CommandIds.ToggleColumnSelect] = "tc",
            [CommandIds.ToggleWordWrap] = "tww",
            // tbf, not tf, which would be a prefix of tfi (#477).
            [CommandIds.ToggleFold] = "tbf",
            [CommandIds.FoldAll] = "fa",
            [CommandIds.UnfoldAll] = "ua",
            [CommandIds.KeepCurrentChange] = "kcc",
            [CommandIds.KeepIncomingChange] = "kic",
            [CommandIds.KeepBothChanges] = "kbc",
            [CommandIds.NextMergeConflict] = "nmc",
            [CommandIds.PreviousMergeConflict] = "pmc",
            [CommandIds.ToggleMatchCase] = "tmc",
            [CommandIds.ToggleWholeWord] = "tmw",
            [CommandIds.ToggleIgnoredFiles] = "tfi",
            [CommandIds.FocusSidebar] = "fs",
            [CommandIds.FocusEditorBody] = "fe",
            [CommandIds.FocusEditorTabStrip] = "ft",
            [CommandIds.FocusReview] = "fr",
            [CommandIds.FocusUsages] = "fu",
            [CommandIds.FollowLink] = "fl",
            [CommandIds.GoToLine] = "gl",
            [CommandIds.GoToSymbol] = "gs",
            [CommandIds.GoToType] = "gt",
            [CommandIds.GoToMatchingBracket] = "gm",
            [CommandIds.GoToDefinition] = "gd",
            [CommandIds.GoToImplementation] = "gi",
            [CommandIds.QuickInfo] = "qi",
            [CommandIds.QuickFix] = "qf",
            [CommandIds.ShowCompletions] = "sc",
            [CommandIds.FindUsages] = "gu",
            [CommandIds.AiAssistance] = "ai",
            [CommandIds.FocusAssistant] = "fi",
            [CommandIds.ToggleToolCalls] = "ttc",
            [CommandIds.NavigateBack] = "gp",
            [CommandIds.NavigateForward] = "gn",
            [CommandIds.GitBlame] = "gb",
            [CommandIds.CopyPermalink] = "cp",
            [CommandIds.OpenOnGitHub] = "og",
            [CommandIds.ToggleFileHistory] = "gh",
            [CommandIds.RevealInExplorer] = "gf",
            [CommandIds.ShowExplorer] = "se",
            [CommandIds.MoveLinesUp] = "mu",
            [CommandIds.MoveLinesDown] = "md",
            [CommandIds.DuplicateLinesUp] = "du",
            [CommandIds.DuplicateLinesDown] = "dd",
            [CommandIds.IndentLines] = "il",
            [CommandIds.OutdentLines] = "ol",
            [CommandIds.ToggleLineComment] = "tlc",
            [CommandIds.AddCursorAbove] = "aa",
            [CommandIds.AddCursorBelow] = "ab",
            [CommandIds.SelectNextOccurrence] = "sno",
            [CommandIds.SelectPreviousOccurrence] = "spo",
            [CommandIds.SelectAllOccurrences] = "sao",
            // Find is the `f` family and replace the `r` family: a trailing `f` is the active file (as in
            // sf/cf/of/nf) and `g` is global. ff/fg share `f` with focus (fs/fe/ft/f1-9) without prefix clashes.
            [CommandIds.FindInFile] = "ff",
            [CommandIds.ReplaceInFile] = "rf",
            [CommandIds.FindGlobally] = "fg",
            [CommandIds.ReplaceGlobally] = "rg",
            [CommandIds.RenameSymbol] = "rs",
        };

        // f1..f9 mirror the Ctrl+D1..Ctrl+D9 "focus editor tab N" bindings. Digits don't
        // collide with fe/ft, so the f-family stays prefix-free.
        for (var i = 1; i <= 9; i++)
            map[CommandIds.FocusEditorByIndex(i)] = $"f{i}";

        return map;
    }
}
