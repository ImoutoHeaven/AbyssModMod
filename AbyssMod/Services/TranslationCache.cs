#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AbyssMod.Services;

/// <summary>
/// 自包含的 Yaku 扁平 MD5 清单翻译缓存管理器（Tier 2）。
/// </summary>
public sealed class TranslationCache
{
    public const long MaxResourceBytes = 64L * 1024 * 1024;
    public static readonly TimeSpan DefaultRevalidateCooldown = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private static readonly Encoding Utf8 = new UTF8Encoding(false);

    private readonly string _manifestRootUrl;
    private readonly string _dictionaryCdn;
    private readonly string _cacheRoot;
    private readonly string _languageTag;
    private readonly string _manifestIndexPath;
    private readonly HttpClient _client;
    private readonly TimeSpan _revalidateCooldown;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Action<string>? _logInfo;
    private readonly Action<string>? _logWarn;

    private readonly SemaphoreSlim _manifestLock = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _keyLocks = new(
        StringComparer.Ordinal
    );

    private Dictionary<string, string>? _manifest;
    private Dictionary<string, string> _localIndex = new(StringComparer.Ordinal);
    private bool _manifestAttempted;
    private bool _manifestSucceeded;
    private bool _localIndexLoaded;
    private long _lastManifestAttemptUtcTicks = DateTimeOffset.MinValue.UtcTicks;

    public TranslationCache(
        string manifestRootUrl,
        string dictionaryCdn,
        string cacheRoot,
        string language,
        HttpClient client,
        Action<string>? logInfo = null,
        Action<string>? logWarn = null
    )
        : this(
            manifestRootUrl,
            dictionaryCdn,
            cacheRoot,
            language,
            client,
            DefaultRevalidateCooldown,
            () => DateTimeOffset.UtcNow,
            logInfo,
            logWarn
        ) { }

    internal TranslationCache(
        string manifestRootUrl,
        string dictionaryCdn,
        string cacheRoot,
        string language,
        HttpClient client,
        TimeSpan revalidateCooldown,
        Func<DateTimeOffset> utcNow,
        Action<string>? logInfo = null,
        Action<string>? logWarn = null
    )
    {
        _manifestRootUrl = (manifestRootUrl ?? string.Empty).Trim().TrimEnd('/');
        _dictionaryCdn = (dictionaryCdn ?? string.Empty).Trim().TrimEnd('/');
        _cacheRoot = cacheRoot;
        _languageTag = TranslationPaths.NormalizeLanguageTag(language);
        _manifestIndexPath = TranslationPaths.BuildManifestIndexPath(_cacheRoot, _languageTag);
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _revalidateCooldown = revalidateCooldown;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _logInfo = logInfo;
        _logWarn = logWarn;

        Directory.CreateDirectory(
            TranslationPaths.BuildStaticCacheDirectory(_cacheRoot, _languageTag)
        );
    }

    public string CacheDir => _cacheRoot;
    public string LanguageTag => _languageTag;
    public bool HasManifest => Volatile.Read(ref _manifestSucceeded);

    public bool IsListedInManifest(string resourceKey)
    {
        string normalized = TranslationPaths.ValidateResourceKey(resourceKey);
        var manifest = Volatile.Read(ref _manifest);
        return manifest != null && manifest.ContainsKey(normalized);
    }

    public bool ShouldRevalidate(string resourceKey)
    {
        string normalized = TranslationPaths.ValidateResourceKey(resourceKey);
        bool listed = IsListedInManifest(normalized);
        if (listed)
            return false;

        long elapsedTicks = _utcNow().UtcTicks - Interlocked.Read(ref _lastManifestAttemptUtcTicks);
        return elapsedTicks >= _revalidateCooldown.Ticks;
    }

    public async Task EnsureManifestLoadedAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _manifestAttempted))
            return;

        await FetchManifestInternalAsync(force: false, cancellationToken).ConfigureAwait(false);
    }

    public Task RevalidateManifestAsync(CancellationToken cancellationToken = default) =>
        FetchManifestInternalAsync(force: true, cancellationToken);

    private async Task FetchManifestInternalAsync(bool force, CancellationToken cancellationToken)
    {
        await _manifestLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureLocalIndexLoadedLocked();

            if (!force && _manifestAttempted)
                return;

            DateTimeOffset now = _utcNow();
            if (
                force
                && _manifestAttempted
                && (now.UtcTicks - Interlocked.Read(ref _lastManifestAttemptUtcTicks)) < _revalidateCooldown.Ticks
            )
                return;

            _manifestAttempted = true;
            Interlocked.Exchange(ref _lastManifestAttemptUtcTicks, now.UtcTicks);

            string url = TranslationPaths.BuildManifestUrl(_manifestRootUrl, _languageTag);
            try
            {
                using var response = await _client
                    .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    _logWarn?.Invoke($"Manifest fetch returned {(int)response.StatusCode}: {url}");
                    return;
                }

                byte[] bytes = await BoundedHttpContentReader
                    .ReadAsync(response.Content, MaxResourceBytes, cancellationToken)
                    .ConfigureAwait(false);
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(bytes);
                if (parsed == null)
                {
                    _logWarn?.Invoke("Remote manifest parse returned null.");
                    return;
                }

                _manifest = new Dictionary<string, string>(parsed, StringComparer.Ordinal);
                _manifestSucceeded = true;
                _logInfo?.Invoke($"Manifest loaded ({_languageTag}). Entries: {_manifest.Count}");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                _logWarn?.Invoke($"Manifest fetch failed ({url}): {e.Message}");
            }
        }
        finally
        {
            _manifestLock.Release();
        }
    }

    public Task<Dictionary<string, string>?> LoadDictionaryAsync(
        string resourceKey,
        CancellationToken cancellationToken = default
    ) => LoadResourceAsync<Dictionary<string, string>>(resourceKey, cancellationToken);

    public Task<Dictionary<string, Dictionary<string, string>>?> LoadUiTextsAsync(
        CancellationToken cancellationToken = default
    ) =>
        LoadResourceAsync<Dictionary<string, Dictionary<string, string>>>(
            TranslationPaths.UiTexts,
            cancellationToken
        );

    public Task<
        Dictionary<string, Dictionary<string, Dictionary<string, string>>>?
    > LoadStaticBundleAsync(CancellationToken cancellationToken = default) =>
        LoadResourceAsync<Dictionary<string, Dictionary<string, Dictionary<string, string>>>>(
            TranslationPaths.Static,
            cancellationToken
        );

    public Dictionary<string, string>? TryLoadLocalDictionary(string resourceKey)
    {
        string normalized = TranslationPaths.ValidateResourceKey(resourceKey);
        string cachePath = TranslationPaths.BuildResourceCachePath(
            _cacheRoot,
            _languageTag,
            normalized
        );
        return File.Exists(cachePath)
            ? TryReadJsonFile<Dictionary<string, string>>(cachePath)
            : null;
    }

    private async Task<T?> LoadResourceAsync<T>(
        string resourceKey,
        CancellationToken cancellationToken
    )
        where T : class
    {
        string normalized = TranslationPaths.ValidateResourceKey(resourceKey);
        await EnsureManifestLoadedAsync(cancellationToken).ConfigureAwait(false);

        string cachePath = TranslationPaths.BuildResourceCachePath(
            _cacheRoot,
            _languageTag,
            normalized
        );
        var keyLock = _keyLocks.GetOrAdd(normalized, _ => new SemaphoreSlim(1, 1));
        await keyLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? remoteHash = null;
            bool manifestSucceeded;
            string? localHash;
            await _manifestLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                EnsureLocalIndexLoadedLocked();
                manifestSucceeded = _manifestSucceeded;
                if (_manifest != null)
                    _manifest.TryGetValue(normalized, out remoteHash);
                _localIndex.TryGetValue(normalized, out localHash);
            }
            finally
            {
                _manifestLock.Release();
            }

            if (manifestSucceeded && string.IsNullOrEmpty(remoteHash))
            {
                // Manifest loaded and does not list this key.
                return null;
            }

            bool hasLocalFile = File.Exists(cachePath);
            if (!manifestSucceeded)
            {
                // Offline fallback: use existing local file if present.
                return hasLocalFile ? TryReadJsonFile<T>(cachePath) : null;
            }

            if (
                hasLocalFile
                && !string.IsNullOrEmpty(localHash)
                && string.Equals(localHash, remoteHash, StringComparison.OrdinalIgnoreCase)
            )
            {
                var cached = TryReadJsonFile<T>(cachePath);
                if (cached != null)
                    return cached;
            }

            string url = TranslationPaths.BuildDictionaryUrl(
                _dictionaryCdn,
                _languageTag,
                normalized
            );
            try
            {
                using var response = await _client
                    .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    _logWarn?.Invoke($"Dictionary fetch returned {(int)response.StatusCode}: {url}");
                    return hasLocalFile ? TryReadJsonFile<T>(cachePath) : null;
                }

                byte[] bytes = await BoundedHttpContentReader
                    .ReadAsync(response.Content, MaxResourceBytes, cancellationToken)
                    .ConfigureAwait(false);
                var parsed = JsonSerializer.Deserialize<T>(bytes);
                if (parsed == null)
                {
                    _logWarn?.Invoke($"Dictionary JSON parsed to null: {normalized}");
                    return hasLocalFile ? TryReadJsonFile<T>(cachePath) : null;
                }

                WriteFileAtomic(cachePath, bytes);

                await _manifestLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    EnsureLocalIndexLoadedLocked();
                    _localIndex[normalized] = remoteHash!;
                    WriteFileAtomic(
                        _manifestIndexPath,
                        JsonSerializer.SerializeToUtf8Bytes(_localIndex, JsonOptions)
                    );
                }
                finally
                {
                    _manifestLock.Release();
                }

                return parsed;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                _logWarn?.Invoke($"Dictionary fetch failed ({normalized}): {e.Message}");
                return hasLocalFile ? TryReadJsonFile<T>(cachePath) : null;
            }
        }
        finally
        {
            keyLock.Release();
        }
    }

    private void EnsureLocalIndexLoadedLocked()
    {
        if (_localIndexLoaded)
            return;

        _localIndexLoaded = true;
        if (!File.Exists(_manifestIndexPath))
            return;

        try
        {
            var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(
                File.ReadAllText(_manifestIndexPath, Utf8)
            );
            if (loaded != null)
                _localIndex = new Dictionary<string, string>(loaded, StringComparer.Ordinal);
        }
        catch (Exception e)
        {
            _logWarn?.Invoke($"Failed to read manifest index ({_manifestIndexPath}): {e.Message}");
        }
    }

    private T? TryReadJsonFile<T>(string path)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path, Utf8));
        }
        catch (Exception e)
        {
            _logWarn?.Invoke($"Failed to read cached JSON ({path}): {e.Message}");
            return null;
        }
    }

    private static void WriteFileAtomic(string destinationPath, byte[] data)
    {
        string? directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        string tempPath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tempPath, data);
            File.Move(tempPath, destinationPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch { }
            throw;
        }
    }
}
