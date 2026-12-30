using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace ShimAuditor;

public sealed class AllowlistFile
{
    [JsonProperty("bfsExcludedHotfixTypes")]
    public List<string> BfsExcludedHotfixTypes { get; set; } = new();

    [JsonProperty("memberRules")]
    public List<AllowlistRule> MemberRules { get; set; } = new();
}

public sealed class AllowlistRule
{
    [JsonProperty("category")]
    public string Category { get; set; } = "";

    [JsonProperty("reason")]
    public string Reason { get; set; } = "";

    [JsonProperty("assembly")]
    public string Assembly { get; set; } = "";

    [JsonProperty("typePrefix")]
    public string TypePrefix { get; set; } = "";

    [JsonProperty("memberPrefix")]
    public string MemberPrefix { get; set; } = "";

    [JsonProperty("callerPrefix")]
    public string CallerPrefix { get; set; } = "";

    [JsonProperty("allowInternalCall")]
    public bool AllowInternalCall { get; set; }
}

public sealed class Allowlist
{
    public IReadOnlyList<string> BfsExcludedHotfixTypes { get; }
    public IReadOnlyList<AllowlistRule> MemberRules { get; }
    public string SourcePath { get; }

    private Allowlist(AllowlistFile file, string sourcePath)
    {
        BfsExcludedHotfixTypes = file.BfsExcludedHotfixTypes ?? new List<string>();
        MemberRules = file.MemberRules ?? new List<AllowlistRule>();
        SourcePath = sourcePath;
    }

    public static Allowlist Load(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Allowlist file not found: {path}", path);
        var file = JsonConvert.DeserializeObject<AllowlistFile>(File.ReadAllText(path)) ?? new AllowlistFile();
        return new Allowlist(file, Path.GetFullPath(path));
    }

    public bool IsBfsExcluded(string fullTypeName)
    {
        if (string.IsNullOrEmpty(fullTypeName))
            return false;

        foreach (var token in BfsExcludedHotfixTypes)
        {
            if (string.IsNullOrEmpty(token)) continue;
            if (token.EndsWith(".", StringComparison.Ordinal))
            {
                if (fullTypeName.StartsWith(token, StringComparison.Ordinal))
                    return true;
            }
            else if (token == "UI")
            {
                // Avoid matching unrelated words like "Builder" or "Equippable" in the middle of a name.
                if (fullTypeName.StartsWith("UI", StringComparison.Ordinal) ||
                    fullTypeName.Contains(".UI", StringComparison.Ordinal) ||
                    fullTypeName.Contains("UIPanel", StringComparison.Ordinal) ||
                    fullTypeName.Contains("UIView", StringComparison.Ordinal) ||
                    fullTypeName.Contains("UIWindow", StringComparison.Ordinal))
                    return true;
            }
            else if (fullTypeName.Contains(token, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Evaluates member allowlist rules. If callerSamples is non-empty and a rule specifies callerPrefix,
    /// the rule only matches when ALL callers match that prefix (so a real combat caller is never hidden
    /// behind an allowlisted UI/debug caller).
    /// </summary>
    public AllowlistRule Match(
        string assemblyName,
        string typeFullName,
        string memberName,
        IReadOnlyCollection<string> callerSamples,
        bool isInternalCallOrShadow)
    {
        foreach (var rule in MemberRules)
        {
            if (!MatchesPrefix(rule.Assembly, assemblyName))
                continue;
            if (!MatchesPrefix(rule.TypePrefix, typeFullName))
                continue;
            if (!MatchesPrefix(rule.MemberPrefix, memberName))
                continue;
            if (!string.IsNullOrEmpty(rule.CallerPrefix))
            {
                if (callerSamples == null || callerSamples.Count == 0)
                    continue;
                if (!callerSamples.All(c => c.StartsWith(rule.CallerPrefix, StringComparison.Ordinal)))
                    continue;
            }
            if (isInternalCallOrShadow && !rule.AllowInternalCall)
                continue;
            return rule;
        }
        return null;
    }

    private static bool MatchesPrefix(string rulePrefix, string value)
    {
        if (string.IsNullOrEmpty(rulePrefix))
            return true;
        if (string.IsNullOrEmpty(value))
            return false;
        if (rulePrefix.EndsWith(".", StringComparison.Ordinal) || rulePrefix.EndsWith("-", StringComparison.Ordinal))
            return value.StartsWith(rulePrefix, StringComparison.Ordinal);
        return value.Equals(rulePrefix, StringComparison.Ordinal) ||
               value.StartsWith(rulePrefix + ".", StringComparison.Ordinal) ||
               value.StartsWith(rulePrefix + "/", StringComparison.Ordinal) ||
               value.StartsWith(rulePrefix + "_", StringComparison.Ordinal) ||
               value.StartsWith(rulePrefix, StringComparison.Ordinal);
    }
}
