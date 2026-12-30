using System.Collections;
using System.Collections.Generic;

namespace Maho.Syntax;

internal interface ISeparatedSyntaxList
{
    IReadOnlyList<SyntaxNode> NodesAndSeparators { get; }
}

/// <summary> View over a syntax list that interleaves nodes and separator tokens. </summary>
internal readonly struct SeparatedSyntaxList<T> : IEnumerable<T>, ISeparatedSyntaxList where T : SyntaxNode
{
    /// <summary> Underlying node/separator storage in source order. </summary>
    public IReadOnlyList<SyntaxNode> NodesAndSeparators { get; }

    /// <summary> Creates one separated syntax list view. </summary>
    public SeparatedSyntaxList(IReadOnlyList<SyntaxNode> nodesAndSeparators) => NodesAndSeparators = nodesAndSeparators;

    /// <summary> Number of typed nodes in the list (O(1) alternating node/separator layout). </summary>
    public int Count => NodesAndSeparators is null ? 0 : (NodesAndSeparators.Count + 1) >> 1;

    /// <summary> Returns the typed node at the requested logical index. </summary>
    public T this[int index] => (T)NodesAndSeparators[index * 2];

    /// <summary> Returns the separator token after the requested node, or <see langword="null"/> for the last entry. </summary>
    public Token? GetSeparator(int index)
    {
        int separatorIndex = index * 2 + 1;
        if (separatorIndex >= NodesAndSeparators.Count)
            return null;

        return (Token)NodesAndSeparators[separatorIndex];
    }

    /// <summary> Enumerates the typed nodes in order without heap allocation. </summary>
    public Enumerator GetEnumerator() => new(NodesAndSeparators);

    /// <inheritdoc/>
    IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();

    /// <inheritdoc/>
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary> Zero-allocation struct enumerator over a <see cref="SeparatedSyntaxList{T}"/>. </summary>
    internal struct Enumerator : IEnumerator<T>
    {
        private readonly IReadOnlyList<SyntaxNode>? list;
        private int index;

        internal Enumerator(IReadOnlyList<SyntaxNode>? list)
        {
            this.list = list;
            index = -2;
        }

        public T Current => (T)list![index];

        object IEnumerator.Current => Current;

        public bool MoveNext()
        {
            if (list is null)
                return false;
            int next = index + 2;
            if (next >= list.Count)
                return false;
            index = next;
            return true;
        }

        public void Reset() => index = -2;

        public void Dispose() { }
    }
}
