#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace AbyssMod.Services;

/// <summary>
/// Tier-1 pure BCL UI text translation index:
/// 1) O(1) exact transformPath lookup (exact text then path-local placeholder templates).
/// 2) Slash-count-bucketed wildcard (*) path lookup via ReadOnlySpan&lt;char&gt; segment comparison.
/// 3) Unambiguous global literal fallback restricted strictly to strings containing Japanese/CJK.
/// </summary>
public sealed class UiTextIndex
{
    private static readonly TimeSpan PatternMatchTimeout = TimeSpan.FromMilliseconds(25);
    private static readonly Regex PlaceholderRegex = new(@"\{(\d+)\}", RegexOptions.Compiled);

    private readonly Dictionary<string, UiTextPathRules> _exactPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<int, List<UiTextWildcardEntry>> _wildcardBuckets = new();
    private readonly Dictionary<string, string> _uniqueExact = new(StringComparer.Ordinal);

    public static UiTextIndex Empty { get; } = new(null);

    public UiTextIndex(IReadOnlyDictionary<string, Dictionary<string, string>>? tables)
    {
        if (tables == null || tables.Count == 0)
            return;

        var ambiguousExact = new HashSet<string>(StringComparer.Ordinal);
        int count = 0;

        foreach (var (path, translations) in tables)
        {
            if (string.IsNullOrEmpty(path) || translations == null)
                continue;

            var rules = new UiTextPathRules(translations);
            if (!rules.HasEntries)
                continue;

            count += rules.Count;

            if (path.Contains('*', StringComparison.Ordinal))
            {
                int slashCount = CountSlashes(path);
                if (!_wildcardBuckets.TryGetValue(slashCount, out var bucket))
                {
                    bucket = new List<UiTextWildcardEntry>();
                    _wildcardBuckets[slashCount] = bucket;
                }
                bucket.Add(new UiTextWildcardEntry(path, rules));
            }
            else
            {
                _exactPaths[path] = rules;
            }

            foreach (var (sourceText, translatedText) in translations)
            {
                if (string.IsNullOrEmpty(sourceText) || string.IsNullOrEmpty(translatedText))
                    continue;
                if (!ContainsJapaneseOrCjk(sourceText))
                    continue;
                if (PlaceholderRegex.IsMatch(sourceText))
                    continue;

                CollectUnique(_uniqueExact, ambiguousExact, sourceText, translatedText);
            }
        }

        foreach (var bucket in _wildcardBuckets.Values)
            bucket.Sort(static (left, right) => right.Specificity.CompareTo(left.Specificity));

        Count = count;
    }

    public int Count { get; }
    public bool HasEntries => Count > 0;

    public bool TryTranslate(string? transformPath, string? sourceText, out string translatedText)
    {
        translatedText = string.Empty;
        if (string.IsNullOrEmpty(sourceText))
            return false;

        if (!string.IsNullOrEmpty(transformPath))
        {
            if (
                _exactPaths.TryGetValue(transformPath, out var exactRules)
                && exactRules.TryTranslate(sourceText, out translatedText)
            )
                return true;

            int slashCount = CountSlashes(transformPath);
            if (_wildcardBuckets.TryGetValue(slashCount, out var bucket))
            {
                var pathSpan = transformPath.AsSpan();
                foreach (var entry in bucket)
                {
                    if (
                        entry.MatchesPath(pathSpan)
                        && entry.Rules.TryTranslate(sourceText, out translatedText)
                    )
                        return true;
                }
            }
        }

        if (
            ContainsJapaneseOrCjk(sourceText)
            && _uniqueExact.TryGetValue(sourceText, out var uniqueTranslation)
        )
        {
            translatedText = uniqueTranslation;
            return true;
        }

        translatedText = string.Empty;
        return false;
    }

    private static void CollectUnique(
        Dictionary<string, string> unique,
        HashSet<string> ambiguous,
        string sourceText,
        string translatedText
    )
    {
        if (ambiguous.Contains(sourceText))
            return;

        if (!unique.TryGetValue(sourceText, out var existing))
        {
            unique[sourceText] = translatedText;
            return;
        }

        if (string.Equals(existing, translatedText, StringComparison.Ordinal))
            return;

        unique.Remove(sourceText);
        ambiguous.Add(sourceText);
    }

    private static bool ContainsJapaneseOrCjk(string text)
    {
        foreach (char c in text)
        {
            if (
                c is (>= '\u3040' and <= '\u309F')
                or (>= '\u30A0' and <= '\u30FF')
                or (>= '\u31F0' and <= '\u31FF')
                or (>= '\u3400' and <= '\u4DBF')
                or (>= '\u4E00' and <= '\u9FFF')
                or (>= '\uF900' and <= '\uFAFF')
                or (>= '\uFF66' and <= '\uFF9F')
            )
                return true;
        }

        return false;
    }

    private static int CountSlashes(string path)
    {
        int count = 0;
        for (int i = 0; i < path.Length; i++)
        {
            if (path[i] == '/')
                count++;
        }
        return count;
    }

    private sealed class UiTextWildcardEntry
    {
        private readonly string[] _segments;

        public UiTextWildcardEntry(string pathPattern, UiTextPathRules rules)
        {
            _segments = pathPattern.Split('/');
            Rules = rules;

            int specificity = 0;
            for (int i = 0; i < pathPattern.Length; i++)
            {
                if (pathPattern[i] != '*')
                    specificity++;
            }
            Specificity = specificity;
        }

        public UiTextPathRules Rules { get; }
        public int Specificity { get; }

        public bool MatchesPath(ReadOnlySpan<char> path)
        {
            int segmentIndex = 0;
            int start = 0;

            for (int i = 0; i <= path.Length; i++)
            {
                if (i < path.Length && path[i] != '/')
                    continue;

                if (segmentIndex >= _segments.Length)
                    return false;

                string expected = _segments[segmentIndex];
                if (expected != "*")
                {
                    ReadOnlySpan<char> actual = path.Slice(start, i - start);
                    if (!actual.Equals(expected.AsSpan(), StringComparison.Ordinal))
                        return false;
                }

                segmentIndex++;
                start = i + 1;
            }

            return segmentIndex == _segments.Length;
        }
    }

    private sealed class UiTextPathRules
    {
        private readonly Dictionary<string, string> _exactTexts = new(StringComparer.Ordinal);
        private readonly List<UiTextPattern> _patterns = new();

        public UiTextPathRules(Dictionary<string, string> translations)
        {
            foreach (var (sourceText, translatedText) in translations)
            {
                if (string.IsNullOrEmpty(sourceText) || string.IsNullOrEmpty(translatedText))
                    continue;

                if (PlaceholderRegex.IsMatch(sourceText))
                    _patterns.Add(new UiTextPattern(sourceText, translatedText));
                else
                    _exactTexts[sourceText] = translatedText;
            }
        }

        public int Count => _exactTexts.Count + _patterns.Count;
        public bool HasEntries => Count > 0;

        public bool TryTranslate(string sourceText, out string translatedText)
        {
            if (_exactTexts.TryGetValue(sourceText, out var exact))
            {
                translatedText = exact;
                return true;
            }

            foreach (var pattern in _patterns)
            {
                if (pattern.TryTranslate(sourceText, out translatedText))
                    return true;
            }

            translatedText = string.Empty;
            return false;
        }
    }

    private sealed class UiTextPattern
    {
        private readonly Regex _sourceRegex;
        private readonly string _translatedTemplate;
        private readonly string _literalPrefix;
        private readonly string _literalSuffix;

        public UiTextPattern(string sourceTemplate, string translatedTemplate)
        {
            _sourceRegex = new Regex(
                BuildSourcePattern(sourceTemplate, out _literalPrefix, out _literalSuffix),
                RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline,
                PatternMatchTimeout
            );
            _translatedTemplate = translatedTemplate;
        }

        public bool TryTranslate(string sourceText, out string translatedText)
        {
            translatedText = string.Empty;

            if (sourceText.Length < _literalPrefix.Length + _literalSuffix.Length)
                return false;
            if (
                _literalPrefix.Length > 0
                && !sourceText.StartsWith(_literalPrefix, StringComparison.Ordinal)
            )
                return false;
            if (
                _literalSuffix.Length > 0
                && !sourceText.EndsWith(_literalSuffix, StringComparison.Ordinal)
            )
                return false;

            Match match;
            try
            {
                match = _sourceRegex.Match(sourceText);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }

            if (!match.Success)
                return false;

            string result = PlaceholderRegex.Replace(
                _translatedTemplate,
                matchResult =>
                {
                    string groupName = $"p{matchResult.Groups[1].Value}";
                    return match.Groups[groupName].Success
                        ? match.Groups[groupName].Value
                        : matchResult.Value;
                }
            );

            if (string.IsNullOrEmpty(result))
                return false;

            translatedText = result;
            return true;
        }

        private static string BuildSourcePattern(
            string sourceTemplate,
            out string literalPrefix,
            out string literalSuffix
        )
        {
            var pattern = new StringBuilder("^");
            var seenPlaceholders = new HashSet<string>(StringComparer.Ordinal);
            int lastIndex = 0;
            bool firstPlaceholderSeen = false;
            literalPrefix = string.Empty;

            foreach (Match match in PlaceholderRegex.Matches(sourceTemplate))
            {
                string literal = sourceTemplate.Substring(lastIndex, match.Index - lastIndex);
                if (!firstPlaceholderSeen)
                {
                    literalPrefix = literal;
                    firstPlaceholderSeen = true;
                }

                pattern.Append(Regex.Escape(literal));

                string groupName = $"p{match.Groups[1].Value}";
                pattern.Append(
                    seenPlaceholders.Add(groupName) ? $"(?<{groupName}>.+?)" : $"\\k<{groupName}>"
                );
                lastIndex = match.Index + match.Length;
            }

            literalSuffix = sourceTemplate.Substring(lastIndex);
            pattern.Append(Regex.Escape(literalSuffix));
            pattern.Append('$');
            return pattern.ToString();
        }
    }
}
