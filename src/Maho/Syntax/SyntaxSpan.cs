using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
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

        PropertyInfo[] properties = GetCachedChildProperties(node.GetType());
        for (int p = 0; p < properties.Length; p++)
        {
            object? value = properties[p].GetValue(node);
            if (value is null)
                continue;

            if (value is SyntaxNode child)
            {
                AccumulateSpan(child, ref minStart, ref maxEnd);
                continue;
            }

            if (value is ISeparatedSyntaxList separated)
            {
                foreach (SyntaxNode item in separated.NodesAndSeparators)
                    AccumulateSpan(item, ref minStart, ref maxEnd);
                continue;
            }

            if (value is IEnumerable sequence)
            {
                foreach (object? item in sequence)
                {
                    if (item is SyntaxNode sequenceChild)
                        AccumulateSpan(sequenceChild, ref minStart, ref maxEnd);
                }
            }
        }

        return minStart <= maxEnd
            ? TextSpan.FromBounds(minStart, maxEnd)
            : null;
    }

    private static void AccumulateSpan(SyntaxNode child, ref int minStart, ref int maxEnd)
    {
        TextSpan? childSpan = child is Token tok ? tok.Span : child.GetSpan();
        if (childSpan is not TextSpan concreteSpan)
            return;

        if (concreteSpan.Start < minStart)
            minStart = concreteSpan.Start;
        if (concreteSpan.End > maxEnd)
            maxEnd = concreteSpan.End;
    }

    /// <summary> Resolves the backing source for one syntax node from the first token reachable under it. </summary>
    public static SourceText? GetSource(SyntaxNode node)
    {
        if (node is Token token)
            return token.Source;

        PropertyInfo[] properties = GetCachedChildProperties(node.GetType());
        for (int p = 0; p < properties.Length; p++)
        {
            object? value = properties[p].GetValue(node);
            if (value is null)
                continue;

            if (value is SyntaxNode child)
            {
                SourceText? found = child is Token tok ? tok.Source : child.GetSource();
                if (found is not null)
                    return found;
                continue;
            }

            if (value is ISeparatedSyntaxList separated)
            {
                foreach (SyntaxNode item in separated.NodesAndSeparators)
                {
                    SourceText? found = item is Token tok ? tok.Source : item.GetSource();
                    if (found is not null)
                        return found;
                }
                continue;
            }

            if (value is IEnumerable sequence)
            {
                foreach (object? item in sequence)
                {
                    if (item is SyntaxNode sequenceChild)
                    {
                        SourceText? found = sequenceChild is Token tok ? tok.Source : sequenceChild.GetSource();
                        if (found is not null)
                            return found;
                    }
                }
            }
        }

        return null;
    }

    /// <summary> Finds the first token reachable under this syntax node in source order. </summary>
    public static Token? GetFirstToken(SyntaxNode node)
    {
        if (node is Token token)
            return token;

        Token? best = null;
        PropertyInfo[] properties = GetCachedChildProperties(node.GetType());
        for (int p = 0; p < properties.Length; p++)
        {
            object? value = properties[p].GetValue(node);
            if (value is null)
                continue;

            if (value is SyntaxNode child)
            {
                ConsiderFirstToken(child, ref best);
                continue;
            }

            if (value is ISeparatedSyntaxList separated)
            {
                foreach (SyntaxNode item in separated.NodesAndSeparators)
                    ConsiderFirstToken(item, ref best);
                continue;
            }

            if (value is IEnumerable sequence)
            {
                foreach (object? item in sequence)
                {
                    if (item is SyntaxNode sequenceChild)
                        ConsiderFirstToken(sequenceChild, ref best);
                }
            }
        }

        return best;
    }

    private static void ConsiderFirstToken(SyntaxNode child, ref Token? best)
    {
        Token? firstToken = child is Token tok ? tok : GetFirstToken(child);
        if (firstToken is null)
            return;

        if (best is null || firstToken.Span.Start < best.Span.Start)
            best = firstToken;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, PropertyInfo[]> CachedProperties = new();

    private static PropertyInfo[] GetPublicProperties(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] Type type)
    {
        PropertyInfo[] raw = type.GetProperties(BindingFlags.Instance | BindingFlags.Public);
        var filtered = new List<PropertyInfo>(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            PropertyInfo prop = raw[i];
            if (prop.Name == nameof(SyntaxNode.ExpansionOrigin))
                continue;
            Type pt = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            if (pt == typeof(string) || (pt.IsValueType && !typeof(ISeparatedSyntaxList).IsAssignableFrom(pt)))
                continue;
            if (typeof(SyntaxNode).IsAssignableFrom(pt) ||
                typeof(ISeparatedSyntaxList).IsAssignableFrom(pt) ||
                typeof(IEnumerable).IsAssignableFrom(pt) ||
                pt == typeof(object))
            {
                filtered.Add(prop);
            }
        }

        PropertyInfo[] props = filtered.ToArray();
        if (RuntimeFeature.IsDynamicCodeSupported && props.Length > 1)
            return props.OrderBy(static property => property.MetadataToken).ToArray();
        return props;
    }

    private static PropertyInfo[] GetCachedChildProperties(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] Type nodeType)
    {
        if (!CachedProperties.TryGetValue(nodeType, out PropertyInfo[]? properties))
        {
            properties = GetPublicProperties(nodeType);
            CachedProperties[nodeType] = properties;
        }
        return properties;
    }

    /// <summary> Reflects over public properties to discover syntax children in source/declaration order. </summary>
    internal static List<(string Name, SyntaxNode Node)> GetChildren(SyntaxNode node)
    {
        List<(string Name, SyntaxNode Node)> children = [];
        PropertyInfo[] properties = GetCachedChildProperties(node.GetType());

        for (int p = 0; p < properties.Length; p++)
        {
            PropertyInfo property = properties[p];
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
                foreach (SyntaxNode item in separated.NodesAndSeparators)
                    children.Add((property.Name, item));
                continue;
            }

            if (value is IEnumerable sequence)
            {
                foreach (object? item in sequence)
                {
                    if (item is SyntaxNode sequenceChild)
                        children.Add((property.Name, sequenceChild));
                }
            }
        }

        if (!RuntimeFeature.IsDynamicCodeSupported && children.Count > 1)
        {
            var keys = new int[children.Count];
            for (int i = 0; i < children.Count; i++)
                keys[i] = GetFirstToken(children[i].Node)?.Span.Start ?? int.MaxValue;

            return children
                .Select((c, i) => (Item: c, Key: keys[i], Index: i))
                .OrderBy(static x => x.Key)
                .ThenBy(static x => x.Index)
                .Select(static x => x.Item)
                .ToList();
        }

        return children;
    }
}
