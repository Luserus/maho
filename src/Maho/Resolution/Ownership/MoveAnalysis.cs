using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Maho.Resolution.Passes;

namespace Maho.Resolution.Ownership;

/// <summary>
/// Forward data-flow analysis for definite initialization, field-by-field partial moves,
/// and whole-object move invariants.
/// </summary>
internal sealed class MoveAnalysis
{
    private readonly ResolutionContext context;
    private readonly OwnershipBody body;
    private readonly OwnershipTypeClassifier ownership;
    private readonly int placeCount;
    private readonly Dictionary<Place, int> placeIds = [];
    private readonly Dictionary<Place, TypeRef> placeTypes = [];
    private readonly bool[] alwaysInitialized = [];
    // Contiguous DFS subtree bounds [subtreeStart[i], subtreeEnd[i]) inside tracked places.
    private readonly int[] subtreeEnd = [];
    // Immediate parent place index (-1 for roots).
    private readonly int[] parentIndex = [];
    // Tracked direct child indices per place (null if none expanded).
    private readonly int[]?[] childIndices = [];
    private readonly HashSet<Symbol> projectedRoots = [];
    private readonly HashSet<Place> projectedContainers = [];
    private readonly SymbolHandle? callerType;
    private readonly ExtensionSymbol? callerExtension;
    private readonly InitializationState[]?[] incoming;
    private readonly InitializationState[]?[] outgoing;
    private readonly bool[]?[] incomingMoved;
    private readonly bool[]?[] outgoingMoved;
    private readonly InitializationState[] defaultInit;
    private readonly bool hasDropCandidate;

    /// <summary>Initializes move and definite-initialization analysis for a lowered ownership body.</summary>
    public MoveAnalysis(ResolutionContext context, OwnershipBody body, OwnershipTypeClassifier? sharedOwnership = null)
    {
        this.context = context;
        this.body = body;
        ownership = sharedOwnership ?? new OwnershipTypeClassifier(context);
        VisibilityAnalysisPass.ResolveEnclosingContext(context, body.ContainingSymbol, out callerType, out callerExtension);
        CollectProjectedPlaces();
        placeCount = DiscoverTrackedPlaces(out var alwaysInitList, out var endList, out var parentList, out var childrenList, out hasDropCandidate);
        alwaysInitialized = alwaysInitList.ToArray();
        subtreeEnd = endList.ToArray();
        parentIndex = parentList.ToArray();
        childIndices = childrenList.ToArray();

        int blockCount = body.Blocks.Count;
        incoming = new InitializationState[]?[blockCount];
        outgoing = new InitializationState[]?[blockCount];
        incomingMoved = new bool[]?[blockCount];
        outgoingMoved = new bool[]?[blockCount];

        defaultInit = new InitializationState[placeCount];
        for (int i = 0; i < alwaysInitialized.Length; i++)
        {
            defaultInit[i] = alwaysInitialized[i]
                ? InitializationState.Initialized
                : InitializationState.Uninitialized;
        }
    }

    /// <summary>
    /// Pre-scans statements to find which root places and strict container prefixes actually have
    /// projections, avoiding eager field expansion of large Copy structs whose subfields are untouched.
    /// </summary>
    private void CollectProjectedPlaces()
    {
        foreach (var block in body.Blocks)
        {
            for (int s = 0; s < block.Statements.Count; s++)
            {
                var place = block.Statements[s].Place;
                int projCount = place.Projections.Count;
                if (projCount == 0)
                    continue;

                projectedRoots.Add(place.Root);
                if (projCount > 1)
                {
                    for (int depth = 1; depth < projCount; depth++)
                    {
                        var prefix = new PlaceProjection[depth];
                        for (int j = 0; j < depth; j++)
                            prefix[j] = place.Projections[j];
                        projectedContainers.Add(new Place(place.Root, prefix));
                    }
                }
            }
        }
    }

    private bool NeedsSubfieldExpansion(TypeRef type) =>
        ownership.RequiresDrop(type) ||
        (ownership.IsOwningIndirection(type, out var pointee) && ownership.RequiresDrop(pointee));

    /// <summary>
    /// Solves forward initialization state to a fixed point, reports invalid uninitialized or
    /// post-move uses, and returns an immutable snapshot for later analyses.
    /// </summary>
    public OwnershipFacts Analyze()
    {
        int blockCount = body.Blocks.Count;
        if (blockCount == 0 || placeCount == 0)
            return new OwnershipFacts(body, placeIds, subtreeEnd, defaultInit, incoming, hasDropCandidate);

        var reachable = new bool[blockCount];

        // Fast-path for straight-line bodies (Entry -> Exit with no back-edges or extra blocks).
        if (blockCount == 2 &&
            body.Entry.Id == 0 &&
            body.Exit.Id == 1 &&
            body.Entry.Predecessors.Count == 0 &&
            body.Exit.Successors.Count == 0)
        {
            reachable[0] = true;
            incoming[0] = CopyState(defaultInit);
            incomingMoved[0] = new bool[placeCount];
            if (body.Exit.Predecessors.Count > 0 && body.Exit.Statements.Count > 0)
            {
                reachable[1] = true;
                var (entryOut, entryOutMoved) = Transfer(incoming[0]!, incomingMoved[0]!, body.Entry.Statements);
                incoming[1] = entryOut;
                incomingMoved[1] = entryOutMoved;
            }
            ReportInvalidUses(reachable);
            return new OwnershipFacts(body, placeIds, subtreeEnd, defaultInit, incoming, hasDropCandidate);
        }

        var rpoBlocks = ComputeReversePostOrder(reachable);
        bool changed;
        do
        {
            changed = false;
            for (int ri = 0; ri < rpoBlocks.Count; ri++)
            {
                var block = rpoBlocks[ri];
                int bid = block.Id;
                if (!TryJoinPredecessors(block, reachable, out var input, out var inMoved))
                    continue;

                var currentInput = incoming[bid];
                var currentInMoved = incomingMoved[bid];
                if (currentInput is null || !input.AsSpan().SequenceEqual(currentInput) ||
                    currentInMoved is null || !inMoved.AsSpan().SequenceEqual(currentInMoved))
                {
                    incoming[bid] = input;
                    incomingMoved[bid] = inMoved;
                    changed = true;
                }

                var (output, outMoved) = Transfer(input, inMoved, block.Statements);
                var currentOutput = outgoing[bid];
                var currentOutMoved = outgoingMoved[bid];
                if (currentOutput is null || !output.AsSpan().SequenceEqual(currentOutput) ||
                    currentOutMoved is null || !outMoved.AsSpan().SequenceEqual(currentOutMoved))
                {
                    outgoing[bid] = output;
                    outgoingMoved[bid] = outMoved;
                    changed = true;
                }
            }
        }
        while (changed);

        ReportInvalidUses(reachable);
        return new OwnershipFacts(body, placeIds, subtreeEnd, defaultInit, incoming, hasDropCandidate);
    }

    /// <summary>Discovers all root places and demand-expanded field/dereference projections in the body.</summary>
    private int DiscoverTrackedPlaces(
        out List<bool> alwaysInitList,
        out List<int> endList,
        out List<int> parentList,
        out List<int[]?> childrenList,
        out bool anyDropCandidate)
    {
        int count = 0;
        int cap = body.PlaceTypes.Count;
        alwaysInitList = new List<bool>(cap);
        endList = new List<int>(cap);
        parentList = new List<int>(cap);
        childrenList = new List<int[]?>(cap);
        anyDropCandidate = false;
        HashSet<SymbolHandle>? visited = null;

        foreach (var (root, type) in body.PlaceTypes)
        {
            var rootPlace = new Place(root);
            int rootIdx = AddTrackedPlace(rootPlace, type, parent: -1, ref count, alwaysInitList, endList, parentList, childrenList);
            bool needsDrop = NeedsSubfieldExpansion(type);
            if (needsDrop)
                anyDropCandidate = true;
            if (projectedRoots.Contains(root) || needsDrop)
            {
                (visited ??= []).Clear();
                CollectFieldPlaces(rootIdx, rootPlace, type, ref count, alwaysInitList, endList, parentList, childrenList, visited);
            }
            endList[rootIdx] = count;
        }
        return count;
    }

    private int AddTrackedPlace(
        Place place,
        TypeRef type,
        int parent,
        ref int count,
        List<bool> alwaysInitList,
        List<int> endList,
        List<int> parentList,
        List<int[]?> childrenList)
    {
        int idx = count++;
        placeIds[place] = idx;
        placeTypes[place] = type;
        alwaysInitList.Add(ownership.IsZeroSizedEmptyStruct(UnwrapOutRef(type)));
        endList.Add(idx + 1);
        parentList.Add(parent);
        childrenList.Add(null);
        return idx;
    }

    /// <summary>Recursively collects dereference and field projection places beneath <paramref name="parent"/> for by-value composites.</summary>
    private void CollectFieldPlaces(
        int parentIdx,
        Place parent,
        TypeRef type,
        ref int count,
        List<bool> alwaysInitList,
        List<int> endList,
        List<int> parentList,
        List<int[]?> childrenList,
        HashSet<SymbolHandle> visited)
    {
        bool isOutRef = type.SpecialType is ReferenceSemanticType { IsOut: true } or ManagedReferenceSemanticType { IsOut: true } or AliasSemanticType { IsOut: true };
        type = UnwrapOutRef(type);

        if (type.Handle is not { } h)
            return;

        var unwrap = context.UnwrapAlias(h);
        if (!visited.Add(unwrap))
            return;

        List<int>? directChildren = null;

        if (!isOutRef && ownership.IsOwningIndirection(type, out var pointeeType))
        {
            var derefPlace = parent.Dereference();
            int derefIdx = AddTrackedPlace(derefPlace, pointeeType, parentIdx, ref count, alwaysInitList, endList, parentList, childrenList);
            (directChildren ??= []).Add(derefIdx);
            if (projectedContainers.Contains(derefPlace) || NeedsSubfieldExpansion(pointeeType))
                CollectFieldPlaces(derefIdx, derefPlace, pointeeType, ref count, alwaysInitList, endList, parentList, childrenList, visited);
            endList[derefIdx] = count;
        }

        var fields = isOutRef && type.Handle is { } outH
            ? OwnershipTypeClassifier.GetAllObjectFields(context, outH)
            : GetTypeFields(type);
        if (fields.Count > 0)
        {
            Dictionary<SymbolHandle, TypeRef>? genericSubs = BuildGenericSubstitutionMap(type);
            for (int f = 0; f < fields.Count; f++)
            {
                var fieldHandle = fields[f];
                if (context.GetFieldSymbol(fieldHandle) is { } fieldSym)
                {
                    var fieldPlace = parent.ProjectField(fieldHandle);
                    var fieldType = genericSubs is { Count: > 0 } ? fieldSym.Type.Substitute(genericSubs) : fieldSym.Type;
                    int fieldIdx = AddTrackedPlace(fieldPlace, fieldType, parentIdx, ref count, alwaysInitList, endList, parentList, childrenList);
                    (directChildren ??= []).Add(fieldIdx);

                    // Only recurse into by-value structs without custom Move/Destructor when projected deeper or requiring drop.
                    if ((fieldType.SpecialType is null or GenericSemanticType or TupleSemanticType) &&
                        !ownership.HasExplicitLifecycle(fieldType) &&
                        (projectedContainers.Contains(fieldPlace) || NeedsSubfieldExpansion(fieldType)))
                    {
                        CollectFieldPlaces(fieldIdx, fieldPlace, fieldType, ref count, alwaysInitList, endList, parentList, childrenList, visited);
                    }
                    endList[fieldIdx] = count;
                }
            }
        }

        if (type.SpecialType is TupleSemanticType tupleType)
        {
            for (int i = 0; i < tupleType.Elements.Count; i++)
            {
                var elemPlace = parent.ProjectTupleElement(i);
                var elemType = tupleType.Elements[i].Type;
                int elemIdx = AddTrackedPlace(elemPlace, elemType, parentIdx, ref count, alwaysInitList, endList, parentList, childrenList);
                (directChildren ??= []).Add(elemIdx);

                if ((elemType.SpecialType is null or GenericSemanticType or TupleSemanticType) &&
                    !ownership.HasExplicitLifecycle(elemType) &&
                    (projectedContainers.Contains(elemPlace) || NeedsSubfieldExpansion(elemType)))
                {
                    CollectFieldPlaces(elemIdx, elemPlace, elemType, ref count, alwaysInitList, endList, parentList, childrenList, visited);
                }
                endList[elemIdx] = count;
            }
        }

        if (directChildren is not null)
            childrenList[parentIdx] = directChildren.ToArray();

        visited.Remove(unwrap);
    }

    /// <summary>Builds a generic-parameter-to-type-argument substitution map for a constructed generic <paramref name="targetType"/>, or <c>null</c> when none apply.</summary>
    private Dictionary<SymbolHandle, TypeRef>? BuildGenericSubstitutionMap(TypeRef targetType)
    {
        if (targetType.SpecialType is not GenericSemanticType gst || gst.TypeArguments.Count == 0 || targetType.Handle is not { } h)
            return null;

        if (context.GetSymbol(context.UnwrapAlias(h)) is not TypeSymbol ts || ts.GenericParameters.Count == 0)
            return null;

        var subs = new Dictionary<SymbolHandle, TypeRef>(Math.Min(ts.GenericParameters.Count, gst.TypeArguments.Count));
        for (int i = 0; i < ts.GenericParameters.Count && i < gst.TypeArguments.Count; i++)
            subs[ts.GenericParameters[i]] = gst.TypeArguments[i];
        return subs;
    }

    /// <summary>Returns all struct field handles for <paramref name="type"/> in declaration order.</summary>
    private IReadOnlyList<SymbolHandle> GetTypeFields(TypeRef type) =>
        ownership.GetAllStructFields(type);

    /// <summary>Determines whether <paramref name="place"/> is a zero-sized empty struct that is always considered initialized.</summary>
    private bool IsPlaceAlwaysInitialized(Place place)
    {
        if (placeIds.TryGetValue(place, out int idx))
            return alwaysInitialized[idx];
        if (placeTypes.TryGetValue(place, out var type))
        {
            var unwrapped = UnwrapOutRef(type);
            if (ownership.IsZeroSizedEmptyStruct(unwrapped))
                return true;
            if (body.OutParameters.Contains(place.Root) &&
                unwrapped.Handle is { } uh &&
                OwnershipTypeClassifier.GetAllObjectFields(context, uh).Count == 0 &&
                context.GetTypeSymbol(context.UnwrapAlias(uh)) is { TypeKind: TypeKind.Class or TypeKind.Struct })
                return true;
        }
        return false;
    }

    private static TypeRef UnwrapOutRef(TypeRef type)
    {
        type = TypeRef.UnwrapDyn(type);
        while (type.SpecialType is ReferenceSemanticType { IsOut: true } rOut)
            type = rOut.ElementType;
        while (type.SpecialType is ManagedReferenceSemanticType { IsOut: true } mrOut)
            type = mrOut.ElementType;
        while (type.SpecialType is AliasSemanticType { IsOut: true } alOut)
            type = alOut.TargetType;
        return type;
    }

    /// <summary>Looks up the initialization and moved state of <paramref name="place"/>, falling back to its nearest tracked ancestor prefix.</summary>
    private InitializationState GetEffectiveState(
        InitializationState[] state,
        bool[] mayBeMoved,
        Place place,
        out bool placeMayBeMoved)
    {
        if (placeIds.TryGetValue(place, out int idx))
        {
            placeMayBeMoved = mayBeMoved[idx];
            return state[idx];
        }

        for (int depth = place.Projections.Count - 1; depth >= 0; depth--)
        {
            Place prefix;
            if (depth == 0)
            {
                prefix = new Place(place.Root);
            }
            else
            {
                var projs = new PlaceProjection[depth];
                for (int j = 0; j < depth; j++)
                    projs[j] = place.Projections[j];
                prefix = new Place(place.Root, projs);
            }

            if (placeIds.TryGetValue(prefix, out int pIdx))
            {
                placeMayBeMoved = mayBeMoved[pIdx];
                return state[pIdx];
            }
        }

        placeMayBeMoved = false;
        return InitializationState.Uninitialized;
    }

    /// <summary>Computes the reachable blocks from <see cref="OwnershipBody.Entry"/> in reverse post-order so forward predecessors are evaluated before merges.</summary>
    private List<OwnershipBlock> ComputeReversePostOrder(bool[] visited)
    {
        var postOrder = new List<OwnershipBlock>(body.Blocks.Count);
        var stack = new Stack<(OwnershipBlock Block, int NextSuccIndex)>();

        visited[body.Entry.Id] = true;
        stack.Push((body.Entry, 0));

        while (stack.Count > 0)
        {
            var (block, nextIndex) = stack.Pop();
            if (nextIndex < block.Successors.Count)
            {
                stack.Push((block, nextIndex + 1));
                var successor = block.Successors[nextIndex];
                if (!visited[successor.Id])
                {
                    visited[successor.Id] = true;
                    stack.Push((successor, 0));
                }
            }
            else
            {
                postOrder.Add(block);
            }
        }

        postOrder.Reverse();
        return postOrder;
    }

    /// <summary>Joins initialization states and may-be-moved sets across all already-evaluated reachable predecessors of <paramref name="block"/>.</summary>
    private bool TryJoinPredecessors(
        OwnershipBlock block,
        bool[] reachable,
        out InitializationState[] init,
        out bool[] mayBeMoved)
    {
        int count = placeCount;
        if (ReferenceEquals(block, body.Entry) || block.Predecessors.Count == 0)
        {
            init = CopyState(defaultInit);
            mayBeMoved = new bool[count];
            return true;
        }

        InitializationState[]? result = null;
        var movedResult = new bool[count];
        for (int pi = 0; pi < block.Predecessors.Count; pi++)
        {
            var predecessor = block.Predecessors[pi];
            int predId = predecessor.Id;
            if (!reachable[predId])
                continue;

            var state = outgoing[predId];
            if (state is null)
                continue;

            var predMoved = outgoingMoved[predId];
            if (predMoved is not null)
            {
                for (int i = 0; i < count; i++)
                    movedResult[i] |= predMoved[i];
            }

            if (result is null)
            {
                result = CopyState(state);
                continue;
            }

            for (int i = 0; i < count; i++)
                result[i] = Join(result[i], state[i]);
        }

        if (result is null)
        {
            init = CopyState(defaultInit);
            mayBeMoved = movedResult;
            return false;
        }

        init = result;
        mayBeMoved = movedResult;
        return true;
    }

    /// <summary>Applies all statements in a block sequentially to produce its outgoing initialization and moved sets.</summary>
    private (InitializationState[] Init, bool[] MayBeMoved) Transfer(
        InitializationState[] input,
        bool[] inMoved,
        IReadOnlyList<OwnershipStatement> statements)
    {
        var result = CopyState(input);
        var moved = CopyBoolArray(inMoved);
        for (int i = 0; i < statements.Count; i++)
            Apply(result, moved, statements[i]);
        return (result, moved);
    }

    /// <summary>Updates initialization and may-be-moved state for a single ownership statement.</summary>
    private void Apply(InitializationState[] state, bool[] mayBeMoved, OwnershipStatement statement)
    {
        var place = statement.Place;
        if (place.Projections.Count > 0 &&
            place.Projections[0].Kind == PlaceProjectionKind.Dereference &&
            body.OutParameters.Contains(place.Root))
        {
            var projs = new PlaceProjection[place.Projections.Count - 1];
            for (int i = 1; i < place.Projections.Count; i++)
                projs[i - 1] = place.Projections[i];
            place = new Place(place.Root, projs);
        }
        if (!placeIds.TryGetValue(place, out int idx))
            return;

        switch (statement.Kind)
        {
            case OwnershipStatementKind.StorageLive:
                SetSubtreeForStorageLive(state, mayBeMoved, idx);
                break;

            case OwnershipStatementKind.StorageDead:
            case OwnershipStatementKind.Drop:
                SetSubtree(state, mayBeMoved, idx, InitializationState.Uninitialized, markMoved: false);
                break;

            case OwnershipStatementKind.Assign:
                SetSubtree(state, mayBeMoved, idx, InitializationState.Initialized, markMoved: false);
                UpdateAncestorStates(state, mayBeMoved, idx);
                break;

            case OwnershipStatementKind.Use when statement.UseKind == OwnershipUseKind.Move:
                SetSubtree(state, mayBeMoved, idx, InitializationState.Moved, markMoved: true);
                break;
        }
    }

    /// <summary>Resets <paramref name="idx"/> and all strict descendants on storage birth, treating zero-sized empty structs as initialized.</summary>
    private void SetSubtreeForStorageLive(InitializationState[] state, bool[] mayBeMoved, int idx)
    {
        int end = subtreeEnd[idx];
        for (int i = idx; i < end; i++)
        {
            state[i] = alwaysInitialized[i] ? InitializationState.Initialized : InitializationState.Uninitialized;
            mayBeMoved[i] = false;
        }
    }

    /// <summary>Sets the initialization state and moved flag on <paramref name="idx"/> and all strict descendant places.</summary>
    private void SetSubtree(InitializationState[] state, bool[] mayBeMoved, int idx, InitializationState newState, bool markMoved)
    {
        int end = subtreeEnd[idx];
        for (int i = idx; i < end; i++)
        {
            state[i] = newState;
            mayBeMoved[i] = markMoved;
        }
    }

    /// <summary>Promotes ancestor composite places to <see cref="InitializationState.Initialized"/> once all of their fields are initialized.</summary>
    private void UpdateAncestorStates(InitializationState[] state, bool[] mayBeMoved, int idx)
    {
        int anc = parentIndex[idx];
        while (anc >= 0)
        {
            var children = childIndices[anc];
            if (children is not null && children.Length > 0)
            {
                bool allInit = true;
                for (int i = 0; i < children.Length; i++)
                {
                    if (state[children[i]] != InitializationState.Initialized)
                    {
                        allInit = false;
                        break;
                    }
                }
                if (allInit)
                {
                    state[anc] = InitializationState.Initialized;
                    mayBeMoved[anc] = false;
                }
            }
            anc = parentIndex[anc];
        }
    }

    /// <summary>Replays converged data-flow states across reachable blocks to report invalid assignments, partial moves, and uninitialized or post-move uses.</summary>
    private void ReportInvalidUses(bool[] reachable)
    {
        for (int bi = 0; bi < body.Blocks.Count; bi++)
        {
            var block = body.Blocks[bi];
            if (!reachable[block.Id])
                continue;

            var state = CopyState(incoming[block.Id] ?? defaultInit);
            var inMoved = incomingMoved[block.Id];
            var mayBeMoved = inMoved is not null
                ? CopyBoolArray(inMoved)
                : new bool[placeCount];

            foreach (var statement in block.Statements)
            {
                if (statement.Kind == OwnershipStatementKind.Assign &&
                    statement.Origin is not Maho.Syntax.VariableDeclaration &&
                    statement.Place.Root is LocalVariableSymbol lvs &&
                    !lvs.Flags.HasFlag(VariableFlags.Mut) &&
                    !HasDereferenceProjection(statement.Place) &&
                    lvs.Syntax is not null &&
                    lvs.Syntax.Declarator.Initializer is null &&
                    !IsPlaceAlwaysInitialized(statement.Place) &&
                    GetEffectiveState(state, mayBeMoved, statement.Place, out _) != InitializationState.Uninitialized)
                {
                    context.Diagnostics.ReportCannotAssignToImmutable(
                        statement.Span,
                        $"variable '{GetPlaceName(statement.Place)}'",
                        $"'{lvs.Name.Text}' was not declared 'mut'",
                        statement.Source);
                }

                if (statement.Kind == OwnershipStatementKind.Assign && statement.Place.Projections.Count > 0)
                {
                    for (int depth = 0; depth < statement.Place.Projections.Count; depth++)
                    {
                        if (statement.Place.Projections[depth].Kind != PlaceProjectionKind.Field)
                            continue;

                        Place containerPlace;
                        if (depth == 0)
                        {
                            containerPlace = new Place(statement.Place.Root);
                        }
                        else
                        {
                            var projs = new PlaceProjection[depth];
                            for (int pj = 0; pj < depth; pj++)
                                projs[pj] = statement.Place.Projections[pj];
                            containerPlace = new Place(statement.Place.Root, projs);
                        }

                        if (GetEffectiveState(state, mayBeMoved, containerPlace, out _) != InitializationState.Initialized &&
                            placeTypes.TryGetValue(containerPlace, out var containerType) &&
                            VisibilityAnalysisPass.TryFindInaccessibleField(context, containerType, callerType, callerExtension, out var inaccessibleField))
                        {
                            context.Diagnostics.ReportStructCannotBePiecewiseInitialized(
                                statement.Span,
                                containerType.ToDisplayString(context),
                                inaccessibleField!.Name.Text,
                                statement.Source);
                            break;
                        }
                    }
                }

                if (statement.Kind == OwnershipStatementKind.Use && statement.UseKind == OwnershipUseKind.Move)
                {
                    // Check 1: If moving a field projection out of a type with custom Move or Destructor
                    if (statement.Place.Projections.Count > 0 &&
                        body.PlaceTypes.TryGetValue(statement.Place.Root, out var rootType) &&
                        ownership.HasExplicitLifecycle(rootType))
                    {
                        bool isAllowedOwningMove = false;
                        if (ownership.IsOwningIndirection(rootType, out var pointeeType))
                        {
                            if (!ownership.HasExplicitLifecycle(pointeeType))
                                isAllowedOwningMove = true;
                        }

                        if (!isAllowedOwningMove)
                        {
                            context.Diagnostics.ReportPartialMoveDisallowed(
                                statement.Span,
                                GetPlaceName(statement.Place),
                                rootType.ToQualifiedString(context),
                                statement.Source);
                        }
                    }
                    // Check 2: If moving the whole struct, but some fields were partially moved
                    else if (statement.Place.Projections.Count == 0 &&
                             placeIds.TryGetValue(statement.Place, out int wholeIdx) &&
                             subtreeEnd[wholeIdx] > wholeIdx + 1)
                    {
                        if (HasMovedDescendant(state, mayBeMoved, wholeIdx))
                        {
                            context.Diagnostics.ReportCannotMovePartiallyMoved(
                                statement.Span,
                                statement.Place.Root.Name.Text,
                                statement.Source);
                        }
                    }
                }

                if (statement.Kind is OwnershipStatementKind.Use or OwnershipStatementKind.Borrow)
                {
                    if (statement.Kind == OwnershipStatementKind.Borrow && statement.BorrowKind == BorrowKind.Out)
                    {
                        Apply(state, mayBeMoved, statement);
                        continue;
                    }

                    var current = GetEffectiveState(state, mayBeMoved, statement.Place, out var placeMoved);
                    if (statement.RequiresInitProof)
                    {
                        if (current != InitializationState.Initialized)
                            context.Diagnostics.ReportWhenInitOnlyUnproven(statement.Span, GetPlaceName(statement.Place), statement.Source);
                        Apply(state, mayBeMoved, statement);
                        continue;
                    }

                    if (current == InitializationState.Moved)
                    {
                        context.Diagnostics.ReportUseAfterMove(statement.Span, GetPlaceName(statement.Place), statement.Source);
                    }
                    else if (current == InitializationState.MaybeInitialized)
                    {
                        if (placeMoved)
                            context.Diagnostics.ReportUseAfterMove(statement.Span, GetPlaceName(statement.Place), statement.Source);
                        else
                            context.Diagnostics.ReportUseOfPossiblyUninitializedValue(statement.Span, GetPlaceName(statement.Place), statement.Source);
                    }
                    else if (current == InitializationState.Uninitialized && !IsPlaceAlwaysInitialized(statement.Place))
                    {
                        context.Diagnostics.ReportUseOfUninitializedValue(statement.Span, GetPlaceName(statement.Place), statement.Source);
                    }
                }

                if (statement.Kind == OwnershipStatementKind.StorageDead &&
                    statement.Place.Projections.Count == 0 &&
                    body.OutParameters.Contains(statement.Place.Root))
                {
                    var outParam = statement.Place.Root;
                    var outState = GetEffectiveState(state, mayBeMoved, statement.Place, out _);
                    if (outState != InitializationState.Initialized && !IsPlaceAlwaysInitialized(statement.Place))
                    {
                        var outSyntax = (outParam as ParameterSymbol)?.Syntax;
                        context.Diagnostics.ReportOutParameterNotInitialized(
                            outSyntax?.GetSpan() ?? statement.Span,
                            outParam.Name.Text,
                            outSyntax?.GetSource() ?? statement.Source);
                    }
                }

                Apply(state, mayBeMoved, statement);
            }

            if (body.OutParameters.Count > 0 && block.Terminator.Kind == OwnershipTerminatorKind.Return)
            {
                foreach (var outParam in body.OutParameters)
                {
                    var outPlace = new Place(outParam);
                    if (!placeIds.ContainsKey(outPlace))
                        continue;
                    var outState = GetEffectiveState(state, mayBeMoved, outPlace, out _);
                    if (outState != InitializationState.Initialized && !IsPlaceAlwaysInitialized(outPlace))
                    {
                        var outSyntax = (outParam as ParameterSymbol)?.Syntax;
                        context.Diagnostics.ReportOutParameterNotInitialized(
                            outSyntax?.GetSpan() ?? block.Terminator.Condition?.GetSpan() ?? default,
                            outParam.Name.Text,
                            outSyntax?.GetSource() ?? block.Terminator.Condition?.GetSource());
                    }
                }
            }
        }
    }

    /// <summary>Determines whether any strict descendant of <paramref name="idx"/> is currently moved or may be moved.</summary>
    private bool HasMovedDescendant(InitializationState[] state, bool[] mayBeMoved, int idx)
    {
        int end = subtreeEnd[idx];
        for (int i = idx + 1; i < end; i++)
        {
            if (state[i] == InitializationState.Moved || mayBeMoved[i])
                return true;
        }
        return false;
    }

    /// <summary>Formats a place and its field, index, and dereference projections for diagnostic messages.</summary>
    private string GetPlaceName(Place place)
    {
        if (place.Projections.Count == 0)
            return place.Root.Name.Text;

        var sb = new StringBuilder(place.Root.Name.Text);
        foreach (var proj in place.Projections)
        {
            if (proj.Kind == PlaceProjectionKind.Field && proj.Field is { } f)
            {
                var fName = context.GetFieldSymbol(f)?.Name.Text ?? f.ToString();
                sb.Append('.').Append(fName);
            }
            else if (proj.Kind == PlaceProjectionKind.TupleElement)
                sb.Append(".item").Append(proj.TupleElementIndex + 1);
            else if (proj.Kind == PlaceProjectionKind.Index)
                sb.Append("[]");
            else if (proj.Kind == PlaceProjectionKind.Dereference)
                sb.Append('*');
        }
        return sb.ToString();
    }

    private static bool HasDereferenceProjection(Place place)
    {
        for (int i = 0; i < place.Projections.Count; i++)
            if (place.Projections[i].Kind == PlaceProjectionKind.Dereference)
                return true;
        return false;
    }

    private static InitializationState[] CopyState(InitializationState[] state)
    {
        var copy = new InitializationState[state.Length];
        Array.Copy(state, copy, state.Length);
        return copy;
    }

    private static bool[] CopyBoolArray(bool[] array)
    {
        var copy = new bool[array.Length];
        Array.Copy(array, copy, array.Length);
        return copy;
    }

    /// <summary>Joins two initialization states across control-flow merge points.</summary>
    private static InitializationState Join(InitializationState left, InitializationState right)
    {
        if (left == right)
            return left;
        if (left == InitializationState.Moved && right == InitializationState.Moved)
            return InitializationState.Moved;
        return InitializationState.MaybeInitialized;
    }
}

/// <summary>Fixed-point ownership states retained for later borrow checking and drop elaboration.</summary>
internal sealed class OwnershipFacts
{
    public OwnershipBody Body { get; }
    internal IReadOnlyDictionary<Place, int> PlaceIds { get; }
    internal int[] SubtreeEnd { get; }
    internal InitializationState[] DefaultInit { get; }
    internal InitializationState[]?[] IncomingStates { get; }
    internal bool HasDropCandidate { get; }

    /// <summary>Initializes converged ownership facts for a body with compact array-backed incoming block states.</summary>
    internal OwnershipFacts(
        OwnershipBody body,
        IReadOnlyDictionary<Place, int> placeIds,
        int[] subtreeEnd,
        InitializationState[] defaultInit,
        InitializationState[]?[] incomingStates,
        bool hasDropCandidate)
    {
        Body = body;
        PlaceIds = placeIds;
        SubtreeEnd = subtreeEnd;
        DefaultInit = defaultInit;
        IncomingStates = incomingStates;
        HasDropCandidate = hasDropCandidate;
    }
}
