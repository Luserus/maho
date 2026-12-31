using System.Collections.Generic;
using EishoCodec;
using Maho.Text;

namespace Maho.Resolution.Ownership;

/// <summary>
/// Enforces drop-check (<c>dropck</c>) soundness: when a local with a custom <c>Destructor</c>
/// (directly or via a field) is dropped, every borrowed local referent it may observe must still
/// be alive — unless the destructor is opted out with <c>unsafe</c> <c>[MayDangle]</c>.
/// Types with no custom destructor anywhere inside are free to drop after their referents die.
/// </summary>
internal sealed class DropChecker
{
    private readonly ResolutionContext context;
    private readonly OwnershipBody body;
    private readonly OwnershipTypeClassifier ownership;

    public DropChecker(ResolutionContext context, OwnershipBody body, OwnershipTypeClassifier ownership)
    {
        this.context = context;
        this.body = body;
        this.ownership = ownership;
    }

    public void Check()
    {
        bool hasAnyDrop = false;
        for (int bi = 0; bi < body.Blocks.Count && !hasAnyDrop; bi++)
        {
            var stmts = body.Blocks[bi].Statements;
            for (int si = 0; si < stmts.Count; si++)
            {
                if (stmts[si].Kind == OwnershipStatementKind.Drop)
                {
                    hasAnyDrop = true;
                    break;
                }
            }
        }
        if (!hasAnyDrop)
            return;

        // Track locals whose StorageDead has already executed on a path reaching each block.
        int blockCount = body.Blocks.Count;
        var indexById = new Dictionary<int, int>(blockCount);
        for (int i = 0; i < blockCount; i++)
            indexById[body.Blocks[i].Id] = i;

        var deadIn = new HashSet<Symbol>[blockCount];
        var deadOut = new HashSet<Symbol>[blockCount];
        for (int i = 0; i < blockCount; i++)
        {
            deadIn[i] = [];
            deadOut[i] = [];
        }

        bool changed;
        do
        {
            changed = false;
            for (int bi = 0; bi < blockCount; bi++)
            {
                var block = body.Blocks[bi];
                var cur = new HashSet<Symbol>();
                for (int p = 0; p < block.Predecessors.Count; p++)
                    cur.UnionWith(deadOut[indexById[block.Predecessors[p].Id]]);

                if (!deadIn[bi].SetEquals(cur))
                {
                    deadIn[bi] = cur;
                    changed = true;
                }

                var outSet = new HashSet<Symbol>(cur);
                for (int si = 0; si < block.Statements.Count; si++)
                {
                    var stmt = block.Statements[si];
                    if (stmt.Kind == OwnershipStatementKind.StorageDead)
                        outSet.Add(stmt.Place.Root);
                    else if (stmt.Kind == OwnershipStatementKind.StorageLive)
                        outSet.Remove(stmt.Place.Root);
                }

                if (!deadOut[bi].SetEquals(outSet))
                {
                    deadOut[bi] = outSet;
                    changed = true;
                }
            }
        }
        while (changed);

        // Validate every Drop whose type carries an explicit Destructor without unsafe [MayDangle].
        for (int bi = 0; bi < blockCount; bi++)
        {
            var block = body.Blocks[bi];
            var dead = new HashSet<Symbol>(deadIn[bi]);
            for (int si = 0; si < block.Statements.Count; si++)
            {
                var stmt = block.Statements[si];
                if (stmt.Kind == OwnershipStatementKind.StorageDead)
                {
                    dead.Add(stmt.Place.Root);
                    continue;
                }
                if (stmt.Kind == OwnershipStatementKind.StorageLive)
                {
                    dead.Remove(stmt.Place.Root);
                    continue;
                }
                if (stmt.Kind != OwnershipStatementKind.Drop)
                    continue;

                if (!body.PlaceTypes.TryGetValue(stmt.Place.Root, out var dropType))
                    continue;

                if (!ownership.HasExplicitDestructor(dropType))
                    continue;

                if (HasMayDangleOnDestructor(dropType, stmt.Span, stmt.Source))
                    continue;

                if (!body.ReferentMap.TryGetValue(stmt.Place.Root, out var referents))
                    continue;

                for (int ri = 0; ri < referents.Count; ri++)
                {
                    var refRoot = referents[ri].Referent.Root;
                    if (refRoot is LocalVariableSymbol localRef &&
                        !ReferenceEquals(refRoot, stmt.Place.Root) &&
                        dead.Contains(refRoot))
                    {
                        context.Diagnostics.ReportDropCheckViolation(
                            stmt.Span,
                            stmt.Place.Root.Name.Text,
                            localRef.Name.Text,
                            stmt.Source);
                    }
                }
            }
        }
    }

    private bool HasMayDangleOnDestructor(TypeRef type, TextSpan fallbackSpan, SourceText? fallbackSource)
    {
        var unwrapped = TypeRef.UnwrapDyn(type);
        if (unwrapped.Handle is not { } rawH)
            return false;

        var uH = context.UnwrapAlias(rawH);
        var sym = context.GetTypeSymbol(uH);
        if (sym is null)
            return false;

        var scope = sym.EnclosingScope.GetChildScope(uH);
        if (scope is null)
            return false;

        foreach (var member in scope.Symbols.Values)
        {
            if (member is not FunctionSymbol fn)
                continue;

            for (int a = 0; a < fn.Attributes.Count; a++)
            {
                var attrSym = context.GetSymbol(fn.Attributes[a]);
                if (attrSym is not null && string.Equals(attrSym.Name.Text, KnownIntrinsics.MayDangle, System.StringComparison.Ordinal))
                {
                    if (!fn.Flags.HasFlag(FunctionFlags.Unsafe))
                    {
                        context.Diagnostics.ReportMayDangleRequiresUnsafe(
                            fn.Syntax?.GetSpan() ?? fallbackSpan,
                            fn.Name.Text,
                            fn.Syntax?.GetSource() ?? fallbackSource);
                    }
                    return true;
                }
            }
        }

        return false;
    }
}
