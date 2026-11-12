using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Absf;
using AbyssMod;
using AbyssMod.Patches;
using BepInEx.Unity.IL2CPP.Utils.Collections;
using Project;
using Project.Master;
using Project.Master.NoaMessagePack;
using TMPro;
using Utility.Fonts;

namespace AbyssMod.Services;

/// <summary>
/// 翻译管理器：协调 masterdata 字典（m_*）、ui_texts 与 legacy 兜底字典的加载与查询。
/// </summary>
public class TranslationManager
{
    private sealed class TranslationSnapshot
    {
        public static readonly TranslationSnapshot Empty = new(
            new Dictionary<string, Dictionary<string, string>>(),
            new Dictionary<string, Dictionary<string, Dictionary<string, string>>>(),
            null,
            new Dictionary<string, string>(),
            new Dictionary<string, string>(),
            new Dictionary<string, string>(),
            new Dictionary<string, string>(),
            new Dictionary<string, string>()
        );

        public TranslationSnapshot(
            Dictionary<string, Dictionary<string, string>> tables,
            Dictionary<string, Dictionary<string, Dictionary<string, string>>> fieldTables,
            ContextualUiTextIndex uiTexts,
            Dictionary<string, string> names,
            Dictionary<string, string> titles,
            Dictionary<string, string> descriptions,
            Dictionary<string, string> texts,
            Dictionary<string, string> abilityDescriptions
        )
        {
            Tables = tables;
            FieldTables = fieldTables;
            UiTexts = uiTexts;
            Names = names;
            Titles = titles;
            Descriptions = descriptions;
            Texts = texts;
            AbilityDescriptions = abilityDescriptions;
        }

        public Dictionary<string, Dictionary<string, string>> Tables { get; }
        public Dictionary<string, Dictionary<string, Dictionary<string, string>>> FieldTables { get; }
        public ContextualUiTextIndex UiTexts { get; }
        public Dictionary<string, string> Names { get; }
        public Dictionary<string, string> Titles { get; }
        public Dictionary<string, string> Descriptions { get; }
        public Dictionary<string, string> Texts { get; }
        public Dictionary<string, string> AbilityDescriptions { get; }
    }

    private static readonly HashSet<string> CriticalTypes = [TranslationPaths.Names];

    private readonly TranslationCache _cache;
    private readonly FontHelper _font;
    private readonly object _loadLock = new();
    private Task _loadTask;

    private readonly ConcurrentDictionary<string, Task> _loadingNovels = new();
    private readonly ConcurrentDictionary<string, byte> _blockedNovels = new();
    private static readonly TimeSpan MainThreadNovelWaitBudget = TimeSpan.FromMilliseconds(1500);
    private readonly NovelTranslationLoadPolicy _novelLoadPolicy = new(TimeSpan.FromSeconds(30));
    private volatile TranslationSnapshot _snapshot = TranslationSnapshot.Empty;

    public Dictionary<string, string> Names => _snapshot.Names;
    public Dictionary<string, string> Titles => _snapshot.Titles;
    public Dictionary<string, string> Descriptions => _snapshot.Descriptions;

    /// <summary>非剧情类文本的合并字典（ui_misc 及所有本地类别兜底）。</summary>
    public Dictionary<string, string> Texts => _snapshot.Texts;

    public Dictionary<string, string> AbilityDescriptions => _snapshot.AbilityDescriptions;
    public ConcurrentDictionary<string, Dictionary<string, string>> Novels { get; private set; } =
        new();

    public FontHelper Font => _font;

    public TranslationManager(TranslationCache cache, FontHelper font)
    {
        _cache = cache;
        _font = font;
    }

    public void Initialize()
    {
        Plugin.Instance.StartCoroutine(
            _font
                .LoadAsync(() =>
                {
                    Logger.Info($"Font loaded: {_font.Asset.name}");
                    TMP_Settings.fallbackFontAssets.Add(_font.Asset);
                })
                .WrapToIl2Cpp()
        );
        _ = EnsureStaticTranslationsLoadedAsync();
    }

    public Task EnsureStaticTranslationsLoadedAsync()
    {
        lock (_loadLock)
            return _loadTask ??= Task.Run(LoadTranslationAsync);
    }

    public void EnsureStaticTranslationsLoaded()
    {
        EnsureStaticTranslationsLoadedAsync().GetAwaiter().GetResult();
    }

    public Dictionary<string, string> GetTable(string type)
    {
        var snapshot = _snapshot;
        return snapshot.Tables.TryGetValue(type, out var table) ? table : null;
    }

    public Dictionary<string, string> GetFieldTable(string type, string field)
    {
        var snapshot = _snapshot;
        return StaticBundleProtocol.GetFieldTable(snapshot.FieldTables, type, field)
            ?? (snapshot.Tables.TryGetValue(type, out var table) ? table : null);
    }

    public bool TryTranslateUiText(
        string transformPath,
        string sourceText,
        out string translatedText
    )
    {
        translatedText = null;
        var index = _snapshot.UiTexts;
        return index != null && index.TryTranslate(transformPath, sourceText, out translatedText);
    }

    public async Task LoadTranslationAsync()
    {
        var loadedTables = new Dictionary<string, Dictionary<string, string>>();
        var loadedFieldTables =
            new Dictionary<string, Dictionary<string, Dictionary<string, string>>>();

        await _cache.FetchManifestAsync().ConfigureAwait(false);
        bool notifyMissingRemoteTables = _cache.IsRemoteAvailable;

        var bundle = await _cache.LoadStaticBundleAsync().ConfigureAwait(false);
        if (bundle != null)
        {
            foreach (var (type, fields) in bundle)
            {
                loadedFieldTables[type] = fields;
                loadedTables[type] = StaticBundleProtocol.Flatten(fields);
            }
            Logger.Info($"Static translation bundle loaded. Tables: {loadedFieldTables.Count}");
        }
        else
        {
            Logger.Warn("MasterData static translation bundle load failed.");
            if (notifyMissingRemoteTables)
                SafeToast.Warn("加载失败", "MasterData 静态翻译合并包加载失败");
        }

        var tasks = new Dictionary<string, Task<Dictionary<string, string>>>
        {
            [TranslationPaths.Names] = _cache.LoadAsync(TranslationPaths.Names),
        };
        var uiTextsTask = _cache.LoadUiTextsAsync();

        await Task.WhenAll(tasks.Values.Cast<Task>().Append(uiTextsTask)).ConfigureAwait(false);

        foreach (var (type, task) in tasks)
        {
            if (task.Result != null)
            {
                loadedTables[type] = task.Result;
                Logger.Info($"Translation loaded [{type}]. Total: {task.Result.Count}");
            }
            else
            {
                Logger.Warn($"Translation load failed [{type}]");
                if (notifyMissingRemoteTables && CriticalTypes.Contains(type))
                    SafeToast.Warn("加载失败", $"翻译加载失败: {type}");
            }
        }

        ContextualUiTextIndex loadedUiTexts = null;
        if (uiTextsTask.Result != null)
        {
            loadedUiTexts = new ContextualUiTextIndex(uiTextsTask.Result);
            Logger.Info(
                $"Contextual UI text translation loaded. Total: "
                    + ContextualUiTextProtocol.CountEntries(uiTextsTask.Result)
            );
        }
        else
        {
            Logger.Warn("Contextual UI text translation load failed.");
            if (notifyMissingRemoteTables)
                SafeToast.Warn("加载失败", "翻译加载失败: ui_texts");
        }

        var loadedNames = loadedTables.TryGetValue(TranslationPaths.Names, out var names)
            ? names
            : new Dictionary<string, string>();
        var loadedAbilityDescriptions = StaticBundleProtocol.GetFieldTable(
            loadedFieldTables,
            "m_ability_details",
            "description"
        );
        if (loadedAbilityDescriptions == null)
            loadedAbilityDescriptions = loadedTables.TryGetValue(
                "m_ability_details",
                out var abilityDetails
            )
                ? abilityDetails
                : new Dictionary<string, string>();

        var loadedTexts = await BuildLocalAddOnFallbackAsync(loadedTables, loadedFieldTables)
            .ConfigureAwait(false);
        AbilityTextMatcher.Rebuild(loadedAbilityDescriptions);
        TemplateTextMatcher.Rebuild(loadedTexts);

        _snapshot = new TranslationSnapshot(
            loadedTables,
            loadedFieldTables,
            loadedUiTexts,
            loadedNames,
            loadedTexts,
            loadedTexts,
            loadedTexts,
            loadedAbilityDescriptions
        );
    }

    private async Task<Dictionary<string, string>> BuildLocalAddOnFallbackAsync(
        Dictionary<string, Dictionary<string, string>> tables,
        Dictionary<string, Dictionary<string, Dictionary<string, string>>> fieldTables
    )
    {
        var merged = new Dictionary<string, string>();
        var masterKeys = BuildMasterDataKeySet(tables, fieldTables);

        void MergeTable(string type, ISet<string> skipKeys = null)
        {
            if (tables.TryGetValue(type, out var table))
                MergeInto(merged, table, type, skipKeys);
        }

        var language = Config.TranslationLanguage.Value;
        var localCategories = TranslationPaths
            .EnumerateLocalCategories(_cache.CacheDir, language)
            .Where(cat => cat != TranslationPaths.Ui)
            .ToList();

        // 本地 add-on 只补充上游 static bundle 未覆盖的文本。
        if (localCategories.Count > 0)
        {
            var localTasks = localCategories.Select(cat => _cache.LoadAsync(cat)).ToList();
            await Task.WhenAll(localTasks).ConfigureAwait(false);
            for (int i = 0; i < localCategories.Count; i++)
                MergeInto(
                    merged,
                    localTasks[i].Result,
                    $"add-on/{localCategories[i]}",
                    masterKeys
                );
        }

        // 上游 static bundle 是所有 MasterData 字典的权威层。
        foreach (string type in fieldTables.Keys)
        {
            if (type.StartsWith("m_", StringComparison.Ordinal))
                MergeTable(type);
        }

        // names 仅补 MasterData 未覆盖的 key；ui_texts 为路径化递归表，不进入扁平兜底。
        MergeTable(TranslationPaths.Names, masterKeys);

        Logger.Info(
            $"Non-story text fallback merged. Total: {merged.Count} "
                + $"(add-on: {localCategories.Count}, m_* keys: {masterKeys.Count})"
        );
        return merged;
    }

    private static HashSet<string> BuildMasterDataKeySet(
        Dictionary<string, Dictionary<string, string>> tables,
        Dictionary<string, Dictionary<string, Dictionary<string, string>>> fieldTables
    )
    {
        var keys = new HashSet<string>();
        foreach (string type in fieldTables.Keys)
        {
            if (!type.StartsWith("m_", StringComparison.Ordinal))
                continue;
            if (!tables.TryGetValue(type, out var table))
                continue;
            foreach (string key in table.Keys)
                keys.Add(key);
        }
        return keys;
    }

    private static void MergeInto(
        Dictionary<string, string> target,
        Dictionary<string, string> source,
        string label,
        ISet<string> skipKeys = null
    )
    {
        if (source == null || source.Count == 0)
            return;

        int merged = 0;
        foreach (var kv in source)
        {
            if (skipKeys != null && skipKeys.Contains(kv.Key))
                continue;
            target[kv.Key] = kv.Value;
            merged++;
        }

        Logger.Info($"Text fallback '{label}' merged. Added: {merged} (source: {source.Count})");
    }

    private async Task GetNovelTranslationAsync(string novelId, bool forceRefresh = false)
    {
        if (!forceRefresh && Novels.ContainsKey(novelId))
            return;

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var existingTask = _loadingNovels.GetOrAdd(novelId, tcs.Task);

        if (existingTask != tcs.Task)
        {
            await existingTask.ConfigureAwait(false);
            return;
        }

        try
        {
            var translations = await _cache.LoadAsync(TranslationPaths.Novels, novelId)
                .ConfigureAwait(false);
            if (translations != null)
            {
                Novels[novelId] = translations;
                _novelLoadPolicy.MarkSucceeded(novelId);
                Logger.Info($"Scenario translation loaded [{novelId}]. Total: {translations.Count}");
            }
            else
            {
                Logger.Warn($"Translations loaded failed: {novelId}");
                if (_cache.IsRemoteAvailable && !Config.MTEnabled.Value)
                    SafeToast.Warn("加载失败", $"剧本ID: {novelId}");
                _novelLoadPolicy.MarkFailed(novelId, DateTimeOffset.UtcNow);
            }
            tcs.SetResult();
        }
        catch (Exception ex)
        {
            Logger.Warn($"Scenario translation load failed [{novelId}]: {ex.Message}");
            _novelLoadPolicy.MarkFailed(novelId, DateTimeOffset.UtcNow);
            tcs.SetResult();
        }
        finally
        {
            _loadingNovels.TryRemove(novelId, out _);
        }
    }

    public void RequestNovelTranslation(string novelId)
    {
        var now = DateTimeOffset.UtcNow;
        if (string.IsNullOrEmpty(novelId)
            || Novels.ContainsKey(novelId)
            || _loadingNovels.ContainsKey(novelId)
            || !_novelLoadPolicy.CanRequest(novelId, now)
            || !CanLoadRemoteNovel(novelId))
            return;

        if (!_cache.IsRemoteAvailable
            && _cache.IsRemoteConfigured
            && !_cache.HasLocalCache(TranslationPaths.Novels, novelId))
        {
            _novelLoadPolicy.MarkFailed(novelId, now);
            return;
        }

        _ = Task.Run(() => GetNovelTranslationAsync(novelId));
    }

    public void EnsureNovelTranslationLoaded(string novelId)
    {
        var now = DateTimeOffset.UtcNow;
        if (string.IsNullOrEmpty(novelId)
            || Novels.ContainsKey(novelId)
            || !_novelLoadPolicy.CanRequest(novelId, now)
            || !CanLoadRemoteNovel(novelId))
            return;

        var local = _cache.TryLoadLocalOnly(TranslationPaths.Novels, novelId);
        if (local != null)
        {
            Novels[novelId] = local;
            _novelLoadPolicy.MarkSucceeded(novelId);
            if (!_cache.IsLocalCacheCurrent(TranslationPaths.Novels, novelId))
                _ = Task.Run(() => GetNovelTranslationAsync(novelId, forceRefresh: true));
            return;
        }

        if (!_cache.IsRemoteConfigured)
        {
            Novels[novelId] = new Dictionary<string, string>();
            _novelLoadPolicy.MarkSucceeded(novelId);
            return;
        }

        if (!_cache.IsRemoteAvailable)
        {
            _novelLoadPolicy.MarkFailed(novelId, now);
            return;
        }

        Task.Run(() => GetNovelTranslationAsync(novelId)).Wait(MainThreadNovelWaitBudget);
    }

    private bool CanLoadRemoteNovel(string novelId)
    {
        bool allowed = CanLoadRemoteCharacterNovel(novelId);
        if (allowed)
        {
            _blockedNovels.TryRemove(novelId, out _);
            return true;
        }

        Novels.TryRemove(novelId, out _);
        _novelLoadPolicy.MarkFailed(novelId, DateTimeOffset.UtcNow);
        if (_blockedNovels.TryAdd(novelId, 0))
            Logger.Info($"Upstream scenario translation skipped by character availability policy: {novelId}");
        return false;
    }

    private static bool CanLoadRemoteCharacterNovel(string novelId)
    {
        string family = CharacterNovelTranslationPolicy.GetFamily(novelId);
        if (family == null)
            return true;
        bool failClosed = CharacterNovelTranslationPolicy.IsKnownCharacterScript(novelId);

        try
        {
            MasterDataStore store = Engine.Get<MasterDataStore>();
            MCharacters[] characters = store?.GetCache<MCharacters>();
            MNovelCharacters[] characterNovels = store?.GetCache<MNovelCharacters>();
            MNovelCharacterSkins[] skinNovels = store?.GetCache<MNovelCharacterSkins>();
            MCharacterSkins[] skins = store?.GetCache<MCharacterSkins>();
            IServerTimeAccessor serverTime = Engine.Get<IServerTimeAccessor>();
            if (characters == null || serverTime == null)
                return !failClosed;

            for (int i = 0; i < (characterNovels?.Length ?? 0); i++)
            {
                var novel = characterNovels[i];
                if (novel != null
                    && string.Equals(
                        family,
                        CharacterNovelTranslationPolicy.GetFamily(novel.script_id),
                        StringComparison.Ordinal
                    ))
                    return CharacterNovelTranslationPolicy.CanLoadRemote(
                        novelId,
                        novel.script_id,
                        IsCharacterOpen(
                            characters,
                            novel.m_character_id,
                            serverTime.NowTime
                        )
                    );
            }

            for (int i = 0; i < (skinNovels?.Length ?? 0); i++)
            {
                var novel = skinNovels[i];
                if (novel == null
                    || !string.Equals(
                        family,
                        CharacterNovelTranslationPolicy.GetFamily(novel.script_id),
                        StringComparison.Ordinal
                    ))
                    continue;

                for (int j = 0; j < (skins?.Length ?? 0); j++)
                {
                    var skin = skins[j];
                    if (skin != null && skin.id == novel.m_character_skin_id)
                        return CharacterNovelTranslationPolicy.CanLoadRemote(
                            novelId,
                            novel.script_id,
                            IsCharacterOpen(
                                characters,
                                skin.m_character_id,
                                serverTime.NowTime
                            )
                        );
                }

                return false;
            }

            return !failClosed;
        }
        catch (Exception e)
        {
            Logger.Warn($"Character novel open_at check failed [{novelId}]: {e.Message}");
            return !failClosed;
        }
    }

    private static bool IsCharacterOpen(
        MCharacters[] characters,
        long characterId,
        Il2CppSystem.DateTime now
    )
    {
        // ponytail: scene-start master scans stay linear; index them if profiling shows a cost.
        for (int i = 0; i < characters.Length; i++)
        {
            var character = characters[i];
            if (character != null && character.id == characterId)
                return DateTimeExtensions.IsBetween(now, character.open_at, null);
        }

        return false;
    }

}
