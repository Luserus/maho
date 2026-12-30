using System.Collections.Generic;

namespace Maho.Resolution.Layout;

/// <summary>
/// Computes C3 superclass linearization for multiple-inheritance hierarchies,
/// guaranteeing monotonicity for non-trait bases while appending deduplicated
/// transitive traits without imposing C3 ordering constraints on them.
/// </summary>
internal static class C3Linearizer
{
    /// <summary>
    /// Computes the linearization list for the given type handle.
    /// The resulting list starts with the type itself, followed by non-trait bases in C3 order
    /// and then deduplicated direct/transitive traits in declaration order.
    /// Returns true if successful, or false if a cycle or non-trait linearization conflict was detected.
    /// </summary>
    public static bool TryLinearize(
        SymbolHandle typeHandle,
        ResolutionContext context,
        out List<SymbolHandle> linearization,
        HashSet<SymbolHandle>? activeCycleDetect = null)
    {
        typeHandle = context.UnwrapAlias(typeHandle);
        linearization = [typeHandle];

        activeCycleDetect ??= [];
        if (!activeCycleDetect.Add(typeHandle))
        {
            // Cycle detected
            return false;
        }

        var sym = context.GetSymbol(typeHandle);
        IReadOnlyList<TypeRef>? directBases = sym switch
        {
            TypeSymbol ts => ts.BaseTypes,
            _ => null
        };

        if (directBases is null || directBases.Count == 0)
        {
            activeCycleDetect.Remove(typeHandle);
            return true;
        }

        bool ownerIsTrait = sym is TypeSymbol { TypeKind: TypeKind.Trait };
        var directNonTraitHandles = new List<SymbolHandle>();
        var nonTraitLinearizations = new List<List<SymbolHandle>>();
        var seenDirectHandles = new HashSet<SymbolHandle>();
        var collectedTraits = new List<SymbolHandle>();
        var seenTraits = new HashSet<SymbolHandle>();

        void AddTrait(SymbolHandle h)
        {
            if (seenTraits.Add(h))
                collectedTraits.Add(h);
        }

        foreach (var b in directBases)
        {
            if (b.Handle is not { } bh)
                continue;

            var unwrappedBh = context.UnwrapAlias(bh);
            if (!seenDirectHandles.Add(unwrappedBh))
                continue;

            if (!TryLinearize(unwrappedBh, context, out var bLin, activeCycleDetect))
            {
                activeCycleDetect.Remove(typeHandle);
                return false;
            }

            bool baseIsTrait = context.GetTypeSymbol(unwrappedBh) is { TypeKind: TypeKind.Trait };
            if (ownerIsTrait || baseIsTrait)
            {
                // Traits are unordered capabilities: preserve cycle checks and transitive membership
                // without imposing C3 merge ordering conflicts on trait lists.
                foreach (var item in bLin)
                {
                    if (item != typeHandle)
                        AddTrait(item);
                }
            }
            else
            {
                var nonTraitLin = new List<SymbolHandle>(bLin.Count);
                foreach (var item in bLin)
                {
                    if (context.GetTypeSymbol(item) is { TypeKind: TypeKind.Trait })
                        AddTrait(item);
                    else
                        nonTraitLin.Add(item);
                }
                nonTraitLinearizations.Add(nonTraitLin);
                directNonTraitHandles.Add(unwrappedBh);
            }
        }

        activeCycleDetect.Remove(typeHandle);

        if (nonTraitLinearizations.Count > 0)
        {
            // Merge non-trait bases strictly: L(C) = [C] + merge(L(B1), L(B2), ..., [B1, B2, ...])
            var inputLists = new List<List<SymbolHandle>>(nonTraitLinearizations)
            {
                new List<SymbolHandle>(directNonTraitHandles)
            };

            var merged = Merge(inputLists);
            if (merged is null)
                return false;

            linearization.AddRange(merged);
        }

        if (collectedTraits.Count > 0)
        {
            var seenInOut = new HashSet<SymbolHandle>(linearization);
            foreach (var tr in collectedTraits)
            {
                if (seenInOut.Add(tr))
                    linearization.Add(tr);
            }
        }

        return true;
    }

    /// <summary>
    /// Performs the C3 merge step:
    /// Repeatedly select the first head of a list that is not in the tail of any other list,
    /// append to output, and remove from all lists.
    /// </summary>
    private static List<SymbolHandle>? Merge(List<List<SymbolHandle>> lists)
    {
        var result = new List<SymbolHandle>();

        while (true)
        {
            // Remove empty lists
            lists.RemoveAll(l => l.Count == 0);
            if (lists.Count == 0)
                break;

            SymbolHandle? nextHead = null;

            foreach (var list in lists)
            {
                var candidate = list[0];
                bool inAnyTail = false;

                foreach (var other in lists)
                {
                    // Tail is elements from index 1 onward
                    for (int i = 1; i < other.Count; i++)
                    {
                        if (other[i] == candidate)
                        {
                            inAnyTail = true;
                            break;
                        }
                    }
                    if (inAnyTail)
                        break;
                }

                if (!inAnyTail)
                {
                    nextHead = candidate;
                    break;
                }
            }

            if (nextHead is null)
            {
                // Inconsistent hierarchy / linearization conflict
                return null;
            }

            result.Add(nextHead.Value);

            foreach (var list in lists)
            {
                if (list.Count > 0 && list[0] == nextHead.Value)
                    list.RemoveAt(0);
            }
        }

        return result;
    }
}
