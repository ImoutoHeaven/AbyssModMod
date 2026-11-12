using AbyssMod.Services;
using Xunit;

namespace AbyssMod.Tests;

public class MachineTranslationPrimitivesTests
{
    [Fact]
    public void Dequeue_prefers_event_text_over_background_text()
    {
        var queue = new TranslationQueue();
        queue.Enqueue("background", "ui_misc", foreground: false);
        queue.Enqueue("event", "system", foreground: true);

        Assert.True(queue.TryDequeue(out var job));
        Assert.Equal("event", job.Template);
    }

    [Fact]
    public void Event_enqueue_promotes_an_already_queued_background_template()
    {
        var queue = new TranslationQueue();
        queue.Enqueue("other", "system", foreground: false);
        queue.Enqueue("existing", "ui_misc", foreground: false);
        queue.Enqueue("existing", "ui_misc", foreground: true);

        Assert.True(queue.TryDequeue(out var job));
        Assert.Equal("existing", job.Template);
    }

    [Fact]
    public void Script_reservation_wins_over_a_racing_sentence_enqueue()
    {
        for (int i = 0; i < 200; i++)
        {
            var queue = new TranslationQueue();
            bool reserved = false;

            Parallel.Invoke(
                () => reserved = queue.TryReserve("template", () => false),
                () =>
                {
                    queue.Enqueue(
                        "template",
                        "dialogue",
                        foreground: true,
                        isCompleted: () => false
                    );
                }
            );

            Assert.True(reserved);
            Assert.False(queue.Enqueue(
                "template",
                "dialogue",
                foreground: true,
                isCompleted: () => false
            ));
        }
    }

    [Fact]
    public void Script_reservation_reports_the_filter_reason()
    {
        var cached = new TranslationQueue();
        Assert.False(cached.TryReserve("cached", () => true, out var cachedStatus));
        Assert.Equal(TranslationReservationStatus.AlreadyCached, cachedStatus);

        var queuedPending = new TranslationQueue();
        queuedPending.Enqueue("pending", "dialogue", foreground: false);
        Assert.True(queuedPending.TryReserve("pending", () => false, out var reclaimedStatus));
        Assert.Equal(TranslationReservationStatus.ReservedFromPending, reclaimedStatus);
        Assert.Equal(0, queuedPending.Count);

        var inFlightPending = new TranslationQueue();
        inFlightPending.Enqueue("pending", "dialogue", foreground: false);
        Assert.True(inFlightPending.TryDequeue(out _));
        Assert.False(inFlightPending.TryReserve("pending", () => false, out var pendingStatus));
        Assert.Equal(TranslationReservationStatus.AlreadyPending, pendingStatus);

        var reserved = new TranslationQueue();
        Assert.True(reserved.TryReserve("reserved", () => false));
        Assert.False(reserved.TryReserve("reserved", () => false, out var reservedStatus));
        Assert.Equal(TranslationReservationStatus.AlreadyReserved, reservedStatus);

        var available = new TranslationQueue();
        Assert.True(available.TryReserve("available", () => false, out var availableStatus));
        Assert.Equal(TranslationReservationStatus.Reserved, availableStatus);
    }

    [Fact]
    public void Three_fast_retries_switch_a_template_to_periodic_only()
    {
        var queue = new TranslationQueue();
        queue.Enqueue("template", "ui_misc", foreground: true);

        for (var retry = 0; retry < 3; retry++)
        {
            Assert.True(queue.TryDequeue(out var job));
            Assert.Equal(TranslationFailureDisposition.FastRetry, queue.CompleteFailure(job, 3));
        }

        Assert.True(queue.TryDequeue(out var lastFastRetry));
        Assert.Equal(TranslationFailureDisposition.PeriodicOnly, queue.CompleteFailure(lastFastRetry, 3));
        Assert.True(queue.IsPeriodicOnly("template"));
        Assert.False(queue.TryDequeue(out _));

        queue.EnqueuePeriodicPending();

        Assert.True(queue.TryDequeue(out var periodicJob));
        Assert.Equal("template", periodicJob.Template);
    }

    [Theory]
    [InlineData("カタカナ")]
    [InlineData("ひらがな")]
    [InlineData("伤害提升")]
    [InlineData("123 <color=#FFFFFF>HP</color>")]
    public void Candidate_detection_requires_kana(string text)
    {
        var expected = text is "カタカナ" or "ひらがな";

        Assert.Equal(expected, MachineTranslationTextProtection.HasKana(text));
    }

    [Fact]
    public void Request_starts_are_spaced_by_the_configured_rate()
    {
        var limiter = new RequestStartRateLimiter();
        var now = new DateTime(2026, 7, 25, 0, 0, 0, DateTimeKind.Utc);

        Assert.Equal(TimeSpan.Zero, limiter.ReserveDelay(now, 2));
        Assert.Equal(TimeSpan.FromMilliseconds(500), limiter.ReserveDelay(now, 2));
        Assert.Equal(TimeSpan.FromMilliseconds(500), limiter.ReserveDelay(now.AddMilliseconds(500), 2));
    }

    [Fact]
    public void In_flight_gate_rejects_requests_at_the_configured_limit()
    {
        var gate = new RequestInFlightGate();

        Assert.True(gate.TryAcquire(2));
        Assert.True(gate.TryAcquire(2));
        Assert.False(gate.TryAcquire(2));

        gate.Release();

        Assert.True(gate.TryAcquire(2));
    }

    [Fact]
    public void Ready_work_is_not_reserved_before_the_dispatcher_selects_it()
    {
        var queue = new TranslationQueue();

        Assert.False(queue.HasQueuedWork);
        queue.Enqueue("background", "ui_misc", foreground: false);
        Assert.True(queue.HasQueuedWork);

        Assert.True(queue.TryDequeue(out _));
        Assert.False(queue.HasQueuedWork);
    }

    [Fact]
    public void Background_work_progresses_after_a_foreground_burst()
    {
        var queue = new TranslationQueue();
        queue.Enqueue("background", "ui_misc", foreground: false);
        for (var i = 0; i < 5; i++)
            queue.Enqueue($"event-{i}", "system", foreground: true);

        for (var i = 0; i < 4; i++)
        {
            Assert.True(queue.TryDequeue(out var foregroundJob));
            Assert.Equal($"event-{i}", foregroundJob.Template);
            queue.Release(foregroundJob);
        }

        Assert.True(queue.TryDequeue(out var backgroundJob));
        Assert.Equal("background", backgroundJob.Template);
    }

    [Fact]
    public void Translation_log_counters_report_and_reset_period_statistics()
    {
        var counters = new MachineTranslationLogCounters();
        counters.RecordEventEnqueued();
        counters.RecordPeriodicEnqueued(2);
        counters.RecordTranslated();
        counters.RecordFastRetry();
        counters.RecordPeriodicOnlyRetry();

        var report = counters.Drain(pending: 4);

        Assert.Equal(4, report.Pending);
        Assert.Equal(1, report.EventEnqueued);
        Assert.Equal(2, report.PeriodicEnqueued);
        Assert.Equal(1, report.Translated);
        Assert.Equal(1, report.FastRetries);
        Assert.Equal(1, report.PeriodicOnlyRetries);
        Assert.True(report.HasActivity);
        Assert.False(counters.Drain(pending: 0).HasActivity);
    }

    [Fact]
    public void Urgent_dialogue_bypasses_script_reservation_and_jumps_ahead_of_ui_backlog()
    {
        var queue = new TranslationQueue();
        for (int i = 0; i < 6; i++)
            queue.Enqueue($"ui-{i}", "ui_misc", foreground: true);

        Assert.True(queue.TryReserve("current-line", () => false));
        Assert.False(queue.Enqueue("current-line", "dialogue", foreground: true, () => false));
        Assert.True(queue.Enqueue(
            "current-line",
            "dialogue",
            TranslationPriority.Urgent,
            () => false
        ));
        Assert.True(queue.HasUrgentWork);

        Assert.True(queue.TryDequeue(out var first));
        Assert.Equal("current-line", first.Template);
        Assert.False(queue.HasUrgentWork);
    }

    [Fact]
    public void Script_reservation_leaves_urgent_dialogue_queued_while_reclaiming_non_urgent_pending()
    {
        var queue = new TranslationQueue();
        queue.Enqueue("urgent-line", "dialogue", TranslationPriority.Urgent, () => false);
        queue.Enqueue("preload-line", "dialogue", TranslationPriority.Novel, () => false);

        Assert.False(queue.TryReserve("urgent-line", () => false, out var urgentStatus));
        Assert.Equal(TranslationReservationStatus.AlreadyPending, urgentStatus);
        Assert.True(queue.HasUrgentWork);

        Assert.True(queue.TryReserve("preload-line", () => false, out var preloadStatus));
        Assert.Equal(TranslationReservationStatus.ReservedFromPending, preloadStatus);
    }

    [Fact]
    public void Novel_preload_runs_ahead_of_generic_ui_with_fairness_and_complete_cached_cleans_up()
    {
        var queue = new TranslationQueue();
        queue.Enqueue("ui-0", "ui_misc", foreground: true);
        queue.Enqueue("ui-1", "ui_misc", foreground: true);
        for (int i = 0; i < 5; i++)
            queue.Enqueue($"novel-{i}", "dialogue", TranslationPriority.Novel, () => false);

        for (int i = 0; i < 4; i++)
        {
            Assert.True(queue.TryDequeue(out var novelJob));
            Assert.Equal($"novel-{i}", novelJob.Template);
            queue.CompleteSuccess(novelJob);
        }

        Assert.True(queue.TryDequeue(out var fairUiJob));
        Assert.Equal("ui-0", fairUiJob.Template);
        queue.CompleteSuccess(fairUiJob);

        queue.CompleteCached("novel-4");
        queue.CompleteCached("ui-1");
        Assert.False(queue.HasQueuedWork);
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public void Reservation_scope_releases_each_template_at_most_once_across_overlapping_scenes()
    {
        var queue = new TranslationQueue();
        Assert.True(queue.TryReserve("shared", () => false));
        Assert.True(queue.TryReserve("tail", () => false));

        var sceneAScope = new TranslationReservationScope(queue, ["shared", "tail"]);
        sceneAScope.Release(["shared"]);

        // Scene B reserves "shared" while Scene A's second chunk is still running.
        Assert.True(queue.TryReserve("shared", () => false));

        // Scene A's final Dispose must release "tail" without deleting Scene B's "shared" reservation.
        sceneAScope.Dispose();
        Assert.False(queue.TryReserve("shared", () => false, out var sharedStatus));
        Assert.Equal(TranslationReservationStatus.AlreadyReserved, sharedStatus);
        Assert.True(queue.TryReserve("tail", () => false));
    }

    [Fact]
    public async Task Script_attempt_coordinator_preempts_sole_slot_for_urgent_dialogue_without_exceeding_limit()
    {
        var gate = new RequestInFlightGate();
        var queue = new TranslationQueue();
        var coordinator = new ScriptAttemptCoordinator(gate, queue);

        var scriptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(bool Executed, bool PreemptedByUrgent, string? Result)> scriptTask = coordinator.RunAttemptAsync<string?>(
            maximumInFlight: static () => 1,
            urgentPreemptGracePeriod: TimeSpan.FromMilliseconds(40),
            isActive: static () => true,
            executeAsync: async ct =>
            {
                scriptStarted.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return "never";
            }
        );

        await scriptStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(gate.HasAvailableSlot(1));

        // Displayed dialogue arrives while maxInFlight=1 is occupied by the hung Script request.
        Assert.True(queue.Enqueue("displayed", "dialogue", TranslationPriority.Urgent, () => false));

        var outcome = await scriptTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(outcome.Executed);
        Assert.True(outcome.PreemptedByUrgent);
        Assert.True(gate.TryAcquire(1));
        Assert.False(gate.TryAcquire(1));
        gate.Release();
    }

    [Fact]
    public async Task Send_and_read_body_enforces_http_client_timeout_when_response_body_stalls_after_headers()
    {
        using var handler = new StalledBodyHttpHandler();
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(80) };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://llm.example.com/v1/chat/completions");

        var sendTask = MachineTranslationHttp.SendAndReadBodyAsync(client, request);
        var completed = await Task.WhenAny(sendTask, Task.Delay(TimeSpan.FromSeconds(2)));

        Assert.Same(sendTask, completed);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await sendTask);
    }

    [Fact]
    public async Task Script_batch_retry_loop_recovers_after_initial_transport_exception()
    {
        var gate = new RequestInFlightGate();
        var queue = new TranslationQueue();
        var coordinator = new ScriptAttemptCoordinator(gate, queue);

        NovelScenarioSnapshot scene = NovelScenarioCandidateCollector.Capture(
            [["message", "ヴェスペラ", "おかえり、<user>"]],
            isComplete: true
        );
        var batch = new NovelScriptTranslationBatch(
            "scene-retry",
            scene,
            [new NovelScriptTranslationTarget("おかえり、<user>", "おかえり、<user>")]
        );

        Dictionary<string, string>? committed = null;
        int calls = 0;

        var result = await coordinator.ExecuteBatchWithRetriesAsync(
            batch,
            maximumAttempts: 4,
            maximumInFlight: static () => 1,
            urgentPreemptGracePeriod: TimeSpan.FromSeconds(3),
            isActive: static () => true,
            sendPromptAsync: (_, prompt, _) =>
            {
                calls++;
                if (calls == 1)
                    throw new HttpRequestException("transient gateway disconnect");

                Assert.Contains("request-exception", prompt);
                return Task.FromResult(
                    """{"version":1,"translations":[{"id":"t0000","text":"欢迎回来，__ABYSS_TOKEN_0__"}]}"""
                );
            },
            tryCommitTranslations: (_, translations) =>
            {
                committed = translations;
                return true;
            },
            onRetryScheduled: static (_, _, _) => 0
        );

        Assert.True(result.Succeeded);
        Assert.Equal("ok", result.FallbackReason);
        Assert.Equal(2, result.Attempts);
        Assert.Equal(2, calls);
        Assert.NotNull(committed);
        Assert.Equal("欢迎回来，<user>", committed!["おかえり、<user>"]);
        Assert.True(gate.HasAvailableSlot(1));
    }

    private sealed class StalledBodyHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new NeverEndingContent(),
            };
            return Task.FromResult(response);
        }

        private sealed class NeverEndingContent : HttpContent
        {
            protected override async Task SerializeToStreamAsync(
                Stream stream,
                System.Net.TransportContext? context
            )
            {
                byte[] chunk = System.Text.Encoding.UTF8.GetBytes("data: ");
                await stream.WriteAsync(chunk);
                await stream.FlushAsync();
                await Task.Delay(Timeout.InfiniteTimeSpan);
            }

            protected override async Task SerializeToStreamAsync(
                Stream stream,
                System.Net.TransportContext? context,
                CancellationToken cancellationToken
            )
            {
                byte[] chunk = System.Text.Encoding.UTF8.GetBytes("data: ");
                await stream.WriteAsync(chunk, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            protected override bool TryComputeLength(out long length)
            {
                length = -1;
                return false;
            }
        }
    }
}
