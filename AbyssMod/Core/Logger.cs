#nullable enable

using BepInEx.Logging;

namespace AbyssMod;

/// <summary>
/// 统一日志封装（Tier 0.5），由 Plugin.Load() 注入 ManualLogSource，避免各层直接引用 Plugin。
/// </summary>
public static class Logger
{
    private static ManualLogSource? _source;

    public static void Initialize(ManualLogSource? source) => _source = source;

    public static void Info(string msg) => _source?.LogInfo(msg);

    public static void Warn(string msg) => _source?.LogWarning(msg);

    public static void Error(string msg) => _source?.LogError(msg);
}
