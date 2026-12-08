using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maho.Text;

namespace Maho.Syntax;

/// <summary> Shared span/source helpers for syntax nodes that do not store coordinates directly. </summary>
internal static class SyntaxSpan
{
    /// <summary> Computes a best-effort span for one syntax node by spanning its token-bearing children. </summary>
    public static TextSpan? GetSpan(SyntaxNode node)
    {
        if (node is Token token)
            return token.Span;

        int minStart = int.MaxValue;
        int maxEnd = int.MinValue;

        foreach ((_, SyntaxNode child) in GetChildren(node))
        {
            TextSpan? childSpan = GetSpan(child);

            if (childSpan is not TextSpan concreteSpan)
                continue;

            if (concreteSpan.Start < minStart)
                minStart = concreteSpan.Start;
            if (concreteSpan.End > maxEnd)
                maxEnd = concreteSpan.End;
        }

        return minStart <= maxEnd
            ? TextSpan.FromBounds(minStart, maxEnd)
            : null;
    }

    /// <summary> Resolves the backing source for one syntax node from the first token reachable under it. </summary>
    public static SourceText? GetSource(SyntaxNode node) => GetFirstToken(node)?.Source;

    /// <summary> Finds the first token reachable under this syntax node in declaration order. </summary>
    public static Token? GetFirstToken(SyntaxNode node)
    {
        if (node is Token token)
            return token;

        foreach ((_, SyntaxNode child) in GetChildren(node))
        {
            Token? firstToken = GetFirstToken(child);

            if (firstToken is not null)
                return firstToken;
        }

        return null;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, PropertyInfo[]> CachedProperties = new();

    /// <summary> Reflects over public properties to discover syntax children in source/declaration order. </summary>
    internal static List<(string Name, SyntaxNode Node)> GetChildren(SyntaxNode node)
    {
        List<(string Name, SyntaxNode Node)> children = [];
        var properties = CachedProperties.GetOrAdd(node.GetType(), static t =>
            t.GetProperties(BindingFlags.Instance | BindingFlags.Public)
             .OrderBy(static property => property.MetadataToken)
             .ToArray());

        foreach (PropertyInfo property in properties)
        {
            if (property.Name == nameof(SyntaxNode.ExpansionOrigin))
                continue;

            object? value = property.GetValue(node);

            if (value is null or string)
                continue;

            if (value is SyntaxNode child)
            {
                children.Add((property.Name, child));
                continue;
            }

            if (value is ISeparatedSyntaxList separated)
            {
                int index = 0;

                foreach (SyntaxNode item in separated.NodesAndSeparators)
                {
                    children.Add(($"{property.Name}[{index}]", item));
                    index++;
                }

                continue;
            }

            if (value is IEnumerable sequence)
            {
                int index = 0;

                foreach (object? item in sequence)
                {
                    if (item is SyntaxNode sequenceChild)
                    {
                        children.Add(($"{property.Name}[{index}]", sequenceChild));
                        index++;
                    }
                }
            }
        }

        return children;
    }
}