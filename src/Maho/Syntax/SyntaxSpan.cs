using System.Collections.Generic;
using Maho.Text;

namespace Maho.Syntax;

/// <summary> Zero-reflection span/source/child helpers backed by <c>SyntaxSpan.Children.cs</c> visitors. </summary>
internal static partial class SyntaxSpan
{
    /// <summary> Computes a best-effort span for one syntax node by spanning its token-bearing children. </summary>
    public static TextSpan? GetSpan(SyntaxNode node)
    {
        if (node is Token token)
            return token.Span;

        var visitor = new SpanVisitor { MinStart = int.MaxValue, MaxEnd = int.MinValue };
        VisitChildren(node, ref visitor);
        return visitor.MinStart <= visitor.MaxEnd
            ? TextSpan.FromBounds(visitor.MinStart, visitor.MaxEnd)
            : null;
    }

    /// <summary> Resolves the backing source for one syntax node from the first token reachable under it. </summary>
    public static SourceText? GetSource(SyntaxNode node)
    {
        if (node is Token token)
            return token.Source;

        var visitor = new SourceVisitor();
        VisitChildren(node, ref visitor);
        return visitor.Source;
    }

    /// <summary> Finds the first token reachable under this syntax node in source order. </summary>
    public static Token? GetFirstToken(SyntaxNode node)
    {
        if (node is Token token)
            return token;

        var visitor = new FirstTokenVisitor();
        VisitChildren(node, ref visitor);
        return visitor.Best;
    }

    /// <summary> Returns syntax children of <paramref name="node"/> in declaration order without reflection. </summary>
    internal static List<(string Name, SyntaxNode Node)> GetChildren(SyntaxNode node)
    {
        var visitor = new ChildrenVisitor { Children = [] };
        VisitChildren(node, ref visitor);
        return visitor.Children;
    }

    private struct SpanVisitor : ISyntaxChildVisitor
    {
        public int MinStart;
        public int MaxEnd;

        public void Visit(string propertyName, SyntaxNode child)
        {
            if (child is null)
                return;

            TextSpan? childSpan = child is Token tok ? tok.Span : child.GetSpan();
            if (childSpan is not TextSpan concreteSpan)
                return;

            if (concreteSpan.Start < MinStart)
                MinStart = concreteSpan.Start;
            if (concreteSpan.End > MaxEnd)
                MaxEnd = concreteSpan.End;
        }
    }

    private struct SourceVisitor : ISyntaxChildVisitor
    {
        public SourceText? Source;

        public void Visit(string propertyName, SyntaxNode child)
        {
            if (child is null || Source is not null)
                return;

            SourceText? found = child is Token tok ? tok.Source : child.GetSource();
            if (found is not null)
                Source = found;
        }
    }

    private struct FirstTokenVisitor : ISyntaxChildVisitor
    {
        public Token? Best;

        public void Visit(string propertyName, SyntaxNode child)
        {
            if (child is null)
                return;

            Token? firstToken = child is Token tok ? tok : GetFirstToken(child);
            if (firstToken is null)
                return;

            if (Best is null || firstToken.Span.Start < Best.Span.Start)
                Best = firstToken;
        }
    }

    private struct ChildrenVisitor : ISyntaxChildVisitor
    {
        public List<(string Name, SyntaxNode Node)> Children;

        public void Visit(string propertyName, SyntaxNode child)
        {
            if (child is not null)
                Children.Add((propertyName, child));
        }
    }
}
