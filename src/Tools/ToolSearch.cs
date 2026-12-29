using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using TestStandMCP.Models;

namespace TestStandMCP.Tools;

/// <summary>Ranks tools for a few words, by BM25 over name, first sentence, description and argument names.</summary>
internal sealed class ToolSearch
{
    // A tool's name says more than its first sentence, and that more than the rest of the description.
    private const int NameWeight = 5, SummaryWeight = 2;
    private const double SynonymWeight = 0.5, QuotedWeight = 0.25, K1 = 1.2, B = 0.75;

    /// <summary>What people say, and the word the tools use for it.</summary>
    private static readonly Dictionary<string, string> Synonyms = new()
    {
        ["skip"] = "run mode enable", ["disable"] = "enable run mode", ["force"] = "run mode",
        ["stop"] = "terminate abort", ["kill"] = "terminate abort", ["everything"] = "all", ["halt"] = "break",
        ["pause"] = "break", ["continue"] = "resume", ["add"] = "insert create", ["new"] = "create insert",
        ["remove"] = "delete", ["change"] = "set", ["edit"] = "set", ["make"] = "set configure", ["show"] = "get",
        ["read"] = "get", ["list"] = "get", ["what"] = "get", ["which"] = "get", ["copy"] = "duplicate",
        ["compare"] = "diff", ["difference"] = "diff", ["differ"] = "diff", ["vi"] = "labview", ["popup"] = "message",
        ["assembly"] = "dotnet", ["net"] = "dotnet", ["subsequence"] = "sequence call", ["repeat"] = "loop",
        ["delay"] = "wait", ["logged"] = "current", ["undeclared"] = "audit reference", ["type"] = "data",
        ["html"] = "report", ["check"] = "audit validate", ["who"] = "user", ["value"] = "variable",
    };

    // A path matches a tool only by chance. So do quoted words, when they are the user's own names.
    private static readonly Regex Paths = new("\"[A-Za-z]:[\\\\/][^\"]*\"|[A-Za-z]:[\\\\/]\\S*"), Quoted = new("\"[^\"]*\"");

    private readonly List<(McpTool Tool, Dictionary<string, int> Words, int Length)> _documents;
    private readonly Dictionary<string, int> _toolsWith;
    private readonly double _averageLength;

    public ToolSearch(IEnumerable<McpTool> tools)
    {
        _documents = tools.Select(t =>
        {
            var name = Words(t.Name).ToList();
            var words = Enumerable.Repeat(name, NameWeight)
                .Concat(Enumerable.Repeat(Words(t.Description.Split(". ")[0]).ToList(), SummaryWeight))
                .Append(Words(t.Description).ToList())
                .Append(t.InputSchema.GetProperty("properties").EnumerateObject().SelectMany(p => Words(p.Name)).ToList())
                .SelectMany(w => w).ToList();
            return (t, words.GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count()), words.Count);
        }).ToList();
        _toolsWith = _documents.SelectMany(d => d.Words.Keys).GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count());
        _averageLength = _documents.Count == 0 ? 1 : _documents.Average(d => d.Length);
    }

    /// <summary>The best matches, best first; tools that share no word with the query are left out.</summary>
    public IEnumerable<McpTool> Find(string query, int count)
    {
        var weights = new Dictionary<string, double>();
        query = Paths.Replace(query, " ");
        var unquoted = Quoted.Replace(query, " ");
        foreach (var word in Words(Words(unquoted).Any() ? unquoted : query)) weights[word] = 1;
        foreach (var (said, meant) in Synonyms)
            if (weights.GetValueOrDefault(Stem(said)) == 1)
                foreach (var word in Words(meant)) weights.TryAdd(word, SynonymWeight);
        foreach (var word in Words(query)) weights.TryAdd(word, QuotedWeight);

        return _documents
            .Select(d => (d.Tool, Score: weights.Sum(w => w.Value * Score(w.Key, d.Words, d.Length))))
            .Where(m => m.Score > 0)
            .OrderByDescending(m => m.Score).ThenBy(m => m.Tool.Name, StringComparer.Ordinal)
            .Take(count).Select(m => m.Tool);
    }

    private double Score(string word, Dictionary<string, int> words, int length)
    {
        if (!words.TryGetValue(word, out var times)) return 0;
        var rarity = Math.Log(1 + (_documents.Count - _toolsWith[word] + 0.5) / (_toolsWith[word] + 0.5));
        return rarity * times * (K1 + 1) / (times + K1 * (1 - B + B * length / _averageLength));
    }

    private static IEnumerable<string> Words(string text) =>
        Regex.Matches(text.ToLowerInvariant(), "[a-z0-9]+").Select(m => Stem(m.Value));

    private static string Stem(string word) => word.Length > 3 ? Regex.Replace(word, "(ing|es|s|ed|e)$", "") : word;
}
