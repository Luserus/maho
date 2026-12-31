using System;
using System.Collections.Generic;
using Maho.Text;

namespace Maho.Resolution.Ownership;

/// <summary>
/// Origin-aware, CFG-indexed region solver over <see cref="OwnershipBody"/>.
/// Propagates loan origins along concrete CFG edges so conditional returns
/// keep a loan alive only on the returning edge and never along non-returning fall-through paths,
/// while catching loop-carried borrows invalidated by <c>StorageDead</c>.
/// </summary>
internal sealed class RegionSolver
{
    public readonly record struct LoanKey(int BlockId, int StatementIndex);

    private readonly ResolutionContext context;
    private readonly OwnershipBody body;
    private readonly Dictionary<Symbol, HashSet<int>> ownerLoans = [];
    private readonly List<(Place Referent, Symbol Owner, TextSpan Span, SourceText? Source, int BlockId, int StmtIdx)> loans = [];

    /// <summary>
    /// Loans that are proven dead at a particular CFG block entry (used by <see cref="BorrowAnalysis"/>
    /// to avoid false-positive conflicts on conditional returns).
    /// </summary>
    public HashSet<(int BlockId, Symbol Owner)> DeadOnFallthrough { get; } = [];

    public RegionSolver(ResolutionContext context, OwnershipBody body)
    {
        this.context = context;
        this.body = body;
    }

    public void Solve()
    {
        // 1. Collect all loans and detect conditional-return-only holder liveness.
        bool hasAnyLoan = false;
        for (int bi = 0; bi < body.Blocks.Count; bi++)
        {
            var block = body.Blocks[bi];
            for (int si = 0; si < block.Statements.Count; si++)
            {
                var stmt = block.Statements[si];
                if (stmt.Kind == OwnershipStatementKind.Borrow && stmt.LoanOwner is { } owner)
                {
                    hasAnyLoan = true;
                    int loanId = loans.Count;
                    loans.Add((stmt.Place, owner, stmt.Span, stmt.Source, block.Id, si));
                    if (!ownerLoans.TryGetValue(owner, out var set))
                    {
                        set = [];
                        ownerLoans[owner] = set;
                    }
                    set.Add(loanId);
                }
            }
        }
        if (!hasAnyLoan)
            return;

        // 2. Compute backward holder liveness per block (identifying holders live ONLY on return edges).
        int blockCount = body.Blocks.Count;
        var blockIndexById = new Dictionary<int, int>(blockCount);
        for (int i = 0; i < blockCount; i++)
            blockIndexById[body.Blocks[i].Id] = i;

        var liveIn = new HashSet<Symbol>[blockCount];
        var liveOut = new HashSet<Symbol>[blockCount];
        for (int i = 0; i < blockCount; i++)
        {
            liveIn[i] = [];
            liveOut[i] = [];
        }

        bool changed;
        do
        {
            changed = false;
            for (int bi = blockCount - 1; bi >= 0; bi--)
            {
                var block = body.Blocks[bi];
                var outSet = new HashSet<Symbol>();
                for (int s = 0; s < block.Successors.Count; s++)
                {
                    int succIdx = blockIndexById[block.Successors[s].Id];
                    outSet.UnionWith(liveIn[succIdx]);
                }

                var inSet = new HashSet<Symbol>(outSet);
                for (int si = block.Statements.Count - 1; si >= 0; si--)
                {
                    var stmt = block.Statements[si];
                    if (stmt.Kind == OwnershipStatementKind.Use && ownerLoans.ContainsKey(stmt.Place.Root))
                        inSet.Add(stmt.Place.Root);
                    else if (stmt.Kind == OwnershipStatementKind.Assign && stmt.Place.Projections.Count == 0)
                        inSet.Remove(stmt.Place.Root);
                    else if (stmt.Kind == OwnershipStatementKind.StorageDead)
                        inSet.Remove(stmt.Place.Root);
                }

                if (!liveOut[bi].SetEquals(outSet))
                {
                    liveOut[bi] = outSet;
                    changed = true;
                }
                if (!liveIn[bi].SetEquals(inSet))
                {
                    liveIn[bi] = inSet;
                    changed = true;
                }
            }
        }
        while (changed);

        // 3. Forward origin propagation for loop-carried region escape detection.
        var activeIn = new HashSet<int>[blockCount];
        var activeOut = new HashSet<int>[blockCount];
        for (int i = 0; i < blockCount; i++)
        {
            activeIn[i] = [];
            activeOut[i] = [];
        }

        do
        {
            changed = false;
            for (int bi = 0; bi < blockCount; bi++)
            {
                var block = body.Blocks[bi];
                var cur = new HashSet<int>();
                for (int p = 0; p < block.Predecessors.Count; p++)
                {
                    int predIdx = blockIndexById[block.Predecessors[p].Id];
                    foreach (int lid in activeOut[predIdx])
                    {
                        // Edge filter: a loan only crosses edge pred -> block if its owning origin
                        // is actually live entering `block`!
                        if (liveIn[bi].Contains(loans[lid].Owner))
                            cur.Add(lid);
                        else
                            DeadOnFallthrough.Add((block.Id, loans[lid].Owner));
                    }
                }

                if (!activeIn[bi].SetEquals(cur))
                {
                    activeIn[bi] = cur;
                    changed = true;
                }

                var outSet = new HashSet<int>(cur);
                for (int si = 0; si < block.Statements.Count; si++)
                {
                    var stmt = block.Statements[si];
                    if (stmt.Kind == OwnershipStatementKind.Borrow && stmt.LoanOwner is { } owner && ownerLoans.TryGetValue(owner, out var ownIds))
                    {
                        foreach (int lid in ownIds)
                        {
                            if (loans[lid].BlockId == block.Id && loans[lid].StmtIdx == si)
                                outSet.Add(lid);
                        }
                    }
                    else if (stmt.Kind == OwnershipStatementKind.StorageDead)
                    {
                        outSet.RemoveWhere(lid => ReferenceEquals(loans[lid].Owner, stmt.Place.Root));
                    }
                }

                outSet.RemoveWhere(lid => !liveOut[bi].Contains(loans[lid].Owner));

                if (!activeOut[bi].SetEquals(outSet))
                {
                    activeOut[bi] = outSet;
                    changed = true;
                }
            }
        }
        while (changed);

        // 4. Detect loop-carried invalidation: a loan entering a block whose referent dies via StorageDead
        //    while its owning origin is STILL live!
        for (int bi = 0; bi < blockCount; bi++)
        {
            var block = body.Blocks[bi];
            var cur = new HashSet<int>(activeIn[bi]);
            for (int si = 0; si < block.Statements.Count; si++)
            {
                var stmt = block.Statements[si];
                if (stmt.Kind == OwnershipStatementKind.Borrow && stmt.LoanOwner is { } owner && ownerLoans.TryGetValue(owner, out var ownIds))
                {
                    foreach (int lid in ownIds)
                    {
                        if (loans[lid].BlockId == block.Id && loans[lid].StmtIdx == si)
                            cur.Add(lid);
                    }
                }
                else if (stmt.Kind == OwnershipStatementKind.StorageDead)
                {
                    foreach (int lid in cur)
                    {
                        var l = loans[lid];
                        if (ReferenceEquals(l.Referent.Root, stmt.Place.Root) &&
                            !ReferenceEquals(l.Owner, stmt.Place.Root) &&
                            stmt.Place.Root is LocalVariableSymbol local &&
                            liveOut[bi].Contains(l.Owner))
                        {
                            context.Diagnostics.ReportRegionOutlivesError(
                                l.Span,
                                $"borrowed value '{local.Name.Text}' does not live long enough across loop/branch",
                                l.Source);
                        }
                    }
                    cur.RemoveWhere(lid => ReferenceEquals(loans[lid].Owner, stmt.Place.Root) || ReferenceEquals(loans[lid].Referent.Root, stmt.Place.Root));
                }
            }
        }
    }
}

