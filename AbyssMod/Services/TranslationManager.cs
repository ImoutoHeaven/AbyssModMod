using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Absf;
using Absf.Master;
using Project;
using Project.Master;
using Project.Master.NoaMessagePack;
using TMPro;
using Utility.Fonts;

namespace AbyssMod.Services;

/// <summary>
/// 翻译管理器：协调上游 Yaku/NTR 静态包（names、static、ui_texts、novels/*）的加载与查询（Tier 2）。
/// </summary>
public class TranslationManager
{
    private static TranslationManager _current;

    public static TranslationManager Current
    {
        get => Volatile.Read(ref _current);
        set => Volatile.Write(ref _current, value);
    }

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
            UiTextIndex uiTexts,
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
        public UiTextIndex UiTexts { get; }
        public Dictionary<string, string> Names { get; }
        public Dictionary<string, string> Titles { get; }
        public Dictionary<string, string> Descriptions { get; }
        public Dictionary<string, string> Texts { get; }
        public Dictionary<string, string> AbilityDescriptions { get; }
    }

    private readonly TranslationCache _cache;
    private readonly FontHelper _font;
    private readonly Action<IEnumerator> _startCoroutine;
    private readonly object _loadLock = new();
    private Task _loadTask;

    private readonly ConcurrentDictionary<string, Task> _loadingNovels = new();
    private readonly ConcurrentDictionary<string, byte> _blockedNovels = new();
    private static readonly TimeSpan MainThreadNovelWaitBudget = TimeSpan.FromMilliseconds(1500);
    private readonly NovelTranslationLoadPolicy _novelLoadPolicy = new(TimeSpan.FromSeconds(30));

    private volatile TranslationSnapshot _snapshot = TranslationSnapshot.Empty;
    private volatile MasterDataTranslator _masterDataTranslator;
    private volatile bool _staticLoadCompleted;

    public Dictionary<string, string> Names => _snapshot.Names;
    public Dictionary<string, string> Titles => _snapshot.Titles;
    public Dictionary<string, string> Descriptions => _snapshot.Descriptions;

    /// <summary>非剧情类文本的合并字典（static m_* 表 + 不冲突的 names）。</summary>
    public Dictionary<string, string> Texts => _snapshot.Texts;

    public Dictionary<string, string> AbilityDescriptions => _snapshot.AbilityDescriptions;
    public ConcurrentDictionary<string, Dictionary<string, string>> Novels { get; private set; } =
        new();

    public FontHelper Font => _font;

    public bool MasterDataTranslationReady => _masterDataTranslator != null;
    public bool StaticLoadCompleted => _staticLoadCompleted;

    public TranslationManager(
        TranslationCache cache,
        FontHelper font,
        Action<IEnumerator> startCoroutine = null
    )
    {
        _cache = cache;
        _font = font;
        _startCoroutine = startCoroutine;
    }

    public void Initialize()
    {
        if (_startCoroutine != null && _font != null)
        {
            _startCoroutine(
                _font.LoadAsync(() =>
                {
                    Logger.Info($"Font loaded: {_font.Asset.name}");
                    TMP_Settings.fallbackFontAssets.Add(_font.Asset);
                })
            );
        }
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

    public bool HasMasterDataTranslation(Il2CppSystem.Type cacheType) =>
        _masterDataTranslator?.Contains(cacheType) == true;

    public bool TryTranslateMasterDataCache(
        Il2CppSystem.Type cacheType,
        IMasterLoadResult result,
        out int translatedEntries
    )
    {
        var translator = _masterDataTranslator;
        if (translator != null)
            return translator.TryTranslate(cacheType, result, out translatedEntries);
        translatedEntries = 0;
        return false;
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
        try
        {
            var loadedTables = new Dictionary<string, Dictionary<string, string>>();
            var loadedFieldTables =
                new Dictionary<string, Dictionary<string, Dictionary<string, string>>>();

            await _cache.EnsureManifestLoadedAsync().ConfigureAwait(false);
            bool hasManifest = _cache.HasManifest;

            var bundleTask = _cache.LoadStaticBundleAsync();
            var namesTask = _cache.LoadDictionaryAsync(TranslationPaths.Names);
            var uiTextsTask = _cache.LoadUiTextsAsync();

            await Task.WhenAll(bundleTask, namesTask, uiTextsTask).ConfigureAwait(false);

            var bundle = bundleTask.GetAwaiter().GetResult();
            if (bundle != null)
            {
                foreach (var (type, fields) in bundle)
                {
                    if (!type.StartsWith("m_", StringComparison.Ordinal) || fields == null)
                        continue;
                    loadedFieldTables[type] = fields;
                    loadedTables[type] = StaticBundleProtocol.Flatten(fields);
                }

                _masterDataTranslator = MasterDataTranslator.Create(loadedFieldTables);
                Logger.Info($"Static translation bundle loaded. Tables: {loadedFieldTables.Count}");
            }
            else if (hasManifest && !_cache.IsListedInManifest(TranslationPaths.Static))
            {
                Logger.Info("Static translation bundle is not listed in manifest.");
            }
            else
            {
                Logger.Warn("MasterData static translation bundle load failed.");
                if (hasManifest)
                    SafeToast.Warn("加载失败", "MasterData 静态翻译合并包加载失败");
            }

            var loadedNames = namesTask.GetAwaiter().GetResult();
            if (loadedNames != null)
            {
                loadedTables[TranslationPaths.Names] = loadedNames;
                Logger.Info($"Translation loaded [names]. Total: {loadedNames.Count}");
            }
            else
            {
                loadedNames = new Dictionary<string, string>();
                Logger.Warn("Translation load failed [names]");
                if (hasManifest && _cache.IsListedInManifest(TranslationPaths.Names))
                    SafeToast.Warn("加载失败", "翻译加载失败: names");
            }

            UiTextIndex loadedUiTexts = null;
            var uiTable = uiTextsTask.GetAwaiter().GetResult();
            if (uiTable != null)
            {
                loadedUiTexts = new UiTextIndex(uiTable);
                Logger.Info($"UI text translation loaded. Paths: {uiTable.Count}");
            }
            else
            {
                Logger.Warn("UI text translation load failed.");
                if (hasManifest && _cache.IsListedInManifest(TranslationPaths.UiTexts))
                    SafeToast.Warn("加载失败", "翻译加载失败: ui_texts");
            }

            var loadedAbilityDescriptions = StaticBundleProtocol.GetFieldTable(
                loadedFieldTables,
                "m_ability_details",
                "description"
            );
            if (loadedAbilityDescriptions == null)
            {
                loadedAbilityDescriptions = loadedTables.TryGetValue(
                    "m_ability_details",
                    out var abilityDetails
                )
                    ? abilityDetails
                    : new Dictionary<string, string>();
            }

            var loadedTexts = BuildFallbackDictionary(loadedTables, loadedFieldTables, loadedNames);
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
        catch (Exception ex)
        {
            Logger.Warn($"Static translation load failed: {ex.Message}");
        }
        finally
        {
            _staticLoadCompleted = true;
        }
    }

    private static Dictionary<string, string> BuildFallbackDictionary(
        Dictionary<string, Dictionary<string, string>> tables,
        Dictionary<string, Dictionary<string, Dictionary<string, string>>> fieldTables,
        Dictionary<string, string> names
    )
    {
        var merged = new Dictionary<string, string>();
        var masterKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (string type in fieldTables.Keys)
        {
            if (!type.StartsWith("m_", StringComparison.Ordinal))
                continue;
            if (!tables.TryGetValue(type, out var table) || table == null)
                continue;
            foreach (var kv in table)
            {
                masterKeys.Add(kv.Key);
                merged[kv.Key] = kv.Value;
            }
        }

        if (names != null)
        {
            foreach (var kv in names)
            {
                if (!masterKeys.Contains(kv.Key))
                    merged[kv.Key] = kv.Value;
            }
        }

        Logger.Info(
            $"Non-story text fallback merged. Total: {merged.Count} (m_* keys: {masterKeys.Count})"
        );
        return merged;
    }

    private async Task GetNovelTranslationAsync(string novelId, bool forceRevalidate = false)
    {
        string resourceKey = $"{TranslationPaths.Novels}/{novelId}";
        if (!forceRevalidate && Novels.ContainsKey(novelId) && !_cache.ShouldRevalidate(resourceKey))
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
            if (_cache.ShouldRevalidate(resourceKey))
                await _cache.RevalidateManifestAsync().ConfigureAwait(false);

            var translations = await _cache
                .LoadDictionaryAsync(resourceKey)
                .ConfigureAwait(false);
            if (translations != null)
            {
                Novels[novelId] = translations;
                _novelLoadPolicy.MarkSucceeded(novelId);
                Logger.Info($"Scenario translation loaded [{novelId}]. Total: {translations.Count}");
            }
            else if (_cache.HasManifest && !_cache.IsListedInManifest(resourceKey))
            {
                Novels.TryRemove(novelId, out _);
                _novelLoadPolicy.MarkFailed(novelId, DateTimeOffset.UtcNow);
                Logger.Info($"Scenario is not translated yet: {novelId}");
            }
            else
            {
                Logger.Warn($"Translations loaded failed: {novelId}");
                if (_cache.HasManifest && !Config.MTEnabled.Value)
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
        if (string.IsNullOrEmpty(novelId))
            return;

        string resourceKey = $"{TranslationPaths.Novels}/{novelId}";
        var now = DateTimeOffset.UtcNow;
        if (
            (Novels.ContainsKey(novelId) && !_cache.ShouldRevalidate(resourceKey))
            || _loadingNovels.ContainsKey(novelId)
            || !_novelLoadPolicy.CanRequest(novelId, now)
            || !CanLoadRemoteNovel(novelId)
        )
            return;

        _ = Task.Run(() => GetNovelTranslationAsync(novelId));
    }

    public void EnsureNovelTranslationLoaded(string novelId)
    {
        if (string.IsNullOrEmpty(novelId))
            return;

        string resourceKey = $"{TranslationPaths.Novels}/{novelId}";
        var now = DateTimeOffset.UtcNow;
        if (
            (Novels.ContainsKey(novelId) && !_cache.ShouldRevalidate(resourceKey))
            || !_novelLoadPolicy.CanRequest(novelId, now)
            || !CanLoadRemoteNovel(novelId)
        )
            return;

        var local = _cache.TryLoadLocalDictionary(resourceKey);
        if (local != null)
        {
            Novels[novelId] = local;
            _novelLoadPolicy.MarkSucceeded(novelId);
            if (_cache.ShouldRevalidate(resourceKey))
                _ = Task.Run(() => GetNovelTranslationAsync(novelId, forceRevalidate: true));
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
        for (int i = 0; i < characters.Length; i++)
        {
            var character = characters[i];
            if (character != null && character.id == characterId)
                return DateTimeExtensions.IsBetween(now, character.open_at, null);
        }

        return false;
    }
}
