namespace TuiCode.Abstractions;

public static class CommandIds
{
    public const string Quit = "workbench.action.quit";
    public const string SuspendToShell = "workbench.action.suspendToShell";
    public const string SaveActiveEditor = "workbench.action.saveActiveEditor";
    public const string SaveAll = "workbench.action.files.saveAll";
    public const string CloseActiveEditor = "workbench.action.closeActiveEditor";
    public const string CloseOtherTabs = "workbench.action.closeOtherEditors";
    public const string CloseAllTabs = "workbench.action.closeAllEditors";
    public const string ReopenClosedEditor = "workbench.action.reopenClosedEditor";
    public const string NextEditor = "workbench.action.nextEditor";
    public const string PreviousEditor = "workbench.action.previousEditor";
    public const string MoveToOtherGroup = "workbench.action.moveEditorToOtherGroup";
    public const string FocusOtherGroup = "workbench.action.focusOtherGroup";
    public const string JoinGroups = "workbench.action.joinAllGroups";

    public const string ToggleSidebar = "workbench.action.toggleSidebar";
    // The ids from when these resized only the sidebar, so a key already bound to them still works.
    public const string WidenPane = "workbench.action.widenSidebar";
    public const string NarrowPane = "workbench.action.narrowSidebar";
    public const string ResetPaneWidth = "workbench.action.resetPaneWidth";
    public const string FocusSidebar = "workbench.action.focusSidebar";
    public const string FocusEditorBody = "workbench.action.focusEditorBody";
    public const string FocusEditorTabStrip = "workbench.action.focusEditorTabStrip";
    public const string FocusReview = "workbench.action.focusReview";
    public const string FocusUsages = "workbench.action.focusUsages";
    public const string ToggleGutter = "workbench.action.toggleGutter";
    public const string OpenSettings = "workbench.action.openSettings";
    public const string Open = "workbench.action.open";
    public const string OpenPullRequest = "workbench.action.openPullRequest";
    public const string OpenRecentFolder = "workbench.action.openRecentFolder";
    public const string OpenWorktree = "workbench.action.openWorktree";
    public const string OpenFilePath = "workbench.action.openFilePath";
    public const string PullRequestOverview = "workbench.action.pullRequestOverview";
    public const string SubmitReview = "workbench.action.submitReview";
    public const string CreateComment = "workbench.action.createComment";
    public const string New = "workbench.action.new";
    public const string NewFolder = "workbench.action.newFolder";

    public const string SettingsSave = "settings.action.save";
    public const string SettingsCancel = "settings.action.cancel";
    public const string SettingsFocusCategories = "settings.action.focusCategories";

    public const string ShowActions = "workbench.action.showActions";
    public const string ShowMnemonics = "workbench.action.showMnemonics";
    public const string ShowMenu = "workbench.action.showMenu";
    public const string ShowHelp = "workbench.action.showHelp";
    public const string ShowDiagnostics = "workbench.action.showDiagnostics";
    public const string ShowLog = "workbench.action.showLog";
    public const string ShowMessages = "workbench.action.showMessages";
    public const string ShowAbout = "workbench.action.showAbout";
    public const string WatchTutorials = "workbench.action.watchTutorials";
    public const string ShowDocumentInfo = "workbench.action.showDocumentInfo";
    public const string CompareToSaved = "workbench.action.compareToSaved";
    public const string CompareToRevision = "workbench.action.compareToRevision";
    public const string CompareToOtherFile = "workbench.action.compareToOtherFile";
    public const string ReloadFromDisk = "workbench.action.reloadFromDisk";
    public const string GitBlame = "workbench.action.gitBlame";
    public const string CopyPermalink = "workbench.action.copyPermalink";
    public const string OpenOnGitHub = "workbench.action.openOnGitHub";
    public const string ToggleFileHistory = "workbench.action.toggleFileHistory";
    public const string RevealInExplorer = "workbench.action.revealInExplorer";

    public const string NextChange = "diff.action.nextChange";
    public const string PreviousChange = "diff.action.previousChange";
    public const string GoToChangeLine = "diff.action.goToLine";
    public const string RevertChange = "diff.action.revertChange";
    public const string RevertAllChanges = "diff.action.revertAll";
    public const string ScrollDiffLeft = "diff.action.scrollLeft";
    public const string ScrollDiffRight = "diff.action.scrollRight";
    public const string ScrollDiffPageLeft = "diff.action.scrollPageLeft";
    public const string ScrollDiffPageRight = "diff.action.scrollPageRight";
    public const string SelectLineUp = "diff.action.selectLineUp";
    public const string SelectLineDown = "diff.action.selectLineDown";
    public const string CopyLines = "diff.action.copyLines";
    public const string ClearLineSelection = "diff.action.clearSelection";

    public const string DiagnosticsClose = "diagnostics.action.close";
    public const string AboutClose = "about.action.close";
    public const string DocumentInfoClose = "documentInfo.action.close";
    public const string BlameClose = "blame.action.close";
    public const string BlameOpenChange = "blame.action.openChange";

    public const string ActionsExecute = "actions.action.execute";
    public const string ActionsCancel = "actions.action.cancel";
    public const string ActionsFocusList = "actions.action.focusList";
    public const string ActionsFocusSearch = "actions.action.focusSearch";

    public const string GoToLine = "workbench.action.goToLine";

    public const string GoToSymbol = "workbench.action.goToSymbol";
    public const string GoToType = "workbench.action.goToType";
    public const string GoToMatchingBracket = "workbench.action.goToMatchingBracket";

    public const string GoToDefinition = "workbench.action.goToDefinition";
    public const string GoToImplementation = "workbench.action.goToImplementation";
    public const string QuickInfo = "workbench.action.quickInfo";
    public const string QuickInfoClose = "quickInfo.action.close";
    public const string QuickInfoGoToDefinition = "quickInfo.action.goToDefinition";
    public const string QuickInfoUp = "quickInfo.action.up";
    public const string QuickInfoDown = "quickInfo.action.down";
    public const string QuickInfoPageUp = "quickInfo.action.pageUp";
    public const string QuickInfoPageDown = "quickInfo.action.pageDown";
    public const string ShowCompletions = "workbench.action.showCompletions";
    public const string CompletionClose = "completion.action.close";
    public const string CompletionAccept = "completion.action.accept";
    public const string CompletionUp = "completion.action.up";
    public const string CompletionDown = "completion.action.down";
    public const string CompletionPageUp = "completion.action.pageUp";
    public const string CompletionPageDown = "completion.action.pageDown";
    public const string FindUsages = "workbench.action.findUsages";
    public const string RenameSymbol = "workbench.action.renameSymbol";
    public const string QuickFix = "workbench.action.quickFix";
    public const string AiAssistance = "workbench.action.aiAssistance";
    public const string FocusAssistant = "workbench.action.focusAssistant";
    public const string AssistantSend = "assistant.action.send";
    public const string AssistantStop = "assistant.action.stop";
    public const string AssistantClear = "assistant.action.clear";
    public const string ToggleToolCalls = "assistant.action.toggleToolCalls";
    public const string FollowLink = "workbench.action.followLink";

    public const string NavigateBack = "workbench.action.navigateBack";
    public const string NavigateForward = "workbench.action.navigateForward";

    public const string FindInFile = "workbench.action.findInFile";
    public const string ReplaceInFile = "workbench.action.replaceInFile";
    public const string FindNext = "find.action.next";
    public const string FindPrevious = "find.action.previous";
    public const string FindClose = "find.action.close";
    public const string FindSwitchField = "find.action.switchField";
    public const string FindReplaceAll = "find.action.replaceAll";

    public const string ShowExplorer = "workbench.action.showExplorer";
    public const string FindGlobally = "workbench.action.findGlobally";
    public const string ReplaceGlobally = "workbench.action.replaceGlobally";
    public const string SearchFocusResults = "search.action.focusResults";
    public const string SearchSwitchField = "search.action.switchField";
    public const string SearchReplaceAll = "search.action.replaceAll";
    public const string SearchStop = "search.action.stop";
    public const string ToggleMatchCase = "find.action.toggleMatchCase";
    public const string ToggleWholeWord = "find.action.toggleWholeWord";
    public const string ToggleIgnoredFiles = "search.action.toggleIgnoredFiles";

    public const string SubmitReviewConfirm = "submitReview.action.confirm";
    public const string SubmitReviewRetry = "submitReview.action.retry";

    public const string CommentConfirm = "comment.action.confirm";
    public const string CommentDelete = "comment.action.delete";

    public const string PathPromptConfirm = "pathPrompt.action.confirm";
    public const string PathPromptCycleSelection = "pathPrompt.action.cycleSelection";

    public const string DeleteFile = "explorer.action.deleteFile";
    public const string DeletePermanently = "explorer.action.deletePermanently";
    public const string RenameFile = "explorer.action.renameFile";
    public const string CutFile = "explorer.action.cutFile";
    public const string PasteFile = "explorer.action.pasteFile";
    public const string CancelCut = "explorer.action.cancelCut";
    public const string RefreshExplorer = "explorer.action.refresh";

    public const string ToggleViewed = "review.action.toggleViewed";
    public const string GoToWalkthrough = "review.action.goToWalkthrough";
    public const string CloseWalkthrough = "review.action.closeWalkthrough";
    public const string NextStop = "review.action.nextStop";
    public const string PreviousStop = "review.action.previousStop";
    public const string RewriteWalkthrough = "review.action.rewriteWalkthrough";
    public const string StopWritingWalkthrough = "review.action.stopWritingWalkthrough";
    public const string ScrollWalkthroughUp = "review.action.scrollWalkthroughUp";
    public const string ScrollWalkthroughDown = "review.action.scrollWalkthroughDown";

    public const string MoveLinesUp = "editor.action.moveLinesUp";
    public const string MoveLinesDown = "editor.action.moveLinesDown";
    public const string DuplicateLinesUp = "editor.action.duplicateLinesUp";
    public const string DuplicateLinesDown = "editor.action.duplicateLinesDown";
    public const string IndentLines = "editor.action.indentLines";
    public const string OutdentLines = "editor.action.outdentLines";
    public const string ToggleLineComment = "editor.action.commentLine";
    public const string AddCursorAbove = "editor.action.addCursorAbove";
    public const string AddCursorBelow = "editor.action.addCursorBelow";
    public const string SelectNextOccurrence = "editor.action.addSelectionToNextFindMatch";
    public const string SelectPreviousOccurrence = "editor.action.addSelectionToPreviousFindMatch";
    public const string SelectAllOccurrences = "editor.action.selectHighlights";
    public const string RemoveSecondaryCursors = "editor.action.removeSecondaryCursors";
    public const string ClearSelection = "editor.action.clearSelection";
    public const string ToggleColumnSelect = "editor.action.toggleColumnSelection";
    public const string ToggleWordWrap = "editor.action.toggleWordWrap";
    public const string ToggleFold = "editor.toggleFold";
    public const string FoldAll = "editor.foldAll";
    public const string UnfoldAll = "editor.unfoldAll";
    public const string KeepCurrentChange = "merge-conflict.accept.current";
    public const string KeepIncomingChange = "merge-conflict.accept.incoming";
    public const string KeepBothChanges = "merge-conflict.accept.both";
    public const string NextMergeConflict = "merge-conflict.next";
    public const string PreviousMergeConflict = "merge-conflict.previous";

    public const string ChangeGrammar = "workbench.action.changeGrammar";

    public static string FocusEditorByIndex(int oneBasedIndex) =>
        $"workbench.action.focusEditor{oneBasedIndex}";
}
