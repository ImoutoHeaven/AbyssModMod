#nullable enable

namespace AbyssMod.Patches;

internal static class NovelMessageRefreshPolicy
{
    public static bool ShouldResetCurrentMessage(
        bool belongsToCurrentMessage,
        bool isRefreshReplay
    ) => belongsToCurrentMessage && !isRefreshReplay;

    public static bool HasAuthoritativeTranslation(string? translated) =>
        !string.IsNullOrEmpty(translated);

    public static bool ShouldProcessMessageWindow(
        bool translationEnabled,
        bool isRefreshReplay,
        string message
    ) => translationEnabled && !isRefreshReplay && !string.IsNullOrEmpty(message);

    public static bool ShouldProcessNovelText(
        bool translationEnabled,
        bool isRefreshReplay,
        string message
    ) => !isRefreshReplay && !string.IsNullOrEmpty(message);

    public static bool ShouldTrackRefreshCandidate(
        bool translationEnabled,
        bool belongsToCurrentMessage,
        string source,
        string displayed
    ) => translationEnabled
        && belongsToCurrentMessage
        && !string.IsNullOrEmpty(source)
        && !string.IsNullOrEmpty(displayed);

    public static bool ShouldRefresh(
        bool translationEnabled,
        bool typewriterFinished,
        string source,
        string? displayed,
        string translated
    ) => translationEnabled
        && ShouldRefresh(typewriterFinished, source, displayed, translated);

    public static bool ShouldRefresh(
        bool typewriterFinished,
        string source,
        string? displayed,
        string translated
    ) => typewriterFinished
        && !string.IsNullOrEmpty(source)
        && !string.IsNullOrEmpty(translated)
        && !string.Equals(source, translated, System.StringComparison.Ordinal)
        && !string.Equals(displayed, translated, System.StringComparison.Ordinal);
}

internal sealed class NovelOverlayTracker<TKey>
    where TKey : notnull
{
    private readonly System.Collections.Generic.Dictionary<TKey, Entry> _entries;

    public NovelOverlayTracker(System.Collections.Generic.IEqualityComparer<TKey>? comparer = null)
    {
        _entries = new System.Collections.Generic.Dictionary<TKey, Entry>(comparer);
    }

    public int Count => _entries.Count;

    public void Record(TKey key, string? source, string? displayed, bool trackForRefresh)
    {
        _entries.Remove(key);
        if (!trackForRefresh
            || string.IsNullOrEmpty(source)
            || string.IsNullOrEmpty(displayed))
            return;

        _entries[key] = new Entry(source, displayed);
    }

    public bool TryGetSource(TKey key, out string source)
    {
        if (_entries.TryGetValue(key, out Entry? entry))
        {
            source = entry.Source;
            return true;
        }

        source = string.Empty;
        return false;
    }

    public bool TryRefresh(
        TKey key,
        bool translationEnabled,
        bool readyToDisplay,
        string translated,
        out string updatedTranslation
    )
    {
        updatedTranslation = string.Empty;
        if (!_entries.TryGetValue(key, out Entry? entry))
            return false;

        if (!NovelMessageRefreshPolicy.ShouldRefresh(
                translationEnabled,
                readyToDisplay,
                entry.Source,
                entry.Displayed,
                translated
            ))
            return false;

        entry.Displayed = translated;
        updatedTranslation = translated;
        return true;
    }

    public void Remove(TKey key) => _entries.Remove(key);

    public void Clear() => _entries.Clear();

    private sealed class Entry
    {
        public Entry(string source, string displayed)
        {
            Source = source;
            Displayed = displayed;
        }

        public string Source { get; }
        public string Displayed { get; set; }
    }
}
