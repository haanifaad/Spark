using System;
using System.Collections.Generic;

namespace OpenClaw.Shared.Security.Sentinel;

/// <summary>
/// High-performance Aho-Corasick multi-pattern string searching automaton.
/// Performs simultaneous pattern matching across arbitrary text in O(N + M) time.
/// Thread-safe for read-only concurrent searches once built.
/// </summary>
public sealed class AhoCorasickScanner
{
    private sealed class Node
    {
        public readonly Dictionary<char, Node> Transitions = new();
        public Node? FailureLink;
        public readonly List<string> Output = new();
    }

    private readonly Node _root;

    public AhoCorasickScanner(IEnumerable<string> patterns)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        _root = new Node();

        // 1. Build Trie
        foreach (var p in patterns)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            var pattern = p.Trim().ToLowerInvariant();
            var current = _root;
            foreach (var ch in pattern)
            {
                if (!current.Transitions.TryGetValue(ch, out var next))
                {
                    next = new Node();
                    current.Transitions[ch] = next;
                }
                current = next;
            }
            current.Output.Add(pattern);
        }

        // 2. Build Failure and Output Links via Breadth-First Search (BFS)
        var queue = new Queue<Node>();
        foreach (var child in _root.Transitions.Values)
        {
            child.FailureLink = _root;
            queue.Enqueue(child);
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();

            foreach (var (ch, nextNode) in current.Transitions)
            {
                queue.Enqueue(nextNode);

                var failNode = current.FailureLink;
                while (failNode != null && !failNode.Transitions.ContainsKey(ch))
                {
                    failNode = failNode.FailureLink;
                }

                nextNode.FailureLink = failNode != null ? failNode.Transitions[ch] : _root;
                if (nextNode.FailureLink != null && nextNode.FailureLink.Output.Count > 0)
                {
                    nextNode.Output.AddRange(nextNode.FailureLink.Output);
                }
            }
        }
    }

    /// <summary>
    /// Searches the target text for any matching patterns.
    /// Returns the matched pattern strings.
    /// </summary>
    public IReadOnlyList<string> FindMatches(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return Array.Empty<string>();
        }

        var matches = new List<string>();
        var current = _root;
        var lower = text.ToLowerInvariant();

        for (int i = 0; i < lower.Length; i++)
        {
            var ch = lower[i];

            while (current != _root && !current.Transitions.ContainsKey(ch))
            {
                current = current.FailureLink ?? _root;
            }

            if (current.Transitions.TryGetValue(ch, out var next))
            {
                current = next;
            }
            else
            {
                current = _root;
            }

            if (current.Output.Count > 0)
            {
                foreach (var pattern in current.Output)
                {
                    if (!matches.Contains(pattern, StringComparer.OrdinalIgnoreCase))
                    {
                        matches.Add(pattern);
                    }
                }
            }
        }

        return matches;
    }

    /// <summary>
    /// Returns true if any pattern in the automaton matches the text.
    /// </summary>
    public bool ContainsAny(string text, out string? firstMatch)
    {
        var matches = FindMatches(text);
        if (matches.Count > 0)
        {
            firstMatch = matches[0];
            return true;
        }

        firstMatch = null;
        return false;
    }
}
