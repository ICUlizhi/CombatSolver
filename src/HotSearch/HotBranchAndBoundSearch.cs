using System.Diagnostics;
using System.Runtime.InteropServices;
using CombatSolver.HotKernel;

namespace CombatSolver.HotSearch;

internal readonly struct HotBnbPassResult
{
    public readonly bool HasBest;
    public readonly bool HasVictory;
    public readonly HotRouteKey BestKey;
    public readonly HotStepTrace BestTrace;
    public readonly int ExpandedParents;
    public readonly long CommittedChildren;
    public readonly int IncumbentPrunes;
    public readonly int PopBoundPrunes;
    public readonly int IncumbentUpdates;
    public readonly long TranspositionPrunes;
    public readonly int PeakOpenCount;
    public readonly bool ReachedTargetStop;
    public readonly bool HitWallClockWatchdog;
    public readonly TimeSpan Elapsed;
    public readonly bool OpenBoundConverged;
    public readonly bool OpenListDrained;
    public readonly int Compactions;
    public readonly long PeakPackedBytes;
    public readonly int RolloutVictoriesFound;

    public HotBnbPassResult(
        bool hasBest,
        bool hasVictory,
        HotRouteKey bestKey,
        HotStepTrace bestTrace,
        int expandedParents,
        long committedChildren,
        int incumbentPrunes,
        int popBoundPrunes,
        int incumbentUpdates,
        long transpositionPrunes,
        int peakOpenCount,
        bool reachedTargetStop,
        bool hitWallClockWatchdog,
        TimeSpan elapsed,
        bool openBoundConverged = false,
        bool openListDrained = false,
        int compactions = 0,
        long peakPackedBytes = 0,
        int rolloutVictoriesFound = 0)
    {
        HasBest = hasBest;
        HasVictory = hasVictory;
        BestKey = bestKey;
        BestTrace = bestTrace;
        ExpandedParents = expandedParents;
        CommittedChildren = committedChildren;
        IncumbentPrunes = incumbentPrunes;
        PopBoundPrunes = popBoundPrunes;
        IncumbentUpdates = incumbentUpdates;
        TranspositionPrunes = transpositionPrunes;
        PeakOpenCount = peakOpenCount;
        ReachedTargetStop = reachedTargetStop;
        HitWallClockWatchdog = hitWallClockWatchdog;
        Elapsed = elapsed;
        OpenBoundConverged = openBoundConverged;
        OpenListDrained = openListDrained;
        Compactions = compactions;
        PeakPackedBytes = peakPackedBytes;
        RolloutVictoriesFound = rolloutVictoriesFound;
    }
}

/// <summary>
/// Best-first branch-and-bound refinement search over HotKernel (non-layer-traversal alternative to beam waves).
/// Expands only the highest-priority open nodes in small deterministic micro-batches via <see cref="HotParallelExpander"/>,
/// and prunes whole subtrees whose penalty lower bound (negative of certified value upper bound) cannot beat the best
/// known penalty — both inside <c>StageWave</c> via <see cref="HotIncumbentBound"/> and on lazy pop via L2/L3 track bounds.
/// Uses a deterministic expanded-parent budget as its primary budget and a bounded open heap trimmed in deterministic order.
/// </summary>
internal static class HotBranchAndBoundSearch
{
    private const int TtEntryLimit = 262_144;
    private const int MaxActionDepth = 180;
    internal const long DefaultPackedCompactionTriggerBytes = 48L * 1024 * 1024;

    public static HotBnbPassResult Run(
        HotRootBundle rootBundle,
        in HotSearchPolicy hotPolicy,
        in HotEvalLookup evalLookup,
        short[] rootPotionCosts,
        SolverSearchProfile profile,
        int dop,
        in HotIncumbentBound seedIncumbent,
        bool allowPaidOptionalPotions,
        bool allowZeroCostOptionalPotions,
        bool allowForcedPotions,
        int maxPotionUses,
        int maxOptionalPaidPotions,
        int maxOptionalPotionStrategicCost,
        int minPaidPotionTurn,
        int maxExpandedParents,
        long maxWallClockMilliseconds,
        int maxOpenHeapCapacity,
        int microBatchSize,
        int maxTurnsAhead,
        CancellationToken cancellationToken,
        int priorityMode = 1,
        long packedCompactionTriggerBytes = DefaultPackedCompactionTriggerBytes,
        int rolloutShortlistLimit = 16,
        int rolloutHorizonTurns = 4)
    {
        Stopwatch clock = Stopwatch.StartNew();
        maxExpandedParents = Math.Max(1, maxExpandedParents);
        maxOpenHeapCapacity = Math.Max(256, maxOpenHeapCapacity);
        microBatchSize = Math.Max(1, microBatchSize);

        using HotNodeArena nodeArena = new HotNodeArena();
        PackedStateArena mainStateArena = new PackedStateArena();
        PackedStateArena compactStateArena = new PackedStateArena();
        try
        {
        packedCompactionTriggerBytes = Math.Max(1, packedCompactionTriggerBytes);
        using HotTranspositionTable tt = new HotTranspositionTable(TtEntryLimit);
        using HotParallelExpander expander = new HotParallelExpander(Math.Clamp(dop, 1, 4));
        using HotRolloutEvaluator rolloutEvaluator = new HotRolloutEvaluator(Math.Clamp(dop, 1, 4));

        HotRules rules = rootBundle.Rules;
        HotWaveStats stats = default;

        CombatHotState rootState = rootBundle.RootState;
        HotColdSidecar? rootCold = rootBundle.RootCold;
        int rootPackedSize = HotStatePacker.ComputePackedSize(in rootState);
        Span<byte> rootBuf = mainStateArena.Reserve(rootPackedSize);
        int rootWritten = HotStatePacker.Pack(ref rootState, ref rootCold, rootBuf, canonicalize: true);
        HotStateHandle rootHandle = mainStateArena.CommitReserved(rootWritten);
        HotHash128 rootHash = HotHash.ComputeHash(mainStateArena.GetSpan(rootHandle), rootCold);

        HotFastSummary rootSummary = HotEvaluator.ExtractStage1(in rootState, in hotPolicy, rootCold, rules);
        HotEvaluator.EvaluateState(
            in rootState,
            rootCold,
            rules,
            in hotPolicy,
            in evalLookup,
            in rootSummary,
            netPotionCostCenti: 0,
            actionCount: 0,
            evalMode: HotEvalMode.Balanced,
            out HotEvalFeatures rootEval);

        HotNodeFlags rootFlags = HotNodeFlags.IsRoot;
        if (rootSummary.DeathSaveUseCount > 0) rootFlags |= HotNodeFlags.HasDeathSave;
        if (rootSummary.ForfeitsGold) rootFlags |= HotNodeFlags.ForfeitsGold;
        if (rootEval.HasTheftEscaped || rootSummary.ForfeitsGold) rootFlags |= HotNodeFlags.TheftEscaped;
        if (rootSummary.AllGrowthTargetsSatisfied) rootFlags |= HotNodeFlags.AllGrowthTargetsSatisfied;
        if (rootSummary.AllRelicTargetsSatisfied) rootFlags |= HotNodeFlags.AllRelicTargetsSatisfied;

        HotSearchNode rootNode = new()
        {
            Hash = rootHash,
            Score = rootEval.Score,
            SubtreeHazardFlags = (byte)rootSummary.SubtreeHazardFlags,
            Cold = rootCold,
            StateHandle = rootHandle,
            ParentId = -1,
            ChoiceOffset = -1,
            HpLost = rootSummary.HpLost,
            HpRecovered = rootSummary.HpRecovered,
            PlayerHp = rootSummary.PlayerHp,
            WuppyHp = rootSummary.WuppyHp,
            EnemyHp = rootSummary.EnemyHpSum,
            EnemyDistSig = rootEval.EnemyDistSig,
            DeckStructSig = rootEval.DeckStructSig,
            SetupScore = rootEval.SetupScore,
            BoardInvestment = rootEval.BoardInvestment,
            MaxDarkEvoke = rootEval.MaxDarkEvoke,
            TotalPoisonAndDoom = rootEval.TotalPoisonAndDoom,
            PlayerMaxHpDelta = (short)Math.Clamp(hotPolicy.InitialPlayerMaxHp - rootSummary.PlayerMaxHp, short.MinValue, short.MaxValue),
            PlayerBlock = (short)Math.Clamp(rootSummary.PlayerBlock, 0, short.MaxValue),
            EffectiveDefense = rootEval.EffectiveDefense,
            OptionalityScore = rootEval.OptionalityScore,
            OutstandingStolen = (short)Math.Clamp(rootSummary.OutstandingStolen, 0, short.MaxValue),
            GrowthHpCredit = rootSummary.GrowthHpCredit,
            PotionInventoryCreditHp = rootSummary.PotionInventoryCreditHp,
            RelicHpCredit = rootSummary.RelicHpCredit,
            RelicHealingHpCredit = rootSummary.RelicHealingHpCredit,
            RelicSatisfiedMask = rootSummary.RelicSatisfiedMask,
            RelicDistance = rootSummary.RelicDistance,
            RelicSatisfiedPriority = rootSummary.RelicSatisfiedPriority,
            FeedCount = rootSummary.FeedCount,
            DeathSaveHpRestored = (short)Math.Clamp(rootSummary.DeathSaveHpRestored, 0, short.MaxValue),
            Turn = (byte)Math.Clamp(rootSummary.Turn, 0, byte.MaxValue),
            AliveEnemyCount = rootSummary.AliveEnemyCount,
            RevivingEnemyCount = rootSummary.RevivingEnemyCount,
            PlayableHandCount = rootEval.PlayableHandCount,
            DeathSaveUseCount = rootSummary.DeathSaveUseCount,
            Outcome = rootSummary.Outcome,
            Flags = rootFlags,
        };

        int rootNodeId = nodeArena.AddNode(in rootNode);
        HotIncumbentBound incumbent = seedIncumbent;

        bool boundFirst = priorityMode != 0;
        int[] heap = new int[maxOpenHeapCapacity];
        HotTrackUpperBound[] heapBounds = new HotTrackUpperBound[maxOpenHeapCapacity];
        HeapStore open = new HeapStore(heap, heapBounds, nodeArena, priorityMode != 0, priorityMode);

        HotWaveExpansionConfig waveConfig = new(
            allowPaidOptionalPotions: allowPaidOptionalPotions,
            allowZeroCostOptionalPotions: allowZeroCostOptionalPotions,
            allowForcedPotions: allowForcedPotions,
            maxPotionUses: maxPotionUses,
            maxCardBranchesPerNode: profile.MaxCardBranchesPerNode,
            maxHandChoiceBranches: profile.MaxHandChoiceBranchesPerAction,
            maxPileChoiceBranches: profile.MaxPileChoiceBranchesPerAction,
            evalMode: HotEvalMode.Balanced,
            allowEndTurn: true,
            enableTurnBoundaryRollouts: false,
            endTurnOnly: false,
            enableChoiceLookahead: false,
            enableStructuralDedup: false,
            computeStructSigs: false,
            relaxRunEndingOngoingHp: false,
            choiceScreeningTier: 0,
            maxOptionalPaidPotions: maxOptionalPaidPotions,
            maxOptionalPotionStrategicCost: maxOptionalPotionStrategicCost,
            minPaidPotionTurn: minPaidPotionTurn,
            allowPaidOptionalPotionsInContinuation: allowPaidOptionalPotions,
            disableDuplicateHandPruning: false,
            disableCertifiedIncumbentPruning: false,
            disableNoOpPotionPruning: false,
            allowZeroCostOptionalPotionsInContinuation: allowZeroCostOptionalPotions,
            allowForcedPotionsInContinuation: allowForcedPotions);

        int[] batchParents = new int[microBatchSize];
        List<int> nextStep = new List<int>(1024);
        List<int> nextTurn = new List<int>(512);
        List<int> victories = new List<int>(64);
        List<int> rolloutVictories = new List<int>(256);
        HotRolloutStats rolloutStats = default;
        int rolloutVictoriesFound = 0;

        int bestVictoryId = -1;
        HotRouteKey bestVictoryKey = default;
        bool hasVictory = false;
        int bestFallbackId = -1;
        HotRouteKey bestFallbackKey = default;
        bool hasBestFallback = false;
        int bestOngoingId = -1;
        HotRouteKey bestOngoingKey = default;
        bool hasOngoingBest = false;
        int bestOngoingTurn = -1;

        int expandedParents = 0;
        int popBoundPrunes = 0;
        int incumbentUpdates = 0;
        int peakOpenCount = 1;
        bool reachedTargetStop = false;
        bool hitWallClockWatchdog = false;
        bool openBoundConverged = false;
        int compactions = 0;
        int microBatchesSinceCompactCheck = 0;
        long peakPackedBytes = mainStateArena.TotalCommittedBytes;

        open.Push(rootNodeId, ComputeNodeMergedBound(in rootNode, in hotPolicy, allowPaidOptionalPotions, maxPotionUses, maxOptionalPaidPotions));
        while (open.Count > 0)
        {
            if (expandedParents >= maxExpandedParents)
                break;
            if (cancellationToken.IsCancellationRequested || clock.ElapsedMilliseconds >= maxWallClockMilliseconds)
            {
                hitWallClockWatchdog = clock.ElapsedMilliseconds >= maxWallClockMilliseconds;
                break;
            }

            if (TryCheckGlobalBoundConvergence(open, hasVictory, in incumbent, in hotPolicy, stats))
            {
                openBoundConverged = true;
                break;
            }

            int batchCount = 0;
            while (batchCount < microBatchSize && open.Count > 0)
            {
                int nodeId = open.Pop();
                ref readonly HotSearchNode n = ref nodeArena.GetRef(nodeId);
                if (!CanOpenExpand(in n, maxTurnsAhead, hotPolicy.StartTurnNumber))
                    continue;

                if (TryPruneOpenNodeByBounds(
                        in n,
                        mainStateArena,
                        expander,
                        rules,
                        in hotPolicy,
                        in incumbent,
                        allowPaidOptionalPotions,
                        allowZeroCostOptionalPotions,
                        allowForcedPotions,
                        maxPotionUses,
                        maxOptionalPaidPotions,
                        ref stats))
                {
                    popBoundPrunes++;
                    continue;
                }

                batchParents[batchCount++] = nodeId;
            }

            if (batchCount == 0)
                continue;

            HotIncumbentBound frozenIncumbent = incumbent;
            nextStep.Clear();
            nextTurn.Clear();
            victories.Clear();

            var batch = expander.StageWave(
                batchParents.AsSpan(0, batchCount),
                nodeArena,
                mainStateArena,
                rules,
                in hotPolicy,
                in evalLookup,
                rootPotionCosts,
                in waveConfig,
                in frozenIncumbent,
                ref stats,
                CancellationToken.None);
            expandedParents += batchCount;

            expander.CommitWave(
                batch,
                mainStateArena,
                tt,
                disableTranspositionPruning: false,
                nextStep,
                nextTurn,
                victories,
                ref bestFallbackId,
                ref bestFallbackKey,
                ref hasBestFallback,
                ref stats);

            if (rolloutShortlistLimit > 0 && nextTurn.Count > 0)
            {
                int shortCount = Math.Min(nextTurn.Count, rolloutShortlistLimit);
                rolloutVictories.Clear();
                rolloutEvaluator.EvaluateTurnBoundary(
                    CollectionsMarshal.AsSpan(nextTurn).Slice(0, shortCount),
                    nodeArena,
                    mainStateArena,
                    rules,
                    in hotPolicy,
                    in evalLookup,
                    HotEvalMode.Balanced,
                    Math.Clamp(rolloutHorizonTurns, 1, 15),
                    rolloutVictories,
                    ref rolloutStats,
                    CancellationToken.None);
            }

            for (int src = 0; src < 2; src++)
            {
                List<int> srcList = src == 0 ? victories : rolloutVictories;
                for (int i = 0; i < srcList.Count; i++)
                {
                    int nid = srcList[i];
                    ref readonly HotSearchNode vn = ref nodeArena.GetRef(nid);
                    HotRouteKey key = HotRouteQuality.Capture(in vn, in hotPolicy);
                    if (!HotPotionPolicy.SatisfiesHardConstraints(in key, in hotPolicy) || !key.Won || !key.Survives)
                        continue;

                    if (src == 1)
                        rolloutVictoriesFound++;

                    if (HotEvaluator.TryUpdateCertifiedIncumbent(ref incumbent, in key, in hotPolicy))
                        incumbentUpdates++;

                    if (!hasVictory || HotRouteQuality.IsBetter(in key, in bestVictoryKey, in hotPolicy, includeOptionalPotionCost: true))
                    {
                        hasVictory = true;
                        bestVictoryId = nid;
                        bestVictoryKey = key;
                    }
                }
            }

            for (int src = 0; src < 2; src++)
            {
                List<int> pushList = src == 0 ? nextStep : nextTurn;
                for (int i = 0; i < pushList.Count; i++)
                {
                    int cid = pushList[i];
                    ref readonly HotSearchNode cn = ref nodeArena.GetRef(cid);
                    if (CanOpenExpand(in cn, maxTurnsAhead, hotPolicy.StartTurnNumber))
                        open.Push(cid, ComputeNodeMergedBound(in cn, in hotPolicy, allowPaidOptionalPotions, maxPotionUses, maxOptionalPaidPotions));

                    if (cn.ActionCount > 0 && cn.Outcome == HotCombatOutcome.Ongoing && !cn.IsDefeat && !cn.IsEventDefeat)
                    {
                        int nodeTurn = cn.Turn;
                        if (!hasOngoingBest || nodeTurn > bestOngoingTurn)
                        {
                            HotRouteKey ok = HotRouteQuality.Capture(in cn, in hotPolicy);
                            if (ok.Survives && HotPotionPolicy.SatisfiesHardConstraints(in ok, in hotPolicy))
                            {
                                hasOngoingBest = true;
                                bestOngoingId = cid;
                                bestOngoingKey = ok;
                                bestOngoingTurn = nodeTurn;
                            }
                        }
                        else if (nodeTurn == bestOngoingTurn)
                        {
                            HotRouteKey ok = HotRouteQuality.Capture(in cn, in hotPolicy);
                            if (ok.Survives && HotPotionPolicy.SatisfiesHardConstraints(in ok, in hotPolicy)
                                && HotRouteQuality.IsBetter(in ok, in bestOngoingKey, in hotPolicy, includeOptionalPotionCost: true))
                            {
                                bestOngoingId = cid;
                                bestOngoingKey = ok;
                            }
                        }
                    }
                }
            }
            if (open.Count > peakOpenCount)
                peakOpenCount = open.Count;

            microBatchesSinceCompactCheck++;
            bool stressCompact = packedCompactionTriggerBytes < DefaultPackedCompactionTriggerBytes;
            bool dueForCompactCheck = stressCompact
                ? mainStateArena.TotalCommittedBytes >= packedCompactionTriggerBytes
                : (mainStateArena.TotalCommittedBytes >= packedCompactionTriggerBytes
                    && microBatchesSinceCompactCheck >= 8);
            if (dueForCompactCheck && open.Count > 0)
            {
                microBatchesSinceCompactCheck = 0;
                long liveBytes = nodeArena.MarkPackedStates(open.LiveIdsSpan());
                long reclaimable = mainStateArena.TotalCommittedBytes - liveBytes;
                if (stressCompact || (reclaimable >= liveBytes && reclaimable >= (DefaultPackedCompactionTriggerBytes >> 1)))
                {
                    compactStateArena.PrepareAdditionalBytes(liveBytes);
                    nodeArena.MovePackedStates(mainStateArena, compactStateArena, move: true);
                    tt.RelocateHandles(nodeArena);
                    mainStateArena.Reset();
                    (mainStateArena, compactStateArena) = (compactStateArena, mainStateArena);
                    compactions++;
                    stats.BetweenBatchCompactions++;
                }
                else
                {
                    nodeArena.MovePackedStates(mainStateArena, compactStateArena, move: false);
                }
            }
            if (mainStateArena.TotalCommittedBytes > peakPackedBytes)
                peakPackedBytes = mainStateArena.TotalCommittedBytes;

            if (hasVictory && HotRouteQuality.MeetsVictoryStopTarget(in bestVictoryKey, in hotPolicy))
            {
                reachedTargetStop = true;
                break;
            }

            if (stats.HardCapacityLimitReached)
                break;
        }

        bool openListDrained = open.Count == 0 && !open.WasTrimmed && stats.BranchTruncations == 0
            && !stats.HardCapacityLimitReached && stats.CapacityExceededDrops == 0 && stats.EmittedByteDrops == 0;
        bool useVictory = hasVictory && bestVictoryId >= 0;
        bool useOngoing = !useVictory && hasOngoingBest && bestOngoingId >= 0;
        int bestNodeId = useVictory ? bestVictoryId : (useOngoing ? bestOngoingId : (hasBestFallback ? bestFallbackId : -1));
        HotRouteKey finalKey = useVictory ? bestVictoryKey : (useOngoing ? bestOngoingKey : bestFallbackKey);
        bool hasBest = useVictory || useOngoing || hasBestFallback;
        HotStepTrace trace = bestNodeId >= 0 && bestNodeId != rootNodeId
            ? HotStepTrace.ExtractFromArena(nodeArena, bestNodeId, hotPolicy.StartTurnNumber)
            : default;

        if (trace.IsEmpty)
            hasBest = false;

        clock.Stop();
        return new HotBnbPassResult(
            hasBest: hasBest,
            hasVictory: useVictory && hasBest,
            bestKey: finalKey,
            bestTrace: trace,
            expandedParents: expandedParents,
            committedChildren: stats.CommittedChildren,
            incumbentPrunes: stats.IncumbentPrunes,
            popBoundPrunes: popBoundPrunes,
            incumbentUpdates: incumbentUpdates,
            transpositionPrunes: stats.TranspositionPrunes,
            peakOpenCount: peakOpenCount,
            reachedTargetStop: reachedTargetStop,
            hitWallClockWatchdog: hitWallClockWatchdog,
            elapsed: clock.Elapsed,
            openBoundConverged: openBoundConverged,
            openListDrained: openListDrained,
            compactions: compactions,
            peakPackedBytes: peakPackedBytes,
            rolloutVictoriesFound: rolloutVictoriesFound);
        }
        finally
        {
            mainStateArena.Dispose();
            compactStateArena.Dispose();
        }
    }

    private static HotTrackUpperBound ComputeNodeMergedBound(
        in HotSearchNode n,
        in HotSearchPolicy policy,
        bool allowPaidOptionalPotions,
        int maxPotionUses,
        int maxOptionalPaidPotions)
    {
        if (policy.HasForcedDirectives)
            return HotTrackUpperBound.Unbounded;

        HotTrackUpperBound z = n.OptionalPaidPotionCount == 0
            ? HotEconomicUpperBounds.ComputeZeroPaidTrackNodeBound(in n, in policy, maxPotionUses, maxOptionalPaidPotions)
            : HotTrackUpperBound.Dead;
        if (!allowPaidOptionalPotions)
            return z;

        HotTrackUpperBound p = HotEconomicUpperBounds.ComputePaidTrackNodeBound(in n, in policy, maxPotionUses, maxOptionalPaidPotions);
        return HotTrackUpperBound.UnionOf(in z, in p);
    }

    private static bool TryCheckGlobalBoundConvergence(
        HeapStore open,
        bool hasVictory,
        in HotIncumbentBound incumbent,
        in HotSearchPolicy policy,
        in HotWaveStats stats)
    {
        if (!hasVictory || !open.IsBoundFirst || open.WasTrimmed || stats.BranchTruncations > 0 || open.Count == 0)
            return false;
        if (stats.HardCapacityLimitReached || stats.CapacityExceededDrops > 0 || stats.EmittedByteDrops > 0)
            return false;

        HotTrackUpperBound top = open.PeekBound();
        return HotEconomicUpperBounds.CannotBeatBound(in top, in incumbent, in policy, allowScoreTie: true);
    }

    private static bool CanOpenExpand(in HotSearchNode n, int maxTurnsAhead, int startTurn)
    {
        return n.Outcome == HotCombatOutcome.Ongoing
            && !n.IsDefeat
            && !n.IsEventDefeat
            && n.StateHandle.Length > 0
            && n.ActionCount < MaxActionDepth
            && n.Turn - startTurn < maxTurnsAhead;
    }

    private static bool TryPruneOpenNodeByBounds(
        in HotSearchNode node,
        PackedStateArena mainStateArena,
        HotParallelExpander expander,
        HotRules rules,
        in HotSearchPolicy policy,
        in HotIncumbentBound incumbent,
        bool allowPaidOptionalPotions,
        bool allowZeroCostOptionalPotions,
        bool allowForcedPotions,
        int maxPotionUses,
        int maxOptionalPaidPotions,
        ref HotWaveStats stats)
    {
        if (policy.HasForcedDirectives || !HotEvaluator.HasActiveCertifiedIncumbent(in incumbent))
            return false;

        if (!allowPaidOptionalPotions)
        {
            HotTrackUpperBound zBound = HotEconomicUpperBounds.ComputeZeroPaidTrackNodeBound(
                in node, in policy, maxPotionUses, maxOptionalPaidPotions);
            if (zBound.IsBounded && !zBound.IsDead)
            {
                zBound = expander.RefineL2FrontierNodeBound(
                    in node,
                    mainStateArena,
                    rules,
                    in policy,
                    in zBound,
                    allowPaidInContinuation: false,
                    allowFreeInContinuation: allowZeroCostOptionalPotions,
                    allowForcedInContinuation: allowForcedPotions,
                    paidTrackRequiresSpend: false,
                    maxPotionUses: maxPotionUses,
                    nodeNetPotionCostCenti: 0,
                    ref stats,
                    maxOptionalPaidPotions: maxOptionalPaidPotions);
            }

            if (HotEvaluator.IsBoundPrunedByCertifiedIncumbent(
                    in zBound,
                    node.OptionalPaidPotionCount,
                    node.ExplicitPotionCount,
                    in incumbent,
                    in policy,
                    allowPaidOptionalPotions: false))
            {
                return true;
            }
            return false;
        }

        if (node.OptionalPaidPotionCount == 0 && node.ExplicitPotionCount == 0)
        {
            HotTrackUpperBound zBound = HotEconomicUpperBounds.ComputeZeroPaidTrackNodeBound(
                in node, in policy, maxPotionUses, maxOptionalPaidPotions);
            if (zBound.IsBounded && !zBound.IsDead)
            {
                zBound = expander.RefineL2FrontierNodeBound(
                    in node,
                    mainStateArena,
                    rules,
                    in policy,
                    in zBound,
                    allowPaidInContinuation: false,
                    allowFreeInContinuation: allowZeroCostOptionalPotions,
                    allowForcedInContinuation: allowForcedPotions,
                    paidTrackRequiresSpend: false,
                    maxPotionUses: maxPotionUses,
                    nodeNetPotionCostCenti: 0,
                    ref stats,
                    maxOptionalPaidPotions: maxOptionalPaidPotions);
            }

            if (HotEvaluator.IsBoundPrunedByCertifiedIncumbent(
                    in zBound,
                    node.OptionalPaidPotionCount,
                    node.ExplicitPotionCount,
                    in incumbent,
                    in policy,
                    allowPaidOptionalPotions: true))
            {
                return true;
            }
        }

        HotTrackUpperBound pBound = HotEconomicUpperBounds.ComputePaidTrackNodeBound(
            in node, in policy, maxPotionUses, maxOptionalPaidPotions);
        if (pBound.IsBounded && !pBound.IsDead)
        {
            int nodeNetPotionCost = HotPotionPolicy.ComputeNetPotionOpportunityCostCenti(
                node.PotionStrategicCost, node.OptionalPaidPotionCount, in policy);
            pBound = expander.RefineL2FrontierNodeBound(
                in node,
                mainStateArena,
                rules,
                in policy,
                in pBound,
                allowPaidInContinuation: allowPaidOptionalPotions,
                allowFreeInContinuation: allowZeroCostOptionalPotions,
                allowForcedInContinuation: allowForcedPotions,
                paidTrackRequiresSpend: node.OptionalPaidPotionCount == 0,
                maxPotionUses: maxPotionUses,
                nodeNetPotionCostCenti: nodeNetPotionCost,
                ref stats,
                maxOptionalPaidPotions: maxOptionalPaidPotions);
        }

        return HotEvaluator.IsBoundPrunedByCertifiedIncumbent(
            in pBound,
            node.OptionalPaidPotionCount,
            node.ExplicitPotionCount,
            in incumbent,
            in policy,
            allowPaidOptionalPotions: true);
    }

    private sealed class HeapStore
    {
        private readonly int[] _heap;
        private readonly HotTrackUpperBound[] _bounds;
        private readonly HotNodeArena _arena;
        private readonly bool _boundFirst;
        private readonly int _priorityMode;
        private int _count;

        public int Count => _count;
        public bool WasTrimmed { get; private set; }
        public bool IsBoundFirst => _boundFirst;

        public ReadOnlySpan<int> LiveIdsSpan() => _heap.AsSpan(0, _count);

        public HeapStore(int[] heap, HotTrackUpperBound[] bounds, HotNodeArena arena, bool boundFirst, int priorityMode)
        {
            _heap = heap;
            _bounds = bounds;
            _arena = arena;
            _boundFirst = boundFirst;
            _priorityMode = priorityMode;
        }

        public HotTrackUpperBound PeekBound()
        {
            return _bounds[0];
        }

        public void Push(int nodeId, in HotTrackUpperBound bound)
        {
            if (_count == _heap.Length)
                TrimHalf();

            int i = _count++;
            while (i > 0)
            {
                int parent = (i - 1) >> 1;
                if (!IsHigherPriority(nodeId, in bound, _heap[parent], in _bounds[parent]))
                    break;
                _heap[i] = _heap[parent];
                _bounds[i] = _bounds[parent];
                i = parent;
            }
            _heap[i] = nodeId;
            _bounds[i] = bound;
        }

        public int Pop()
        {
            int result = _heap[0];
            _count--;
            if (_count > 0)
            {
                int last = _heap[_count];
                HotTrackUpperBound lastBound = _bounds[_count];
                SiftDown(0, last, in lastBound);
            }
            return result;
        }

        private void SiftDown(int start, int item, in HotTrackUpperBound itemBound)
        {
            int cur = start;
            while (true)
            {
                int left = (cur << 1) + 1;
                if (left >= _count)
                    break;
                int right = left + 1;
                int child = right < _count && IsHigherPriority(_heap[right], in _bounds[right], _heap[left], in _bounds[left])
                    ? right : left;
                if (!IsHigherPriority(_heap[child], in _bounds[child], item, in itemBound))
                    break;
                _heap[cur] = _heap[child];
                _bounds[cur] = _bounds[child];
                cur = child;
            }
            _heap[cur] = item;
            _bounds[cur] = itemBound;
        }

        private void TrimHalf()
        {
            WasTrimmed = true;
            int gap = 1;
            while (gap < _count / 3)
                gap = gap * 3 + 1;
            for (; gap > 0; gap /= 3)
            {
                for (int i = gap; i < _count; i++)
                {
                    int id = _heap[i];
                    HotTrackUpperBound ub = _bounds[i];
                    int j = i;
                    while (j >= gap && IsHigherPriority(id, in ub, _heap[j - gap], in _bounds[j - gap]))
                    {
                        _heap[j] = _heap[j - gap];
                        _bounds[j] = _bounds[j - gap];
                        j -= gap;
                    }
                    _heap[j] = id;
                    _bounds[j] = ub;
                }
            }

            int keep = Math.Max(1, _count / 2);
            _count = keep;
            for (int i = (_count >> 1) - 1; i >= 0; i--)
            {
                int item = _heap[i];
                HotTrackUpperBound itemBound = _bounds[i];
                SiftDown(i, item, in itemBound);
            }
        }

        private bool IsHigherPriority(int idA, in HotTrackUpperBound boundA, int idB, in HotTrackUpperBound boundB)
        {
            if (_boundFirst)
            {
                int cmp = HotTrackUpperBound.CompareLex(in boundA, in boundB);
                if (cmp != 0)
                    return cmp > 0;
                if (_priorityMode == 2)
                {
                    int ta = _arena.GetRef(idA).Turn;
                    int tb = _arena.GetRef(idB).Turn;
                    if (ta != tb)
                        return ta > tb;
                }
            }
            long sa = _arena.GetRef(idA).Score;
            long sb = _arena.GetRef(idB).Score;
            return sa > sb || (sa == sb && idA < idB);
        }
    }
}
