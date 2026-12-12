using System;
using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>
/// Interned table of macro hygiene contexts mapping each <see cref="SyntaxContextId"/>
/// to an immutable sorted set of opaque expansion marks and optional definition-site provenance.
/// </summary>
internal sealed class SyntaxContextTable
{
    private readonly record struct Entry(
        int[] OpaqueMarks,
        int OriginExpansionId,
        SyntaxNode? DefinitionNode);

    private readonly List<Entry> entries = [new Entry([], 0, null)];
    private readonly Dictionary<long, SyntaxContextId> expandCache = [];
    private int nextExpansionId;

    /// <summary> Allocates a new unique macro expansion identifier. </summary>
    public int AllocateExpansionId() => ++nextExpansionId;

    /// <summary>
    /// Extends <paramref name="baseContext"/> with a macro expansion mark.
    /// When <paramref name="isOpaque"/> is <c>true</c>, <paramref name="expansionId"/> is added to the opaque mark set;
    /// otherwise the context keeps <paramref name="baseContext"/>'s opaque marks while updating origin/definition provenance.
    /// </summary>
    public SyntaxContextId PushExpansion(
        SyntaxContextId baseContext,
        int expansionId,
        SyntaxNode? definitionNode,
        bool isOpaque = true)
    {
        var baseEntry = GetEntry(baseContext);
        var nextDefNode = definitionNode ?? baseEntry.DefinitionNode;

        int[] nextMarks;
        if (!isOpaque)
        {
            nextMarks = baseEntry.OpaqueMarks;
        }
        else
        {
            nextMarks = InsertSortedUnique(baseEntry.OpaqueMarks, expansionId);
        }

        // Fast-path cache when definitionNode matches or we only append one expansionId onto an existing id
        if (isOpaque && ReferenceEquals(nextDefNode, definitionNode) && nextDefNode is not null)
        {
            long key = ((long)baseContext.Value << 32) | (uint)expansionId;
            if (expandCache.TryGetValue(key, out var cached) &&
                ReferenceEquals(entries[cached.Value].DefinitionNode, nextDefNode))
            {
                return cached;
            }

            var id = new SyntaxContextId(entries.Count);
            entries.Add(new Entry(nextMarks, expansionId, nextDefNode));
            expandCache[key] = id;
            return id;
        }

        var resultId = new SyntaxContextId(entries.Count);
        entries.Add(new Entry(nextMarks, expansionId, nextDefNode));
        return resultId;
    }

    /// <summary>
    /// Creates a call-site visible context retaining the creating expansion ID for intra-expansion resolution
    /// while clearing opaque marks so callers can reference public macro-generated declarations.
    /// </summary>
    public SyntaxContextId ExposeToCallSite(SyntaxContextId context)
    {
        var entry = GetEntry(context);
        if (entry.OpaqueMarks.Length == 0 && entry.DefinitionNode is null)
            return context;

        var id = new SyntaxContextId(entries.Count);
        entries.Add(new Entry([], entry.OriginExpansionId, null));
        return id;
    }

    /// <summary>Returns whether <paramref name="context"/> carries one or more opaque macro expansion marks.</summary>
    public bool IsOpaque(SyntaxContextId context) => GetEntry(context).OpaqueMarks.Length > 0;

    /// <summary>Returns the macro expansion identifier that originated <paramref name="context"/>, or <c>0</c> for root.</summary>
    public int GetOriginExpansionId(SyntaxContextId context) => GetEntry(context).OriginExpansionId;

    /// <summary>Returns the macro definition syntax node associated with <paramref name="context"/>, if any.</summary>
    public SyntaxNode? GetDefinitionNode(SyntaxContextId context) => GetEntry(context).DefinitionNode;

    /// <summary>
    /// Checks whether a binder with <paramref name="binderContext"/> is visible to a reference with
    /// <paramref name="referenceContext"/> under the mark-subset hygiene rule (<c>binder.Marks ⊆ reference.Marks</c>),
    /// and computes a specificity rank so more deeply matching macro binders shadow outer ones.
    /// </summary>
    public bool TryMatchBinder(SyntaxContextId binderContext, SyntaxContextId referenceContext, out int specificityRank)
    {
        if (binderContext == referenceContext)
        {
            var e = GetEntry(binderContext);
            specificityRank = (e.OpaqueMarks.Length * 2) + (e.OriginExpansionId != 0 ? 1 : 0);
            return true;
        }

        var binder = GetEntry(binderContext);
        var reference = GetEntry(referenceContext);

        if (!IsSubset(binder.OpaqueMarks, reference.OpaqueMarks))
        {
            specificityRank = -1;
            return false;
        }

        int sameOriginBonus = binder.OriginExpansionId != 0 && binder.OriginExpansionId == reference.OriginExpansionId ? 1 : 0;
        specificityRank = (binder.OpaqueMarks.Length * 2) + sameOriginBonus;
        return true;
    }

    /// <summary>
    /// Checks whether a binder was directly created by the same macro expansion line as <paramref name="referenceContext"/>
    /// (either carrying at least one matching opaque mark or sharing <c>OriginExpansionId</c>).
    /// </summary>
    public bool IsSameMacroExpansionMatch(SyntaxContextId binderContext, SyntaxContextId referenceContext, out int specificityRank)
    {
        var binder = GetEntry(binderContext);
        var reference = GetEntry(referenceContext);

        if (binder.OpaqueMarks.Length == 0)
        {
            if (binder.OriginExpansionId != 0 && binder.OriginExpansionId == reference.OriginExpansionId)
            {
                specificityRank = 1;
                return true;
            }

            specificityRank = -1;
            return false;
        }

        if (!IsSubset(binder.OpaqueMarks, reference.OpaqueMarks))
        {
            specificityRank = -1;
            return false;
        }

        int sameOriginBonus = binder.OriginExpansionId != 0 && binder.OriginExpansionId == reference.OriginExpansionId ? 1 : 0;
        specificityRank = (binder.OpaqueMarks.Length * 2) + sameOriginBonus;
        return true;
    }

    /// <summary>Looks up the table entry for <paramref name="id"/>, falling back to the root entry if out of range.</summary>
    private Entry GetEntry(SyntaxContextId id) =>
        (uint)id.Value < (uint)entries.Count ? entries[id.Value] : entries[0];

    /// <summary>Inserts <paramref name="value"/> into the sorted <paramref name="sorted"/> array if not already present.</summary>
    private static int[] InsertSortedUnique(int[] sorted, int value)
    {
        int idx = Array.BinarySearch(sorted, value);
        if (idx >= 0)
            return sorted;

        int insertAt = ~idx;
        var next = new int[sorted.Length + 1];
        if (insertAt > 0)
            Array.Copy(sorted, 0, next, 0, insertAt);
        next[insertAt] = value;
        if (insertAt < sorted.Length)
            Array.Copy(sorted, insertAt, next, insertAt + 1, sorted.Length - insertAt);
        return next;
    }

    /// <summary>Checks whether sorted array <paramref name="candidateSubset"/> is a subset of sorted array <paramref name="superset"/>.</summary>
    private static bool IsSubset(int[] candidateSubset, int[] superset)
    {
        if (candidateSubset.Length == 0)
            return true;
        if (candidateSubset.Length > superset.Length)
            return false;

        int i = 0;
        int j = 0;
        while (i < candidateSubset.Length && j < superset.Length)
        {
            int a = candidateSubset[i];
            int b = superset[j];
            if (a == b)
            {
                i++;
                j++;
            }
            else if (a > b)
            {
                j++;
            }
            else
            {
                return false;
            }
        }

        return i == candidateSubset.Length;
    }
}
