#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace AbyssMod.Tests;

/// <summary>
/// 严格下三角分层与 Tarjan SCC 环路机械守卫。
/// 扫描 AbyssMod/**/*.cs（排除 bin/ 与 obj/），剥离注释与字面量并忽略前导 '.' 成员访问。
/// </summary>
public sealed class ArchitectureLayeringTests
{
    private static readonly string[] Tier35FileNames =
    {
        "PatchInstallPlan.cs",
        "PatchInventory.cs",
        "PatchManager.cs",
        "PatchRegistrationPolicy.cs",
    };

    private static readonly string[] Tier4FileNames =
    {
        "Plugin.cs",
        "Hotkey.cs",
        "ConfigAutoReload.cs",
    };

    private static readonly Regex DeclaredTypeRegex = new(
        @"\b(?:class|struct|interface|enum|record(?:\s+(?:class|struct))?)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Compiled
    );

    private static readonly Regex IdentifierRegex = new(
        @"(?<!\.)\b[A-Za-z_][A-Za-z0-9_]*\b",
        RegexOptions.Compiled
    );

    private static readonly string[] ForbiddenTier1Tokens =
    {
        "Config",
        "Logger",
        "UnityEngine",
        "HarmonyLib",
        "BepInEx",
        "TMPro",
    };

    [Fact]
    public void Services_do_not_reference_Patches()
    {
        var graph = BuildGraph();
        var violations = new List<string>();

        foreach (var (from, targets) in graph.Edges)
        {
            if (!IsInFolder(from, "Services"))
                continue;
            foreach (string to in targets)
            {
                if (IsInFolder(to, "Patches"))
                    violations.Add($"{from} -> {to}");
            }
        }

        Assert.True(
            violations.Count == 0,
            "Services -> Patches violations:\n" + string.Join("\n", violations)
        );
    }

    [Fact]
    public void Models_do_not_reference_non_Models()
    {
        var graph = BuildGraph();
        var violations = new List<string>();

        foreach (var (from, targets) in graph.Edges)
        {
            if (!IsInFolder(from, "Models"))
                continue;
            foreach (string to in targets)
            {
                if (!IsInFolder(to, "Models"))
                    violations.Add($"{from} -> {to}");
            }
        }

        Assert.True(
            violations.Count == 0,
            "Models -> non-Models violations:\n" + string.Join("\n", violations)
        );
    }

    [Fact]
    public void Non_Tier4_files_do_not_reference_Tier4_composition_root()
    {
        var graph = BuildGraph();
        var violations = new List<string>();

        foreach (var (from, targets) in graph.Edges)
        {
            if (IsTier4(from))
                continue;
            foreach (string to in targets)
            {
                if (IsTier4(to))
                    violations.Add($"{from} -> {to}");
            }
        }

        Assert.True(
            violations.Count == 0,
            "Non-Tier4 -> Tier4 violations:\n" + string.Join("\n", violations)
        );
    }

    [Fact]
    public void Tier3_Patches_do_not_reference_Tier35_orchestrators()
    {
        var graph = BuildGraph();
        var violations = new List<string>();

        foreach (var (from, targets) in graph.Edges)
        {
            if (!IsInFolder(from, "Patches") || IsTier35(from))
                continue;
            foreach (string to in targets)
            {
                if (IsTier35(to))
                    violations.Add($"{from} -> {to}");
            }
        }

        Assert.True(
            violations.Count == 0,
            "Tier 3 -> Tier 3.5 violations:\n" + string.Join("\n", violations)
        );
    }

    [Fact]
    public void Services_and_Patches_have_zero_multi_file_SCC_cycles()
    {
        var graph = BuildGraph();
        var nodes = graph.Files
            .Where(f => IsInFolder(f, "Services") || IsInFolder(f, "Patches"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var cycles = FindMultiNodeSccs(nodes, graph.Edges);
        Assert.True(
            cycles.Count == 0,
            "Multi-file SCC cycles detected:\n"
                + string.Join(
                    "\n",
                    cycles.Select(c => string.Join(" <-> ", c.OrderBy(x => x, StringComparer.Ordinal)))
                )
        );
    }

    [Fact]
    public void Tier1_test_linked_files_stay_pure_BCL()
    {
        string root = FindRepositoryRoot();
        string testCsproj = Path.Combine(root, "AbyssMod.Tests", "AbyssMod.Tests.csproj");
        var doc = XDocument.Load(testCsproj);
        var linkedFiles = doc
            .Descendants("Compile")
            .Select(e => (string?)e.Attribute("Include"))
            .Where(p => !string.IsNullOrEmpty(p) && p.Contains("AbyssMod", StringComparison.OrdinalIgnoreCase))
            .Select(p =>
                Path.GetFullPath(
                    Path.Combine(
                        Path.GetDirectoryName(testCsproj)!,
                        p!.Replace('\\', Path.DirectorySeparatorChar)
                    )
                )
            )
            .Where(File.Exists)
            .ToList();

        Assert.NotEmpty(linkedFiles);

        var violations = new List<string>();
        foreach (string file in linkedFiles)
        {
            string stripped = StripCommentsAndLiterals(File.ReadAllText(file));
            string rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            foreach (Match m in IdentifierRegex.Matches(stripped))
            {
                string id = m.Value;
                if (
                    ForbiddenTier1Tokens.Contains(id, StringComparer.Ordinal)
                    || id.StartsWith("Il2Cpp", StringComparison.Ordinal)
                )
                {
                    violations.Add($"{rel} references '{id}'");
                    break;
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "Tier 1 purity violations:\n" + string.Join("\n", violations)
        );
    }

    private static bool IsInFolder(string relPath, string folder) =>
        relPath.StartsWith($"AbyssMod/{folder}/", StringComparison.OrdinalIgnoreCase);

    private static bool IsTier35(string relPath) =>
        IsInFolder(relPath, "Patches")
        && Tier35FileNames.Any(n => relPath.EndsWith("/" + n, StringComparison.OrdinalIgnoreCase));

    private static bool IsTier4(string relPath) =>
        IsInFolder(relPath, "Core")
        && Tier4FileNames.Any(n => relPath.EndsWith("/" + n, StringComparison.OrdinalIgnoreCase));

    private sealed record CodeGraph(
        List<string> Files,
        Dictionary<string, HashSet<string>> Edges
    );

    private static CodeGraph BuildGraph()
    {
        string root = FindRepositoryRoot();
        string sourceRoot = Path.Combine(root, "AbyssMod");
        var files = Directory
            .EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .Where(p =>
            {
                string norm = p.Replace('\\', '/');
                return !norm.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                    && !norm.Contains("/obj/", StringComparison.OrdinalIgnoreCase);
            })
            .Select(p => Path.GetRelativePath(root, p).Replace('\\', '/'))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var strippedByFile = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var typeOwners = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (string rel in files)
        {
            string full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            string stripped = StripCommentsAndLiterals(File.ReadAllText(full));
            strippedByFile[rel] = stripped;

            foreach (string typeName in ExtractTopLevelTypes(stripped))
            {
                if (!typeOwners.TryGetValue(typeName, out var list))
                {
                    list = new List<string>();
                    typeOwners[typeName] = list;
                }
                if (!list.Contains(rel, StringComparer.OrdinalIgnoreCase))
                    list.Add(rel);
            }
        }

        // Only build edges for globally unique type names to avoid false positives.
        var uniqueTypeToFile = typeOwners
            .Where(kv => kv.Value.Count == 1)
            .ToDictionary(kv => kv.Key, kv => kv.Value[0], StringComparer.Ordinal);

        var edges = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string rel in files)
        {
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string stripped = strippedByFile[rel];
            foreach (Match m in IdentifierRegex.Matches(stripped))
            {
                if (
                    uniqueTypeToFile.TryGetValue(m.Value, out string? owner)
                    && !string.Equals(owner, rel, StringComparison.OrdinalIgnoreCase)
                )
                {
                    targets.Add(owner);
                }
            }
            edges[rel] = targets;
        }

        return new CodeGraph(files, edges);
    }

    private static IEnumerable<string> ExtractTopLevelTypes(string stripped)
    {
        int braceDepth = 0;
        bool inNamespaceBody = false;
        int namespaceDepth = -1;

        for (int i = 0; i < stripped.Length; i++)
        {
            char c = stripped[i];
            if (c == '{')
            {
                braceDepth++;
                continue;
            }
            if (c == '}')
            {
                if (inNamespaceBody && braceDepth == namespaceDepth)
                {
                    inNamespaceBody = false;
                    namespaceDepth = -1;
                }
                braceDepth = Math.Max(0, braceDepth - 1);
                continue;
            }

            if (c == 'n' && MatchesKeywordAt(stripped, i, "namespace"))
            {
                // Detect block-scoped vs file-scoped namespace.
                int semi = stripped.IndexOf(';', i);
                int open = stripped.IndexOf('{', i);
                if (open >= 0 && (semi < 0 || open < semi))
                {
                    inNamespaceBody = true;
                    namespaceDepth = braceDepth + 1;
                }
            }

            int allowedDepth = inNamespaceBody ? namespaceDepth : 0;
            if (braceDepth == allowedDepth)
            {
                var match = DeclaredTypeRegex.Match(stripped, i);
                if (match.Success && match.Index == i)
                {
                    yield return match.Groups["name"].Value;
                    i += match.Length - 1;
                }
            }
        }
    }

    private static bool MatchesKeywordAt(string text, int index, string keyword)
    {
        if (index + keyword.Length > text.Length)
            return false;
        if (index > 0 && IsIdentChar(text[index - 1]))
            return false;
        if (string.CompareOrdinal(text, index, keyword, 0, keyword.Length) != 0)
            return false;
        int end = index + keyword.Length;
        return end == text.Length || !IsIdentChar(text[end]);
    }

    private static bool IsIdentChar(char c) =>
        char.IsLetterOrDigit(c) || c == '_';

    private static List<List<string>> FindMultiNodeSccs(
        HashSet<string> nodes,
        Dictionary<string, HashSet<string>> edges
    )
    {
        int nextIndex = 0;
        var indices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var lowlink = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var onStack = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        var result = new List<List<string>>();

        void StrongConnect(string v)
        {
            indices[v] = nextIndex;
            lowlink[v] = nextIndex;
            nextIndex++;
            stack.Push(v);
            onStack.Add(v);

            if (edges.TryGetValue(v, out var targets))
            {
                foreach (string w in targets)
                {
                    if (!nodes.Contains(w))
                        continue;
                    if (!indices.ContainsKey(w))
                    {
                        StrongConnect(w);
                        lowlink[v] = Math.Min(lowlink[v], lowlink[w]);
                    }
                    else if (onStack.Contains(w))
                    {
                        lowlink[v] = Math.Min(lowlink[v], indices[w]);
                    }
                }
            }

            if (lowlink[v] == indices[v])
            {
                var component = new List<string>();
                while (true)
                {
                    string w = stack.Pop();
                    onStack.Remove(w);
                    component.Add(w);
                    if (string.Equals(w, v, StringComparison.OrdinalIgnoreCase))
                        break;
                }
                if (component.Count > 1)
                    result.Add(component);
            }
        }

        foreach (string v in nodes)
        {
            if (!indices.ContainsKey(v))
                StrongConnect(v);
        }

        return result;
    }

    private static string StripCommentsAndLiterals(string src)
    {
        var sb = new StringBuilder(src.Length);
        int i = 0;
        int n = src.Length;

        while (i < n)
        {
            char c = src[i];
            char next = i + 1 < n ? src[i + 1] : '\0';

            // Line comment
            if (c == '/' && next == '/')
            {
                i += 2;
                while (i < n && src[i] != '\n')
                    i++;
                sb.Append('\n');
                continue;
            }

            // Block comment
            if (c == '/' && next == '*')
            {
                i += 2;
                while (i + 1 < n && !(src[i] == '*' && src[i + 1] == '/'))
                    i++;
                i += 2;
                sb.Append(' ');
                continue;
            }

            // Verbatim or interpolated verbatim string
            if (
                (c == '@' && next == '"')
                || (c == '$' && next == '@' && i + 2 < n && src[i + 2] == '"')
                || (c == '@' && next == '$' && i + 2 < n && src[i + 2] == '"')
            )
            {
                bool interp = c == '$' || next == '$';
                i += interp ? 3 : 2;
                sb.Append(' ');
                while (i < n)
                {
                    if (src[i] == '"')
                    {
                        if (i + 1 < n && src[i + 1] == '"')
                        {
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    if (interp && src[i] == '{')
                    {
                        if (i + 1 < n && src[i + 1] == '{')
                        {
                            i += 2;
                            continue;
                        }
                        i++;
                        int depth = 1;
                        var expr = new StringBuilder();
                        while (i < n && depth > 0)
                        {
                            if (src[i] == '{')
                                depth++;
                            else if (src[i] == '}')
                            {
                                depth--;
                                if (depth == 0)
                                {
                                    i++;
                                    break;
                                }
                            }
                            expr.Append(src[i]);
                            i++;
                        }
                        sb.Append(' ');
                        sb.Append(StripCommentsAndLiterals(expr.ToString()));
                        sb.Append(' ');
                        continue;
                    }
                    i++;
                }
                continue;
            }

            // Interpolated regular string $"..."
            if (c == '$' && next == '"')
            {
                i += 2;
                sb.Append(' ');
                while (i < n)
                {
                    if (src[i] == '\\')
                    {
                        i += 2;
                        continue;
                    }
                    if (src[i] == '"')
                    {
                        i++;
                        break;
                    }
                    if (src[i] == '{')
                    {
                        if (i + 1 < n && src[i + 1] == '{')
                        {
                            i += 2;
                            continue;
                        }
                        i++;
                        int depth = 1;
                        var expr = new StringBuilder();
                        while (i < n && depth > 0)
                        {
                            if (src[i] == '{')
                                depth++;
                            else if (src[i] == '}')
                            {
                                depth--;
                                if (depth == 0)
                                {
                                    i++;
                                    break;
                                }
                            }
                            expr.Append(src[i]);
                            i++;
                        }
                        sb.Append(' ');
                        sb.Append(StripCommentsAndLiterals(expr.ToString()));
                        sb.Append(' ');
                        continue;
                    }
                    i++;
                }
                continue;
            }

            // Regular string
            if (c == '"')
            {
                i++;
                sb.Append(' ');
                while (i < n)
                {
                    if (src[i] == '\\')
                    {
                        i += 2;
                        continue;
                    }
                    if (src[i] == '"')
                    {
                        i++;
                        break;
                    }
                    i++;
                }
                continue;
            }

            // Char literal
            if (c == '\'')
            {
                i++;
                sb.Append(' ');
                while (i < n)
                {
                    if (src[i] == '\\')
                    {
                        i += 2;
                        continue;
                    }
                    if (src[i] == '\'')
                    {
                        i++;
                        break;
                    }
                    i++;
                }
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AbyssMod.Tests", "AbyssMod.Tests.csproj")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
