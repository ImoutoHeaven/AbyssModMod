using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AbyssMod.Services
{
    /// <summary>
    /// 基于清单（Manifest）的翻译缓存管理器，支持本地持久化。
    ///
    /// <para>使用示例：</para>
    /// <code>
    ///   await cache.LoadAsync("names");
    ///   await cache.LoadAsync("novels", "10005");
    /// </code>
    ///
    /// <para>加载流程：</para>
    /// <list type="number">
    ///   <item>检查清单中是否存在资源哈希</item>
    ///   <item>如果本地缓存文件存在，计算其规范化哈希值</item>
    ///   <item>哈希匹配 → 使用本地缓存</item>
    ///   <item>哈希不匹配或不存在 → 从远程获取并保存到本地缓存</item>
    /// </list>
    /// </summary>
    public class TranslationCache
    {
        private static readonly TimeSpan DefaultRemoteUnavailableCooldown = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan DefaultManifestProbeTimeout = TimeSpan.FromSeconds(3);

        private readonly string _cdn;
        private readonly string _cacheDir;
        private readonly string _language;
        private readonly HttpClient _client;
        private readonly RemoteTranslationAvailabilityPolicy _availability;
        private readonly TimeSpan _manifestProbeTimeout;
        private Manifest _manifest;

        /// <summary>防止同一资源并发加载的锁集合。</summary>
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

        /// <summary>锁清理计数器，用于定期清理无引用的锁。</summary>
        private int _lockCleanupCounter;

        private const int LockCleanupInterval = 32;

        /// <summary>JSON 序列化选项（用于保存缓存文件）。</summary>
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false,
        };

        /// <summary>UTF-8 编码（无 BOM），用于所有文件 I/O。</summary>
        private static readonly Encoding Utf8 = new UTF8Encoding(false);

        /// <summary>
        /// 初始化翻译缓存管理器。
        /// </summary>
        /// <param name="cdn">CDN 根地址。</param>
        /// <param name="cacheDir">本地缓存根目录。</param>
        /// <param name="language">目标语言代码。</param>
        /// <param name="client">HTTP 客户端实例。</param>
        public TranslationCache(string cdn, string cacheDir, string language, HttpClient client)
            : this(
                cdn,
                cacheDir,
                language,
                client,
                DefaultRemoteUnavailableCooldown,
                DefaultManifestProbeTimeout
            ) { }

        internal TranslationCache(
            string cdn,
            string cacheDir,
            string language,
            HttpClient client,
            TimeSpan unavailableCooldown,
            TimeSpan manifestProbeTimeout
        )
        {
            _cdn = (cdn ?? string.Empty).Trim().TrimEnd('/');
            _cacheDir = cacheDir;
            _language = language;
            _client = client;
            _availability = new RemoteTranslationAvailabilityPolicy(_cdn, unavailableCooldown);
            _manifestProbeTimeout = manifestProbeTimeout;

            // 新结构按类型分目录，具体子目录在写文件时按需创建
            Directory.CreateDirectory(_cacheDir);
        }

        /// <summary>获取当前已加载的翻译清单。</summary>
        public Manifest Manifest => _manifest;

        /// <summary>本地缓存根目录（translations/）。</summary>
        public string CacheDir => _cacheDir;

        public bool IsRemoteConfigured => _availability.IsConfigured;

        public bool IsRemoteAvailable => _availability.IsAvailable(DateTimeOffset.UtcNow);

        public bool HasLocalCache(string type, string id = null) =>
            File.Exists(TranslationPaths.BuildCachePath(_cacheDir, type, _language, id));

        public Dictionary<string, string> TryLoadLocalOnly(string type, string id = null)
        {
            string cachePath = TranslationPaths.BuildCachePath(_cacheDir, type, _language, id);
            return File.Exists(cachePath) ? LoadFromFile(cachePath) : null;
        }

        public bool IsLocalCacheCurrent(string type, string id = null)
        {
            string cachePath = TranslationPaths.BuildCachePath(_cacheDir, type, _language, id);
            if (!File.Exists(cachePath))
                return false;
            if (!IsRemoteAvailable)
                return true;

            string expectedHash = GetManifestHash(type, id);
            if (_manifest != null && expectedHash == null)
                return true;
            if (expectedHash == null)
                return false;

            try
            {
                return HashFile(cachePath) == expectedHash;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 获取并缓存远程翻译清单。
        /// 失败时回退到本地已缓存的清单，并在冷却窗口内停止重复请求失效远程源。
        /// </summary>
        public async Task FetchManifestAsync()
        {
            var path = TranslationPaths.BuildCachePath(
                _cacheDir,
                TranslationPaths.Manifest,
                _language
            );

            if (!IsRemoteConfigured)
            {
                TryLoadLocalManifest(path, remoteConfigured: false, notifyToast: false);
                return;
            }

            if (!IsRemoteAvailable)
            {
                TryLoadLocalManifest(path, remoteConfigured: true, notifyToast: false);
                return;
            }

            var url = TranslationPaths.BuildRemoteUrl(_cdn, TranslationPaths.Manifest, _language);

            try
            {
                using var cts = new CancellationTokenSource(_manifestProbeTimeout);
                using var response = await _client.GetAsync(url, cts.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content
                        .ReadAsStringAsync(cts.Token)
                        .ConfigureAwait(false);
                    _manifest = JsonSerializer.Deserialize<Manifest>(json);
                    if (_manifest == null)
                    {
                        Logger.Warn("Remote manifest parse returned null");
                    }
                    else
                    {
                        _availability.MarkAvailable();
                        EnsureCacheDirectory(path);
                        await File.WriteAllTextAsync(path, json, Utf8).ConfigureAwait(false);
                        Logger.Info($"Manifest loaded ({_language}). Hash: {_manifest.Hash}");
                        return;
                    }
                }
                else
                {
                    Logger.Warn($"Manifest fetch returned {response.StatusCode}");
                }
            }
            catch (Exception e)
            {
                Logger.Error($"Failed to fetch manifest: {e.Message}");
            }

            bool newlyUnavailable = _availability.MarkUnavailable(DateTimeOffset.UtcNow);
            TryLoadLocalManifest(path, remoteConfigured: true, notifyToast: newlyUnavailable);
        }

        /// <summary>
        /// 尝试从磁盘加载之前缓存的清单文件。
        /// </summary>
        private void TryLoadLocalManifest(string path, bool remoteConfigured, bool notifyToast)
        {
            if (!File.Exists(path))
            {
                if (!remoteConfigured)
                {
                    Logger.Info("CDN disabled and no local manifest cache; using local/MT fallback.");
                    return;
                }

                Logger.Warn(
                    "No local manifest cache available; remote source unavailable, falling back to local/MT."
                );
                if (notifyToast)
                    SafeToast.Warn("翻译服务", "远程翻译源不可用，已切换本地/机翻模式");
                return;
            }

            try
            {
                var json = File.ReadAllText(path, Utf8);
                _manifest = JsonSerializer.Deserialize<Manifest>(json);
                if (_manifest != null)
                {
                    Logger.Info(
                        $"Loaded cached manifest from local ({_language}). Hash: {_manifest.Hash}"
                    );
                    if (notifyToast)
                        SafeToast.Warn("翻译服务", "无法连接远程，使用本地翻译清单");
                }
                else
                {
                    Logger.Warn("Cached manifest parse returned null");
                }
            }
            catch (Exception e)
            {
                Logger.Error($"Failed to load local manifest: {e.Message}");
            }
        }

        /// <summary>
        /// 加载翻译数据，支持缓存感知逻辑。
        /// </summary>
        /// <param name="type">翻译类型：names、words 或 novels。</param>
        /// <param name="id">可选标识符（如 novels 的 novelId）。</param>
        /// <returns>加载的字典，失败时返回 null。</returns>
        public async Task<Dictionary<string, string>> LoadAsync(string type, string id = null)
        {
            string cacheKey = id != null ? $"{_language}/{type}/{id}" : $"{_language}/{type}";

            // 本地自定义类别（不在 CDN 扁平字典中）直接读本地文件
            bool isLocalOnly =
                !TranslationPaths.IsCdnFlatType(type) && type != TranslationPaths.Novels;
            if (isLocalOnly)
            {
                string localCachePath = TranslationPaths.BuildAddOnCachePath(
                    _cacheDir,
                    type,
                    _language
                );
                if (File.Exists(localCachePath))
                {
                    var local = LoadFromFile(localCachePath);
                    Logger.Info($"Local-only category '{type}' loaded: {local?.Count ?? 0} entries");
                    return local;
                }
                // 文件不存在视为空（未有人工翻译），返回空字典而非 null，避免 Warn 噪音
                return new System.Collections.Generic.Dictionary<string, string>();
            }

            string cachePath = TranslationPaths.BuildCachePath(_cacheDir, type, _language, id);
            string expectedHash = GetManifestHash(type, id);

            if (_manifest != null && expectedHash == null)
            {
                if (File.Exists(cachePath))
                    return LoadFromFile(cachePath) ?? new Dictionary<string, string>();
                Logger.Info($"Manifest has no entry for {cacheKey}, skipped.");
                return new Dictionary<string, string>();
            }

            // 序列化同一资源的并发加载
            var semaphore = _locks.GetOrAdd(cacheKey, _ => new SemaphoreSlim(1, 1));
            await semaphore.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!IsRemoteAvailable)
                {
                    if (File.Exists(cachePath))
                    {
                        Logger.Info($"Remote unavailable/disabled, loading local cache: {cacheKey}");
                        return LoadFromFile(cachePath);
                    }
                    if (!IsRemoteConfigured)
                    {
                        Logger.Info($"CDN disabled and no local cache for {cacheKey}");
                        return new Dictionary<string, string>();
                    }
                    return null;
                }

                // 如果清单中有预期哈希值，先检查本地缓存
                if (expectedHash != null && File.Exists(cachePath))
                {
                    string localHash = HashFile(cachePath);
                    if (localHash == expectedHash)
                    {
                        Logger.Info($"Cache hit: {cacheKey}");
                        return LoadFromFile(cachePath);
                    }
                    Logger.Info(
                        $"Cache hash mismatch for {cacheKey}, "
                            + $"expected={expectedHash}, local={localHash}"
                    );
                }

                // 从远程获取
                string remoteUrl = TranslationPaths.BuildRemoteUrl(_cdn, type, _language, id);
                Logger.Info($"Fetching from remote: {remoteUrl}");
                var data = await GetAsync<Dictionary<string, string>>(remoteUrl).ConfigureAwait(false);
                if (data != null)
                {
                    // ability_descriptions 尚无 manifest 哈希，且社群 repo 常领先 CDN；
                    // 合并而非覆盖，保留本机已有、远端尚未发布的条目。
                    if (type == TranslationPaths.AbilityDescriptions && File.Exists(cachePath))
                    {
                        var local = LoadFromFile(cachePath) ?? new Dictionary<string, string>();
                        int remoteCount = data.Count;
                        var merged = new Dictionary<string, string>(local);
                        foreach (var kv in data)
                            merged[kv.Key] = kv.Value;
                        data = merged;
                        Logger.Info(
                            $"ability_descriptions merged: {data.Count} total "
                                + $"(remote {remoteCount}, +{data.Count - remoteCount} local-only kept)"
                        );
                    }

                    SaveToFile(cachePath, data);
                }
                else
                {
                    // 远程获取失败 → 回退到本地缓存（即使哈希不匹配）
                    Logger.Warn($"Remote fetch failed for {cacheKey}, trying local fallback.");
                    if (File.Exists(cachePath))
                    {
                        data = LoadFromFile(cachePath);
                        Logger.Info($"Loaded stale cache for {cacheKey}");
                    }
                }
                return data;
            }
            finally
            {
                semaphore.Release();
                CleanupLocksIfNeeded();
            }
        }

        /// <summary>加载 breaking v2 ui_texts 递归表：{ transformPath: { source: target } }。</summary>
        public async Task<Dictionary<string, Dictionary<string, string>>> LoadUiTextsAsync()
        {
            string type = TranslationPaths.UiTexts;
            string cacheKey = $"{_language}/{type}";
            string cachePath = TranslationPaths.BuildCachePath(_cacheDir, type, _language);
            string expectedHash = GetManifestHash(type, null);

            if (_manifest != null && expectedHash == null)
            {
                if (File.Exists(cachePath))
                    return LoadUiTextsFromFile(cachePath)
                        ?? new Dictionary<string, Dictionary<string, string>>();
                Logger.Info($"Manifest has no entry for {cacheKey}, skipped.");
                return new Dictionary<string, Dictionary<string, string>>();
            }

            var semaphore = _locks.GetOrAdd(cacheKey, _ => new SemaphoreSlim(1, 1));
            await semaphore.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!IsRemoteAvailable)
                {
                    if (File.Exists(cachePath))
                        return LoadUiTextsFromFile(cachePath);
                    return IsRemoteConfigured
                        ? null
                        : new Dictionary<string, Dictionary<string, string>>();
                }

                if (expectedHash != null && File.Exists(cachePath))
                {
                    string localHash = HashUiTextFile(cachePath);
                    if (localHash == expectedHash)
                    {
                        Logger.Info($"Cache hit: {cacheKey}");
                        return LoadUiTextsFromFile(cachePath);
                    }
                    Logger.Info(
                        $"Cache hash mismatch for {cacheKey}, "
                            + $"expected={expectedHash}, local={localHash}"
                    );
                }

                string remoteUrl = TranslationPaths.BuildRemoteUrl(_cdn, type, _language);
                Logger.Info($"Fetching from remote: {remoteUrl}");
                var data = await GetAsync<Dictionary<string, Dictionary<string, string>>>(
                    remoteUrl
                ).ConfigureAwait(false);
                if (data != null)
                {
                    SaveUiTextsToFile(cachePath, data);
                    return data;
                }

                Logger.Warn($"Remote fetch failed for {cacheKey}, trying local fallback.");
                return File.Exists(cachePath) ? LoadUiTextsFromFile(cachePath) : null;
            }
            finally
            {
                semaphore.Release();
                CleanupLocksIfNeeded();
            }
        }

        public async Task<Dictionary<string, Dictionary<string, Dictionary<string, string>>>> LoadStaticBundleAsync()
        {
            string cacheKey = $"{_language}/{TranslationPaths.Static}";
            string cachePath = TranslationPaths.BuildCachePath(
                _cacheDir,
                TranslationPaths.Static,
                _language
            );
            string expectedHash = GetManifestHash(TranslationPaths.Static, null);
            if (_manifest != null && expectedHash == null)
            {
                return File.Exists(cachePath)
                    ? LoadBundleFromFile(cachePath)
                        ?? new Dictionary<string, Dictionary<string, Dictionary<string, string>>>()
                    : new Dictionary<string, Dictionary<string, Dictionary<string, string>>>();
            }

            var semaphore = _locks.GetOrAdd(cacheKey, _ => new SemaphoreSlim(1, 1));
            await semaphore.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!IsRemoteAvailable)
                {
                    if (File.Exists(cachePath))
                        return LoadBundleFromFile(cachePath);
                    return IsRemoteConfigured
                        ? null
                        : new Dictionary<string, Dictionary<string, Dictionary<string, string>>>();
                }

                if (expectedHash != null && File.Exists(cachePath))
                {
                    string localHash = HashBundleFile(cachePath);
                    if (localHash == expectedHash)
                    {
                        Logger.Info($"Cache hit: {cacheKey}");
                        return LoadBundleFromFile(cachePath);
                    }
                }

                var data = await GetAsync<Dictionary<string, Dictionary<string, Dictionary<string, string>>>>(
                    TranslationPaths.BuildRemoteUrl(_cdn, TranslationPaths.Static, _language)
                ).ConfigureAwait(false);
                if (data != null)
                {
                    SaveBundleToFile(cachePath, data);
                    return data;
                }

                return File.Exists(cachePath) ? LoadBundleFromFile(cachePath) : null;
            }
            finally
            {
                semaphore.Release();
                CleanupLocksIfNeeded();
            }
        }

        /// <summary>
        /// 定期移除不再竞争的 SemaphoreSlim 条目。
        /// 防止 _locks 字典无限增长。
        /// </summary>
        private void CleanupLocksIfNeeded()
        {
            if (++_lockCleanupCounter % LockCleanupInterval != 0)
                return;

            // 仅移除无等待者的条目 - 安全删除空闲信号量
            var keysToRemove = new List<string>();
            foreach (var kvp in _locks)
            {
                if (kvp.Value.CurrentCount > 0) // 无活动等待者
                    keysToRemove.Add(kvp.Key);
            }

            foreach (var key in keysToRemove)
            {
                if (_locks.TryRemove(key, out var sem) && sem.CurrentCount > 0)
                    sem.Dispose();
            }
        }

        /// <summary>
        /// 从清单中获取指定类型/ID 组合的预期哈希值。
        /// </summary>
        /// <returns>清单不包含此资源时返回 null。</returns>
        private string GetManifestHash(string type, string id)
        {
            if (_manifest == null)
                return null;

            if (type == TranslationPaths.Novels && id != null)
            {
                return _manifest.Novels != null
                && _manifest.Novels.TryGetValue(id, out var novelHash)
                    ? novelHash
                    : null;
            }

            string dynamic = _manifest.GetFileHash(type);
            if (!string.IsNullOrEmpty(dynamic))
                return dynamic;

            return type switch
            {
                TranslationPaths.Names => _manifest.Names,
                TranslationPaths.Titles => _manifest.Titles,
                TranslationPaths.Descriptions => _manifest.Descriptions,
                TranslationPaths.AnotherName => _manifest.AnotherName,
                TranslationPaths.AbilityDescriptions => _manifest.AbilityDescriptions,
                TranslationPaths.UiTexts => _manifest.UiTexts,
                _ => null,
            };
        }

        /// <summary>
        /// 发起 HTTP GET 请求并反序列化 JSON 响应。
        /// </summary>
        private async Task<T> GetAsync<T>(string url)
            where T : class
        {
            try
            {
                using var response = await _client.GetAsync(url).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                    return await response.Content.ReadFromJsonAsync<T>().ConfigureAwait(false);
                if ((int)response.StatusCode >= 500)
                    _availability.MarkUnavailable(DateTimeOffset.UtcNow);
            }
            catch (Exception e)
            {
                _availability.MarkUnavailable(DateTimeOffset.UtcNow);
                Logger.Error($"HTTP GET error for {url}: {e.Message}");
            }
            return null;
        }

        /// <summary>
        /// 从本地文件加载翻译字典。
        /// </summary>
        private static Dictionary<string, string> LoadFromFile(string path)
        {
            try
            {
                var json = File.ReadAllText(path, Utf8);
                return JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            }
            catch (Exception e)
            {
                Logger.Error($"Failed to load translation cache {path}: {e.Message}");
                return null;
            }
        }

        private static Dictionary<string, Dictionary<string, Dictionary<string, string>>> LoadBundleFromFile(
            string path
        )
        {
            try
            {
                return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, Dictionary<string, string>>>>(
                    File.ReadAllText(path, Utf8)
                );
            }
            catch (Exception e)
            {
                Logger.Warn($"Static bundle cache is incompatible: {e.Message}");
                return null;
            }
        }

        private static Dictionary<string, Dictionary<string, string>> LoadUiTextsFromFile(
            string path
        )
        {
            try
            {
                return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(
                    File.ReadAllText(path, Utf8)
                );
            }
            catch (Exception e)
            {
                Logger.Warn($"UI text cache is incompatible: {e.Message}");
                return null;
            }
        }

        /// <summary>
        /// 将翻译字典保存到本地文件。
        /// </summary>
        private static void SaveToFile(string path, Dictionary<string, string> data)
        {
            EnsureCacheDirectory(path);

            var json = JsonSerializer.Serialize(data, JsonOptions);
            File.WriteAllText(path, json, Utf8);
        }

        private static void SaveBundleToFile(
            string path,
            Dictionary<string, Dictionary<string, Dictionary<string, string>>> data
        )
        {
            EnsureCacheDirectory(path);
            File.WriteAllText(path, JsonSerializer.Serialize(data, JsonOptions), Utf8);
        }

        private static void SaveUiTextsToFile(
            string path,
            Dictionary<string, Dictionary<string, string>> data
        )
        {
            EnsureCacheDirectory(path);
            File.WriteAllText(path, JsonSerializer.Serialize(data, JsonOptions), Utf8);
        }

        private static void EnsureCacheDirectory(string path)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
        }

        /// <summary>
        /// 计算翻译 JSON 文件的规范化哈希值。
        /// </summary>
        private static string HashFile(string path)
        {
            var json = File.ReadAllText(path, Utf8);
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return GetHash(dict);
        }

        private static string HashBundleFile(string path)
        {
            var bundle = LoadBundleFromFile(path);
            return StaticBundleProtocol.ComputeHash(bundle);
        }

        private static string HashUiTextFile(string path)
        {
            var table = LoadUiTextsFromFile(path);
            return table == null ? null : ContextualUiTextProtocol.ComputeHash(table);
        }

        /// <summary>
        /// 计算字典的规范化哈希值（与 Python 脚本兼容）。
        /// </summary>
        private static string GetHash(Dictionary<string, string> dict)
        {
            if (dict == null)
                return null;

            var sb = new StringBuilder();
            foreach (var key in dict.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                sb.Append(key);
                sb.Append('\0');
                sb.Append(dict[key]);
                sb.Append('\0');
            }

            var hash = MD5.HashData(Utf8.GetBytes(sb.ToString()));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
    }
}
