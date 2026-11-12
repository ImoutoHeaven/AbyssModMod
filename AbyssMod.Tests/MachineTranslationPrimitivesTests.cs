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
    public void Active_script_reservation_blocks_urgent_dialogue_until_released_for_fallback()
    {
        var queue = new TranslationQueue();
        for (int i = 0; i < 6; i++)
            queue.Enqueue($"ui-{i}", "ui_misc", foreground: true);
        for (int i = 0; i < 3; i++)
            queue.Enqueue($"novel-{i}", "dialogue", TranslationPriority.Novel, () => false);

        Assert.True(queue.TryReserve("current-line", () => false));
        Assert.False(queue.Enqueue("current-line", "dialogue", foreground: true, () => false));
        Assert.False(queue.Enqueue(
            "current-line",
            "dialogue",
            TranslationPriority.Urgent,
            () => false
        ));
        Assert.False(queue.EnqueueContextual(
            "Canvas/NovelSelect/Button1/Text",
            "current-line",
            "ui_texts",
            foreground: true
        ));
        Assert.False(queue.HasUrgentWork);

        // Once Script releases its reservation on fallback, the displayed line promotes to Urgent
        // and jumps ahead of both Novel preload items and generic UI backlog.
        queue.ReleaseReservation("current-line");
        Assert.True(queue.Enqueue(
            "current-line",
            "dialogue",
            TranslationPriority.Novel,
            () => false
        ));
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
    public void Script_reservation_reclaims_any_non_inflight_pending_including_urgent()
    {
        var queue = new TranslationQueue();
        queue.Enqueue("urgent-line", "dialogue", TranslationPriority.Urgent, () => false);
        queue.Enqueue("preload-line", "dialogue", TranslationPriority.Novel, () => false);

        Assert.True(queue.TryReserve("urgent-line", () => false, out var urgentStatus));
        Assert.Equal(TranslationReservationStatus.ReservedFromPending, urgentStatus);
        Assert.False(queue.HasUrgentWork);

        Assert.True(queue.TryReserve("preload-line", () => false, out var preloadStatus));
        Assert.Equal(TranslationReservationStatus.ReservedFromPending, preloadStatus);
        Assert.Equal(0, queue.Count);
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

    [Fact]
    public async Task Execute_scene_plans_dispatches_chunks_concurrently_in_strict_script_order()
    {
        var gate = new RequestInFlightGate();
        var queue = new TranslationQueue();
        var coordinator = new ScriptAttemptCoordinator(gate, queue);

        var rows = new List<IReadOnlyList<string>>();
        var targets = new List<NovelScriptTranslationTarget>();
        var reserved = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < 4; i++)
        {
            string line = new string((char)('あ' + i), 3) + "です";
            rows.Add(["message", "A", line]);
            targets.Add(new NovelScriptTranslationTarget(line, line));
            Assert.True(queue.TryReserve(line, () => false));
            reserved.Add(line);
        }

        NovelScenarioSnapshot scene = NovelScenarioCandidateCollector.Capture(rows, isComplete: true);
        var plans = NovelScriptTranslationBatch.CreateBatches(
            "hmr_concurrent",
            scene,
            targets,
            maxTargetsPerBatch: 1
        );
        Assert.Equal(4, plans.Count);

        using var scope = new TranslationReservationScope(queue, reserved);
        var dispatchOrder = new List<int>();
        var allInFlight = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseResponses = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int concurrentInFlight = 0;
        var committed = new Dictionary<string, string>(StringComparer.Ordinal);
        object sync = new();

        Task<bool> runTask = coordinator.ExecuteScenePlansAsync(
            plans,
            scope,
            maximumAttempts: 2,
            maximumInFlight: static () => 4,
            urgentPreemptGracePeriod: TimeSpan.FromSeconds(5),
            isActive: static () => true,
            sendPromptAsync: async (chunkIndex, _, _, _, onFirstDispatchReady, ct) =>
            {
                // Simulate a rate-limit or scheduling delay on chunk 1 before HTTP initiation;
                // chunk 2 must still not initiate its HTTP send ahead of chunk 1.
                if (chunkIndex == 1)
                    await Task.Delay(50, ct);

                Task<string> simulatedHttpTask = WaitForSimulatedHttpResponseAsync(
                    chunkIndex,
                    dispatchOrder,
                    sync,
                    () =>
                    {
                        if (Interlocked.Increment(ref concurrentInFlight) == 4)
                            allInFlight.TrySetResult();
                    },
                    releaseResponses.Task,
                    ct
                );
                onFirstDispatchReady();
                return await simulatedHttpTask;
            },
            tryCommitTranslations: (_, _, _, chunkTranslations) =>
            {
                lock (sync)
                {
                    foreach (var pair in chunkTranslations)
                        committed[pair.Key] = pair.Value;
                }
                return true;
            },
            onRetryScheduled: static (_, _, _, _, _) => 0,
            onChunkFallback: static (_, _, _, _, _) =>
                throw new InvalidOperationException("No fallback expected")
        );

        // All 4 chunks must be concurrently awaiting responses before any response completes,
        // and actual HTTP initiation order must remain 1 -> 2 -> 3 -> 4 despite chunk 1's pre-send delay.
        await allInFlight.Task.WaitAsync(TimeSpan.FromSeconds(2));
        lock (sync)
            Assert.Equal([1, 2, 3, 4], dispatchOrder);

        releaseResponses.TrySetResult();
        Assert.True(await runTask.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(4, committed.Count);
        Assert.True(gate.HasAvailableSlot(1));
        foreach (string line in reserved)
            Assert.True(queue.TryReserve(line, () => false));

        static async Task<string> WaitForSimulatedHttpResponseAsync(
            int chunkIndex,
            List<int> order,
            object orderLock,
            Action onSent,
            Task barrier,
            CancellationToken ct
        )
        {
            lock (orderLock)
                order.Add(chunkIndex);
            onSent();
            await barrier.WaitAsync(ct);
            return $"{{\"version\":1,\"translations\":[{{\"id\":\"t0000\",\"text\":\"译文{chunkIndex}\"}}]}}";
        }
    }

    [Fact]
    public async Task Execute_scene_plans_aborts_unstarted_chunks_when_an_earlier_chunk_hits_transport_failure()
    {
        var gate = new RequestInFlightGate();
        var queue = new TranslationQueue();
        var coordinator = new ScriptAttemptCoordinator(gate, queue);

        var rows = new List<IReadOnlyList<string>>();
        var targets = new List<NovelScriptTranslationTarget>();
        var reserved = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < 3; i++)
        {
            string line = new string((char)('か' + i), 3) + "です";
            rows.Add(["message", "A", line]);
            targets.Add(new NovelScriptTranslationTarget(line, line));
            Assert.True(queue.TryReserve(line, () => false));
            reserved.Add(line);
        }

        NovelScenarioSnapshot scene = NovelScenarioCandidateCollector.Capture(rows, isComplete: true);
        var plans = NovelScriptTranslationBatch.CreateBatches(
            "hmr_abort_rest",
            scene,
            targets,
            maxTargetsPerBatch: 1
        );
        using var scope = new TranslationReservationScope(queue, reserved);
        var fallbacks = new List<(int Chunk, string Reason, int Attempts)>();
        int networkCalls = 0;
        object sync = new();

        bool succeeded = await coordinator.ExecuteScenePlansAsync(
            plans,
            scope,
            maximumAttempts: 1,
            maximumInFlight: static () => 1,
            urgentPreemptGracePeriod: TimeSpan.FromSeconds(3),
            isActive: static () => true,
            sendPromptAsync: async (_, _, _, _, onFirstDispatchReady, _) =>
            {
                Interlocked.Increment(ref networkCalls);
                onFirstDispatchReady();
                // Allow chunk 2 to reach its slot wait while chunk 1 still holds the sole slot;
                // terminal failure must cancel unstarted chunks before releasing the slot.
                await Task.Delay(30);
                throw new HttpRequestException("endpoint unreachable");
            },
            tryCommitTranslations: static (_, _, _, _) => true,
            onRetryScheduled: static (_, _, _, _, _) => 0,
            onChunkFallback: (chunkIndex, _, fallbackCandidates, reason, attempts) =>
            {
                lock (sync)
                    fallbacks.Add((chunkIndex, reason, attempts));
                foreach (string candidate in fallbackCandidates)
                    Assert.True(queue.Enqueue(
                        candidate,
                        "dialogue",
                        TranslationPriority.Novel,
                        () => false
                    ));
            }
        );

        Assert.False(succeeded);
        Assert.Equal(1, networkCalls);
        lock (sync)
        {
            Assert.Equal(3, fallbacks.Count);
            Assert.Contains((1, "request-exception", 1), fallbacks);
            Assert.Contains((2, "upstream-chunk-request-exception", 0), fallbacks);
            Assert.Contains((3, "upstream-chunk-request-exception", 0), fallbacks);
        }
        Assert.Equal(3, queue.Count);
    }

    [Fact]
    public void Persistence_keeps_script_translation_authoritative_over_sentence_in_memory_and_on_disk()
    {
        string tempDir = Path.Combine(
            Path.GetTempPath(),
            "abyssmod-persist-" + Guid.NewGuid().ToString("N")
        );
        try
        {
            string dialoguePath = Path.Combine(tempDir, "dialogue", "zh_Hans.json");
            object syncRoot = new();
            var cache = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(
                StringComparer.Ordinal
            );

            // Order 1: Sentence completes first, then Script completes -> Script overwrites both memory and disk.
            Assert.True(MachineTranslationPersistence.TryPersistSentence(
                syncRoot,
                dialoguePath,
                cache,
                "ファリスの声",
                "法里斯的声音",
                out bool firstSentencePersisted
            ));
            Assert.True(firstSentencePersisted);
            Assert.Equal("法里斯的声音", cache["ファリスの声"]);

            Assert.True(MachineTranslationPersistence.TryPersistScript(
                syncRoot,
                dialoguePath,
                cache,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["ファリスの声"] = "法莉丝的声音",
                    ["二行目"] = "整幕第二行",
                }
            ));
            Assert.Equal("法莉丝的声音", cache["ファリスの声"]);
            Assert.Equal("整幕第二行", cache["二行目"]);

            // Order 2: Script already committed, then an in-flight Sentence request returns late ->
            // Sentence must NOT overwrite either memory or disk.
            Assert.True(MachineTranslationPersistence.TryPersistSentence(
                syncRoot,
                dialoguePath,
                cache,
                "二行目",
                "逐句覆盖失败",
                out bool lateSentencePersisted
            ));
            Assert.False(lateSentencePersisted);
            Assert.Equal("整幕第二行", cache["二行目"]);

            var onDisk = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(
                File.ReadAllText(dialoguePath)
            )!;
            Assert.Equal("法莉丝的声音", onDisk["ファリスの声"]);
            Assert.Equal("整幕第二行", onDisk["二行目"]);

            // Order 3 (monitor-contention race): cache is initially empty for "競合行".
            // Sentence thread starts while syncRoot is held; if ContainsKey lived outside the lock,
            // it would pass the check before blocking and clobber the Script write upon release.
            bool sentencePersistedUnderContention = true;
            bool sentenceSucceeded = false;
            using var enteringSentence = new ManualResetEventSlim(false);
            var sentenceThread = new Thread(() =>
            {
                enteringSentence.Set();
                sentenceSucceeded = MachineTranslationPersistence.TryPersistSentence(
                    syncRoot,
                    dialoguePath,
                    cache,
                    "競合行",
                    "逐句竞争败者",
                    out sentencePersistedUnderContention
                );
            })
            {
                IsBackground = true,
            };

            lock (syncRoot)
            {
                sentenceThread.Start();
                Assert.True(enteringSentence.Wait(TimeSpan.FromSeconds(2)));
                Assert.True(SpinWait.SpinUntil(
                    () => (sentenceThread.ThreadState & ThreadState.WaitSleepJoin) != 0,
                    TimeSpan.FromSeconds(2)
                ));

                Assert.True(MachineTranslationPersistence.TryPersistScript(
                    syncRoot,
                    dialoguePath,
                    cache,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["競合行"] = "整幕竞争胜者",
                    }
                ));
            }

            Assert.True(sentenceThread.Join(TimeSpan.FromSeconds(2)));
            Assert.True(sentenceSucceeded);
            Assert.False(sentencePersistedUnderContention);
            Assert.Equal("整幕竞争胜者", cache["競合行"]);

            var contendedDisk = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(
                File.ReadAllText(dialoguePath)
            )!;
            Assert.Equal("整幕竞争胜者", contendedDisk["競合行"]);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Concurrent_script_chunks_preempt_only_the_latest_chunk_for_unreserved_urgent_work()
    {
        var gate = new RequestInFlightGate();
        var queue = new TranslationQueue();
        var coordinator = new ScriptAttemptCoordinator(gate, queue);

        long seq1 = coordinator.NextSequence();
        long seq2 = coordinator.NextSequence();
        var bothRunning = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var finishChunk1 = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int started = 0;

        var chunk1 = coordinator.RunAttemptAsync(
            maximumInFlight: static () => 2,
            urgentPreemptGracePeriod: TimeSpan.FromMilliseconds(40),
            isActive: static () => true,
            executeAsync: async ct =>
            {
                if (Interlocked.Increment(ref started) == 2)
                    bothRunning.TrySetResult();
                await finishChunk1.Task.WaitAsync(ct);
                return "chunk-1-ok";
            },
            sequence: seq1
        );
        var chunk2 = coordinator.RunAttemptAsync(
            maximumInFlight: static () => 2,
            urgentPreemptGracePeriod: TimeSpan.FromMilliseconds(40),
            isActive: static () => true,
            executeAsync: async ct =>
            {
                if (Interlocked.Increment(ref started) == 2)
                    bothRunning.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return "chunk-2-never";
            },
            sequence: seq2
        );

        await bothRunning.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(queue.Enqueue("novel-title", "titles", TranslationPriority.Urgent, () => false));

        var outcome2 = await chunk2.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(outcome2.Executed);
        Assert.True(outcome2.PreemptedByUrgent);

        // Dequeue the urgent item so contention clears; chunk 1 must finish unpreempted.
        Assert.True(queue.TryDequeue(out var urgentJob));
        queue.CompleteSuccess(urgentJob);
        finishChunk1.TrySetResult();

        var outcome1 = await chunk1.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(outcome1.Executed);
        Assert.False(outcome1.PreemptedByUrgent);
        Assert.Equal("chunk-1-ok", outcome1.Result);
    }

    [Fact]
    public async Task Partial_entry_drop_commits_valid_lines_and_falls_back_only_dropped_candidates()
    {
        var gate = new RequestInFlightGate();
        var queue = new TranslationQueue();
        var coordinator = new ScriptAttemptCoordinator(gate, queue);

        IReadOnlyList<string>[] rows =
        [
            ["message", "A", "こんにちは"],
            ["message", "A", "おかえり、<user>"],
        ];
        var targets = new[]
        {
            new NovelScriptTranslationTarget("こんにちは", "こんにちは"),
            new NovelScriptTranslationTarget("おかえり、<user>", "おかえり、<user>"),
        };
        foreach (var target in targets)
            Assert.True(queue.TryReserve(target.Template, static () => false));

        NovelScenarioSnapshot scene = NovelScenarioCandidateCollector.Capture(rows, isComplete: true);
        var plans = NovelScriptTranslationBatch.CreateBatches("hmr_partial", scene, targets);
        using var scope = new TranslationReservationScope(queue, plans[0].ReservedTemplates);

        Dictionary<string, string>? committed = null;
        IReadOnlyList<string>? fallbackCandidates = null;
        string? fallbackReason = null;

        bool allSucceeded = await coordinator.ExecuteScenePlansAsync(
            plans,
            scope,
            maximumAttempts: 2,
            maximumInFlight: static () => 1,
            urgentPreemptGracePeriod: TimeSpan.FromSeconds(3),
            isActive: static () => true,
            sendPromptAsync: static (_, _, _, _, onFirstDispatchReady, _) =>
            {
                onFirstDispatchReady();
                return Task.FromResult(
                    """{"version":1,"translations":[{"id":"t0000","text":"你好"},{"id":"t0001","text":"丢了占位符"}]}"""
                );
            },
            tryCommitTranslations: (_, _, _, chunkTranslations) =>
            {
                committed = chunkTranslations;
                return true;
            },
            onRetryScheduled: static (_, _, _, _, _) => 0,
            onChunkFallback: (_, _, candidates, reason, _) =>
            {
                fallbackCandidates = candidates;
                fallbackReason = reason;
                foreach (string candidate in candidates)
                    Assert.True(queue.Enqueue(candidate, "dialogue", TranslationPriority.Novel, static () => false));
            }
        );

        Assert.False(allSucceeded);
        Assert.NotNull(committed);
        Assert.Equal("你好", committed!["こんにちは"]);
        Assert.Equal("partial-entry-drop", fallbackReason);
        Assert.Equal(["おかえり、<user>"], fallbackCandidates);
    }

    [Fact]
    public async Task Envelope_json_exception_does_not_abort_unstarted_downstream_chunks()
    {
        var gate = new RequestInFlightGate();
        var queue = new TranslationQueue();
        var coordinator = new ScriptAttemptCoordinator(gate, queue);

        IReadOnlyList<string>[] rows =
        [
            ["message", "A", "あいうです"],
            ["message", "B", "かきくです"],
        ];
        var targets = new[]
        {
            new NovelScriptTranslationTarget("あいうです", "あいうです"),
            new NovelScriptTranslationTarget("かきくです", "かきくです"),
        };
        foreach (var target in targets)
            Assert.True(queue.TryReserve(target.Template, static () => false));

        NovelScenarioSnapshot scene = NovelScenarioCandidateCollector.Capture(rows, isComplete: true);
        var plans = NovelScriptTranslationBatch.CreateBatches("hmr_envelope", scene, targets, maxTargetsPerBatch: 1);
        using var scope = new TranslationReservationScope(queue, ["あいうです", "かきくです"]);

        var committed = new Dictionary<string, string>(StringComparer.Ordinal);
        var fallbacks = new List<(int Chunk, string Reason)>();
        object sync = new();

        bool allSucceeded = await coordinator.ExecuteScenePlansAsync(
            plans,
            scope,
            maximumAttempts: 1,
            maximumInFlight: static () => 1,
            urgentPreemptGracePeriod: TimeSpan.FromSeconds(3),
            isActive: static () => true,
            sendPromptAsync: (chunkIndex, _, _, _, onFirstDispatchReady, _) =>
            {
                onFirstDispatchReady();
                if (chunkIndex == 1)
                    throw new System.Text.Json.JsonException("Chat completion did not finish normally.");

                return Task.FromResult("""{"version":1,"translations":[{"id":"t0000","text":"第二段成功"}]}""");
            },
            tryCommitTranslations: (_, _, _, chunkTranslations) =>
            {
                lock (sync)
                {
                    foreach (var pair in chunkTranslations)
                        committed[pair.Key] = pair.Value;
                }
                return true;
            },
            onRetryScheduled: static (_, _, _, _, _) => 0,
            onChunkFallback: (chunkIndex, _, _, reason, _) =>
            {
                lock (sync)
                    fallbacks.Add((chunkIndex, reason));
            }
        );

        Assert.False(allSucceeded);
        lock (sync)
        {
            Assert.Equal([(1, "invalid-completion-envelope")], fallbacks);
            Assert.Equal("第二段成功", committed["かきくです"]);
        }
    }

    [Fact]
    public async Task Non_success_http_status_throws_request_exception_instead_of_empty_response()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), MachineTranslationHttp.ResolveRequestTimeout(isScriptRequest: false, configuredSeconds: 1));
        Assert.Equal(TimeSpan.FromSeconds(90), MachineTranslationHttp.ResolveRequestTimeout(isScriptRequest: false, configuredSeconds: 90));
        Assert.Equal(TimeSpan.FromSeconds(120), MachineTranslationHttp.ResolveRequestTimeout(isScriptRequest: true, configuredSeconds: 30));
        Assert.Equal(TimeSpan.FromSeconds(180), MachineTranslationHttp.ResolveRequestTimeout(isScriptRequest: true, configuredSeconds: 180));

        int attempts = 0;
        using var handler = new DelegateHttpHandler(_ =>
        {
            int current = Interlocked.Increment(ref attempts);
            if (current == 1)
            {
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("rate limited"),
                });
            }

            var okJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        message = new
                        {
                            content = """{"version":1,"translations":[{"id":"t0000","text":"你好"}]}""",
                        },
                    },
                },
            });
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(okJson),
            });
        });
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };

        var gate = new RequestInFlightGate();
        var queue = new TranslationQueue();
        var coordinator = new ScriptAttemptCoordinator(gate, queue);
        NovelScenarioSnapshot scene = NovelScenarioCandidateCollector.Capture(
            [["message", "A", "こんにちは"]],
            isComplete: true
        );
        var batch = new NovelScriptTranslationBatch(
            "hmr_status",
            scene,
            [new NovelScriptTranslationTarget("こんにちは", "こんにちは")]
        );

        var rejectedReasons = new List<string>();
        var requestErrors = new List<string>();
        Dictionary<string, string>? committed = null;

        var result = await coordinator.ExecuteBatchWithRetriesAsync(
            batch,
            maximumAttempts: 2,
            maximumInFlight: static () => 1,
            urgentPreemptGracePeriod: TimeSpan.FromSeconds(3),
            isActive: static () => true,
            sendPromptAsync: async (_, _, ct) =>
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "https://llm.example.com/v1/chat/completions");
                string raw = await MachineTranslationHttp.SendAndRequireSuccessAsync(
                    client,
                    req,
                    TimeSpan.FromSeconds(5),
                    cancellationToken: ct
                );
                return OpenAiResponse.Read(raw)!;
            },
            tryCommitTranslations: (_, translations) =>
            {
                committed = translations;
                return true;
            },
            onRetryScheduled: static (_, _, _) => 0,
            onRejected: (_, reason) => rejectedReasons.Add(reason),
            onRequestException: (_, ex) => requestErrors.Add(ex.Message)
        );

        Assert.True(result.Succeeded);
        Assert.Empty(rejectedReasons);
        Assert.Single(requestErrors);
        Assert.Contains("429", requestErrors[0]);
        Assert.Equal("你好", committed!["こんにちは"]);
    }

    [Fact]
    public async Task Dynamic_request_timeout_reloads_on_shared_infinite_client_and_distinguishes_urgent_preemption()
    {
        using var handler = new DelegateHttpHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(120), ct);
            var okJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        message = new
                        {
                            content = """{"version":1,"translations":[{"id":"t0000","text":"你好"}]}""",
                        },
                    },
                },
            });
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(okJson),
            };
        });
        using var sharedClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };

        var gate = new RequestInFlightGate();
        var queue = new TranslationQueue();
        var coordinator = new ScriptAttemptCoordinator(gate, queue);
        NovelScenarioSnapshot scene = NovelScenarioCandidateCollector.Capture(
            [["message", "A", "こんにちは"]],
            isComplete: true
        );
        var batch = new NovelScriptTranslationBatch(
            "hmr_timeout_reload",
            scene,
            [new NovelScriptTranslationTarget("こんにちは", "こんにちは")]
        );

        // Attempt 1 uses a 40ms timeout (times out as request-exception, NOT urgent preemption);
        // Attempt 2 dynamically reloads a 2s timeout on the same HttpClient instance and succeeds.
        TimeSpan currentTimeout = TimeSpan.FromMilliseconds(40);
        var retryReasons = new List<(bool Preempted, string Reason)>();
        var preemptedAttempts = new List<int>();

        var result = await coordinator.ExecuteBatchWithRetriesAsync(
            batch,
            maximumAttempts: 2,
            maximumInFlight: static () => 1,
            urgentPreemptGracePeriod: TimeSpan.FromSeconds(5),
            isActive: static () => true,
            sendPromptAsync: async (_, _, ct) =>
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "https://llm.example.com/v1/chat/completions");
                string raw = await MachineTranslationHttp.SendAndRequireSuccessAsync(
                    sharedClient,
                    req,
                    currentTimeout,
                    cancellationToken: ct
                );
                return OpenAiResponse.Read(raw)!;
            },
            tryCommitTranslations: static (_, _) => true,
            onRetryScheduled: (_, preempted, reason) =>
            {
                retryReasons.Add((preempted, reason));
                currentTimeout = TimeSpan.FromSeconds(2);
                return 0;
            },
            onPreempted: preemptedAttempts.Add
        );

        Assert.True(result.Succeeded);
        Assert.Equal([(false, "request-exception")], retryReasons);
        Assert.Empty(preemptedAttempts);

        // Conversely, when urgent preemption cancels caller ct while requestTimeout is long,
        // RunAttemptAsync classifies the cancellation as PreemptedByUrgent.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stallClient = new HttpClient(new StalledBodyHttpHandler())
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        var preemptTask = coordinator.RunAttemptAsync(
            maximumInFlight: static () => 1,
            urgentPreemptGracePeriod: TimeSpan.FromMilliseconds(30),
            isActive: static () => true,
            executeAsync: async ct =>
            {
                started.TrySetResult();
                using var req = new HttpRequestMessage(HttpMethod.Post, "https://llm.example.com/v1/chat/completions");
                return await MachineTranslationHttp.SendAndRequireSuccessAsync(
                    stallClient,
                    req,
                    TimeSpan.FromSeconds(30),
                    cancellationToken: ct
                );
            }
        );

        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(queue.Enqueue("urgent-line", "dialogue", TranslationPriority.Urgent, static () => false));
        var preemptOutcome = await preemptTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(preemptOutcome.Executed);
        Assert.True(preemptOutcome.PreemptedByUrgent);
    }

    private sealed class DelegateHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _send;

        public DelegateHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send)
            : this((req, _) => send(req)) { }

        public DelegateHttpHandler(
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send
        )
        {
            _send = send;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => _send(request, cancellationToken);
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
