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
}

/// <summary>
/// Sync problems no longer sit on top of the task list. The Sync item shows a small mark, the Sync page
/// explains each problem, and only a problem the person must fix themselves gets a line above the list.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private IReadOnlyList<SyncProblem> _syncRunProblems = [];
    private SyncProblem? _oneDriveProblem;
    private string? _hiddenNeedsYouKey;

    public ObservableCollection<SyncProblem> SyncProblems { get; } = [];
    public bool HasSyncProblems => SyncProblems.Count > 0;
    public SyncProblem? FirstNeedsYouProblem => SyncProblems.FirstOrDefault(problem => problem.NeedsYou);

    /// <summary>The line above the list: shown until fixed, or until the person closes it and nothing new comes up.</summary>
    public bool ShowNeedsYouLine => FirstNeedsYouProblem is not null && NeedsYouKey() != _hiddenNeedsYouKey;

    public string NeedsYouLineText
    {
        get
        {
            var needsYou = SyncProblems.Where(problem => problem.NeedsYou).ToArray();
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
        _hiddenNeedsYouKey = NeedsYouKey();
        OnPropertyChanged(nameof(ShowNeedsYouLine));
    }

    private string NeedsYouKey() => string.Join("\n", SyncProblems.Where(problem => problem.NeedsYou).Select(problem => problem.Title));

    private void SetSyncRunProblems(IReadOnlyList<SyncProblem> problems)
    {
        _syncRunProblems = problems;
        RebuildSyncProblems();
    }

    private void SetOneDriveProblem(Exception? failure)
    {
        _oneDriveProblem = failure is null ? null : IsSignInRequired(failure)
            ? new SyncProblem("OneDrive backup needs you to sign in again.",
                "Backups to OneDrive are paused until you sign in. Your tasks are safe on this computer.", true) { OpensSettings = true }
            : new SyncProblem("OneDrive backup didn't finish.", $"{failure.Message} It tries again with the next backup.", false);
        RebuildSyncProblems();
    }

    private void RebuildSyncProblems()
    {
        var all = _syncRunProblems.Concat(_oneDriveProblem is null ? [] : [_oneDriveProblem])
            .OrderByDescending(problem => problem.NeedsYou).ToArray();
        if (all.SequenceEqual(SyncProblems)) return;
        SyncProblems.Clear();
        foreach (var problem in all) SyncProblems.Add(problem);
        OnPropertyChanged(nameof(HasSyncProblems));
        OnPropertyChanged(nameof(FirstNeedsYouProblem));
        OnPropertyChanged(nameof(ShowNeedsYouLine));
        OnPropertyChanged(nameof(NeedsYouLineText));
    }

    private static bool IsSignInRequired(Exception exception) =>
        exception.Message.StartsWith("Sign in", StringComparison.OrdinalIgnoreCase);

    private IReadOnlyList<SyncProblem> DescribeSyncProblems(ConnectedSyncResult result, string? cloudError, int decisions)
    {
        var problems = new List<SyncProblem>();
        foreach (var summary in result.Providers.Where(summary => !summary.Success && summary.ErrorCode != "sync_busy"))
        {
            var app = IntegrationIds.DisplayName(summary.Provider);
            problems.Add(summary.ErrorCode == SyncSummary.AuthenticationRequiredCode
                ? new SyncProblem($"{app} needs you to connect it again.",
                    $"Openza can't reach your {app} account, so its tasks aren't syncing. Reconnect it in Settings.", true) { OpensSettings = true }
                : new SyncProblem($"{app} didn't finish syncing.", $"{summary.Error} It tries again with the next sync.", false));
        }
        foreach (var phase in result.Phases.Where(phase => phase.Outcome == ConnectedSyncPhaseOutcome.TimedOut))
            problems.Add(new SyncProblem($"{SyncPhaseName(phase.Phase)} didn't finish syncing.", "It took too long, so sync stopped. Your changes are kept and go with the next sync.", false));
        var cloudCode = result.PersonalCloudErrorCode ?? result.PersonalCloud?.BlockedCode;
        var cloudDetail = cloudError ?? result.Phases.FirstOrDefault(phase => phase.Phase != ConnectedSyncPhase.Providers &&
            phase.Outcome == ConnectedSyncPhaseOutcome.Failed)?.Error;
        if (cloudCode is "unauthorized")
            problems.Add(new SyncProblem("Personal Cloud no longer accepts this computer.",
                "It may have been removed from your Personal Cloud. Pair it again in Settings. Your tasks here are kept.", true) { OpensSettings = true });
        else if (cloudCode is "desktop_update_required")
            problems.Add(new SyncProblem("Update Openza to keep syncing.", cloudDetail ?? "Your Personal Cloud needs a newer Openza on this computer.", true));
        else if (cloudCode is PersonalCloudSyncResult.LabelSpacesUpgradeCode or PersonalCloudSyncResult.ProjectMoveUpgradeCode or PersonalCloudSyncResult.BulkTaskEditsUpgradeCode)
            problems.Add(new SyncProblem("Update your Personal Cloud to sync some changes.", cloudDetail ?? "Some changes wait until your Personal Cloud is updated in Settings.", true) { OpensSettings = true });
        else if (cloudDetail is not null && _cloudDispatchStatus is not { IsPaused: true }
            && !result.Phases.Any(phase => phase.Phase != ConnectedSyncPhase.Providers && phase.Outcome == ConnectedSyncPhaseOutcome.TimedOut))
            problems.Add(new SyncProblem("Personal Cloud didn't finish syncing.", $"{cloudDetail} Your changes are kept and go with the next sync.", false));
        if (decisions > 0)
            problems.Add(new SyncProblem(decisions == 1 ? "1 task needs your decision before it can sync." : $"{decisions:N0} tasks need your decision before they can sync.",
                "Choose which version to keep under Sync conflicts in Settings.", true) { OpensSettings = true });
        return problems;
    }
}
