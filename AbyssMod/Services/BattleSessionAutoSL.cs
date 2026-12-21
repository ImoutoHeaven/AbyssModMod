using System;
using System.Collections.Generic;
using System.Diagnostics;
using Absf;
using Cysharp.Threading.Tasks;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppSystem.Threading;
using Project.Api;
using Project.Ingame.Disaster;
using Project.Ingame.Exploration;

namespace AbyssMod.Services;

public static class BattleSessionAutoSL
{
    private static readonly List<Operation> Operations = new();

    public static UniTask<BattleSessionStatusResponseEntity> RunExploration(
        IExplorationQuestAPIService apiService,
        UniTask<BattleSessionStatusResponseEntity> initial,
        CancellationToken ct,
        string source
    )
    {
        var operation = new ExplorationOperation(
            apiService,
            ResolveExplorationRetryMode(apiService),
            source,
            ct,
            Engine.RebootCancellationToken,
            initial
        );
        Operations.Add(operation);
        return operation.Task;
    }

    private static BattleSessionExplorationRetryMode ResolveExplorationRetryMode(
        IExplorationQuestAPIService apiService
    )
    {
        if (apiService.TryCast<EncounterQuestAPIService>() != null)
            return BattleSessionExplorationRetryMode.IdleExploration;
        if (apiService.TryCast<HuntEventAPIService>() != null)
            return BattleSessionExplorationRetryMode.HuntEvent;
        if (apiService.TryCast<EventBonusQuestAPIService>() != null)
            return BattleSessionExplorationRetryMode.EventBonus;
        if (apiService.TryCast<StoryEventAPIService>() != null)
            return BattleSessionExplorationRetryMode.StoryEvent;
        if (apiService.TryCast<TrainingEventAPIService>() != null)
            return BattleSessionExplorationRetryMode.TrainingEvent;
        if (apiService.TryCast<CommissionEventRequestAPIService>() != null)
            return BattleSessionExplorationRetryMode.CommissionEvent;
        if (apiService.TryCast<MiningEventRequestAPIService>() != null)
            return BattleSessionExplorationRetryMode.MiningEvent;

        return BattleSessionExplorationRetryMode.Exploration;
    }

    public static UniTask<BattleSessionStatusResponseEntity> RunDisaster(
        IDisasterQuestAPIService apiService,
        UniTask<BattleSessionStatusResponseEntity> initial,
        CancellationToken ct,
        string source
    )
    {
        var operation = new DisasterOperation(
            apiService,
            source,
            ct,
            Engine.RebootCancellationToken,
            initial
        );
        Operations.Add(operation);
        return operation.Task;
    }

    public static UniTask<BattleSessionStatusResponseEntity> RunNether(
        IExplorationQuestAPIService apiService,
        NetherAPIService netherApiService,
        UniTask<BattleSessionStatusResponseEntity> initial,
        CancellationToken ct,
        string source
    )
    {
        var operation = new NetherOperation(
            apiService,
            netherApiService,
            source,
            ct,
            Engine.RebootCancellationToken,
            initial
        );
        Operations.Add(operation);
        return operation.Task;
    }

    public static void Update()
    {
        for (int i = Operations.Count - 1; i >= 0; i--)
        {
            if (Operations[i].Update())
                Operations.RemoveAt(i);
        }
    }

    private abstract class Operation
    {
        protected readonly UniTaskCompletionSource<BattleSessionStatusResponseEntity> Completion =
            new();
        protected readonly BattleSessionAutoSLStateMachine State;
        protected readonly CancellationToken RequestCancellationToken;
        protected readonly CancellationToken RetryCancellationToken;
        protected UniTask<BattleSessionStatusResponseEntity> Current;
        private readonly BattleSessionRetryRequestFlow _retryRequestFlow = new();
        private BattleSessionStatusResponseEntity _lastResponse;
        private UniTask<IFinishQuestResponseEntity> _closeTask;
        private bool _closeTaskActive;
        private long _retryDueTimestamp;
        private string _scheduledRetryMode = string.Empty;

        protected virtual string LogPrefix => "[F11][BattleAutoSL]";

        protected Operation(
            UniTask<BattleSessionStatusResponseEntity> initial,
            CancellationToken cancellationToken,
            CancellationToken retryCancellationToken
        )
        {
            Current = initial;
            RequestCancellationToken = cancellationToken;
            RetryCancellationToken = retryCancellationToken;
            State = new BattleSessionAutoSLStateMachine();
        }

        public UniTask<BattleSessionStatusResponseEntity> Task => Completion.Task;

        public bool Update()
        {
            try
            {
                if (_closeTaskActive)
                    return PollCloseTask();

                if (_retryDueTimestamp != 0)
                {
                    if (Stopwatch.GetTimestamp() < _retryDueTimestamp)
                        return false;

                    _retryDueTimestamp = 0;
                    BattleSessionRetryRequestAction action =
                        _retryRequestFlow.OnCooldownElapsed(
                            Config.BattleSessionAutoSL.Value
                        );
                    return DispatchRetryAction(action);
                }

                switch (Current.Status)
                {
                    case UniTaskStatus.Pending:
                        State.ObservePending();
                        return false;
                    case UniTaskStatus.Canceled:
                        State.ObserveCanceled();
                        Completion.TrySetCanceled(RequestCancellationToken);
                        return true;
                    case UniTaskStatus.Faulted:
                        State.ObserveFaulted();
                        try
                        {
                            Current.GetAwaiter().GetResult();
                        }
                        catch (Exception ex)
                        {
                            Logger.Error($"{LogPrefix} source fault: {ex}");
                            Completion.TrySetException(new Il2CppSystem.Exception(ex.Message));
                        }
                        return true;
                    case UniTaskStatus.Succeeded:
                        _lastResponse = Current.GetAwaiter().GetResult();
                        if (
                            _retryRequestFlow.Phase
                            == BattleSessionRetryRequestPhase.Starting
                        )
                            _retryRequestFlow.OnStartResponseReceived();
                        return HandleResponse(_lastResponse);
                    default:
                        State.ObserveFaulted();
                        Completion.TrySetException(
                            new Il2CppSystem.Exception("Unknown UniTask status.")
                        );
                        return true;
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"{LogPrefix} update fault: {ex}");
                State.ObserveFaulted();
                Completion.TrySetException(new Il2CppSystem.Exception(ex.Message));
                return true;
            }
        }

        protected abstract bool HandleResponse(BattleSessionStatusResponseEntity response);

        protected abstract void StartRetry();

        protected virtual UniTask<IFinishQuestResponseEntity> StartClose() =>
            throw new InvalidOperationException(
                $"{GetType().Name} does not support a close-before-start retry."
            );

        protected void ScheduleRetry(string mode, bool closeBeforeStart = false)
        {
            _scheduledRetryMode = mode;
            _retryRequestFlow.Schedule(closeBeforeStart);
            ArmCooldown(mode, closeBeforeStart ? "close" : "start");
        }

        private void ArmCooldown(string mode, string nextRequest)
        {
            float cooldownSeconds = BattleSessionAutoSLPolicy.ClampCooldown(
                Config.BattleSessionAutoSLCooldown.Value
            );
            _retryDueTimestamp = Stopwatch.GetTimestamp()
                + (long)(cooldownSeconds * Stopwatch.Frequency);
            Logger.Info(
                $"{LogPrefix} {mode} retry cooldown scheduled before {nextRequest}, "
                    + $"requestCanceled={RequestCancellationToken.IsCancellationRequested}, "
                    + $"retryCanceled={RetryCancellationToken.IsCancellationRequested}, "
                    + $"cooldown={cooldownSeconds:0.0}s"
            );
        }

        private bool DispatchRetryAction(BattleSessionRetryRequestAction action)
        {
            switch (action)
            {
                case BattleSessionRetryRequestAction.AcceptCurrentResponse:
                    State.ObserveDecision(false);
                    Completion.TrySetResult(_lastResponse);
                    Logger.Info(
                        $"{LogPrefix} disabled before the next retry request; "
                            + "accepting the still-open response"
                    );
                    return true;
                case BattleSessionRetryRequestAction.InvokeClose:
                    _closeTask = StartClose();
                    _closeTaskActive = true;
                    Logger.Info(
                        $"{LogPrefix} close request invoked; "
                            + $"taskStatus={_closeTask.Status}"
                    );
                    return false;
                case BattleSessionRetryRequestAction.InvokeStart:
                    StartRetry();
                    return false;
                default:
                    throw new InvalidOperationException(
                        $"Unexpected retry request action: {action}."
                    );
            }
        }

        private bool PollCloseTask()
        {
            switch (_closeTask.Status)
            {
                case UniTaskStatus.Pending:
                    return false;
                case UniTaskStatus.Canceled:
                    _closeTaskActive = false;
                    State.ObserveCanceled();
                    Completion.TrySetCanceled(RetryCancellationToken);
                    return true;
                case UniTaskStatus.Faulted:
                    _closeTaskActive = false;
                    State.ObserveFaulted();
                    try
                    {
                        _closeTask.GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        Logger.Error($"{LogPrefix} close request fault: {ex}");
                        Completion.TrySetException(
                            new Il2CppSystem.Exception(ex.Message)
                        );
                    }
                    return true;
                case UniTaskStatus.Succeeded:
                    _closeTask.GetAwaiter().GetResult();
                    _closeTaskActive = false;
                    _retryRequestFlow.OnCloseSucceeded();
                    ArmCooldown(_scheduledRetryMode, "start");
                    Logger.Info(
                        $"{LogPrefix} {_scheduledRetryMode} close completed; "
                            + "waiting the second cooldown before start"
                    );
                    return false;
                default:
                    throw new InvalidOperationException(
                        $"Unknown close UniTask status: {_closeTask.Status}."
                    );
            }
        }
    }

    private sealed class ExplorationOperation : Operation
    {
        private readonly IExplorationQuestAPIService _apiService;
        private readonly BattleSessionExplorationRetryMode _retryMode;
        private readonly string _source;

        public ExplorationOperation(
            IExplorationQuestAPIService apiService,
            BattleSessionExplorationRetryMode retryMode,
            string source,
            CancellationToken ct,
            CancellationToken retryCancellationToken,
            UniTask<BattleSessionStatusResponseEntity> initial
        )
            : base(initial, ct, retryCancellationToken)
        {
            _apiService = apiService;
            _retryMode = retryMode;
            _source = source;
        }

        private bool RequiresCloseBeforeStart =>
            BattleSessionExplorationRetryPolicy.RequiresCloseBeforeStart(_retryMode);

        private string Mode => BattleSessionExplorationRetryPolicy.GetLogName(_retryMode);

        protected override void StartRetry()
        {
            Current = _apiService.StartQuestAsync(RetryCancellationToken);
            Logger.Info(
                $"[F11][BattleAutoSL] {Mode} retry start task status={Current.Status}, "
                    + $"source={_source}"
            );
        }

        protected override UniTask<IFinishQuestResponseEntity> StartClose()
        {
            if (!RequiresCloseBeforeStart)
                return base.StartClose();

            var endRecord = new ExplorationBattleEndRecord { PlayTime = 0 };
            return _apiService.CloseQuestAsync(endRecord, RetryCancellationToken);
        }

        protected override bool HandleResponse(BattleSessionStatusResponseEntity response)
        {
            if (!Config.BattleSessionAutoSL.Value)
            {
                Logger.Info(
                    $"[F11][BattleAutoSL] disabled; accepting current {Mode} response, "
                        + $"source={_source}"
                );
                Completion.TrySetResult(response);
                return true;
            }

            BattleDropProbeReport report = BattleSessionDropProbe.Parse(response?.stage_detail);
            BattleSessionAutoSLStopMode stopMode =
                Config.BattleSessionAutoSLNormalStopMode.Value;
            BattleSessionDropRarity minimumRarity =
                Config.BattleSessionAutoSLNormalMinimumRarity.Value;
            BattleSessionNormalContentTypeFilter contentTypes =
                Config.BattleSessionAutoSLNormalContentTypes.Value;
            string normalExactTargets = Config.BattleSessionAutoSLNormalExactTargets.Value;
            BattleSessionDropEvaluation evaluation = EvaluateNormalDrops(
                report,
                stopMode,
                minimumRarity,
                contentTypes,
                normalExactTargets
            );
            LogAttempt(
                Mode,
                _source,
                State.RetryCount,
                response,
                report,
                evaluation,
                stopMode,
                minimumRarity,
                contentTypes,
                normalExactTargets
            );
            if (State.ObserveDecision(evaluation.ShouldRetry) == BattleSessionAutoSLTransition.Retry)
            {
                ScheduleRetry(Mode, closeBeforeStart: RequiresCloseBeforeStart);
                return false;
            }

            BattleSettlementPayloadTrace.CaptureAccepted(
                Mode,
                _source,
                State.RetryCount + 1,
                response,
                report.Items,
                evaluation.Targets
            );
            Completion.TrySetResult(response);
            return true;
        }
    }

    private sealed class DisasterOperation : Operation
    {
        private readonly IDisasterQuestAPIService _apiService;
        private readonly string _source;

        public DisasterOperation(
            IDisasterQuestAPIService apiService,
            string source,
            CancellationToken ct,
            CancellationToken retryCancellationToken,
            UniTask<BattleSessionStatusResponseEntity> initial
        )
            : base(initial, ct, retryCancellationToken)
        {
            _apiService = apiService;
            _source = source;
        }

        protected override void StartRetry()
        {
            Current = _apiService.StartQuestAsync(RetryCancellationToken);
            Logger.Info(
                $"[F11][BattleAutoSL] disaster retry task status={Current.Status}, "
                    + $"source={_source}"
            );
        }

        protected override UniTask<IFinishQuestResponseEntity> StartClose()
        {
            DisasterBattleEndRecord endRecord = new DisasterBattleEndRecord().Dummy;
            return _apiService.CloseQuestAsync(endRecord, RetryCancellationToken);
        }

        protected override bool HandleResponse(BattleSessionStatusResponseEntity response)
        {
            if (!Config.BattleSessionAutoSL.Value)
            {
                Logger.Info(
                    $"[F11][BattleAutoSL] disabled; accepting current disaster response, "
                        + $"source={_source}"
                );
                Completion.TrySetResult(response);
                return true;
            }

            BattleDropProbeReport report = BattleSessionDropProbe.Parse(response?.stage_detail);
            BattleSessionAutoSLStopMode stopMode =
                Config.BattleSessionAutoSLNormalStopMode.Value;
            BattleSessionDropRarity minimumRarity =
                Config.BattleSessionAutoSLNormalMinimumRarity.Value;
            BattleSessionNormalContentTypeFilter contentTypes =
                Config.BattleSessionAutoSLNormalContentTypes.Value;
            string normalExactTargets = Config.BattleSessionAutoSLNormalExactTargets.Value;
            BattleSessionDropEvaluation evaluation = EvaluateNormalDrops(
                report,
                stopMode,
                minimumRarity,
                contentTypes,
                normalExactTargets
            );
            LogAttempt(
                "disaster",
                _source,
                State.RetryCount,
                response,
                report,
                evaluation,
                stopMode,
                minimumRarity,
                contentTypes,
                normalExactTargets
            );
            if (State.ObserveDecision(evaluation.ShouldRetry) == BattleSessionAutoSLTransition.Retry)
            {
                ScheduleRetry("disaster", closeBeforeStart: true);
                return false;
            }

            BattleSettlementPayloadTrace.CaptureAccepted(
                "disaster",
                _source,
                State.RetryCount + 1,
                response,
                report.Items,
                evaluation.Targets
            );
            Completion.TrySetResult(response);
            return true;
        }
    }

    private sealed class NetherOperation : Operation
    {
        private readonly IExplorationQuestAPIService _apiService;
        private readonly NetherAPIService _netherApiService;
        private readonly string _source;

        protected override string LogPrefix => "[F11][NetherAutoSL]";

        public NetherOperation(
            IExplorationQuestAPIService apiService,
            NetherAPIService netherApiService,
            string source,
            CancellationToken ct,
            CancellationToken retryCancellationToken,
            UniTask<BattleSessionStatusResponseEntity> initial
        )
            : base(initial, ct, retryCancellationToken)
        {
            _apiService = apiService;
            _netherApiService = netherApiService;
            _source = source;
        }

        protected override void StartRetry()
        {
            Current = _apiService.StartQuestAsync(RetryCancellationToken);
            Logger.Info(
                $"{LogPrefix} retry task status={Current.Status}, source={_source}, "
                    + FormatLocation()
            );
        }

        protected override bool HandleResponse(BattleSessionStatusResponseEntity response)
        {
            if (!Config.BattleSessionAutoSL.Value)
            {
                Logger.Info($"{LogPrefix} disabled; accepting current response");
                Completion.TrySetResult(response);
                return true;
            }

            var param = _netherApiService?._param;
            if (param == null)
            {
                return AcceptWithoutNetherPolicy(response, CreateLocationBypass("missing-nether-param"));
            }
            if (param.FloorLevel < 1)
            {
                return AcceptWithoutNetherPolicy(response, CreateLocationBypass($"invalid-floor-level:{param.FloorLevel}"));
            }
            if (param.MNetherMapFloorId <= 0)
            {
                return AcceptWithoutNetherPolicy(response, CreateLocationBypass($"invalid-nether-map-floor-id:{param.MNetherMapFloorId}"));
            }

            NetherQuestScope questScope = NetherQuestScopeClassifier.Classify((int)param.QuestType);
            int minimumEquipmentRank = questScope == NetherQuestScope.Nether2
                ? Config.BattleSessionAutoSLNether2MinimumEquipmentRank.Value
                : Config.BattleSessionAutoSLNetherMinimumEquipmentRank.Value;

            if (!NetherFloorEncounterCatalog.TryGetRawFloorType(
                param.MNetherMapFloorId, out int rawFloorType, out string classificationError
            ))
            {
                return AcceptWithoutNetherPolicy(
                    response, CreateLocationBypass(classificationError), questScope, minimumEquipmentRank
                );
            }

            NetherRuntimeDecision runtimeDecision = NetherRuntimeDecisionEngine.Resolve(
                questScope,
                rawFloorType,
                param.FloorLevel,
                new NetherStrategySettings(
                    Config.BattleSessionAutoSLNetherBattleStrategy.Value,
                    Config.BattleSessionAutoSLNetherMiniBossStrategy.Value,
                    Config.BattleSessionAutoSLNetherBossStrategy.Value
                ),
                new NetherStrategySettings(
                    Config.BattleSessionAutoSLNether2BattleStrategy.Value,
                    Config.BattleSessionAutoSLNether2MiniBossStrategy.Value,
                    Config.BattleSessionAutoSLNether2BossStrategy.Value
                )
            );
            if (!runtimeDecision.RequiresDropEvaluation)
                return AcceptWithoutNetherPolicy(response, runtimeDecision, questScope, minimumEquipmentRank);

            NetherBattleDropProbeReport report = NetherBattleDropProbe.Parse(response?.stage_detail);
            bool equipmentOnly = Config.BattleSessionAutoSLNetherEquipmentOnly.Value;
            NetherWeaponTypeFilter weaponTypes = Config.BattleSessionAutoSLNetherWeaponTypes.Value;
            NetherPreserveMode preserveMode = Config.BattleSessionAutoSLNetherPreserveMode.Value;
            bool preserveConfigValid = NetherPreserveItemIdParser.TryParse(
                Config.BattleSessionAutoSLNetherPreserveItemIds.Value,
                out HashSet<long> preservedItemIds,
                out string preserveConfigError
            );

            IReadOnlyDictionary<long, NetherItemMasterInfo> masterItems = null;
            string masterError = string.Empty;
            bool requiresMasterItems = equipmentOnly || preservedItemIds.Count > 0;
            bool hasMasterItems = !requiresMasterItems
                || NetherItemMasterCatalog.TryGet(out masterItems, out masterError);
            NetherBattleDropEvaluation evaluation;
            if (!preserveConfigValid)
            {
                evaluation = NetherBattleAutoSLPolicy.Error(preserveConfigError);
            }
            else if (!hasMasterItems)
            {
                evaluation = NetherBattleAutoSLPolicy.Error(masterError);
            }
            else
            {
                evaluation = NetherBattleAutoSLPolicy.Evaluate(
                    report,
                    masterItems,
                    runtimeDecision.Target,
                    equipmentOnly,
                    preserveMode,
                    preservedItemIds,
                    weaponTypes,
                    minimumEquipmentRank,
                    questScope
                );
            }

            LogNetherAttempt(
                response,
                report,
                evaluation,
                evaluation.ShouldRetry ? "retry" : evaluation.Targets.Count > 0 ? "accept-target" : "accept-error",
                runtimeDecision.Reason,
                questScope,
                runtimeDecision.EncounterKind,
                runtimeDecision.RawFloorType,
                runtimeDecision.ConfigKey,
                runtimeDecision.StrategyText,
                runtimeDecision.StrategyDecision,
                equipmentOnly,
                minimumEquipmentRank,
                weaponTypes,
                preserveMode,
                preservedItemIds,
                Config.BattleSessionAutoSLNetherPreserveItemIds.Value,
                false
            );
            if (State.ObserveDecision(evaluation.ShouldRetry) == BattleSessionAutoSLTransition.Retry)
            {
                ScheduleRetry("nether");
                return false;
            }

            BattleSettlementPayloadTrace.CaptureAcceptedNether(
                _source,
                State.RetryCount + 1,
                response,
                report.AllItems,
                evaluation.Targets
            );
            Completion.TrySetResult(response);
            return true;
        }

        private void LogNetherAttempt(
            BattleSessionStatusResponseEntity response,
            NetherBattleDropProbeReport report,
            NetherBattleDropEvaluation evaluation,
            string decision,
            string strategyError,
            NetherQuestScope questScope,
            NetherEncounterKind encounterKind,
            int rawFloorType,
            string configKey,
            string strategyText,
            NetherFloorStrategyDecision strategyDecision,
            bool equipmentOnly,
            int minimumEquipmentRank,
            NetherWeaponTypeFilter weaponTypes,
            NetherPreserveMode preserveMode,
            HashSet<long> preservedItemIds,
            string rawPreserveItemIds,
            bool warning
        )
        {
            string message =
                $"{LogPrefix} attempt={State.RetryCount + 1}, retry={State.RetryCount}, "
                    + $"source={_source}, questId={response?.quest_id ?? 0}, "
                    + $"stageType={response?.stage_type ?? 0}, drops={report.DropCount}, "
                    + $"enemyDrops={report.EnemyDropCount}, targets={evaluation.Targets.Count}, "
                    + $"equipmentTargets={evaluation.EquipmentTargetCount}, "
                    + $"preserveTargets={evaluation.PreservedItemTargetCount}, "
                    + $"combinedMatched={evaluation.StopConditionMatched}, decision={decision}, "
                    + $"netherScope={questScope}, floorType={rawFloorType}, encounter={encounterKind}, configKey={configKey}, "
                    + $"strategy={strategyText}, selector={strategyDecision.Selector}, clause={strategyDecision.ClauseIndex}, "
                    + $"target={strategyDecision.Target}, strategyMatched={strategyDecision.Matched}, strategyError={strategyError}, "
                    + $"equipmentOnly={equipmentOnly}, minRank={minimumEquipmentRank}, weaponTypes={weaponTypes}, "
                    + $"preserveMode={preserveMode}, rawPreserveItemIds={rawPreserveItemIds}, "
                    + $"parsedPreserveItemIds={NetherPreserveItemIdParser.Format(preservedItemIds)}, "
                    + $"probeError={report.Error}, "
                    + $"policyError={evaluation.Error}, {FormatLocation()}";
            if (warning)
                Logger.Warn(message);
            else
                Logger.Info(message);
            Logger.Info($"{LogPrefix} allItems={report.FormatAllItems()}");
            Logger.Info($"{LogPrefix} enemyItems={report.FormatEnemyItems()}");
            Logger.Info($"{LogPrefix} targets={evaluation.FormatTargets()}");
        }

        private bool AcceptWithoutNetherPolicy(
            BattleSessionStatusResponseEntity response,
            NetherRuntimeDecision runtimeDecision,
            NetherQuestScope questScope = NetherQuestScope.Unknown,
            int minimumEquipmentRank = 0
        )
        {
            NetherBypassTraceInput trace = NetherBypassTraceInput.FromStageDetail(response?.stage_detail);
            var report = new NetherBattleDropProbeReport(
                trace.RootDrops, Array.Empty<BattleDropItem>(), trace.Error
            );
            var evaluation = new NetherBattleDropEvaluation(Array.Empty<NetherTargetDrop>(), false);
            string rawPreserveItemIds = Config.BattleSessionAutoSLNetherPreserveItemIds.Value;
            NetherWeaponTypeFilter weaponTypes = Config.BattleSessionAutoSLNetherWeaponTypes.Value;
            NetherPreserveMode preserveMode = Config.BattleSessionAutoSLNetherPreserveMode.Value;
            NetherAttemptLogContext logContext = new(rawPreserveItemIds, preserveMode, runtimeDecision);
            LogNetherAttempt(
                response, report, evaluation,
                runtimeDecision.Kind == NetherRuntimeDecisionKind.AcceptError ? "accept-error" : "accept-off",
                runtimeDecision.Reason, questScope, runtimeDecision.EncounterKind, runtimeDecision.RawFloorType,
                runtimeDecision.ConfigKey, runtimeDecision.StrategyText, runtimeDecision.StrategyDecision,
                Config.BattleSessionAutoSLNetherEquipmentOnly.Value,
                minimumEquipmentRank,
                weaponTypes,
                preserveMode,
                new HashSet<long>(),
                logContext.RawPreserveItemIds,
                logContext.Level == NetherAttemptLogLevel.Warning
            );
            BattleSettlementPayloadTrace.CaptureAcceptedNether(
                _source, State.RetryCount + 1, response, report.AllItems, evaluation.Targets
            );
            Completion.TrySetResult(response);
            return true;
        }

        private static NetherRuntimeDecision CreateLocationBypass(string reason) =>
            NetherRuntimeDecisionEngine.CreateBypass(reason);

        private string FormatLocation()
        {
            var param = _netherApiService?._param;
            if (param == null)
                return "netherLocation=missing";

            return $"questType={(int)param.QuestType}, netherId={param.MNetherId}, mapId={param.MNetherMapId}, "
                + $"mNetherMapFloorId={param.MNetherMapFloorId}, floorLevel={param.FloorLevel}, floorIndex={param.FloorIndex}";
        }
    }

    private static void LogAttempt(
        string mode,
        string source,
        int retryCount,
        BattleSessionStatusResponseEntity response,
        BattleDropProbeReport report,
        BattleSessionDropEvaluation evaluation,
        BattleSessionAutoSLStopMode stopMode,
        BattleSessionDropRarity minimumRarity,
        BattleSessionNormalContentTypeFilter contentTypes,
        string normalExactTargets
    )
    {
        string decision = evaluation.ShouldRetry
            ? "retry"
            : evaluation.Targets.Count > 0
                ? "accept-target"
                : "accept-error";
        string condition = BattleSessionAutoSLPolicy.DescribeNormalStopCondition(
            stopMode,
            minimumRarity,
            contentTypes,
            normalExactTargets
        );
        string matchedTargets = evaluation.MatchedTargetDetails.Count == 0
            ? "none"
            : string.Join("|", evaluation.MatchedTargetDetails);

        Logger.Info(
            $"[F11][BattleAutoSL] mode={mode}, source={source}, attempt={retryCount + 1}, "
                + $"retry={retryCount}, questId={response?.quest_id ?? 0}, "
                + $"rootDrops={report.RootDropCount}, drops={report.DropCount}, "
                + $"excludedInactive={report.ExcludedInactiveDropCount}, "
                + $"rare={report.RareDropCount}, "
                + $"targets={evaluation.Targets.Count}, decision={decision}, "
                + $"condition={condition}, matchedTargets={matchedTargets}, "
                + $"error={evaluation.Error}"
        );
        Logger.Info($"[F11][BattleAutoSL] items={report.FormatItemList()}");
    }

    private static BattleSessionDropEvaluation EvaluateNormalDrops(
        BattleDropProbeReport report,
        BattleSessionAutoSLStopMode stopMode,
        BattleSessionDropRarity minimumRarity,
        BattleSessionNormalContentTypeFilter contentTypes,
        string normalExactTargets
    )
    {
        NormalExactDropTargetParseResult parsed = NormalExactDropTargetParser.Parse(
            normalExactTargets
        );
        bool requiresFamilyMaster = false;
        foreach (NormalExactDropTarget target in parsed.Targets)
        {
            if (target.MatchMode == NormalDropTargetMatchMode.FamilyAtOrAbove)
            {
                requiresFamilyMaster = true;
                break;
            }
        }

        NormalEquipmentMasterIndex master = null;
        if (requiresFamilyMaster
            && !NormalEquipmentMasterCatalog.TryGet(out master, out string masterError))
        {
            return new BattleSessionDropEvaluation(
                Array.Empty<BattleDropItem>(),
                $"normal-family-master-unavailable:{masterError}"
            );
        }

        return BattleSessionAutoSLPolicy.EvaluateNormal(
            report,
            stopMode,
            minimumRarity,
            contentTypes,
            normalExactTargets,
            master
        );
    }

}
