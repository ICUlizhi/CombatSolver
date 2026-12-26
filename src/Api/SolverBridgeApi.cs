using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Nodes;

namespace CombatSolver.Api;

/// <summary>
/// Options for an in-memory Combat Solver delegation session owned by an external assistant mod.
/// User settings on disk are never modified; <see cref="SolverBridgeApi.EndDelegation"/> restores them.
/// </summary>
public sealed record SolverDelegationOptions
{
    public int NormalMaxCombatSolveSeconds { get; init; } = 20;
    public int EliteMaxCombatSolveSeconds { get; init; } = 30;
    public int BossMaxCombatSolveSeconds { get; init; } = 45;
    public int MaxCombatSolveSeconds { get; init; } = 45;
    public int? MaxDegreeOfParallelism { get; init; }
    public bool FastDeployment { get; init; } = true;
    public double? InterActionDelaySeconds { get; init; } = 0.05;
}

/// <summary>
/// Unified read-only projection of Combat Solver's telemetry, real overlay labels, effective config and solve gates.
/// Callers (e.g. SpireAdvisor) render these fields directly so their HUD matches the solver overlay and settings.
/// </summary>
public sealed record SolverBridgeDisplaySnapshot(
    bool CombatActive,
    bool IsPlayerTurn,
    bool IsSearching,
    bool IsDeploying,
    bool FullAutoEnabled,
    bool AutomaticSearchPaused,
    string StatusCode,
    string? LastStopReason,
    int? ProjectedBattleHpLost,
    int TurnNumber,
    IReadOnlyList<string> PlannedActionSummaries,
    bool OverlayVisible,
    string OverlayBadgeText,
    string OverlayContextText,
    string OverlayDetailText,
    bool CanSolveNow,
    string CanSolveRejection,
    int EffectiveSolveSeconds,
    int EffectiveDop,
    string PotionPolicyName,
    string DeploymentFastModeName,
    double DeploymentDelaySeconds,
    bool StopOnWorseRecalculation,
    bool StopOnDeathTurn,
    bool StopOnCombatEnd,
    bool DelegationActive);

public static class SolverBridgeApi
{
    private static readonly object DelegationGate = new();
    private static bool _delegationActive;
    private static SolverSettingsData? _savedSettingsData;
    private static SolverSettingsSnapshot? _savedSettingsSnapshot;

    public static bool IsDelegationActive
    {
        get { lock (DelegationGate) return _delegationActive; }
    }

    public static SolverBridgeDisplaySnapshot CaptureSnapshot()
    {
        LiveCombatTelemetrySnapshot t = SolverController.CaptureLiveTelemetry();
        var (overlayVisible, badge, context, detail) = SolverOverlay.CaptureBridgeDisplay();
        SolverSettingsSnapshot settings = SolverSettings.Capture();
        CombatState? state = CombatManager.Instance.IsInProgress
            ? CombatManager.Instance.DebugOnlyGetState()
            : null;

        bool canSolve = false;
        string rejection = string.Empty;
        if (state != null)
            canSolve = SolverController.CanSolveForBridge(state, out rejection);

        return new SolverBridgeDisplaySnapshot(
            CombatActive: t.CombatActive,
            IsPlayerTurn: t.IsPlayerTurn,
            IsSearching: t.IsSearching,
            IsDeploying: t.IsDeploying,
            FullAutoEnabled: t.FullAutoEnabled,
            AutomaticSearchPaused: SolverController.AutomaticSearchPausedForBridge,
            StatusCode: t.StatusCode,
            LastStopReason: t.LastStopReason,
            ProjectedBattleHpLost: t.ProjectedBattleHpLost,
            TurnNumber: t.TurnNumber,
            PlannedActionSummaries: t.PlannedActionSummaries,
            OverlayVisible: overlayVisible,
            OverlayBadgeText: badge,
            OverlayContextText: context,
            OverlayDetailText: detail,
            CanSolveNow: canSolve,
            CanSolveRejection: rejection,
            EffectiveSolveSeconds: SolverController.ComputeEffectiveSolveSecondsForBridge(state, settings),
            EffectiveDop: settings.SearchMaxDegreeOfParallelism,
            PotionPolicyName: settings.PotionPolicy.ToString(),
            DeploymentFastModeName: settings.DeploymentFastMode.ToString(),
            DeploymentDelaySeconds: settings.DeploymentInterActionDelaySeconds,
            StopOnWorseRecalculation: settings.StopFullAutoOnWorseRecalculation,
            StopOnDeathTurn: settings.StopFullAutoOnDeathTurn,
            StopOnCombatEnd: settings.StopFullAutoOnCombatEnd,
            DelegationActive: IsDelegationActive);
    }

    public static bool BeginDelegation(SolverDelegationOptions? options = null)
    {
        if (!NGame.IsMainThread())
        {
            if (NGame.Instance == null)
                return false;
            SolverDispatcher.Post(() => BeginDelegation(options));
            return true;
        }

        SolverDelegationOptions preset = options ?? new SolverDelegationOptions();
        lock (DelegationGate)
        {
            SolverSettingsData baseData = _savedSettingsData ?? SolverSettings.Current;
            if (!_delegationActive)
            {
                _savedSettingsData = baseData;
                _savedSettingsSnapshot = SolverSettings.Capture();
            }

            int ClampSec(int seconds)
                => Math.Clamp(seconds, SolverSettings.MinimumMaxCombatSolveSeconds, SolverSettings.MaximumMaxCombatSolveSeconds);

            SolverSettingsData next = baseData with
            {
                SolverDisabled = false,
                AutomaticCalculationEnabled = true,
                EnableBranchAndBoundPass = true,
                AutoEnableFullAuto = false,
                StopFullAutoOnCombatEnd = false,
                StopFullAutoOnDeathTurn = false,
                StopFullAutoOnWorseRecalculation = false,
                MaxCombatSolveSeconds = ClampSec(preset.MaxCombatSolveSeconds),
                LiveNormalMaxCombatSolveSeconds = ClampSec(preset.NormalMaxCombatSolveSeconds),
                LiveEliteMaxCombatSolveSeconds = ClampSec(preset.EliteMaxCombatSolveSeconds),
                LiveBossMaxCombatSolveSeconds = ClampSec(preset.BossMaxCombatSolveSeconds),
                LiveBossUnwonExtendMaxSeconds = 0,
                LiveEliteUnwonExtendMaxSeconds = 0,
                SearchMaxDegreeOfParallelism = preset.MaxDegreeOfParallelism.HasValue
                    ? Math.Clamp(preset.MaxDegreeOfParallelism.Value, 1, SolverWeights.MaximumSearchMaxDegreeOfParallelism)
                    : baseData.SearchMaxDegreeOfParallelism,
                DeploymentFastMode = preset.FastDeployment
                    ? SolverDeploymentFastMode.Fast
                    : baseData.DeploymentFastMode,
                DeploymentInterActionDelaySeconds = preset.InterActionDelaySeconds.HasValue
                    ? Math.Clamp(preset.InterActionDelaySeconds.Value, 0d, 3d)
                    : baseData.DeploymentInterActionDelaySeconds,
            };

            SolverSettings.ApplyInMemoryOverride(next);
            SolverController.ApplyPersistentSettings(SolverSettings.Capture());
            _delegationActive = true;
            SolverOverlay.RefreshControls();
            Entry.Logger.Info(
                $"[CombatSolver/Bridge] DELEGATION_BEGIN normal={next.LiveNormalMaxCombatSolveSeconds}s " +
                $"elite={next.LiveEliteMaxCombatSolveSeconds}s boss={next.LiveBossMaxCombatSolveSeconds}s " +
                $"dop={next.SearchMaxDegreeOfParallelism} delay={next.DeploymentInterActionDelaySeconds:0.###}");
            return true;
        }
    }

    public static void EndDelegation()
    {
        if (!NGame.IsMainThread())
        {
            if (NGame.Instance != null)
                SolverDispatcher.Post(() => EndDelegation());
            return;
        }

        lock (DelegationGate)
        {
            if (!_delegationActive)
                return;

            SolverController.StopFullAutoForBridge();
            if (_savedSettingsData != null)
            {
                SolverSettings.ApplyInMemoryOverride(_savedSettingsData);
                SolverController.ApplyPersistentSettings(_savedSettingsSnapshot ?? SolverSettings.Capture());
            }

            _delegationActive = false;
            _savedSettingsData = null;
            _savedSettingsSnapshot = null;
            SolverOverlay.RefreshControls();
            Entry.Logger.Info("[CombatSolver/Bridge] DELEGATION_END restored in-memory settings");
        }
    }
}
