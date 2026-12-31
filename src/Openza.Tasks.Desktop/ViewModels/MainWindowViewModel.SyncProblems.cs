using System.Collections.ObjectModel;
using Openza.Tasks.Application.Sync;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Desktop.ViewModels;

/// <summary>A sync problem in plain words. <see cref="NeedsYou"/> marks one that only the person can fix.</summary>
public sealed record SyncProblem(string Title, string Detail, bool NeedsYou)
{
    /// <summary>The fix lives in Settings: signing in, updating or choosing a version.</summary>
    public bool OpensSettings { get; init; }
    /// <summary>The technical text, shown only when asked for.</summary>
    public string? Technical { get; init; }
}

/// <summary>
/// Sync problems no longer sit on top of the task list. The Sync item shows a small mark, the Sync page
/// explains each problem, and only a problem the person must fix themselves gets a line above the list.
/// </summary>
public sealed partial class MainWindowViewModel
{
    // Each connected app keeps its own last result, so an app skipped by one sync keeps its earlier problem.
    private readonly Dictionary<string, SyncProblem> _providerProblems = new(StringComparer.Ordinal);
    private IReadOnlyList<SyncProblem> _syncRunProblems = [];
    private SyncProblem? _oneDriveProblem;
    private bool _oneDriveProblemFromUpload;
    private string? _hiddenNeedsYouKey;
    private bool _syncOffLineClosed;
    private const string SyncOffTitle = "Automatic sync is off, so your changes are waiting to upload.";

    public ObservableCollection<SyncProblem> SyncProblems { get; } = [];
    public bool HasSyncProblems => SyncProblems.Count > 0;

    /// <summary>What a screen reader says for the Sync item, so the mark is not only visual.</summary>
    public string SyncNavigationName => SyncProblems.Count switch
    {
        0 => "Sync",
        1 => "Sync, 1 problem",
        _ => $"Sync, {SyncProblems.Count} problems",
    };
    public SyncProblem? FirstNeedsYouProblem => NeedsYouForLine().FirstOrDefault();

    // Closed once, the automatic sync warning leaves the line for this session: someone who syncs by hand
    // would otherwise see it again after every edit. The mark on Sync and the Sync page still show it.
    private IEnumerable<SyncProblem> NeedsYouForLine() =>
        SyncProblems.Where(problem => problem.NeedsYou && !(_syncOffLineClosed && problem.Title == SyncOffTitle));

    /// <summary>The line above the list: shown until fixed, or until the person closes it and nothing new comes up.</summary>
    public bool ShowNeedsYouLine => FirstNeedsYouProblem is not null && NeedsYouKey() != _hiddenNeedsYouKey;

    public string NeedsYouLineText
    {
        get
        {
            var needsYou = NeedsYouForLine().ToArray();
            return needsYou.Length switch
            {
                0 => string.Empty,
                1 => needsYou[0].Title,
                _ => $"{needsYou[0].Title} And {needsYou.Length - 1} more on the Sync page.",
            };
        }
    }

    public void HideNeedsYouLine()
    {
        if (NeedsYouForLine().Any(problem => problem.Title == SyncOffTitle)) _syncOffLineClosed = true;
        _hiddenNeedsYouKey = NeedsYouKey();
        OnPropertyChanged(nameof(FirstNeedsYouProblem));
        OnPropertyChanged(nameof(ShowNeedsYouLine));
        OnPropertyChanged(nameof(NeedsYouLineText));
    }

    private string NeedsYouKey() => string.Join("\n", NeedsYouForLine().Select(problem => problem.Title));

    /// <summary>Problems of a sync run that aren't tied to one connected app; the apps' own results are kept.</summary>
    private void SetSyncRunProblems(IReadOnlyList<SyncProblem> problems)
    {
        _syncRunProblems = problems;
        RebuildSyncProblems();
    }

    private void SetSyncRunResult(ConnectedSyncResult result, string? cloudError)
    {
        foreach (var summary in result.Providers)
        {
            if (summary.ErrorCode == "sync_busy") continue;
            if (summary.Success) _providerProblems.Remove(summary.Provider);
            else _providerProblems[summary.Provider] = DescribeProviderProblem(summary);
        }
        SetSyncRunProblems(DescribeSyncProblems(result, cloudError));
    }

    /// <summary>
    /// Sets or clears the OneDrive problem. A successful listing clears a sign-in or listing problem, but a failed
    /// upload stays until an upload works or backup is turned off.
    /// </summary>
    private void SetOneDriveProblem(Exception? failure, bool fromUpload = false, bool clearsUpload = true)
    {
        if (failure is null && !clearsUpload && _oneDriveProblemFromUpload) return;
        _oneDriveProblemFromUpload = failure is not null && fromUpload;
        _oneDriveProblem = failure is null ? null : IsSignInRequired(failure)
            ? new SyncProblem("OneDrive backup needs you to sign in again.",
                "Backups to OneDrive are paused until you sign in. Your tasks are safe on this computer.", true) { OpensSettings = true }
            : new SyncProblem("OneDrive backup didn't finish.", "It tries again with the next backup. Your tasks are safe on this computer.", false) { Technical = failure.Message };
        RebuildSyncProblems();
    }

    /// <summary>A disconnected app has nothing left to fix.</summary>
    private void ClearProviderProblem(string provider)
    {
        if (_providerProblems.Remove(provider)) RebuildSyncProblems();
    }

    /// <summary>Clears the OneDrive sign-in problem after signing in again; other OneDrive problems stay.</summary>
    private void ClearOneDriveSignInProblem()
    {
        if (_oneDriveProblem is { NeedsYou: true }) SetOneDriveProblem(null);
    }

    private void RebuildSyncProblems()
    {
        // The decisions count follows the conflicts as they are now, not as they were at the last sync.
        var decisions = IsPersonalCloudConnected ? PersonalCloudTaskConflicts.Count : 0;
        var all = _providerProblems.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value)
            .Concat(_syncRunProblems)
            .Concat(decisions > 0 ? [DecisionsProblem(decisions)] : [])
            .Concat(IsPersonalCloudConnected && !AutomaticSyncEnabled && _cloudWaiting.Ready > 0 ? [SyncOffProblem()] : [])
            .Concat(_oneDriveProblem is null ? [] : [_oneDriveProblem])
            .OrderByDescending(problem => problem.NeedsYou).ToArray();
        // A closed line stays closed only while the same problems are reported; a change, or a fix, ends that.
        if (AutomaticSyncEnabled) _syncOffLineClosed = false;
        if (_hiddenNeedsYouKey is not null &&
            string.Join("\n", all.Where(problem => problem.NeedsYou && !(_syncOffLineClosed && problem.Title == SyncOffTitle))
                .Select(problem => problem.Title)) != _hiddenNeedsYouKey)
            _hiddenNeedsYouKey = null;
        if (all.SequenceEqual(SyncProblems))
        {
            OnPropertyChanged(nameof(ShowNeedsYouLine));
            return;
        }
        SyncProblems.Clear();
        foreach (var problem in all) SyncProblems.Add(problem);
        OnPropertyChanged(nameof(HasSyncProblems));
        OnPropertyChanged(nameof(SyncNavigationName));
        OnPropertyChanged(nameof(FirstNeedsYouProblem));
        OnPropertyChanged(nameof(ShowNeedsYouLine));
        OnPropertyChanged(nameof(NeedsYouLineText));
    }

    private static bool IsSignInRequired(Exception exception) =>
        exception.Message.StartsWith("Sign in", StringComparison.OrdinalIgnoreCase);

    private static SyncProblem DescribeProviderProblem(SyncSummary summary)
    {
        var app = IntegrationIds.DisplayName(summary.Provider);
        return summary.ErrorCode == SyncSummary.AuthenticationRequiredCode
            ? new SyncProblem($"{app} needs you to connect it again.",
                $"Openza can't reach your {app} account, so its tasks aren't syncing. Reconnect it in Settings.", true) { OpensSettings = true }
            : new SyncProblem($"{app} didn't finish syncing.", "It tries again with the next sync.", false) { Technical = summary.Error };
    }

    private static SyncProblem DecisionsProblem(int decisions) =>
        new(decisions == 1 ? "1 task needs your decision before it can sync." : $"{decisions:N0} tasks need your decision before they can sync.",
            "Choose which version to keep under Sync conflicts in Settings.", true) { OpensSettings = true };

    private static SyncProblem SyncOffProblem() =>
        new(SyncOffTitle, "Turn on automatic sync in Settings, or choose Sync now.", true) { OpensSettings = true };

    private IReadOnlyList<SyncProblem> DescribeSyncProblems(ConnectedSyncResult result, string? cloudError)
    {
        var problems = new List<SyncProblem>();
        foreach (var phase in result.Phases.Where(phase => phase.Outcome == ConnectedSyncPhaseOutcome.TimedOut))
            problems.Add(new SyncProblem($"{SyncPhaseName(phase.Phase)} didn't finish syncing.", "It took too long, so sync stopped. Your changes are kept and go with the next sync.", false));
        var cloudCode = result.PersonalCloudErrorCode ?? result.PersonalCloud?.BlockedCode;
        var failedPhase = result.Phases.FirstOrDefault(phase => phase.Phase != ConnectedSyncPhase.Providers &&
            phase.Outcome == ConnectedSyncPhaseOutcome.Failed);
        var cloudDetail = cloudError ?? failedPhase?.Error;
        if (cloudCode is "unauthorized")
            problems.Add(new SyncProblem("Personal Cloud no longer accepts this computer.",
                "It may have been removed from your Personal Cloud. Connect it again in Settings. Your tasks here are kept.", true) { OpensSettings = true });
        else if (cloudCode is "desktop_update_required")
            problems.Add(new SyncProblem("Update Openza to keep syncing.", "Your Personal Cloud needs a newer Openza on this computer.", true) { Technical = cloudDetail });
        else if (cloudCode is PersonalCloudSyncResult.LabelSpacesUpgradeCode or PersonalCloudSyncResult.ProjectMoveUpgradeCode or PersonalCloudSyncResult.BulkTaskEditsUpgradeCode)
            problems.Add(new SyncProblem("Update your Personal Cloud to sync some changes.", "Some changes wait until your Personal Cloud is updated in Settings.", true) { OpensSettings = true, Technical = cloudDetail });
        else if (cloudDetail is not null && _cloudDispatchStatus is not { IsPaused: true } && (failedPhase is not null
            || !result.Phases.Any(phase => phase.Phase != ConnectedSyncPhase.Providers && phase.Outcome == ConnectedSyncPhaseOutcome.TimedOut)))
            problems.Add(new SyncProblem("Personal Cloud didn't finish syncing.", "Your changes are kept and go with the next sync.", false) { Technical = cloudDetail });
        return problems;
    }
}
