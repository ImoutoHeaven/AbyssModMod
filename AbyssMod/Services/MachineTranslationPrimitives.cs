using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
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
            if (_reservations.Contains(template) && priority < TranslationPriority.Urgent)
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
                if (!pending.InFlight && pending.Priority < TranslationPriority.Urgent)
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
    private int _waitingCount;

    public ScriptAttemptCoordinator(RequestInFlightGate gate, TranslationQueue queue)
    {
        _gate = gate;
        _queue = queue;
    }

    public bool ShouldDeferNonUrgentDispatch =>
        Volatile.Read(ref _waitingCount) > 0 && !_queue.HasUrgentWork;

    public async Task<(bool Executed, bool PreemptedByUrgent, T Result)> RunAttemptAsync<T>(
        Func<int> maximumInFlight,
        TimeSpan urgentPreemptGracePeriod,
        Func<bool> isActive,
        Func<CancellationToken, Task<T>> executeAsync
    )
    {
        bool acquired = false;
        while (isActive())
        {
            if (_queue.HasUrgentWork)
            {
                await Task.Delay(15).ConfigureAwait(false);
                continue;
            }

            Interlocked.Increment(ref _waitingCount);
            try
            {
                while (isActive() && !_queue.HasUrgentWork)
                {
                    if (_gate.TryAcquire(Math.Max(1, maximumInFlight())))
                    {
                        acquired = true;
                        break;
                    }
                    await Task.Delay(10).ConfigureAwait(false);
                }
            }
            finally
            {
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
        Task monitorTask = MonitorUrgentContentionAsync(
            maximumInFlight,
            urgentPreemptGracePeriod,
            isActive,
            () =>
            {
                Interlocked.Exchange(ref preempted, 1);
                try
                {
                    preemptCts.Cancel();
                }
                catch (ObjectDisposedException) { }
            },
            doneCts.Token
        );

        try
        {
            T result = await executeAsync(preemptCts.Token).ConfigureAwait(false);
            return (true, false, result);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref preempted) == 1)
        {
            return (true, true, default);
        }
        finally
        {
            doneCts.Cancel();
            try
            {
                await monitorTask.ConfigureAwait(false);
            }
            catch { }
            _gate.Release();
        }
    }

    private async Task MonitorUrgentContentionAsync(
        Func<int> maximumInFlight,
        TimeSpan gracePeriod,
        Func<bool> isActive,
        Action onPreempt,
        CancellationToken stopToken
    )
    {
        DateTimeOffset? blockedSince = null;
        while (!stopToken.IsCancellationRequested && isActive())
        {
            bool urgentBlocked = _queue.HasUrgentWork
                && !_gate.HasAvailableSlot(Math.Max(1, maximumInFlight()));
            if (urgentBlocked)
            {
                var now = DateTimeOffset.UtcNow;
                blockedSince ??= now;
                if (now - blockedSince.Value >= gracePeriod)
                {
                    onPreempt();
                    return;
                }
            }
            else
            {
                blockedSince = null;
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
        Action<int> onPreempted = null
    )
    {
        string fallbackReason = "request-failed";
        int attempts = 0;

        for (int attempt = 1; attempt <= maximumAttempts && isActive(); attempt++)
        {
            attempts = attempt;
            bool preempted = false;
            string previousFailure = attempt == 1 || fallbackReason == "preempted-by-urgent"
                ? null
                : fallbackReason;
            string requestPrompt = NovelScriptTranslationProtocol.BuildRetryPrompt(
                batch.Prompt,
                previousFailure
            );

            try
            {
                var outcome = await RunAttemptAsync(
                    maximumInFlight,
                    urgentPreemptGracePeriod,
                    isActive,
                    ct => sendPromptAsync(attempt, requestPrompt, ct)
                ).ConfigureAwait(false);

                if (!outcome.Executed || !isActive())
                    return (false, "cancelled", attempts);

                if (outcome.PreemptedByUrgent)
                {
                    preempted = true;
                    fallbackReason = "preempted-by-urgent";
                    onPreempted?.Invoke(attempt);
                }
                else if (!batch.TryParseResponse(
                        outcome.Result,
                        out var translations,
                        out string rejectionReason
                    ))
                {
                    fallbackReason = rejectionReason;
                    onRejected?.Invoke(attempt, rejectionReason);
                }
                else if (!tryCommitTranslations(attempt, translations))
                {
                    fallbackReason = "persist-failed";
                }
                else
                {
                    return (true, "ok", attempts);
                }
            }
            catch (Exception ex)
            {
                fallbackReason = "request-exception";
                onRequestException?.Invoke(attempt, ex);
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
}

internal static class MachineTranslationHttp
{
    public static async Task<(int StatusCode, bool IsSuccess, string Body)> SendAndReadBodyAsync(
        HttpClient client,
        HttpRequestMessage request,
        CancellationToken cancellationToken = default
    )
    {
        using var response = await client
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        string body = await response.Content
            .ReadAsStringAsync(cancellationToken)
            .ConfigureAwait(false);
        return ((int)response.StatusCode, response.IsSuccessStatusCode, body);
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
