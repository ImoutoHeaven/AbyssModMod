#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AbyssMod.Services;

public enum NovelMachineTranslationMode
{
    Sentence = 0,
    Script = 1,
}

internal sealed class NovelScenarioSnapshot
{
    public NovelScenarioSnapshot(
        IReadOnlyList<IReadOnlyList<string>> rows,
        IReadOnlyList<string> candidates,
        bool isComplete
    )
    {
        Rows = rows;
        Candidates = candidates;
        IsComplete = isComplete && rows.Count > 0;
    }

    public IReadOnlyList<IReadOnlyList<string>> Rows { get; }

    public IReadOnlyList<string> Candidates { get; }

    public bool IsComplete { get; }
}

internal sealed record NovelScriptSceneWork(
    NovelScenarioSnapshot Scene,
    IReadOnlyList<string> Candidates
);

internal sealed class NovelScriptSceneCoalescer
{
    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly List<DispatchLease> _activeLeases = new();

    public int Submit(
        string sceneId,
        NovelScenarioSnapshot scene,
        IReadOnlyList<string> candidates,
        out int selectedRows
    )
    {
        var incomingTemplates = BuildTemplateSet(candidates);
        lock (_lock)
        {
            int generation = 1;
            NovelScriptSceneWork selected = new(scene, candidates.ToArray());
            HashSet<string> selectedTemplates = incomingTemplates;
            if (_entries.TryGetValue(sceneId, out Entry? current))
            {
                generation = current.Generation + 1;
                if (!IsBetter(scene, current.Work.Scene))
                {
                    selected = current.Work;
                    selectedTemplates = current.Templates;
                }
            }

            _entries[sceneId] = new Entry(generation, selected, selectedTemplates);
            selectedRows = selected.Scene.Rows.Count;
            return generation;
        }
    }

    public bool IsHolding(string template)
    {
        if (string.IsNullOrEmpty(template))
            return false;

        lock (_lock)
        {
            foreach (var entry in _entries.Values)
            {
                if (entry.Templates.Contains(template))
                    return true;
            }

            for (int i = 0; i < _activeLeases.Count; i++)
            {
                if (_activeLeases[i].Templates.Contains(template))
                    return true;
            }

            return false;
        }
    }

    public bool TryBeginDispatch(
        string sceneId,
        int generation,
        out NovelScriptSceneWork? work,
        out IDisposable? lease
    )
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(sceneId, out Entry? current)
                || current.Generation != generation)
            {
                work = null;
                lease = null;
                return false;
            }

            _entries.Remove(sceneId);
            var dispatchLease = new DispatchLease(this, current.Templates);
            _activeLeases.Add(dispatchLease);
            work = current.Work;
            lease = dispatchLease;
            return true;
        }
    }

    private void ReleaseLease(DispatchLease lease)
    {
        lock (_lock)
            _activeLeases.Remove(lease);
    }

    private static HashSet<string> BuildTemplateSet(IReadOnlyList<string> candidates)
    {
        var templates = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < candidates.Count; i++)
        {
            string source = candidates[i];
            if (string.IsNullOrWhiteSpace(source))
                continue;
            var (template, _) = MachineTranslationTemplate.Normalize(source);
            if (!string.IsNullOrEmpty(template))
                templates.Add(template);
        }

        return templates;
    }

    private static bool IsBetter(
        NovelScenarioSnapshot incoming,
        NovelScenarioSnapshot current
    )
    {
        if (incoming.IsComplete != current.IsComplete)
            return incoming.IsComplete;
        return incoming.Rows.Count >= current.Rows.Count;
    }

    private sealed record Entry(
        int Generation,
        NovelScriptSceneWork Work,
        HashSet<string> Templates
    );

    private sealed class DispatchLease : IDisposable
    {
        private readonly NovelScriptSceneCoalescer _owner;
        private int _disposed;

        public DispatchLease(NovelScriptSceneCoalescer owner, HashSet<string> templates)
        {
            _owner = owner;
            Templates = templates;
        }

        public HashSet<string> Templates { get; }

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 0)
                _owner.ReleaseLease(this);
        }
    }
}

internal sealed class NovelScriptRetryRegistry
{
    private readonly object _lock = new();
    private readonly HashSet<string> _scenes;
    private readonly Dictionary<string, long> _failureEpochs = new(StringComparer.Ordinal);

    public NovelScriptRetryRegistry()
        : this(Array.Empty<string>()) { }

    private NovelScriptRetryRegistry(IEnumerable<string> scenes)
    {
        _scenes = new HashSet<string>(scenes, StringComparer.Ordinal);
    }

    public int Count
    {
        get
        {
            lock (_lock)
                return _scenes.Count;
        }
    }

    public bool Contains(string sceneId)
    {
        lock (_lock)
            return _scenes.Contains(sceneId);
    }

    public long GetFailureEpoch(string sceneId)
    {
        if (string.IsNullOrEmpty(sceneId))
            return 0;

        lock (_lock)
            return _failureEpochs.TryGetValue(sceneId, out long epoch) ? epoch : 0;
    }

    public bool Mark(string sceneId)
    {
        if (string.IsNullOrEmpty(sceneId))
            return false;

        lock (_lock)
        {
            _failureEpochs[sceneId] =
                (_failureEpochs.TryGetValue(sceneId, out long epoch) ? epoch : 0) + 1;
            return _scenes.Add(sceneId);
        }
    }

    public bool Complete(string sceneId)
    {
        lock (_lock)
            return _scenes.Remove(sceneId);
    }

    public bool TryComplete(string sceneId, long expectedFailureEpoch)
    {
        lock (_lock)
        {
            long current = _failureEpochs.TryGetValue(sceneId, out long epoch) ? epoch : 0;
            if (current != expectedFailureEpoch)
                return false;
            return _scenes.Remove(sceneId);
        }
    }

    public string Serialize()
    {
        lock (_lock)
            return JsonSerializer.Serialize(
                _scenes.OrderBy(scene => scene, StringComparer.Ordinal).ToArray()
            );
    }

    public static bool TryDeserialize(string? json, out NovelScriptRetryRegistry registry)
    {
        registry = new NovelScriptRetryRegistry();
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            string[]? scenes = JsonSerializer.Deserialize<string[]>(json);
            if (scenes == null)
                return false;

            registry = new NovelScriptRetryRegistry(
                scenes.Where(scene => !string.IsNullOrEmpty(scene))
            );
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

internal static class NovelScenarioCandidateCollector
{
    private static readonly HashSet<string> MessageCommands = new(
        [
            "message",
            "l2dmessage",
            "dotmessage",
            "asyncdotmessage",
            "messagetextcenter",
            "messagetextunder",
        ],
        StringComparer.OrdinalIgnoreCase
    );

    public static IReadOnlyList<string> Collect(IEnumerable<IReadOnlyList<string>> rows) =>
        Capture(rows, isComplete: true).Candidates;

    public static NovelScenarioSnapshot Capture(
        IEnumerable<IReadOnlyList<string>?>? rows,
        bool isComplete
    )
    {
        var capturedRows = new List<IReadOnlyList<string>>();
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (rows == null)
            return new NovelScenarioSnapshot(capturedRows, candidates, isComplete: false);

        foreach (var row in rows)
        {
            if (row == null)
            {
                isComplete = false;
                continue;
            }

            var copy = row.ToArray();
            capturedRows.Add(copy);
            if (TryGetTranslatableText(copy, out string text)
                && MachineTranslationTextProtection.HasKana(text)
                && seen.Add(text))
                candidates.Add(text);
        }

        return new NovelScenarioSnapshot(capturedRows, candidates, isComplete);
    }

    public static IReadOnlyList<string> CollectSceneIds(
        string rootSceneId,
        NovelScenarioSnapshot scene
    )
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string trimmedRoot = rootSceneId?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(trimmedRoot) && seen.Add(trimmedRoot))
            ids.Add(trimmedRoot);

        if (scene == null)
            return ids;

        for (int i = 0; i < scene.Rows.Count; i++)
        {
            var row = scene.Rows[i];
            if (row == null || row.Count <= 1)
                continue;

            if (!string.Equals(row[0]?.Trim(), "file", StringComparison.OrdinalIgnoreCase))
                continue;

            string segmentId = row[1]?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(segmentId) && seen.Add(segmentId))
                ids.Add(segmentId);
        }

        return ids;
    }

    public static (IReadOnlyList<string> Unresolved, int StaticHits, int KnownHits) FilterCandidates(
        string rootSceneId,
        NovelScenarioSnapshot scene,
        Func<string, string, bool> hasStaticTranslation,
        Func<string, bool> hasKnownTranslation
    )
    {
        var seenInRows = new HashSet<string>(StringComparer.Ordinal);
        var missingStaticInAnySegment = new HashSet<string>(StringComparer.Ordinal);
        string activeSceneId = rootSceneId?.Trim() ?? string.Empty;

        for (int i = 0; i < scene.Rows.Count; i++)
        {
            var row = scene.Rows[i];
            if (row == null || row.Count == 0)
                continue;

            if (row.Count > 1
                && string.Equals(row[0]?.Trim(), "file", StringComparison.OrdinalIgnoreCase))
            {
                string segmentId = row[1]?.Trim() ?? string.Empty;
                if (!string.IsNullOrEmpty(segmentId))
                {
                    activeSceneId = segmentId;
                    continue;
                }
            }

            if (!TryGetTranslatableText(row, out string text)
                || !MachineTranslationTextProtection.HasKana(text))
                continue;

            seenInRows.Add(text);
            if (!hasStaticTranslation(activeSceneId, text))
                missingStaticInAnySegment.Add(text);
        }

        var unresolved = new List<string>(scene.Candidates.Count);
        int staticHits = 0;
        int knownHits = 0;
        foreach (string candidate in scene.Candidates)
        {
            bool coveredByStatic = seenInRows.Contains(candidate)
                ? !missingStaticInAnySegment.Contains(candidate)
                : hasStaticTranslation(rootSceneId?.Trim() ?? string.Empty, candidate);
            if (coveredByStatic)
            {
                staticHits++;
                continue;
            }

            if (hasKnownTranslation(candidate))
            {
                knownHits++;
                continue;
            }

            unresolved.Add(candidate);
        }

        return (unresolved, staticHits, knownHits);
    }

    internal static bool TryGetTranslatableText(
        IReadOnlyList<string> row,
        out string text
    )
    {
        text = string.Empty;
        if (row == null || row.Count <= 2)
            return false;

        string command = row[0]?.Trim() ?? string.Empty;
        if (!MessageCommands.Contains(command)
            && !string.Equals(command, "select", StringComparison.OrdinalIgnoreCase))
            return false;

        text = row[2];
        return !string.IsNullOrEmpty(text);
    }
}

internal readonly record struct NovelScriptTranslationTarget(string Source, string Template);

internal sealed record NovelScriptBatchPlan(
    NovelScriptTranslationBatch Batch,
    IReadOnlyList<string> FallbackCandidates,
    IReadOnlyCollection<string> ReservedTemplates
);

internal static class NovelScriptTranslationProtocol
{
    public const int Version = 1;

    public static bool CanUse(
        NovelMachineTranslationMode mode,
        string? engine,
        bool hasCompleteScene
    )
    {
        if (mode != NovelMachineTranslationMode.Script || !hasCompleteScene)
            return false;

        string normalized = (engine ?? "openai").Trim().ToLowerInvariant();
        return normalized != "sugoi" && normalized != "libre";
    }

    public static int GetMaximumAttempts(int configuredRetries) =>
        1 + Math.Max(3, configuredRetries);

    public static string BuildRetryPrompt(string prompt, string? previousFailure)
    {
        if (string.IsNullOrEmpty(previousFailure))
            return prompt;

        return "上一次整幕响应未通过验证，原因："
            + previousFailure
            + "。请从头生成完整 JSON，逐项核对数量、ID、顺序和所有 token。\n"
            + prompt;
    }

}

internal sealed class NovelScriptTranslationBatch
{
    public const int DefaultMaxTargetsPerBatch = 24;
    public const int DefaultContextPaddingRows = 16;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly IReadOnlyList<TargetState> _targets;

    public NovelScriptTranslationBatch(
        string sceneId,
        NovelScenarioSnapshot scene,
        IEnumerable<NovelScriptTranslationTarget> targets
    )
    {
        var targetStates = new List<TargetState>();
        var byTemplate = new Dictionary<string, TargetState>(StringComparer.Ordinal);
        var idBySource = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var target in targets)
        {
            if (string.IsNullOrEmpty(target.Source) || string.IsNullOrEmpty(target.Template))
                continue;

            if (!byTemplate.TryGetValue(target.Template, out var state))
            {
                state = new TargetState(
                    $"t{targetStates.Count:D4}",
                    target.Template,
                    MachineTranslationTextProtection.Protect(NormalizeSceneText(target.Template))
                );
                byTemplate.Add(target.Template, state);
                targetStates.Add(state);
            }

            idBySource[target.Source] = state.Id;
        }

        _targets = targetStates;
        var occurrences = targetStates.ToDictionary(
            target => target.Id,
            _ => new List<int>(),
            StringComparer.Ordinal
        );
        var sceneRows = new List<SceneRowPayload>(scene.Rows.Count);
        for (int i = 0; i < scene.Rows.Count; i++)
        {
            string[] fields = scene.Rows[i].ToArray();
            if (NovelScenarioCandidateCollector.TryGetTranslatableText(
                    fields,
                    out string text
                ))
            {
                fields[2] = NormalizeSceneText(text);
                if (idBySource.TryGetValue(text, out string? id))
                    occurrences[id].Add(i);
            }

            sceneRows.Add(new SceneRowPayload { Row = i, Fields = fields });
        }

        Prompt = JsonSerializer.Serialize(
            new ScriptRequestPayload
            {
                Version = NovelScriptTranslationProtocol.Version,
                SceneId = sceneId ?? string.Empty,
                Scene = sceneRows,
                Targets = targetStates.Select(target => new TargetPayload
                {
                    Id = target.Id,
                    Source = target.Protected.Text,
                    Occurrences = occurrences[target.Id],
                }).ToList(),
            },
            JsonOptions
        );
    }

    public string Prompt { get; }

    public int TargetCount => _targets.Count;

    public static IReadOnlyList<NovelScriptBatchPlan> CreateBatches(
        string sceneId,
        NovelScenarioSnapshot scene,
        IReadOnlyList<NovelScriptTranslationTarget> targets,
        int maxTargetsPerBatch = DefaultMaxTargetsPerBatch,
        int contextPaddingRows = DefaultContextPaddingRows
    )
    {
        int chunkSize = Math.Max(1, maxTargetsPerBatch);
        int padding = Math.Max(0, contextPaddingRows);
        var orderedGroups = new List<(string Template, List<NovelScriptTranslationTarget> Items)>();
        var groupIndexByTemplate = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var target in targets)
        {
            if (string.IsNullOrEmpty(target.Source) || string.IsNullOrEmpty(target.Template))
                continue;

            if (!groupIndexByTemplate.TryGetValue(target.Template, out int groupIndex))
            {
                groupIndex = orderedGroups.Count;
                groupIndexByTemplate.Add(target.Template, groupIndex);
                orderedGroups.Add((target.Template, new List<NovelScriptTranslationTarget>()));
            }

            orderedGroups[groupIndex].Items.Add(target);
        }

        if (orderedGroups.Count == 0)
            return Array.Empty<NovelScriptBatchPlan>();

        var rowSpanBySource = new Dictionary<string, (int MinRow, int MaxRow)>(
            StringComparer.Ordinal
        );
        for (int i = 0; i < scene.Rows.Count; i++)
        {
            if (NovelScenarioCandidateCollector.TryGetTranslatableText(
                    scene.Rows[i],
                    out string text
                ))
            {
                if (rowSpanBySource.TryGetValue(text, out var span))
                    rowSpanBySource[text] = (span.MinRow, i);
                else
                    rowSpanBySource.Add(text, (i, i));
            }
        }

        var plans = new List<NovelScriptBatchPlan>(
            (orderedGroups.Count + chunkSize - 1) / chunkSize
        );
        for (int offset = 0; offset < orderedGroups.Count; offset += chunkSize)
        {
            int count = Math.Min(chunkSize, orderedGroups.Count - offset);
            var chunkTargets = new List<NovelScriptTranslationTarget>();
            var chunkTemplates = new HashSet<string>(StringComparer.Ordinal);
            var chunkCandidates = new List<string>();
            var seenSources = new HashSet<string>(StringComparer.Ordinal);
            int minRow = int.MaxValue;
            int maxRow = int.MinValue;

            for (int i = 0; i < count; i++)
            {
                var group = orderedGroups[offset + i];
                chunkTemplates.Add(group.Template);
                foreach (var item in group.Items)
                {
                    chunkTargets.Add(item);
                    if (seenSources.Add(item.Source))
                    {
                        chunkCandidates.Add(item.Source);
                        if (rowSpanBySource.TryGetValue(item.Source, out var span))
                        {
                            if (span.MinRow < minRow)
                                minRow = span.MinRow;
                            if (span.MaxRow > maxRow)
                                maxRow = span.MaxRow;
                        }
                    }
                }
            }

            NovelScenarioSnapshot chunkScene = scene;
            if (minRow <= maxRow && scene.Rows.Count > 0)
            {
                int startRow = Math.Max(0, minRow - padding);
                int endRow = Math.Min(scene.Rows.Count - 1, maxRow + padding);
                if (startRow > 0 || endRow < scene.Rows.Count - 1)
                {
                    var slicedRows = new List<IReadOnlyList<string>>(endRow - startRow + 1);
                    for (int row = startRow; row <= endRow; row++)
                        slicedRows.Add(scene.Rows[row]);
                    chunkScene = new NovelScenarioSnapshot(
                        slicedRows,
                        chunkCandidates,
                        scene.IsComplete
                    );
                }
            }

            plans.Add(
                new NovelScriptBatchPlan(
                    new NovelScriptTranslationBatch(sceneId, chunkScene, chunkTargets),
                    chunkCandidates,
                    chunkTemplates
                )
            );
        }

        return plans;
    }

    public bool TryParseResponse(
        string? response,
        out Dictionary<string, string> translations
    ) => TryParseResponse(response, out translations, out _);

    public bool TryParseResponse(
        string? response,
        out Dictionary<string, string> translations,
        out string rejectionReason
    )
    {
        translations = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(response))
        {
            rejectionReason = "empty-response";
            return false;
        }

        try
        {
            var document = JsonSerializer.Deserialize<ScriptResponsePayload>(
                StripCodeFence(response),
                JsonOptions
            );
            if (document == null)
            {
                rejectionReason = "invalid-json";
                return false;
            }
            if (document.Version != NovelScriptTranslationProtocol.Version)
            {
                rejectionReason = $"version-mismatch expected={NovelScriptTranslationProtocol.Version} actual={document.Version}";
                return false;
            }
            if (document.Translations == null)
            {
                rejectionReason = "missing-translations";
                return false;
            }
            if (document.Translations.Count != _targets.Count)
            {
                rejectionReason = $"count-mismatch expected={_targets.Count} actual={document.Translations.Count}";
                return false;
            }

            for (int i = 0; i < _targets.Count; i++)
            {
                TargetState expected = _targets[i];
                TranslationPayload? actual = document.Translations[i];
                if (actual == null)
                {
                    rejectionReason = $"null-entry index={i}";
                    return false;
                }
                if (!string.Equals(actual.Id, expected.Id, StringComparison.Ordinal))
                {
                    rejectionReason = $"id-mismatch index={i} expected={expected.Id} actual={actual.Id}";
                    return false;
                }
            }

            string? firstEntryRejection = null;
            for (int i = 0; i < _targets.Count; i++)
            {
                TargetState expected = _targets[i];
                TranslationPayload actual = document.Translations[i]!;
                if (string.IsNullOrWhiteSpace(actual.Text))
                {
                    firstEntryRejection ??= $"empty-text id={expected.Id}";
                    continue;
                }
                if (!expected.Protected.TryRestore(actual.Text.Trim(), out string restored))
                {
                    firstEntryRejection ??= $"token-mismatch id={expected.Id}";
                    continue;
                }
                if (string.IsNullOrWhiteSpace(restored))
                {
                    firstEntryRejection ??= $"empty-restored-text id={expected.Id}";
                    continue;
                }

                translations.TryAdd(expected.Template, restored);
            }

            if (translations.Count == 0)
            {
                rejectionReason = firstEntryRejection ?? "no-accepted-entries";
                return false;
            }

            rejectionReason = "ok";
            return true;
        }
        catch (JsonException)
        {
            rejectionReason = "invalid-json";
            return false;
        }
        catch (ArgumentException)
        {
            rejectionReason = "duplicate-template";
            return false;
        }
    }

    private static string NormalizeSceneText(string text) =>
        text.Replace("%user%", "<user>", StringComparison.Ordinal)
            .Replace("\\r\\n", "<br>", StringComparison.Ordinal)
            .Replace("\\n", "<br>", StringComparison.Ordinal)
            .Replace("\\r", "<br>", StringComparison.Ordinal)
            .Replace("\r\n", "<br>", StringComparison.Ordinal)
            .Replace("\r", "<br>", StringComparison.Ordinal)
            .Replace("\n", "<br>", StringComparison.Ordinal);

    private static string StripCodeFence(string response)
    {
        string trimmed = response.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
            return trimmed;

        int start = trimmed.IndexOf('\n');
        int end = trimmed.LastIndexOf("```", StringComparison.Ordinal);
        return start >= 0 && end > start
            ? trimmed.Substring(start + 1, end - start - 1).Trim()
            : trimmed;
    }

    private sealed record TargetState(
        string Id,
        string Template,
        ProtectedMachineTranslationText Protected
    );

    private sealed class ScriptRequestPayload
    {
        public int Version { get; set; }
        public string SceneId { get; set; } = string.Empty;
        public List<SceneRowPayload> Scene { get; set; } = new();
        public List<TargetPayload> Targets { get; set; } = new();
    }

    private sealed class SceneRowPayload
    {
        public int Row { get; set; }
        public IReadOnlyList<string> Fields { get; set; } = Array.Empty<string>();
    }

    private sealed class TargetPayload
    {
        public string Id { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public IReadOnlyList<int> Occurrences { get; set; } = Array.Empty<int>();
    }

    private sealed class ScriptResponsePayload
    {
        public int Version { get; set; }
        public List<TranslationPayload?>? Translations { get; set; }
    }

    private sealed class TranslationPayload
    {
        public string Id { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
    }
}
