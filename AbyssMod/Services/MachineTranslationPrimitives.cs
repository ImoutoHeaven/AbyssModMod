using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace AbyssMod.Services;

internal enum TranslationFailureDisposition
{
    FastRetry,
    PeriodicOnly,
}

internal enum TranslationPriority
{
    Background = 0,
    Foreground = 1,
    Novel = 2,
    Urgent = 3,
}

internal enum TranslationReservationStatus
{
    Reserved,
    ReservedFromPending,
    AlreadyCached,
    AlreadyPending,
    AlreadyReserved,
}

internal readonly record struct TranslationJob(
    string Key,
    string Template,
    string Category,
    string ContextPath,
    int QueueVersion
);

internal sealed class PendingTranslation
{
    public string Category { get; set; } = "ui_misc";

    public string Template { get; set; }

    public string ContextPath { get; set; }

    public int FastRetryCount { get; set; }

    public bool PeriodicOnly { get; set; }

    [JsonIgnore]
    public bool Queued { get; set; }

    [JsonIgnore]
    public bool InFlight { get; set; }

    [JsonIgnore]
    public TranslationPriority Priority { get; set; }

    [JsonIgnore]
    public int QueueVersion { get; set; }

    public PendingTranslation Clone() => new()
    {
        Category = Category,
        Template = Template,
        ContextPath = ContextPath,
        FastRetryCount = FastRetryCount,
        PeriodicOnly = PeriodicOnly,
    };
}

/// <summary>
/// Owns pending translation state and priority FIFO queues. All mutable state is protected
/// by one lock so game-thread enqueueing and background dispatching cannot duplicate work.
/// </summary>
internal sealed class TranslationQueue
{
    private const int ForegroundBurstLimit = 4;

    private readonly object _lock = new();
    private readonly Dictionary<string, PendingTranslation> _pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reservations = new(StringComparer.Ordinal);
    private readonly Queue<TranslationJob> _urgent = new();
    private readonly Queue<TranslationJob> _novel = new();
    private readonly Queue<TranslationJob> _foreground = new();
    private readonly Queue<TranslationJob> _background = new();
    private int _foregroundDequeuesSinceBackground;
    private int _novelDequeuesSinceForeground;

    public int Count
    {
        get
        {
            lock (_lock)
                return _pending.Count;
        }
    }

    public bool HasQueuedWork
    {
        get
        {
            lock (_lock)
                return HasValidEntryNoLock(_urgent)
                    || HasValidEntryNoLock(_novel)
                    || HasValidEntryNoLock(_foreground)
                    || HasValidEntryNoLock(_background);
        }
    }

    public bool HasUrgentWork
    {
        get
        {
            lock (_lock)
                return HasValidEntryNoLock(_urgent);
        }
    }

    public bool Enqueue(string template, string category, bool foreground) =>
        Enqueue(template, category, foreground, static () => false);

    public bool Enqueue(
        string template,
        string category,
        bool foreground,
        Func<bool> isCompleted
    ) =>
        Enqueue(
            template,
            category,
            foreground ? TranslationPriority.Foreground : TranslationPriority.Background,
            isCompleted
        );

    public bool Enqueue(
        string template,
        string category,
        TranslationPriority priority,
        Func<bool> isCompleted
    )
    {
        lock (_lock)
        {
            if (isCompleted())
                return false;
            if (_reservations.Contains(template))
                return false;

            if (!_pending.TryGetValue(template, out var pending))
            {
                pending = new PendingTranslation { Category = category, Template = template };
                _pending.Add(template, pending);
            }

            return EnqueueNoLock(template, pending, priority);
        }
    }

    public bool TryReserve(string template, Func<bool> isCompleted) =>
        TryReserve(template, isCompleted, out _);

    public bool TryReserve(
        string template,
        Func<bool> isCompleted,
        out TranslationReservationStatus status
    )
    {
        lock (_lock)
        {
            if (isCompleted())
            {
                status = TranslationReservationStatus.AlreadyCached;
                return false;
            }
            if (_reservations.Contains(template))
            {
                status = TranslationReservationStatus.AlreadyReserved;
                return false;
            }
            if (_pending.TryGetValue(template, out var pending))
            {
                if (!pending.InFlight)
                {
                    _pending.Remove(template);
                    _reservations.Add(template);
                    status = TranslationReservationStatus.ReservedFromPending;
                    return true;
                }

                status = TranslationReservationStatus.AlreadyPending;
                return false;
            }

            _reservations.Add(template);
            status = TranslationReservationStatus.Reserved;
            return true;
        }
    }

    public void ReleaseReservation(string template)
    {
        lock (_lock)
            _reservations.Remove(template);
    }

    public void CompleteCached(string template)
    {
        lock (_lock)
        {
            if (_pending.TryGetValue(template, out var pending) && !pending.InFlight)
                _pending.Remove(template);
        }
    }

    public bool EnqueueContextual(
        string contextPath,
        string template,
        string category,
        bool foreground
    )
    {
        string key = ContextualMachineTranslationProtocol.BuildPendingKey(contextPath, template);
        lock (_lock)
        {
            if (_reservations.Contains(template))
                return false;

            if (!_pending.TryGetValue(key, out var pending))
            {
                pending = new PendingTranslation
                {
                    Category = category,
                    Template = template,
                    ContextPath = contextPath,
                };
                _pending.Add(key, pending);
            }

            return EnqueueNoLock(
                key,
                pending,
                foreground ? TranslationPriority.Foreground : TranslationPriority.Background
            );
        }
    }

    public void AddPending(string template, PendingTranslation pending)
    {
        lock (_lock)
        {
            pending.Template ??= template;
            _pending.TryAdd(template, pending);
        }
    }

    public bool Remove(string template)
    {
        lock (_lock)
            return _pending.Remove(template);
    }

    public bool TryDequeue(out TranslationJob job)
    {
        lock (_lock)
        {
            while (TryTakeNoLock(out var candidate, out var foreground))
            {
                if (!_pending.TryGetValue(candidate.Key, out var pending)
                    || !pending.Queued
                    || pending.InFlight
                    || pending.QueueVersion != candidate.QueueVersion)
                    continue;

                pending.Queued = false;
                pending.InFlight = true;
                if (foreground)
                    _foregroundDequeuesSinceBackground++;
                else
                    _foregroundDequeuesSinceBackground = 0;
                job = candidate;
                return true;
            }
        }

        job = default;
        return false;
    }

    public void CompleteSuccess(TranslationJob job)
    {
        lock (_lock)
        {
            if (_pending.TryGetValue(job.Key, out var pending) && pending.InFlight)
                _pending.Remove(job.Key);
        }
    }

    public TranslationFailureDisposition CompleteFailure(TranslationJob job, int fastRetryCount)
    {
        lock (_lock)
        {
            if (!_pending.TryGetValue(job.Key, out var pending))
                return TranslationFailureDisposition.PeriodicOnly;

            pending.InFlight = false;
            if (pending.PeriodicOnly)
                return TranslationFailureDisposition.PeriodicOnly;

            if (pending.FastRetryCount < Math.Max(0, fastRetryCount))
            {
                pending.FastRetryCount++;
                EnqueueNoLock(job.Key, pending, TranslationPriority.Background);
                return TranslationFailureDisposition.FastRetry;
            }

            pending.PeriodicOnly = true;
            return TranslationFailureDisposition.PeriodicOnly;
        }
    }

    public void Release(TranslationJob job)
    {
        lock (_lock)
        {
            if (_pending.TryGetValue(job.Key, out var pending))
                pending.InFlight = false;
        }
    }

    public int EnqueuePeriodicPending()
    {
        lock (_lock)
        {
            var queued = 0;
            foreach (var item in _pending)
                if (EnqueueNoLock(item.Key, item.Value, TranslationPriority.Background))
                    queued++;
            return queued;
        }
    }

    public bool IsPeriodicOnly(string template)
    {
        lock (_lock)
            return _pending.TryGetValue(template, out var pending) && pending.PeriodicOnly;
    }

    public Dictionary<string, PendingTranslation> Snapshot()
    {
        lock (_lock)
            return _pending.ToDictionary(pair => pair.Key, pair => pair.Value.Clone(), StringComparer.Ordinal);
    }

    private bool EnqueueNoLock(
        string template,
        PendingTranslation pending,
        TranslationPriority priority
    )
    {
        bool foreground = priority >= TranslationPriority.Foreground;
        if (pending.InFlight || (foreground && pending.PeriodicOnly))
            return false;

        if (pending.Queued && priority <= pending.Priority)
            return false;

        pending.Queued = true;
        pending.Priority = priority;
        pending.QueueVersion++;
        var job = new TranslationJob(
            template,
            pending.Template ?? template,
            pending.Category,
            pending.ContextPath,
            pending.QueueVersion
        );
        GetQueueNoLock(priority).Enqueue(job);
        return true;
    }

    private Queue<TranslationJob> GetQueueNoLock(TranslationPriority priority) =>
        priority switch
        {
            TranslationPriority.Urgent => _urgent,
            TranslationPriority.Novel => _novel,
            TranslationPriority.Foreground => _foreground,
            _ => _background,
        };

    private bool HasValidEntryNoLock(Queue<TranslationJob> queue)
    {
        while (queue.TryPeek(out var candidate))
        {
            if (_pending.TryGetValue(candidate.Key, out var pending)
                && pending.Queued
                && !pending.InFlight
                && pending.QueueVersion == candidate.QueueVersion)
                return true;

            queue.Dequeue();
        }
        return false;
    }

    private bool TryTakeNoLock(out TranslationJob job, out bool foreground)
    {
        if (HasValidEntryNoLock(_urgent))
        {
            job = _urgent.Dequeue();
            foreground = true;
            return true;
        }

        bool hasBackground = HasValidEntryNoLock(_background);
        if (!hasBackground || _foregroundDequeuesSinceBackground < ForegroundBurstLimit)
        {
            bool hasNovel = HasValidEntryNoLock(_novel);
            bool hasForeground = HasValidEntryNoLock(_foreground);
            if (hasNovel && (!hasForeground || _novelDequeuesSinceForeground < ForegroundBurstLimit))
            {
                job = _novel.Dequeue();
                _novelDequeuesSinceForeground++;
                foreground = true;
                return true;
            }

            if (hasForeground)
            {
                job = _foreground.Dequeue();
                _novelDequeuesSinceForeground = 0;
                foreground = true;
                return true;
            }

            if (hasNovel)
            {
                job = _novel.Dequeue();
                foreground = true;
                return true;
            }
        }

        if (hasBackground)
        {
            job = _background.Dequeue();
            foreground = false;
            return true;
        }

        job = default;
        foreground = false;
        return false;
    }
}

internal sealed class RequestStartRateLimiter
{
    private readonly object _lock = new();
    private DateTime _nextRequestStartUtc = DateTime.MinValue;

    public TimeSpan ReserveDelay(DateTime nowUtc, int requestsPerSecond)
    {
        var interval = TimeSpan.FromSeconds(1d / Math.Max(1, requestsPerSecond));
        lock (_lock)
        {
            var start = nowUtc > _nextRequestStartUtc ? nowUtc : _nextRequestStartUtc;
            _nextRequestStartUtc = start + interval;
            return start - nowUtc;
        }
    }
}

internal sealed class TranslationReservationScope : IDisposable
{
    private readonly TranslationQueue _queue;
    private readonly object _lock = new();
    private readonly HashSet<string> _owned;

    public TranslationReservationScope(TranslationQueue queue, IEnumerable<string> templates)
    {
        _queue = queue;
        _owned = new HashSet<string>(templates, StringComparer.Ordinal);
    }

    public void Release(IEnumerable<string> templates)
    {
        var toRelease = new List<string>();
        lock (_lock)
        {
            foreach (string template in templates)
            {
                if (_owned.Remove(template))
                    toRelease.Add(template);
            }
        }

        foreach (string template in toRelease)
            _queue.ReleaseReservation(template);
    }

    public void Dispose()
    {
        string[] remaining;
        lock (_lock)
        {
            if (_owned.Count == 0)
                return;
            remaining = _owned.ToArray();
            _owned.Clear();
        }

        foreach (string template in remaining)
            _queue.ReleaseReservation(template);
    }
}

internal sealed class RequestInFlightGate
{
    private readonly object _lock = new();
    private int _count;

    public bool HasAvailableSlot(int maximumInFlight)
    {
        lock (_lock)
            return _count < Math.Max(1, maximumInFlight);
    }

    public bool TryAcquire(int maximumInFlight)
    {
        lock (_lock)
        {
            if (_count >= Math.Max(1, maximumInFlight))
                return false;
            _count++;
            return true;
        }
    }

    public void Release()
    {
        lock (_lock)
        {
            if (_count > 0)
                _count--;
        }
    }
}

internal sealed class ScriptAttemptCoordinator
{
    private readonly RequestInFlightGate _gate;
    private readonly TranslationQueue _queue;
    private readonly object _sync = new();
    private readonly SortedSet<long> _waitingSequences = new();
    private readonly List<ActiveAttempt> _activeAttempts = new();
    private DateTimeOffset? _urgentBlockedSince;
    private long _nextSequence;
    private int _waitingCount;

    public ScriptAttemptCoordinator(RequestInFlightGate gate, TranslationQueue queue)
    {
        _gate = gate;
        _queue = queue;
    }

    public long NextSequence() => Interlocked.Increment(ref _nextSequence);

    public bool ShouldDeferNonUrgentDispatch =>
        Volatile.Read(ref _waitingCount) > 0 && !_queue.HasUrgentWork;

    public async Task<(bool Executed, bool PreemptedByUrgent, T Result)> RunAttemptAsync<T>(
        Func<int> maximumInFlight,
        TimeSpan urgentPreemptGracePeriod,
        Func<bool> isActive,
        Func<CancellationToken, Task<T>> executeAsync,
        long sequence = 0,
        CancellationToken waitCancellationToken = default,
        Action onPreemptedBeforeRelease = null
    )
    {
        long attemptSequence = sequence > 0 ? sequence : NextSequence();
        bool acquired = false;
        while (isActive() && !waitCancellationToken.IsCancellationRequested)
        {
            if (_queue.HasUrgentWork)
            {
                try
                {
                    await Task.Delay(15, waitCancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                continue;
            }

            lock (_sync)
                _waitingSequences.Add(attemptSequence);
            Interlocked.Increment(ref _waitingCount);
            try
            {
                while (isActive()
                       && !waitCancellationToken.IsCancellationRequested
                       && !_queue.HasUrgentWork)
                {
                    lock (_sync)
                    {
                        if (_waitingSequences.Min == attemptSequence
                            && _gate.TryAcquire(Math.Max(1, maximumInFlight())))
                        {
                            acquired = true;
                            break;
                        }
                    }

                    try
                    {
                        await Task.Delay(10, waitCancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
            finally
            {
                lock (_sync)
                    _waitingSequences.Remove(attemptSequence);
                Interlocked.Decrement(ref _waitingCount);
            }

            if (acquired)
                break;
        }

        if (!acquired || !isActive())
        {
            if (acquired)
                _gate.Release();
            return (false, false, default);
        }

        using var preemptCts = new CancellationTokenSource();
        using var doneCts = new CancellationTokenSource();
        int preempted = 0;
        var activeAttempt = new ActiveAttempt(
            attemptSequence,
            () =>
            {
                if (Interlocked.Exchange(ref preempted, 1) != 0)
                    return false;
                try
                {
                    preemptCts.Cancel();
                }
                catch (ObjectDisposedException) { }
                return true;
            }
        );
        lock (_sync)
            _activeAttempts.Add(activeAttempt);

        Task monitorTask = MonitorUrgentContentionAsync(
            activeAttempt,
            maximumInFlight,
            urgentPreemptGracePeriod,
            isActive,
            doneCts.Token
        );

        try
        {
            T result = await executeAsync(preemptCts.Token).ConfigureAwait(false);
            return (true, false, result);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref preempted) == 1)
        {
            onPreemptedBeforeRelease?.Invoke();
            return (true, true, default);
        }
        finally
        {
            doneCts.Cancel();
            lock (_sync)
                _activeAttempts.Remove(activeAttempt);
            try
            {
                await monitorTask.ConfigureAwait(false);
            }
            catch { }
            _gate.Release();
        }
    }

    private async Task MonitorUrgentContentionAsync(
        ActiveAttempt currentAttempt,
        Func<int> maximumInFlight,
        TimeSpan gracePeriod,
        Func<bool> isActive,
        CancellationToken stopToken
    )
    {
        while (!stopToken.IsCancellationRequested && isActive())
        {
            bool urgentBlocked = _queue.HasUrgentWork
                && !_gate.HasAvailableSlot(Math.Max(1, maximumInFlight()));
            lock (_sync)
            {
                if (!urgentBlocked)
                {
                    _urgentBlockedSince = null;
                }
                else
                {
                    var now = DateTimeOffset.UtcNow;
                    _urgentBlockedSince ??= now;
                    if (now - _urgentBlockedSince.Value >= gracePeriod
                        && IsLatestActiveAttemptNoLock(currentAttempt))
                    {
                        _urgentBlockedSince = now;
                        if (currentAttempt.TryPreempt())
                            return;
                    }
                }
            }

            try
            {
                await Task.Delay(20, stopToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private bool IsLatestActiveAttemptNoLock(ActiveAttempt candidate)
    {
        long maxSequence = long.MinValue;
        for (int i = 0; i < _activeAttempts.Count; i++)
        {
            if (_activeAttempts[i].Sequence > maxSequence)
                maxSequence = _activeAttempts[i].Sequence;
        }

        return candidate.Sequence == maxSequence;
    }

    public async Task<(bool Succeeded, string FallbackReason, int Attempts)> ExecuteBatchWithRetriesAsync(
        NovelScriptTranslationBatch batch,
        int maximumAttempts,
        Func<int> maximumInFlight,
        TimeSpan urgentPreemptGracePeriod,
        Func<bool> isActive,
        Func<int, string, CancellationToken, Task<string>> sendPromptAsync,
        Func<int, Dictionary<string, string>, bool> tryCommitTranslations,
        Func<int, bool, string, int> onRetryScheduled,
        Action<int, string> onRejected = null,
        Action<int, Exception> onRequestException = null,
        Action<int> onPreempted = null,
        long sequence = 0,
        CancellationToken waitCancellationToken = default,
        Action<string> onTerminalFailure = null
    )
    {
        long batchSequence = sequence > 0 ? sequence : NextSequence();
        string fallbackReason = "request-failed";
        int attempts = 0;

        for (int attempt = 1; attempt <= maximumAttempts && isActive(); attempt++)
        {
            CancellationToken slotWaitToken = attempt == 1
                ? waitCancellationToken
                : CancellationToken.None;
            if (slotWaitToken.IsCancellationRequested)
                return (false, "aborted-before-start", 0);

            attempts = attempt;
            bool preempted = false;
            bool isFinalAttempt = attempt == maximumAttempts;
            string previousFailure = attempt == 1 || fallbackReason == "preempted-by-urgent"
                ? null
                : fallbackReason;
            string requestPrompt = NovelScriptTranslationProtocol.BuildRetryPrompt(
                batch.Prompt,
                previousFailure
            );

            var outcome = await RunAttemptAsync(
                maximumInFlight,
                urgentPreemptGracePeriod,
                isActive,
                async ct =>
                {
                    try
                    {
                        string response = await sendPromptAsync(attempt, requestPrompt, ct)
                            .ConfigureAwait(false);
                        if (!batch.TryParseResponse(
                                response,
                                out var translations,
                                out string rejectionReason
                            ))
                        {
                            fallbackReason = rejectionReason;
                            onRejected?.Invoke(attempt, rejectionReason);
                            if (isFinalAttempt)
                                onTerminalFailure?.Invoke(fallbackReason);
                            return false;
                        }

                        if (!tryCommitTranslations(attempt, translations))
                        {
                            fallbackReason = "persist-failed";
                            if (isFinalAttempt)
                                onTerminalFailure?.Invoke(fallbackReason);
                            return false;
                        }

                        fallbackReason = "ok";
                        return true;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (JsonException ex)
                    {
                        fallbackReason = "invalid-completion-envelope";
                        onRequestException?.Invoke(attempt, ex);
                        if (isFinalAttempt)
                            onTerminalFailure?.Invoke(fallbackReason);
                        return false;
                    }
                    catch (Exception ex)
                    {
                        fallbackReason = "request-exception";
                        onRequestException?.Invoke(attempt, ex);
                        if (isFinalAttempt)
                            onTerminalFailure?.Invoke(fallbackReason);
                        return false;
                    }
                },
                batchSequence,
                slotWaitToken,
                onPreemptedBeforeRelease: () =>
                {
                    if (isFinalAttempt)
                        onTerminalFailure?.Invoke("preempted-by-urgent");
                }
            ).ConfigureAwait(false);

            if (!outcome.Executed || !isActive())
            {
                if (slotWaitToken.IsCancellationRequested && isActive())
                    return (false, "aborted-before-start", 0);
                return (false, "cancelled", attempts);
            }

            if (outcome.PreemptedByUrgent)
            {
                preempted = true;
                fallbackReason = "preempted-by-urgent";
                onPreempted?.Invoke(attempt);
            }
            else if (outcome.Result)
            {
                return (true, "ok", attempts);
            }

            if (attempt < maximumAttempts && isActive())
            {
                int retryDelayMs = onRetryScheduled(attempt, preempted, fallbackReason);
                if (retryDelayMs > 0)
                    await Task.Delay(retryDelayMs).ConfigureAwait(false);
            }
        }

        return (false, fallbackReason, attempts);
    }

    public async Task<bool> ExecuteScenePlansAsync(
        IReadOnlyList<NovelScriptBatchPlan> plans,
        TranslationReservationScope reservationScope,
        int maximumAttempts,
        Func<int> maximumInFlight,
        TimeSpan urgentPreemptGracePeriod,
        Func<bool> isActive,
        Func<int, int, int, string, Action, CancellationToken, Task<string>> sendPromptAsync,
        Func<int, int, int, Dictionary<string, string>, bool> tryCommitTranslations,
        Func<int, int, int, bool, string, int> onRetryScheduled,
        Action<int, int, IReadOnlyList<string>, string, int> onChunkFallback,
        Action<int, int> onChunkCancelled = null,
        Action<int, int, int, string> onRejected = null,
        Action<int, int, int, Exception> onRequestException = null,
        Action<int, int, int> onPreempted = null
    )
    {
        if (plans == null || plans.Count == 0)
            return true;

        bool allSucceeded = true;
        string upstreamAbortReason = null;
        using var unstartedAbortCts = new CancellationTokenSource();
        var chunkTasks = new List<Task<bool>>(plans.Count);
        int chunkCount = plans.Count;

        for (int index = 0; index < chunkCount; index++)
        {
            int chunkIndex = index + 1;
            var plan = plans[index];
            if (!isActive())
            {
                allSucceeded = false;
                break;
            }

            if (unstartedAbortCts.IsCancellationRequested)
            {
                allSucceeded = false;
                reservationScope.Release(plan.ReservedTemplates);
                if (isActive())
                    onChunkFallback?.Invoke(
                        chunkIndex,
                        chunkCount,
                        plan.FallbackCandidates,
                        $"upstream-chunk-{upstreamAbortReason ?? "request-failed"}",
                        0
                    );
                continue;
            }

            long sequence = NextSequence();
            var firstDispatchSignal = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            chunkTasks.Add(
                Task.Run(async () =>
                {
                    bool succeeded = false;
                    string fallbackReason = "request-failed";
                    int attempts = 0;
                    string[] unresolvedCandidates = Array.Empty<string>();
                    try
                    {
                        var result = await ExecuteBatchWithRetriesAsync(
                            plan.Batch,
                            maximumAttempts,
                            maximumInFlight,
                            urgentPreemptGracePeriod,
                            isActive,
                            (attempt, requestPrompt, ct) => sendPromptAsync(
                                chunkIndex,
                                chunkCount,
                                attempt,
                                requestPrompt,
                                () => firstDispatchSignal.TrySetResult(),
                                ct
                            ),
                            (attempt, translations) =>
                            {
                                if (!tryCommitTranslations(
                                        chunkIndex,
                                        chunkCount,
                                        attempt,
                                        translations
                                    ))
                                    return false;

                                unresolvedCandidates = plan.FallbackCandidates
                                    .Where(candidate =>
                                    {
                                        var (template, _) = MachineTranslationTemplate.Normalize(candidate);
                                        return !translations.ContainsKey(template);
                                    })
                                    .ToArray();
                                return true;
                            },
                            (attempt, preempted, reason) => onRetryScheduled(
                                chunkIndex,
                                chunkCount,
                                attempt,
                                preempted,
                                reason
                            ),
                            onRejected == null
                                ? null
                                : (attempt, reason) =>
                                    onRejected(chunkIndex, chunkCount, attempt, reason),
                            onRequestException == null
                                ? null
                                : (attempt, ex) =>
                                    onRequestException(chunkIndex, chunkCount, attempt, ex),
                            onPreempted == null
                                ? null
                                : attempt => onPreempted(chunkIndex, chunkCount, attempt),
                            sequence,
                            unstartedAbortCts.Token,
                            reason =>
                            {
                                if (reason is "request-exception" or "empty-response" or "preempted-by-urgent")
                                {
                                    Interlocked.CompareExchange(
                                        ref upstreamAbortReason,
                                        reason,
                                        null
                                    );
                                    try
                                    {
                                        unstartedAbortCts.Cancel();
                                    }
                                    catch (ObjectDisposedException) { }
                                }
                            }
                        ).ConfigureAwait(false);

                        succeeded = result.Succeeded;
                        fallbackReason = result.FallbackReason;
                        attempts = result.Attempts;
                    }
                    finally
                    {
                        firstDispatchSignal.TrySetResult();
                        reservationScope.Release(plan.ReservedTemplates);
                    }

                    if (succeeded)
                    {
                        if (unresolvedCandidates.Length > 0 && isActive())
                        {
                            onChunkFallback?.Invoke(
                                chunkIndex,
                                chunkCount,
                                unresolvedCandidates,
                                "partial-entry-drop",
                                attempts
                            );
                            return false;
                        }
                        return true;
                    }

                    if (fallbackReason == "cancelled")
                    {
                        onChunkCancelled?.Invoke(chunkIndex, chunkCount);
                        return false;
                    }

                    if (fallbackReason == "aborted-before-start")
                    {
                        if (isActive())
                            onChunkFallback?.Invoke(
                                chunkIndex,
                                chunkCount,
                                plan.FallbackCandidates,
                                $"upstream-chunk-{upstreamAbortReason ?? "request-failed"}",
                                0
                            );
                        return false;
                    }

                    if (isActive())
                        onChunkFallback?.Invoke(
                            chunkIndex,
                            chunkCount,
                            plan.FallbackCandidates,
                            fallbackReason,
                            attempts
                        );
                    return false;
                })
            );

            await firstDispatchSignal.Task.ConfigureAwait(false);
        }

        bool[] outcomes = await Task.WhenAll(chunkTasks).ConfigureAwait(false);
        for (int i = 0; i < outcomes.Length; i++)
        {
            if (!outcomes[i])
                allSucceeded = false;
        }

        return allSucceeded;
    }

    private sealed record ActiveAttempt(long Sequence, Func<bool> TryPreempt);
}

internal static class MachineTranslationHttp
{
    public static TimeSpan ResolveRequestTimeout(bool isScriptRequest, int configuredSeconds) =>
        TimeSpan.FromSeconds(
            isScriptRequest
                ? Math.Max(120, configuredSeconds)
                : Math.Max(5, configuredSeconds)
        );

    public static async Task<string> SendAndRequireSuccessAsync(
        HttpClient client,
        HttpRequestMessage request,
        TimeSpan? requestTimeout = null,
        string errorPrefix = "MT endpoint returned",
        bool includeBodySnippetOnError = false,
        CancellationToken cancellationToken = default
    )
    {
        using var timeoutCts = requestTimeout.HasValue
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        if (timeoutCts != null)
            timeoutCts.CancelAfter(requestTimeout!.Value);

        var (statusCode, isSuccess, body) = await SendAndReadBodyAsync(
                client,
                request,
                timeoutCts?.Token ?? cancellationToken
            )
            .ConfigureAwait(false);
        if (!isSuccess)
        {
            if (includeBodySnippetOnError && !string.IsNullOrEmpty(body))
            {
                string detail = body[..Math.Min(200, body.Length)];
                throw new HttpRequestException($"{errorPrefix} {statusCode}: {detail}");
            }

            throw new HttpRequestException($"{errorPrefix} {statusCode}");
        }

        return body;
    }

    public static async Task<(int StatusCode, bool IsSuccess, string Body)> SendAndReadBodyAsync(
        HttpClient client,
        HttpRequestMessage request,
        CancellationToken cancellationToken = default
    )
    {
        using var response = await client
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        var body = await response.Content
            .ReadAsStringAsync(cancellationToken)
            .ConfigureAwait(false);
        return ((int)response.StatusCode, response.IsSuccessStatusCode, body);
    }
}

internal static class MachineTranslationPersistence
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static bool TryPersistSentence(
        object syncRoot,
        string path,
        ConcurrentDictionary<string, string> cache,
        string template,
        string translated,
        out bool persistedNew,
        Action<Exception> onError = null
    )
    {
        lock (syncRoot)
        {
            if (cache.ContainsKey(template))
            {
                persistedNew = false;
                return true;
            }

            if (!WriteEntriesNoLock(
                    path,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [template] = translated,
                    },
                    onError
                ))
            {
                persistedNew = false;
                return false;
            }

            cache[template] = translated;
            persistedNew = true;
            return true;
        }
    }

    public static bool TryPersistScript(
        object syncRoot,
        string path,
        ConcurrentDictionary<string, string> cache,
        IReadOnlyDictionary<string, string> translations,
        Action<Exception> onError = null
    )
    {
        lock (syncRoot)
        {
            if (!WriteEntriesNoLock(path, translations, onError))
                return false;

            foreach (var pair in translations)
                cache[pair.Key] = pair.Value;
            return true;
        }
    }

    private static bool WriteEntriesNoLock(
        string path,
        IReadOnlyDictionary<string, string> translations,
        Action<Exception> onError
    )
    {
        try
        {
            Dictionary<string, string> dict;
            if (File.Exists(path))
            {
                string raw = File.ReadAllText(path, Utf8NoBom);
                dict = JsonSerializer.Deserialize<Dictionary<string, string>>(raw)
                    ?? new Dictionary<string, string>(StringComparer.Ordinal);
            }
            else
            {
                dict = new Dictionary<string, string>(StringComparer.Ordinal);
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
            }

            foreach (var pair in translations)
                dict[pair.Key] = pair.Value;

            File.WriteAllText(path, JsonSerializer.Serialize(dict, JsonOptions), Utf8NoBom);
            return true;
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex);
            return false;
        }
    }
}

internal readonly record struct MachineTranslationLogStats(
    int Pending,
    int EventEnqueued,
    int PeriodicEnqueued,
    int Translated,
    int FastRetries,
    int PeriodicOnlyRetries
)
{
    public bool HasActivity =>
        EventEnqueued > 0
        || PeriodicEnqueued > 0
        || Translated > 0
        || FastRetries > 0
        || PeriodicOnlyRetries > 0;
}

internal sealed class MachineTranslationLogCounters
{
    private int _eventEnqueued;
    private int _periodicEnqueued;
    private int _translated;
    private int _fastRetries;
    private int _periodicOnlyRetries;

    public void RecordEventEnqueued() => Interlocked.Increment(ref _eventEnqueued);

    public void RecordPeriodicEnqueued(int count)
    {
        if (count > 0)
            Interlocked.Add(ref _periodicEnqueued, count);
    }

    public void RecordTranslated() => Interlocked.Increment(ref _translated);

    public void RecordFastRetry() => Interlocked.Increment(ref _fastRetries);

    public void RecordPeriodicOnlyRetry() => Interlocked.Increment(ref _periodicOnlyRetries);

    public MachineTranslationLogStats Drain(int pending) => new(
        pending,
        Interlocked.Exchange(ref _eventEnqueued, 0),
        Interlocked.Exchange(ref _periodicEnqueued, 0),
        Interlocked.Exchange(ref _translated, 0),
        Interlocked.Exchange(ref _fastRetries, 0),
        Interlocked.Exchange(ref _periodicOnlyRetries, 0)
    );
}
