using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Text;

namespace Maho.Resolution.Ownership;

/// <summary>
/// Checks exclusivity of safe aliases and references.  Loans are propagated through the lowered
/// CFG, so branches and loops are handled soundly.  Backward liveness of the alias/reference
/// holder gives named loans non-lexical end points: they end after their final use, not merely at
/// the closing brace.
/// </summary>
internal sealed class BorrowAnalysis
{
    private readonly ResolutionContext context;
    private readonly OwnershipBody body;
    private readonly Dictionary<OwnershipBlock, HashSet<Loan>> incoming = [];
    private readonly Dictionary<OwnershipBlock, HashSet<Loan>> outgoing = [];
    private readonly Dictionary<OwnershipBlock, HashSet<Symbol>> liveIn = [];
    private readonly Dictionary<OwnershipBlock, HashSet<Symbol>> liveOut = [];
    private readonly HashSet<(int BlockId, Symbol Owner)>? deadOnFallthrough;
    private HashSet<Symbol>?[][] liveAfter = [];

    /// <summary>Initializes borrow exclusivity analysis for a lowered ownership body.</summary>
    public BorrowAnalysis(ResolutionContext context, OwnershipBody body, HashSet<(int BlockId, Symbol Owner)>? deadOnFallthrough = null)
    {
        this.context = context;
        this.body = body;
        this.deadOnFallthrough = deadOnFallthrough;
    }

    /// <summary>
    /// Computes non-lexical holder liveness, solves active loans forward to a fixed point, then
    /// performs one stable diagnostic traversal.
    /// </summary>
    /// <remarks>
    /// A two-stage solution matters for loops: the forward loan set needs converged liveness, and
    /// diagnostics must not be emitted repeatedly while either fixed point is changing.
    /// </remarks>
    public void Analyze()
    {
        // Fast-path: loans only enter the active set from Borrow statements with a LoanOwner.
        bool hasAnyLoan = false;
        for (int bi = 0; bi < body.Blocks.Count && !hasAnyLoan; bi++)
        {
            var stmts = body.Blocks[bi].Statements;
            for (int si = 0; si < stmts.Count; si++)
            {
                if (stmts[si].Kind == OwnershipStatementKind.Borrow && stmts[si].LoanOwner is not null)
                {
                    hasAnyLoan = true;
                    break;
                }
            }
        }
        if (!hasAnyLoan)
            return;

        ComputeLoanLiveness();
        bool changed;
        do
        {
            changed = false;
            for (int bi = 0; bi < body.Blocks.Count; bi++)
            {
                var block = body.Blocks[bi];
                var input = Join(block);
                if (!SetEquals(Get(incoming, block), input))
                {
                    incoming[block] = input;
                    changed = true;
                }

                var output = Transfer(input, bi, block, report: false);
                if (!SetEquals(Get(outgoing, block), output))
                {
                    outgoing[block] = output;
                    changed = true;
                }
            }
        }
        while (changed);

        for (int bi = 0; bi < body.Blocks.Count; bi++)
        {
            var block = body.Blocks[bi];
            Transfer(Get(incoming, block), bi, block, report: true);
        }
    }

    /// <summary>
    /// Unions all active predecessor loans because a loan live on any feasible path is live at the
    /// merge until its holder is proven dead.
    /// </summary>
    private HashSet<Loan> Join(OwnershipBlock block)
    {
        var result = new HashSet<Loan>();
        foreach (var predecessor in block.Predecessors)
        {
            foreach (var loan in Get(outgoing, predecessor))
            {
                if (deadOnFallthrough is not null && deadOnFallthrough.Contains((block.Id, loan.Owner)))
                    continue;
                result.Add(loan);
            }
        }
        return result;
    }

    /// <summary>
    /// Applies ownership operations to the active loan set for one block.
    /// </summary>
    /// <remarks>
    /// Storage death kills loans owned by that holder. A new mutable loan conflicts with every
    /// overlapping loan; a shared loan conflicts only with a mutable one. Moves and assignments
    /// conflict with all overlapping loans. Holder liveness then retires loans at their final use.
    /// </remarks>
    private HashSet<Loan> Transfer(IEnumerable<Loan> input, int blockIndex, OwnershipBlock block, bool report)
    {
        var active = new HashSet<Loan>(input);
        List<Loan>? toRemove = null;
        var stmts = block.Statements;
        for (int stmtIndex = 0; stmtIndex < stmts.Count; stmtIndex++)
        {
            var statement = stmts[stmtIndex];
            if (statement.Kind == OwnershipStatementKind.StorageDead)
            {
                active.RemoveWhere(loan => ReferenceEquals(loan.Owner, statement.Place.Root));
                if (active.Count > 0)
                {
                    toRemove?.Clear();
                    foreach (var loan in active)
                    {
                        if (Overlaps(loan.Referent, statement.Place))
                        {
                            if (report && statement.Place.Root is LocalVariableSymbol local)
                            {
                                context.Diagnostics.ReportBorrowEscapesLocal(
                                    loan.Origin,
                                    local.Name.Text,
                                    statement.Span,
                                    loan.Source,
                                    statement.Source);
                            }
                            (toRemove ??= []).Add(loan);
                        }
                    }
                    if (toRemove is { Count: > 0 })
                    {
                        for (int ri = 0; ri < toRemove.Count; ri++)
                            active.Remove(toRemove[ri]);
                    }
                }
                continue;
            }

            if (statement.Kind == OwnershipStatementKind.Borrow)
            {
                var kind = statement.BorrowKind ?? BorrowKind.Shared;
                if (report && active.Count > 0)
                {
                    foreach (var loan in active)
                    {
                        if (!Overlaps(loan.Referent, statement.Place))
                            continue;
                        bool conflicts = kind is BorrowKind.Mutable or BorrowKind.Out ||
                            loan.Kind is BorrowKind.Mutable or BorrowKind.Out ||
                            (kind == BorrowKind.Reserved && loan.Kind == BorrowKind.Reserved);
                        if (conflicts)
                            ReportConflict(statement, loan, kind == BorrowKind.Shared ? "borrow" : (kind == BorrowKind.Out ? "out-borrow" : "mutably borrow"));
                    }
                }

                // A borrow passed directly to a call ends with the call; only a local/parameter
                // owner creates a loan that can survive into a subsequent program point.
                if (statement.LoanOwner is { } owner)
                    active.Add(new Loan(statement.Place, kind, owner, statement.Span, statement.Source));
                EndDeadLoans(active, blockIndex, stmtIndex);
                continue;
            }

            if (statement.Kind is OwnershipStatementKind.Assign or OwnershipStatementKind.Use)
            {
                bool isMove = statement.Kind == OwnershipStatementKind.Use && statement.UseKind == OwnershipUseKind.Move;
                bool isWrite = statement.Kind == OwnershipStatementKind.Assign;
                if (report && (isMove || isWrite) && active.Count > 0)
                {
                    foreach (var loan in active)
                    {
                        if (Overlaps(loan.Referent, statement.Place))
                            ReportConflict(statement, loan, isMove ? "move" : "assign to");
                    }
                }
                if (isWrite &&
                    statement.Place.Projections.Count == 0 &&
                    (!body.PlaceTypes.TryGetValue(statement.Place.Root, out var targetType) ||
                     TypeRef.UnwrapDyn(targetType).SpecialType is not AliasSemanticType))
                {
                    active.RemoveWhere(loan => ReferenceEquals(loan.Owner, statement.Place.Root));
                }
            }

            EndDeadLoans(active, blockIndex, stmtIndex);
        }
        active.RemoveWhere(loan => !GetLive(liveOut, block).Contains(loan.Owner));
        return active;
    }

    /// <summary>
    /// Solves backward liveness of alias/reference holders and records each statement's live-after
    /// set for non-lexical loan expiration.
    /// </summary>
    /// <remarks>
    /// Liveness is over holder symbols, not referents: a named loan may end when its alias is no
    /// longer usable even though the referent's storage remains alive.
    /// </remarks>
    private void ComputeLoanLiveness()
    {
        bool changed;
        do
        {
            changed = false;
            for (int bi = body.Blocks.Count - 1; bi >= 0; bi--)
            {
                var block = body.Blocks[bi];
                var output = new HashSet<Symbol>();
                for (int si = 0; si < block.Successors.Count; si++)
                {
                    if (liveIn.TryGetValue(block.Successors[si], out var succLive))
                        output.UnionWith(succLive);
                }
                var input = TransferLiveness(bi, block, output);
                if (!SetEquals(GetLive(liveOut, block), output))
                {
                    liveOut[block] = output;
                    changed = true;
                }
                if (!SetEquals(GetLive(liveIn, block), input))
                {
                    liveIn[block] = input;
                    changed = true;
                }
            }
        }
        while (changed);

        liveAfter = new HashSet<Symbol>?[body.Blocks.Count][];
        for (int bi = 0; bi < body.Blocks.Count; bi++)
        {
            var block = body.Blocks[bi];
            TransferLiveness(bi, block, GetLive(liveOut, block), recordAfter: true);
        }
    }

    /// <summary>
    /// Runs the backwards liveness transfer for one block.
    /// </summary>
    /// <param name="recordAfter">
    /// When true, snapshots the set immediately after each statement for the forward loan pass.
    /// </param>
    private HashSet<Symbol> TransferLiveness(int blockIndex, OwnershipBlock block, IEnumerable<Symbol> output, bool recordAfter = false)
    {
        var live = new HashSet<Symbol>(output);
        HashSet<Symbol>? sharedSnapshot = null;
        HashSet<Symbol>?[]? afterRow = recordAfter ? new HashSet<Symbol>?[block.Statements.Count] : null;
        if (afterRow is not null)
            liveAfter[blockIndex] = afterRow;
        for (int index = block.Statements.Count - 1; index >= 0; index--)
        {
            var statement = block.Statements[index];
            if (afterRow is not null)
                afterRow[index] = sharedSnapshot ??= [.. live];

            bool mutated;
            switch (statement.Kind)
            {
                case OwnershipStatementKind.StorageDead:
                case OwnershipStatementKind.Assign:
                    mutated = live.Remove(statement.Place.Root);
                    break;
                case OwnershipStatementKind.Borrow:
                case OwnershipStatementKind.Use:
                    mutated = live.Add(statement.Place.Root);
                    break;
                default:
                    mutated = false;
                    break;
            }
            if (mutated)
                sharedSnapshot = null;
        }
        return live;
    }

    /// <summary>Removes named loans whose holder is not live after statement <paramref name="stmtIndex"/> in block <paramref name="blockIndex"/>.</summary>
    private void EndDeadLoans(HashSet<Loan> active, int blockIndex, int stmtIndex)
    {
        if (active.Count == 0 || (uint)blockIndex >= (uint)liveAfter.Length)
            return;
        var row = liveAfter[blockIndex];
        if (row is not null && (uint)stmtIndex < (uint)row.Length && row[stmtIndex] is { } live)
            active.RemoveWhere(loan => !live.Contains(loan.Owner));
    }

    /// <summary>Emits a two-span diagnostic linking a conflicting operation to the loan origin.</summary>
    private void ReportConflict(OwnershipStatement statement, Loan loan, string operation)
    {
        string name = statement.Place.Root.Name.Text;
        context.Diagnostics.ReportBorrowConflict(statement.Span, operation, name, loan.Origin, statement.Source, loan.Source);
    }

    // Projection-sensitive overlap is deliberately conservative until element-disjointness is
    // proven.  This is sound for fields, indices, dereferences, and dyn fat-reference data.
    /// <summary>
    /// Determines whether two places might alias. Distinct fields of the same struct are disjoint.
    /// </summary>
    private static bool Overlaps(Place left, Place right)
    {
        if (!ReferenceEquals(left.Root, right.Root))
            return false;

        int minLen = Math.Min(left.Projections.Count, right.Projections.Count);
        for (int i = 0; i < minLen; i++)
        {
            var pLeft = left.Projections[i];
            var pRight = right.Projections[i];

            if (pLeft.Kind == PlaceProjectionKind.Field && pRight.Kind == PlaceProjectionKind.Field)
            {
                if (pLeft.Field != pRight.Field)
                    return false; // Distinct fields do not overlap!
            }
            else if (pLeft.Kind == PlaceProjectionKind.TupleElement && pRight.Kind == PlaceProjectionKind.TupleElement)
            {
                if (pLeft.TupleElementIndex != pRight.TupleElementIndex)
                    return false; // Distinct tuple slots do not overlap!
            }
            else if (pLeft.Kind == PlaceProjectionKind.Index && pRight.Kind == PlaceProjectionKind.Index)
            {
                if (pLeft.ConstantIndex >= 0 && pRight.ConstantIndex >= 0 && pLeft.ConstantIndex != pRight.ConstantIndex)
                    return false; // Distinct constant array indices do not overlap!
            }
            else if (pLeft.Kind == PlaceProjectionKind.Dereference && pRight.Kind == PlaceProjectionKind.Dereference)
            {
                if (pLeft.IsCustomDeref || pRight.IsCustomDeref)
                    return true; // Non-PureDeref custom deref aliases the entire smart pointer!
            }
            else if (pLeft.Kind != pRight.Kind)
            {
                return true;
            }
        }

        return true;
    }

    /// <summary>Returns the tracked loan set for <paramref name="block"/>, or an empty set if absent.</summary>
    private static HashSet<Loan> Get(IReadOnlyDictionary<OwnershipBlock, HashSet<Loan>> map, OwnershipBlock block) =>
        map.TryGetValue(block, out var loans) ? loans : [];

    /// <summary>Returns the live-symbol set for <paramref name="block"/>, or an empty set if absent.</summary>
    private static HashSet<Symbol> GetLive(IReadOnlyDictionary<OwnershipBlock, HashSet<Symbol>> map, OwnershipBlock block) =>
        map.TryGetValue(block, out var symbols) ? symbols : [];

    /// <summary>Determines whether two loan sets contain identical elements.</summary>
    private static bool SetEquals(ISet<Loan> left, ISet<Loan> right) => left.SetEquals(right);

    /// <summary>Determines whether two symbol sets contain identical elements.</summary>
    private static bool SetEquals(HashSet<Symbol> left, ISet<Symbol> right) => left.SetEquals(right);

    private sealed record Loan(Place Referent, BorrowKind Kind, Symbol Owner, TextSpan Origin, SourceText? Source);
}
