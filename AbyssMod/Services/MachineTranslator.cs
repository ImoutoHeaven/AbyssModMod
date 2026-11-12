using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AbyssMod.Services;

/// <summary>
/// 机翻预处理：采用「平时收集 + 启动批翻」模式（非实时）。
///
/// <para>工作流程：</para>
/// <list type="number">
///   <item>游戏运行中，字典未命中的日文文本按"数字模板"归一化去重后记入待翻队列
///         <c>other/&lt;lang&gt;.pending.json</c>（格式 <c>{ "模板": "category" }</c>）。</item>
///   <item>每次启动时（以及会话中定期）后台调用本地翻译引擎，把待翻队列里还没翻的批量翻译，
///         按类别写入 <c>other/{category}/&lt;lang&gt;.json</c>，同时维护内存单一缓存字典。</item>
///   <item>显示时若命中机翻缓存（按模板匹配后填回数字）即返回中文，否则返回原文并继续收集。</item>
/// </list>
///
/// <para>机翻输出语言跟随 <c>Translation.Language</c>：
/// <c>zh_Hans</c> → 简体提示词与范例；<c>zh_Hant</c> → 繁体（台湾）提示词与范例。
/// 适用于 openai / claude 等 LLM 引擎。</para>
/// </summary>
public static class MachineTranslator
{
    private static bool _initialized;
    private static string _otherDir;         // translations/other/
    private static string _pendingPath;      // translations/other/<lang>.pending.json
    private static string _language;

    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly HttpClient _scriptHttp = new() { Timeout = TimeSpan.FromSeconds(120) };

    /// <summary>模板（已数字占位）-> 译文模板。内存单一查找字典。</summary>
    private static readonly ConcurrentDictionary<string, string> _cache = new();

    /// <summary>UI 专用 v1 上下文缓存；旧的 source-only 缓存不会进入此命名空间。</summary>
    private static ContextualMachineTranslationStore _uiCache = new();
    private static string _uiCachePath;

    /// <summary>待翻译模板及其重试状态。</summary>
    private static readonly TranslationQueue _pending = new();
    private static readonly NovelScriptSceneCoalescer _novelScriptScenes = new();
    private static NovelScriptRetryRegistry _novelScriptRetries = new();
    private static string _novelScriptRetryPath;
    private const int NovelScriptCoalesceDelayMs = 500;
    private static readonly SemaphoreSlim _queueSignal = new(0);
    private static readonly RequestStartRateLimiter _requestRateLimiter = new();
    private static readonly RequestInFlightGate _inFlightGate = new();
    private static readonly ScriptAttemptCoordinator _scriptCoordinator = new(_inFlightGate, _pending);
    private static readonly TimeSpan ScriptUrgentPreemptGracePeriod = TimeSpan.FromSeconds(3);
    private static readonly object _pendingFileLock = new();
    private static readonly MachineTranslationLogCounters _logCounters = new();

    private static int _cacheDirty;
    private const int SaveCacheEvery    = 10;

    // ──────────────────────────────────────────────────
    // 初始化
    // ──────────────────────────────────────────────────

    /// <summary>
    /// 初始化：加载缓存与待翻队列，并启动后台批翻循环。
    /// <paramref name="otherDir"/> 即 translations/other 目录。
    /// </summary>
    public static void Initialize(string otherDir, string language)
    {
        if (_initialized)
            return;
        _initialized = true;
        _otherDir    = otherDir;
        _language    = language;

        try
        {
            _http.Timeout = TimeSpan.FromSeconds(Math.Max(5, Config.MTTimeout.Value));
            _scriptHttp.Timeout = TimeSpan.FromSeconds(Math.Max(120, Config.MTTimeout.Value));
        }
        catch { }

        Directory.CreateDirectory(otherDir);
        _pendingPath = Path.Combine(otherDir, $"{language}.pending.json");
        _novelScriptRetryPath = Path.Combine(otherDir, $"{language}.script-retry.json");
        _uiCachePath = Path.Combine(
            otherDir,
            TranslationPaths.UiTexts,
            $"{language}.contextual.v{ContextualMachineTranslationProtocol.CurrentVersion}.json"
        );

        LoadAllCaches();   // 扫描 other/* 子目录，全量载入
        LoadContextualUiCache();
        PruneGraduatedKeys(); // 移除已被 add-on/ 收录的重复 key
        LoadPending();
        LoadNovelScriptRetries();

        Task.Run(TranslationLoop);
        Task.Run(PeriodicQueueLoop);

        var langLabel = IsTraditional ? "zh_Hant (繁體)" : "zh_Hans (簡體)";
        Logger.Info(
            $"MachineTranslator (event queue mode) initialized. Enabled={Config.MTEnabled.Value}, "
                + $"language={langLabel}, cached={_cache.Count}, uiCached={_uiCache.Count}, "
                + $"pending={_pending.Count}, scriptRetries={_novelScriptRetries.Count}"
        );
    }

    /// <summary>
    /// 重新从磁盘加载 other/ 缓存（CDN 同步完成后调用）。
    /// </summary>
    public static void ReloadFromDisk()
    {
        if (!_initialized)
            return;

        _cache.Clear();
        LoadAllCaches();
        LoadContextualUiCache();
        PruneGraduatedKeys();
        Logger.Info(
            $"MachineTranslator reloaded from disk. cached={_cache.Count}, "
                + $"uiCached={_uiCache.Count}"
        );
    }

    public static void WakeQueue()
    {
        if (!_initialized)
            return;

        if (EnqueuePeriodicPending() == 0 && _pending.HasQueuedWork)
            _queueSignal.Release();
    }

    // ──────────────────────────────────────────────────
    // 公开接口
    // ──────────────────────────────────────────────────

    /// <summary>
    /// 在 TMP set_text 拦截点调用：命中机翻缓存返回中文，否则将日文候选加入事件队列。
    /// </summary>
    public static string Handle(string category, string text)
    {
        if (!Config.Translation.Value || !_initialized || string.IsNullOrEmpty(text))
            return text;
        // 角色名不机翻：片假名音译不可靠，仅由 TextTranslator 收集 raw 供人工翻译后补入 names。
        if (category == TextClassifier.Name)
            return text;
        if (!MachineTranslationTextProtection.HasKana(text))
            return text;

        var (template, numbers) = MachineTranslationTemplate.Normalize(text);

        if (_cache.TryGetValue(template, out var tt))
        {
            var filled = MachineTranslationTemplate.Fill(tt, numbers);
            if (filled != null)
                return filled;
        }

        if (!Config.MTEnabled.Value)
            return text;

        var priority = category == TextClassifier.Dialogue || category == TranslationPaths.Titles
            ? TranslationPriority.Urgent
            : TranslationPriority.Foreground;
        if (_pending.Enqueue(
                template,
                category,
                priority,
                isCompleted: () => _cache.ContainsKey(template)
            ))
        {
            _logCounters.RecordEventEnqueued();
            _queueSignal.Release();
            SavePending();
        }

        return text;
    }

    /// <summary>
    /// UI 专用入口。缓存和队列均以 Transform 路径 + 数字模板为键，不读取旧扁平缓存。
    /// </summary>
    public static string HandleUi(string transformPath, string category, string text)
    {
        if (
            !Config.Translation.Value
            || !_initialized
            || string.IsNullOrEmpty(transformPath)
            || string.IsNullOrEmpty(text)
        )
            return text;
        if (category == TextClassifier.Name || !MachineTranslationTextProtection.HasKana(text))
            return text;

        var (template, numbers) = MachineTranslationTemplate.Normalize(text);
        if (_uiCache.TryGet(transformPath, template, out var cached))
        {
            var filled = MachineTranslationTemplate.Fill(cached, numbers);
            if (filled != null)
                return filled;
        }

        if (!Config.MTEnabled.Value)
            return text;

        if (
            _pending.EnqueueContextual(
                transformPath,
                template,
                TranslationPaths.UiTexts,
                foreground: true
            )
        )
        {
            _logCounters.RecordEventEnqueued();
            _queueSignal.Release();
            SavePending();
        }

        return text;
    }

    /// <summary>
    /// 查询已完成的机翻缓存，但绝不把文本加入待翻队列。
    /// 用于在当前界面的完整原句已显示完后安全刷新显示。
    /// </summary>
    public static bool TryGetCachedTranslation(string text, out string translated)
    {
        translated = null;
        if (!_initialized || string.IsNullOrEmpty(text))
            return false;

        var (template, numbers) = MachineTranslationTemplate.Normalize(text);
        if (!_cache.TryGetValue(template, out var cached))
            return false;

        translated = MachineTranslationTemplate.Fill(cached, numbers);
        return !string.IsNullOrEmpty(translated);
    }

    internal static void PreloadNovelScene(
        string sceneId,
        NovelScenarioSnapshot scene,
        IEnumerable<string> candidates
    )
    {
        var candidateList = candidates?
            .Where(text => !string.IsNullOrWhiteSpace(text)
                && MachineTranslationTextProtection.HasKana(text))
            .Distinct(StringComparer.Ordinal)
            .ToList() ?? new List<string>();

        bool shouldCoalesce = candidateList.Count > 0
            && !string.IsNullOrEmpty(sceneId)
            && NovelScriptTranslationProtocol.CanUse(
                Config.MTNovelMode.Value,
                Config.MTEngine.Value,
                scene?.IsComplete == true
            );
        if (!shouldCoalesce)
        {
            PrepareNovelScene(sceneId, scene, candidateList);
            return;
        }

        int generation = _novelScriptScenes.Submit(
            sceneId,
            scene,
            candidateList,
            out int selectedRows
        );
        Logger.Info(
            $"[NovelScriptMT] coalesce-wait scene={sceneId} generation={generation} "
                + $"incomingRows={scene.Rows.Count} selectedRows={selectedRows} "
                + $"delayMs={NovelScriptCoalesceDelayMs}"
        );
        _ = Task.Run(async () =>
        {
            await Task.Delay(NovelScriptCoalesceDelayMs);
            if (!_novelScriptScenes.TryTake(sceneId, generation, out var work) || work == null)
                return;

            Logger.Info(
                $"[NovelScriptMT] coalesce-dispatch scene={sceneId} generation={generation} "
                    + $"rows={work.Scene.Rows.Count} candidates={work.Candidates.Count}"
            );
            try
            {
                PrepareNovelScene(sceneId, work.Scene, work.Candidates);
            }
            catch (Exception e)
            {
                MarkNovelScriptRetry(sceneId);
                int queued = PreloadNovelCandidates(work.Candidates);
                Logger.Warn(
                    $"[NovelScriptMT] coalesce-dispatch-failed scene={sceneId} "
                        + $"error={e.Message} fallbackQueued={queued}"
                );
            }
        });
    }

    private static int PrepareNovelScene(
        string sceneId,
        NovelScenarioSnapshot scene,
        IReadOnlyList<string> candidateList
    )
    {

        if (!Config.Translation.Value
            || !Config.MTEnabled.Value
            || !_initialized
            || candidateList.Count == 0)
        {
            if (candidateList.Count == 0
                && scene?.IsComplete == true
                && !string.IsNullOrEmpty(sceneId))
                CompleteNovelScriptRetry(sceneId);
            string reason = !Config.Translation.Value
                ? "translation-disabled"
                : !Config.MTEnabled.Value
                    ? "mt-disabled"
                    : !_initialized
                        ? "translator-not-ready"
                        : "no-candidates";
            Logger.Info(
                $"[NovelScriptMT] no-request scene={sceneId ?? "<none>"} reason={reason} "
                    + $"candidates={candidateList.Count}"
            );
            return 0;
        }

        if (!NovelScriptTranslationProtocol.CanUse(
                Config.MTNovelMode.Value,
                Config.MTEngine.Value,
                scene?.IsComplete == true
            )
            || string.IsNullOrEmpty(sceneId))
        {
            string engine = (Config.MTEngine.Value ?? "openai").Trim().ToLowerInvariant();
            string reason = string.IsNullOrEmpty(sceneId)
                ? "missing-scene-id"
                : Config.MTNovelMode.Value != NovelMachineTranslationMode.Script
                    ? "sentence-mode"
                    : scene?.IsComplete != true
                        ? "incomplete-scene"
                        : $"unsupported-engine:{engine}";
            if (!string.IsNullOrEmpty(sceneId)
                && Config.MTNovelMode.Value == NovelMachineTranslationMode.Script)
                MarkNovelScriptRetry(sceneId);
            int sentenceQueued = PreloadNovelCandidates(candidateList);
            Logger.Info(
                $"[NovelScriptMT] sentence-fallback scene={sceneId ?? "<none>"} reason={reason} "
                    + $"candidates={candidateList.Count} queued={sentenceQueued}"
            );
            return sentenceQueued;
        }

        var reservedTemplates = new HashSet<string>(StringComparer.Ordinal);
        var targets = new List<NovelScriptTranslationTarget>();
        int cached = 0;
        int pending = 0;
        int reclaimedPending = 0;
        int cachedOverrides = 0;
        int reservedElsewhere = 0;
        int normalizedDuplicates = 0;
        bool retryPriority = _novelScriptRetries.Contains(sceneId);
        if (!retryPriority)
        {
            retryPriority = candidateList.Any(source =>
            {
                var (template, _) = MachineTranslationTemplate.Normalize(source);
                return _pending.IsPeriodicOnly(template);
            });
            if (retryPriority)
                MarkNovelScriptRetry(sceneId);
        }
        foreach (string source in candidateList)
        {
            var (template, _) = MachineTranslationTemplate.Normalize(source);
            if (reservedTemplates.Contains(template))
            {
                targets.Add(new NovelScriptTranslationTarget(source, template));
                normalizedDuplicates++;
                continue;
            }

            bool cachedTemplate = _cache.ContainsKey(template);
            if (retryPriority && cachedTemplate)
                cachedOverrides++;
            if (_pending.TryReserve(
                    template,
                    () => !retryPriority && _cache.ContainsKey(template),
                    out var status
                ))
            {
                reservedTemplates.Add(template);
                targets.Add(new NovelScriptTranslationTarget(source, template));
                if (status == TranslationReservationStatus.ReservedFromPending)
                    reclaimedPending++;
                continue;
            }

            switch (status)
            {
                case TranslationReservationStatus.AlreadyCached:
                    cached++;
                    break;
                case TranslationReservationStatus.AlreadyPending:
                    pending++;
                    break;
                case TranslationReservationStatus.AlreadyReserved:
                    reservedElsewhere++;
                    break;
            }
        }
        if (reclaimedPending > 0)
            SavePending();

        var reservationScope = new TranslationReservationScope(_pending, reservedTemplates);
        IReadOnlyList<NovelScriptBatchPlan> plans;
        try
        {
            plans = NovelScriptTranslationBatch.CreateBatches(sceneId, scene, targets);
        }
        catch (Exception e)
        {
            reservationScope.Dispose();
            MarkNovelScriptRetry(sceneId);
            int sentenceQueued = PreloadNovelCandidates(candidateList);
            Logger.Warn(
                $"[NovelScriptMT] prepare-failed scene={sceneId} error={e.Message} "
                    + $"fallbackQueued={sentenceQueued}"
            );
            return sentenceQueued;
        }

        int totalTargets = plans.Sum(plan => plan.Batch.TargetCount);
        int totalPromptChars = plans.Sum(plan => plan.Batch.Prompt.Length);
        Logger.Info(
            $"[NovelScriptMT] prepared scene={sceneId} rows={scene.Rows.Count} "
                + $"candidates={candidateList.Count} targets={totalTargets} batches={plans.Count} "
                + $"cached={cached} pending={pending} reclaimedPending={reclaimedPending} "
                + $"cachedOverrides={cachedOverrides} retryPriority={retryPriority} "
                + $"reservedElsewhere={reservedElsewhere} "
                + $"normalizedDuplicates={normalizedDuplicates} promptChars={totalPromptChars}"
        );
        if (totalTargets == 0)
        {
            reservationScope.Dispose();
            Logger.Info(
                $"[NovelScriptMT] no-request scene={sceneId} reason=no-new-targets "
                    + $"cached={cached} pending={pending} reclaimedPending={reclaimedPending} "
                    + $"cachedOverrides={cachedOverrides} retryPriority={retryPriority} "
                    + $"reservedElsewhere={reservedElsewhere}"
            );
            return 0;
        }

        _ = Task.Run(() => TranslateNovelScriptSceneAsync(
            sceneId,
            plans,
            reservationScope,
            retryPriority,
            retryPriority && pending == 0 && reservedElsewhere == 0
        ));
        Logger.Info(
            $"[NovelScriptMT] scheduled scene={sceneId} targets={totalTargets} "
                + $"batches={plans.Count} promptChars={totalPromptChars} "
                + $"maxAttempts={NovelScriptTranslationProtocol.GetMaximumAttempts(Config.MTRetryCount.Value)}"
        );
        return totalTargets;
    }

    public static int PreloadNovelCandidates(IEnumerable<string> candidates)
    {
        if (!Config.Translation.Value
            || !Config.MTEnabled.Value
            || !_initialized
            || candidates == null)
            return 0;

        int queued = 0;
        foreach (string text in candidates)
        {
            if (string.IsNullOrWhiteSpace(text)
                || !MachineTranslationTextProtection.HasKana(text))
                continue;

            var (template, _) = MachineTranslationTemplate.Normalize(text);
            if (_pending.Enqueue(
                    template,
                    TextClassifier.Dialogue,
                    TranslationPriority.Novel,
                    isCompleted: () => _cache.ContainsKey(template)
                ))
                queued++;
        }

        if (queued > 0)
        {
            _queueSignal.Release();
            SavePending();
        }

        return queued;
    }

    private static async Task TranslateNovelScriptSceneAsync(
        string sceneId,
        IReadOnlyList<NovelScriptBatchPlan> plans,
        TranslationReservationScope reservationScope,
        bool retryPriority,
        bool clearRetryMarkerOnSuccess
    )
    {
        bool allSucceeded = true;
        using (reservationScope)
        {
            for (int index = 0; index < plans.Count; index++)
            {
                if (!_initialized || !Config.MTEnabled.Value)
                {
                    allSucceeded = false;
                    break;
                }

                var (succeeded, fallbackReason) = await TranslateNovelScriptChunkAsync(
                    sceneId,
                    index + 1,
                    plans.Count,
                    plans[index],
                    reservationScope
                );
                if (!succeeded)
                {
                    allSucceeded = false;
                    if (_initialized
                        && Config.MTEnabled.Value
                        && (fallbackReason is "request-exception" or "empty-response" or "preempted-by-urgent")
                        && index + 1 < plans.Count)
                    {
                        for (int rest = index + 1; rest < plans.Count; rest++)
                        {
                            reservationScope.Release(plans[rest].ReservedTemplates);
                            int restQueued = PreloadNovelCandidates(plans[rest].FallbackCandidates);
                            Logger.Info(
                                $"[NovelScriptMT] sentence-fallback scene={sceneId} "
                                    + $"chunk={rest + 1}/{plans.Count} reason=upstream-chunk-{fallbackReason} "
                                    + $"candidates={plans[rest].FallbackCandidates.Count} queued={restQueued}"
                            );
                        }
                        break;
                    }
                }
            }

            if (allSucceeded && clearRetryMarkerOnSuccess)
            {
                CompleteNovelScriptRetry(sceneId);
                Logger.Info($"[NovelScriptMT] retry-marker-cleared scene={sceneId}");
            }
            else if (allSucceeded && retryPriority && !clearRetryMarkerOnSuccess)
            {
                Logger.Info(
                    $"[NovelScriptMT] script-retry retained scene={sceneId} "
                        + "reason=incomplete-target-coverage"
                );
            }
        }
    }

    private static async Task<(bool Succeeded, string FallbackReason)> TranslateNovelScriptChunkAsync(
        string sceneId,
        int chunkIndex,
        int chunkCount,
        NovelScriptBatchPlan plan,
        TranslationReservationScope reservationScope
    )
    {
        var batch = plan.Batch;
        bool succeeded = false;
        string fallbackReason = "request-failed";
        int attempts = 0;
        int maximumAttempts = NovelScriptTranslationProtocol.GetMaximumAttempts(
            Config.MTRetryCount.Value
        );
        try
        {
            var result = await _scriptCoordinator.ExecuteBatchWithRetriesAsync(
                batch,
                maximumAttempts,
                static () => Config.MTRequestMaxInFlight.Value,
                ScriptUrgentPreemptGracePeriod,
                static () => _initialized && Config.MTEnabled.Value,
                sendPromptAsync: async (attempt, requestPrompt, ct) =>
                {
                    var delay = _requestRateLimiter.ReserveDelay(
                        DateTime.UtcNow,
                        Math.Max(1, Config.MTRequestPerSecond.Value)
                    );
                    if (delay > TimeSpan.Zero)
                        await Task.Delay(delay, ct);
                    if (!_initialized || !Config.MTEnabled.Value)
                        return null;

                    Logger.Info(
                        $"[NovelScriptMT] request-start scene={sceneId} "
                            + $"chunk={chunkIndex}/{chunkCount} attempt={attempt}/{maximumAttempts} "
                            + $"targets={batch.TargetCount} promptChars={requestPrompt.Length} "
                            + $"engine={Config.MTEngine.Value}"
                    );
                    string response = await TranslateNovelScriptRequest(
                        requestPrompt,
                        batch.TargetCount,
                        ct
                    );
                    Logger.Info(
                        $"[NovelScriptMT] response scene={sceneId} chunk={chunkIndex}/{chunkCount} "
                            + $"attempt={attempt}/{maximumAttempts} chars={response?.Length ?? 0}"
                    );
                    return response;
                },
                tryCommitTranslations: (attempt, translations) =>
                {
                    if (!WriteToCategoryFile(TextClassifier.Dialogue, translations))
                    {
                        Logger.Warn(
                            $"[NovelScriptMT] persist-failed scene={sceneId} "
                                + $"chunk={chunkIndex}/{chunkCount} attempt={attempt}/{maximumAttempts} "
                                + $"translations={translations.Count}"
                        );
                        return false;
                    }

                    foreach (var pair in translations)
                    {
                        _cache[pair.Key] = pair.Value;
                        _pending.CompleteCached(pair.Key);
                        _logCounters.RecordTranslated();
                    }
                    SavePending();
                    Logger.Info(
                        $"[NovelScriptMT] completed scene={sceneId} "
                            + $"chunk={chunkIndex}/{chunkCount} attempt={attempt}/{maximumAttempts} "
                            + $"translated={translations.Count} persisted=true"
                    );
                    return true;
                },
                onRetryScheduled: (attempt, preempted, reason) =>
                {
                    int retryDelayMs = preempted ? 250 : attempt * 1000;
                    Logger.Info(
                        $"[NovelScriptMT] retry scene={sceneId} chunk={chunkIndex}/{chunkCount} "
                            + $"nextAttempt={attempt + 1}/{maximumAttempts} "
                            + $"reason={reason} delayMs={retryDelayMs}"
                    );
                    return retryDelayMs;
                },
                onRejected: (attempt, rejectionReason) =>
                    Logger.Warn(
                        $"[NovelScriptMT] response-rejected scene={sceneId} "
                            + $"chunk={chunkIndex}/{chunkCount} attempt={attempt}/{maximumAttempts} "
                            + $"targets={batch.TargetCount} reason={rejectionReason}"
                    ),
                onRequestException: (attempt, ex) =>
                    Logger.Warn(
                        $"[NovelScriptMT] request-failed scene={sceneId} "
                            + $"chunk={chunkIndex}/{chunkCount} attempt={attempt}/{maximumAttempts} "
                            + $"error={ex.Message}"
                    ),
                onPreempted: attempt =>
                    Logger.Info(
                        $"[NovelScriptMT] preempted-for-urgent scene={sceneId} "
                            + $"chunk={chunkIndex}/{chunkCount} attempt={attempt}/{maximumAttempts}"
                    )
            );

            succeeded = result.Succeeded;
            fallbackReason = result.FallbackReason;
            attempts = result.Attempts;
            if (fallbackReason == "cancelled")
            {
                Logger.Info(
                    $"[NovelScriptMT] cancelled scene={sceneId} chunk={chunkIndex}/{chunkCount} "
                        + $"stage=request-slot initialized={_initialized} enabled={Config.MTEnabled.Value}"
                );
                return (false, "cancelled");
            }
        }
        finally
        {
            reservationScope.Release(plan.ReservedTemplates);
        }

        if (!succeeded && _initialized && Config.MTEnabled.Value)
        {
            MarkNovelScriptRetry(sceneId);
            int queued = PreloadNovelCandidates(plan.FallbackCandidates);
            Logger.Info(
                $"[NovelScriptMT] sentence-fallback scene={sceneId} "
                    + $"chunk={chunkIndex}/{chunkCount} reason={fallbackReason} "
                    + $"attempts={attempts}/{maximumAttempts} "
                    + $"candidates={plan.FallbackCandidates.Count} queued={queued}"
            );
        }

        return (succeeded, fallbackReason);
    }

    /// <summary>立即保存缓存与待翻队列（退出时调用）。</summary>
    public static void Save()
    {
        SaveAllCaches();
        SaveContextualUiCache();
        SavePending();
    }

    // ──────────────────────────────────────────────────
    // 后台队列调度
    // ──────────────────────────────────────────────────

    private static async Task TranslationLoop()
    {
        while (_initialized)
        {
            try
            {
                await _queueSignal.WaitAsync();
                await DispatchQueuedTranslations();
            }
            catch (Exception e)
            {
                Logger.Error($"MT queue error: {e.Message}");
            }
        }
    }

    private static async Task PeriodicQueueLoop()
    {
        await Task.Delay(3000);
        while (_initialized)
        {
            _logCounters.RecordPeriodicEnqueued(EnqueuePeriodicPending());
            LogTranslationStats();
            await Task.Delay(TranslatePeriod);
        }
    }

    private static async Task DispatchQueuedTranslations()
    {
        while (_initialized && Config.MTEnabled.Value && _pending.HasQueuedWork)
        {
            if (_scriptCoordinator.ShouldDeferNonUrgentDispatch)
            {
                await Task.Delay(25);
                continue;
            }

            while (_initialized
                   && !_inFlightGate.TryAcquire(Math.Max(1, Config.MTRequestMaxInFlight.Value)))
                await Task.Delay(10);

            if (!_initialized || !Config.MTEnabled.Value)
            {
                _inFlightGate.Release();
                return;
            }

            if (_scriptCoordinator.ShouldDeferNonUrgentDispatch)
            {
                _inFlightGate.Release();
                await Task.Delay(25);
                continue;
            }

            if (!_pending.TryDequeue(out var job))
            {
                _inFlightGate.Release();
                continue;
            }

            bool contextual = !string.IsNullOrEmpty(job.ContextPath);
            bool alreadyCached = contextual
                ? _uiCache.TryGet(job.ContextPath, job.Template, out _)
                : _cache.ContainsKey(job.Template);
            if (alreadyCached)
            {
                _pending.CompleteSuccess(job);
                _inFlightGate.Release();
                SavePending();
                continue;
            }

            var delay = _requestRateLimiter.ReserveDelay(
                DateTime.UtcNow,
                Math.Max(1, Config.MTRequestPerSecond.Value)
            );
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay);

            if (!_initialized || !Config.MTEnabled.Value)
            {
                _pending.Release(job);
                _inFlightGate.Release();
                return;
            }

            _ = TranslateQueuedAsync(job);
        }
    }

    private static async Task TranslateQueuedAsync(TranslationJob job)
    {
        try
        {
            bool contextual = !string.IsNullOrEmpty(job.ContextPath);
            bool alreadyCached = contextual
                ? _uiCache.TryGet(job.ContextPath, job.Template, out _)
                : _cache.ContainsKey(job.Template);
            if (alreadyCached)
            {
                _pending.CompleteSuccess(job);
                SavePending();
                return;
            }

            var translated = await TranslateAsync(job.Template, job.ContextPath);
            if (!string.IsNullOrEmpty(translated))
            {
                if (contextual)
                {
                    _uiCache.Set(job.ContextPath, job.Template, translated);
                    SaveContextualUiCache();
                }
                else if (!_cache.ContainsKey(job.Template))
                {
                    if (!WriteToCategoryFile(job.Category, job.Template, translated))
                    {
                        CompleteQueuedFailure(job);
                        return;
                    }
                    _cache[job.Template] = translated;
                }

                _pending.CompleteSuccess(job);
                if (Interlocked.Increment(ref _cacheDirty) % SaveCacheEvery == 0)
                    SaveAllCaches();

                SavePending();
                _logCounters.RecordTranslated();
                return;
            }

            CompleteQueuedFailure(job);
        }
        catch (Exception e)
        {
            Logger.Warn($"MT queued request failed: {e.Message}");
            CompleteQueuedFailure(job);
        }
        finally
        {
            _inFlightGate.Release();
        }
    }

    private static void CompleteQueuedFailure(TranslationJob job)
    {
        var retry = _pending.CompleteFailure(job, Math.Max(0, Config.MTRetryCount.Value));
        if (retry == TranslationFailureDisposition.FastRetry)
        {
            _logCounters.RecordFastRetry();
            _queueSignal.Release();
        }
        else
            _logCounters.RecordPeriodicOnlyRetry();
        SavePending();
    }

    private static TimeSpan TranslatePeriod =>
        TimeSpan.FromSeconds(Math.Max(1, Config.MTTranslatePeriod.Value));

    private static int EnqueuePeriodicPending()
    {
        var queued = _pending.EnqueuePeriodicPending();
        for (var i = 0; i < queued; i++)
            _queueSignal.Release();
        return queued;
    }

    private static void LogTranslationStats()
    {
        var stats = _logCounters.Drain(_pending.Count);
        if (!stats.HasActivity && stats.Pending == 0)
            return;

        Logger.Info(
            $"MT translate: pending={stats.Pending}, eventQueued={stats.EventEnqueued}, "
            + $"periodicQueued={stats.PeriodicEnqueued}, translated={stats.Translated}, "
            + $"fastRetries={stats.FastRetries}, periodicOnlyRetries={stats.PeriodicOnlyRetries}, "
                + $"cache={_cache.Count}, uiCache={_uiCache.Count}"
        );
    }

    // ──────────────────────────────────────────────────
    // 分类别文件 I/O
    // ──────────────────────────────────────────────────

    private static readonly object _fileLock = new();

    private static string CategoryCachePath(string category) =>
        Path.Combine(_otherDir, category, $"{_language}.json");

    /// <summary>
    /// 把单条译文追加写入对应类别的缓存文件（线程安全）。
    /// </summary>
    private static bool WriteToCategoryFile(string category, string template, string translated) =>
        WriteToCategoryFile(
            category,
            new Dictionary<string, string>(StringComparer.Ordinal) { [template] = translated }
        );

    private static bool WriteToCategoryFile(
        string category,
        IReadOnlyDictionary<string, string> translations
    )
    {
        var path = CategoryCachePath(category);
        lock (_fileLock)
        {
            try
            {
                Dictionary<string, string> dict;
                if (File.Exists(path))
                {
                    var raw = File.ReadAllText(path, Utf8NoBom);
                    dict = JsonSerializer.Deserialize<Dictionary<string, string>>(raw)
                           ?? new Dictionary<string, string>();
                }
                else
                {
                    dict = new Dictionary<string, string>();
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                }
                foreach (var pair in translations)
                    dict[pair.Key] = pair.Value;
                return WriteJson(path, dict);
            }
            catch (Exception e)
            {
                Logger.Warn($"WriteToCategoryFile failed ({category}): {e.Message}");
                return false;
            }
        }
    }

    /// <summary>
    /// 启动时扫描 other/* 所有子目录的缓存文件，全量载入 _cache。
    /// 同时兼容旧版单文件 other/&lt;lang&gt;.json。
    /// </summary>
    private static void LoadAllCaches()
    {
        // 旧版单文件兼容
        var legacySingle = Path.Combine(_otherDir, $"{_language}.json");
        if (File.Exists(legacySingle))
        {
            LoadCacheFile(legacySingle, "(legacy)");
        }

        // 新版 other/{category}/<lang>.json
        if (!Directory.Exists(_otherDir))
            return;

        foreach (var subDir in Directory.GetDirectories(_otherDir))
        {
            if (
                string.Equals(
                    Path.GetFileName(subDir),
                    TranslationPaths.UiTexts,
                    StringComparison.Ordinal
                )
            )
                continue;

            var catFile = Path.Combine(subDir, $"{_language}.json");
            if (File.Exists(catFile))
            {
                var catName = Path.GetFileName(subDir);
                LoadCacheFile(catFile, catName);
            }
        }
    }

    private static void LoadContextualUiCache()
    {
        _uiCache = new ContextualMachineTranslationStore();
        if (string.IsNullOrEmpty(_uiCachePath) || !File.Exists(_uiCachePath))
            return;

        try
        {
            string json = File.ReadAllText(_uiCachePath, Utf8NoBom);
            if (ContextualMachineTranslationStore.TryDeserialize(json, out var loaded))
            {
                _uiCache = loaded;
                Logger.Info($"Contextual UI MT cache loaded: {_uiCache.Count} entries");
            }
            else
            {
                Logger.Warn(
                    "Contextual UI MT cache has an unsupported schema and was ignored."
                );
            }
        }
        catch (Exception e)
        {
            Logger.Warn($"Load contextual UI MT cache failed: {e.Message}");
        }
    }

    private static readonly object _uiCacheFileLock = new();

    private static void SaveContextualUiCache()
    {
        if (string.IsNullOrEmpty(_uiCachePath))
            return;

        lock (_uiCacheFileLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_uiCachePath)!);
                File.WriteAllText(_uiCachePath, _uiCache.Serialize(), Utf8NoBom);
            }
            catch (Exception e)
            {
                Logger.Warn($"Save contextual UI MT cache failed: {e.Message}");
            }
        }
    }

    /// <summary>
    /// 啟動清理：掃描 add-on/{category}/lang.json，
    /// 把 other/{category}/lang.json 中已被 add-on 收錄的 key 移除。
    /// 讓 other/ 只保留「尚未人工校對」的機翻條目。
    /// </summary>
    private static void PruneGraduatedKeys()
    {
        // add-on 目錄：other/ 的兄弟目錄
        var addOnDir = Path.Combine(Path.GetDirectoryName(_otherDir)!, TranslationPaths.AddOn);
        if (!Directory.Exists(addOnDir) || !Directory.Exists(_otherDir))
            return;

        int totalPruned = 0;

        foreach (var otherSubDir in Directory.GetDirectories(_otherDir))
        {
            var category  = Path.GetFileName(otherSubDir);
            var otherFile = Path.Combine(otherSubDir, $"{_language}.json");
            if (!File.Exists(otherFile))
                continue;

            // 對應的 add-on/{category}/lang.json
            var addOnFile = Path.Combine(addOnDir, category, $"{_language}.json");
            if (!File.Exists(addOnFile))
                continue;

            try
            {
                var otherRaw  = File.ReadAllText(otherFile, Utf8NoBom);
                var addOnRaw  = File.ReadAllText(addOnFile, Utf8NoBom);
                var otherDict = JsonSerializer.Deserialize<Dictionary<string, string>>(otherRaw) ?? new();
                var addOnDict = JsonSerializer.Deserialize<Dictionary<string, string>>(addOnRaw) ?? new();

                int before = otherDict.Count;
                foreach (var key in addOnDict.Keys)
                {
                    if (otherDict.Remove(key))
                        _cache.TryRemove(key, out _); // 同步從記憶體 cache 移除
                }

                int pruned = before - otherDict.Count;
                if (pruned > 0)
                {
                    WriteJson(otherFile, otherDict);
                    totalPruned += pruned;
                    Logger.Info($"MT prune: removed {pruned} graduated key(s) from other/{category}");
                }
            }
            catch (Exception e)
            {
                Logger.Warn($"PruneGraduatedKeys failed for '{category}': {e.Message}");
            }
        }

        // 同步清理 pending（已有 add-on 翻譯的模板不必再翻）
        if (totalPruned > 0)
        {
            int pendingPruned = 0;
            foreach (var key in _pending.Snapshot().Keys)
                if (_cache.ContainsKey(key) == false && IsInAnyAddOn(addOnDir, key))
                {
                    _pending.Remove(key);
                    pendingPruned++;
                }

            Logger.Info($"MT prune total: {totalPruned} entries cleaned from other/, {pendingPruned} removed from pending");
        }
    }

    /// <summary>
    /// 檢查指定 key 是否已存在於 add-on/ 任意類別檔案中（供清理 pending 用）。
    /// </summary>
    private static bool IsInAnyAddOn(string addOnDir, string key)
    {
        foreach (var catDir in Directory.GetDirectories(addOnDir))
        {
            var f = Path.Combine(catDir, $"{_language}.json");
            if (!File.Exists(f)) continue;
            try
            {
                var d = JsonSerializer.Deserialize<Dictionary<string, string>>(
                    File.ReadAllText(f, Utf8NoBom));
                if (d != null && d.ContainsKey(key))
                    return true;
            }
            catch { }
        }
        return false;
    }

    private static void LoadCacheFile(string path, string label)
    {
        try
        {
            var json = File.ReadAllText(path, Utf8NoBom);
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (dict != null)
                foreach (var kv in dict)
                    _cache[kv.Key] = kv.Value;
            Logger.Info($"MT cache loaded from '{label}': {dict?.Count ?? 0} entries");
        }
        catch (Exception e)
        {
            Logger.Warn($"Load MT cache '{label}' failed: {e.Message}");
        }
    }

    /// <summary>把内存 _cache 按类别刷回各自文件（全量重写，确保无遗漏）。</summary>
    private static void SaveAllCaches()
    {
        // 重建各类别的缓存文件。
        // 只保存在 _pending（已知 category）里有记录的，或已有对应文件的条目。
        // 实际上，翻完一条就已经 WriteToCategoryFile 了，这里是保险兜底。
        // 不做此处的全量扫描——避免覆盖已正确写入的文件。
    }

    // ──────────────────────────────────────────────────
    // Pending 文件（{模板: { category, fastRetryCount, periodicOnly }} 映射）
    // ──────────────────────────────────────────────────

    private static void LoadPending()
    {
        if (!File.Exists(_pendingPath))
            return;
        try
        {
            var json = File.ReadAllText(_pendingPath, Utf8NoBom);

            // 当前格式：{ "template": { "category": "...", ... } }
            try
            {
                var dict = JsonSerializer.Deserialize<Dictionary<string, PendingTranslation>>(json);
                if (dict != null)
                {
                    foreach (var kv in dict)
                        if (!HasCachedPending(kv.Key, kv.Value))
                            _pending.AddPending(kv.Key, kv.Value);
                    Logger.Info($"MT pending loaded: {dict.Count} entries");
                    return;
                }
            }
            catch { }

            // 兼容上一版格式：{ "template": "category" }
            try
            {
                var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                if (dict != null)
                {
                    foreach (var kv in dict)
                        if (!_cache.ContainsKey(kv.Key))
                            _pending.AddPending(
                                kv.Key,
                                new PendingTranslation
                                {
                                    Category = kv.Value,
                                    Template = kv.Key,
                                }
                            );
                    Logger.Info($"MT pending loaded (legacy map): {dict.Count} entries");
                    return;
                }
            }
            catch { }

            // 兼容旧格式：["template1", "template2", ...]
            var list = JsonSerializer.Deserialize<List<string>>(json);
            if (list != null)
            {
                foreach (var t in list)
                    if (!_cache.ContainsKey(t))
                        _pending.AddPending(
                            t,
                            new PendingTranslation
                            {
                                Category = TextClassifier.UiMisc,
                                Template = t,
                            }
                        );
                Logger.Info($"MT pending loaded (legacy list format): {list.Count} entries");
            }
        }
        catch (Exception e)
        {
            Logger.Warn($"Load MT pending failed: {e.Message}");
        }
    }

    private static bool HasCachedPending(string key, PendingTranslation pending)
    {
        if (!string.IsNullOrEmpty(pending.ContextPath))
        {
            return !string.IsNullOrEmpty(pending.Template)
                && _uiCache.TryGet(pending.ContextPath, pending.Template, out _);
        }

        // A contextual category without its path is an obsolete/invalid UI queue entry.
        if (string.Equals(pending.Category, TranslationPaths.UiTexts, StringComparison.Ordinal))
            return true;

        return _cache.ContainsKey(pending.Template ?? key);
    }

    private static void SavePending()
    {
        lock (_pendingFileLock)
            WriteJson(_pendingPath, _pending.Snapshot());
    }

    private static readonly object _novelScriptRetryFileLock = new();

    private static void LoadNovelScriptRetries()
    {
        _novelScriptRetries = new NovelScriptRetryRegistry();
        if (string.IsNullOrEmpty(_novelScriptRetryPath)
            || !File.Exists(_novelScriptRetryPath))
            return;

        try
        {
            string json = File.ReadAllText(_novelScriptRetryPath, Utf8NoBom);
            if (NovelScriptRetryRegistry.TryDeserialize(json, out var loaded))
                _novelScriptRetries = loaded;
            else
                Logger.Warn("[NovelScriptMT] script-retry state ignored: invalid JSON");
        }
        catch (Exception e)
        {
            Logger.Warn($"[NovelScriptMT] script-retry state load failed: {e.Message}");
        }
    }

    private static void MarkNovelScriptRetry(string sceneId)
    {
        if (_novelScriptRetries.Mark(sceneId))
            SaveNovelScriptRetries();
    }

    private static void CompleteNovelScriptRetry(string sceneId)
    {
        if (_novelScriptRetries.Complete(sceneId))
            SaveNovelScriptRetries();
    }

    private static void SaveNovelScriptRetries()
    {
        lock (_novelScriptRetryFileLock)
        {
            try
            {
                File.WriteAllText(
                    _novelScriptRetryPath,
                    _novelScriptRetries.Serialize(),
                    Utf8NoBom
                );
            }
            catch (Exception e)
            {
                Logger.Warn($"[NovelScriptMT] script-retry state save failed: {e.Message}");
            }
        }
    }

    // ──────────────────────────────────────────────────
    // 翻译引擎
    // ──────────────────────────────────────────────────

    private static async Task<string> TranslateAsync(string text, string contextPath = null)
    {
        try
        {
            var protectedText = MachineTranslationTextProtection.Protect(text);
            var engine = (Config.MTEngine.Value ?? "openai").Trim().ToLowerInvariant();
            var translated = engine switch
            {
                "claude" => await TranslateClaude(protectedText.Text, contextPath),
                "sugoi"  => await TranslateSugoi(protectedText.Text),
                "libre"  => await TranslateLibre(protectedText.Text),
                _ => await TranslateOpenAI(protectedText.Text, contextPath),
            };
            if (string.IsNullOrEmpty(translated))
                return null;
            if (!protectedText.TryRestore(translated, out var restored))
            {
                Logger.Warn("MT response rejected because protected runtime tokens changed.");
                return null;
            }
            return restored;
        }
        catch (Exception e)
        {
            Logger.Warn($"MT request failed: {e.Message}");
            return null;
        }
    }

    /// <summary>当前翻译语言是否为繁体中文（台湾）。</summary>
    private static bool IsTraditional =>
        string.Equals(Config.TranslationLanguage.Value, "zh_Hant", StringComparison.OrdinalIgnoreCase);

    /// <summary>依语言设置选择对应的系统提示词（简体/繁体台湾）。</summary>
    private static string SystemPrompt => IsTraditional ? SystemPromptHant : SystemPromptHans;

    private static string NovelScriptSystemPrompt =>
        IsTraditional ? NovelScriptSystemPromptHant : NovelScriptSystemPromptHans;

    private const string SystemPromptHans =
        "你是手机游戏《ドットアビス》的日译简体中文本地化译者。"
        + "请把用户给出的日文翻译成简体中文，只输出译文本身，不要解释、不要加引号、不要输出英文。"
        + "最重要：原文中形如 __ABYSS_TOKEN_0__ 的占位符必须逐字原样保留，位置、数量和顺序都不能改。"
        + "术语：紋章=纹章，衝撃=冲击，情熱=热情，会心=会心，スキル=技能，マナ=魔力，"
        + "バリア=护盾，付与=附加，上昇=提升，永続=永续，リトライ=重试，パーティ=队伍，ソート=排序。";

    private const string SystemPromptHant =
        "你是手機遊戲《ドットアビス》的日譯繁體中文（台灣）在地化譯者。"
        + "請把使用者給出的日文翻譯成台灣慣用的繁體中文，只輸出譯文本身，不要解釋、不要加引號、不要輸出英文或簡體字。"
        + "最重要：原文中形如 __ABYSS_TOKEN_0__ 的佔位符必須逐字原樣保留，位置、數量和順序都不能改。"
        + "術語：紋章=紋章，衝撃=衝擊，情熱=熱情，会心=會心，スキル=技能，マナ=魔力，"
        + "バリア=護盾，付与=附加，上昇=提升，永続=永續，リトライ=重試，パーティ=隊伍，ソート=排序。";

    private const string NovelScriptSystemPromptHans =
        "你是手机游戏《ドットアビス》的日译简体中文剧情本地化译者。"
        + "用户会发送一个严格 JSON 对象：scene 是按原始顺序排列的完整剧本，只用于理解人物、语气、事件和格式；"
        + "targets 是必须翻译的去重文本。请结合整幕上下文保持称谓、人物口吻和术语一致。"
        + "只输出严格 JSON，结构必须是 {\"version\":1,\"translations\":[{\"id\":\"t0000\",\"text\":\"译文\"}]}。"
        + "translations 必须与 targets 数量、ID 和顺序完全一致，不得合并、拆分、遗漏或新增条目；不要输出 scene、Markdown 或解释。"
        + "scene 中的人名、命令和资源参数只用于语境，不要作为额外条目输出。"
        + "最重要：每个 source 中形如 __ABYSS_TOKEN_0__ 的占位符必须在对应 text 中逐字原样保留，位置、数量和顺序都不能改。";

    private const string NovelScriptSystemPromptHant =
        "你是手機遊戲《ドットアビス》的日譯繁體中文（台灣）劇情在地化譯者。"
        + "使用者會傳送一個嚴格 JSON 物件：scene 是依原始順序排列的完整劇本，只用於理解人物、語氣、事件與格式；"
        + "targets 是必須翻譯的去重文字。請結合整幕上下文保持稱謂、人物口吻與術語一致。"
        + "只輸出嚴格 JSON，結構必須是 {\"version\":1,\"translations\":[{\"id\":\"t0000\",\"text\":\"譯文\"}]}。"
        + "translations 必須與 targets 數量、ID 與順序完全一致，不得合併、拆分、遺漏或新增項目；不要輸出 scene、Markdown 或解釋。"
        + "scene 中的人名、命令與資源參數只用於語境，不要作為額外項目輸出。"
        + "最重要：每個 source 中形如 __ABYSS_TOKEN_0__ 的佔位符必須在對應 text 中逐字原樣保留，位置、數量與順序都不能改。";

    private static object[] FewShot => IsTraditional ? FewShotHant : FewShotHans;

    private static readonly object[] FewShotHans =
    {
        new { role = "user", content = "自身の攻撃力が【__ABYSS_TOKEN_0__】上昇" },
        new { role = "assistant", content = "自身攻击力提升【__ABYSS_TOKEN_0__】" },
        new { role = "user", content = "紋章：衝撃を【__ABYSS_TOKEN_0__】付与 / 自身に最大HP【__ABYSS_TOKEN_1__】分の回復" },
        new { role = "assistant", content = "附加纹章：冲击【__ABYSS_TOKEN_0__】 / 回复自身最大HP的【__ABYSS_TOKEN_1__】" },
    };

    private static readonly object[] FewShotHant =
    {
        new { role = "user", content = "自身の攻撃力が【__ABYSS_TOKEN_0__】上昇" },
        new { role = "assistant", content = "自身攻擊力提升【__ABYSS_TOKEN_0__】" },
        new { role = "user", content = "紋章：衝撃を【__ABYSS_TOKEN_0__】付与 / 自身に最大HP【__ABYSS_TOKEN_1__】分の回復" },
        new { role = "assistant", content = "附加紋章：衝擊【__ABYSS_TOKEN_0__】 / 回復自身最大HP的【__ABYSS_TOKEN_1__】" },
    };

    /// <summary>
    /// 调用 Anthropic Claude API（非 OpenAI 兼容，原生格式）。
    /// 需要在 AbyssMod.cfg 设置 Engine=claude、ApiKey=sk-ant-...
    /// 默认 Endpoint 为 https://api.anthropic.com/v1/messages，可自行修改为代理地址。
    /// </summary>
    private static async Task<string> TranslateNovelScriptRequest(
        string prompt,
        int targetCount,
        CancellationToken cancellationToken = default
    )
    {
        string engine = (Config.MTEngine.Value ?? "openai").Trim().ToLowerInvariant();
        int maxTokens = Math.Min(8192, Math.Max(1024, targetCount * 192));
        return engine switch
        {
            "claude" => await TranslateClaude(
                prompt,
                contextPath: null,
                systemPrompt: NovelScriptSystemPrompt,
                includeFewShot: false,
                maxTokens: maxTokens,
                httpClient: _scriptHttp,
                cancellationToken: cancellationToken
            ),
            "sugoi" or "libre" => null,
            _ => await TranslateOpenAI(
                prompt,
                contextPath: null,
                systemPrompt: NovelScriptSystemPrompt,
                includeFewShot: false,
                httpClient: _scriptHttp,
                cancellationToken: cancellationToken
            ),
        };
    }

    private static async Task<string> TranslateClaude(
        string text,
        string contextPath,
        string systemPrompt = null,
        bool includeFewShot = true,
        int maxTokens = 512,
        HttpClient httpClient = null,
        CancellationToken cancellationToken = default
    )
    {
        var apiKey  = Config.MTApiKey?.Value ?? "";
        var model   = Config.MTModel.Value ?? "claude-haiku-4-5";
        var endpoint = Config.MTEndpoint.Value;

        // 若用户没改 Endpoint（还是 Ollama 地址），自动改用官方地址
        if (string.IsNullOrEmpty(endpoint) || endpoint.Contains("11434"))
            endpoint = "https://api.anthropic.com/v1/messages";

        var messages = new List<object>();
        if (includeFewShot)
            foreach (var fs in FewShot)
                messages.Add(fs);
        messages.Add(new
        {
            role = "user",
            content = BuildTranslationInput(text, contextPath),
        });

        var body = new
        {
            model,
            max_tokens = maxTokens,
            system     = systemPrompt ?? SystemPrompt,
            messages,
        };

        var payload = JsonSerializer.Serialize(body);
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        req.Headers.Add("x-api-key", apiKey);
        req.Headers.Add("anthropic-version", "2023-06-01");

        var (statusCode, isSuccess, json) = await MachineTranslationHttp.SendAndReadBodyAsync(
            httpClient ?? _http,
            req,
            cancellationToken
        );
        if (!isSuccess)
        {
            Logger.Warn($"Claude API {statusCode}: {json[..Math.Min(200, json.Length)]}");
            return null;
        }
        using var doc = JsonDocument.Parse(json);
        // Claude 响应格式：{"content": [{"type": "text", "text": "..."}], ...}
        var content = doc.RootElement
            .GetProperty("content")[0]
            .GetProperty("text")
            .GetString();
        return Clean(content);
    }

    private static async Task<string> TranslateOpenAI(
        string text,
        string contextPath,
        string systemPrompt = null,
        bool includeFewShot = true,
        HttpClient httpClient = null,
        bool stream = true,
        CancellationToken cancellationToken = default
    )
    {
        var messages = new List<object>
        {
            new { role = "system", content = systemPrompt ?? SystemPrompt },
        };
        if (includeFewShot)
            messages.AddRange(FewShot);
        messages.Add(new
        {
            role = "user",
            content = BuildTranslationInput(text, contextPath),
        });

        var body = new { model = Config.MTModel.Value, temperature = 0, stream, messages };
        var json = await PostJson(
            Config.MTEndpoint.Value,
            body,
            apiKey: Config.MTApiKey?.Value,
            httpClient: httpClient,
            cancellationToken: cancellationToken
        );
        if (json == null)
            return null;
        return Clean(OpenAiResponse.Read(json));
    }

    private static async Task<string> TranslateLibre(string text)
    {
        var body = new { q = text, source = "ja", target = "zh", format = "text" };
        var json = await PostJson(Config.MTEndpoint.Value, body);
        if (json == null)
            return null;
        using var doc = JsonDocument.Parse(json);
        return Clean(doc.RootElement.GetProperty("translatedText").GetString());
    }

    private static string BuildTranslationInput(string text, string contextPath) =>
        string.IsNullOrEmpty(contextPath)
            ? text
            : ContextualMachineTranslationProtocol.BuildUserPrompt(contextPath, text);

    private static async Task<string> TranslateSugoi(string text)
    {
        var body = new { content = text, message = "translate sentences" };
        var raw = await PostJson(Config.MTEndpoint.Value, body);
        if (raw == null)
            return null;
        var json = raw.Trim();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.String)
                return Clean(doc.RootElement.GetString());
            if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                return Clean(doc.RootElement[0].GetString());
        }
        catch { }
        return Clean(json);
    }

    private static async Task<string> PostJson(
        string url,
        object body,
        string apiKey = null,
        HttpClient httpClient = null,
        CancellationToken cancellationToken = default
    )
    {
        var payload = JsonSerializer.Serialize(body);
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        if (!string.IsNullOrEmpty(apiKey))
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);

        var (statusCode, isSuccess, responseBody) = await MachineTranslationHttp.SendAndReadBodyAsync(
            httpClient ?? _http,
            req,
            cancellationToken
        );
        if (!isSuccess)
        {
            Logger.Warn($"MT endpoint returned {statusCode}");
            return null;
        }
        return responseBody;
    }

    private static string Clean(string s)
    {
        if (string.IsNullOrEmpty(s))
            return null;
        s = s.Trim();
        if (s.Length >= 2 && (s[0] == '"' || s[0] == '「' || s[0] == '\u201C'))
        {
            char last = s[s.Length - 1];
            if ((s[0] == '"' && last == '"') || (s[0] == '「' && last == '」') || (s[0] == '\u201C' && last == '\u201D'))
                s = s.Substring(1, s.Length - 2).Trim();
        }
        return s.Length == 0 ? null : s;
    }

    // ──────────────────────────────────────────────────
    // 工具
    // ──────────────────────────────────────────────────

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static bool WriteJson(string path, object data)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(data, JsonOpts), Utf8NoBom);
            return true;
        }
        catch (Exception e)
        {
            Logger.Warn($"Save MT file failed ({Path.GetFileName(path)}): {e.Message}");
            return false;
        }
    }

}
