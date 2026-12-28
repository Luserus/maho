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
    private readonly List<Place> allTrackedPlaces;
    private readonly Dictionary<Place, int> placeIds = [];
    private readonly Dictionary<Place, TypeRef> placeTypes = [];
    private readonly bool[] alwaysInitialized = [];
    // Contiguous DFS subtree bounds [subtreeStart[i], subtreeEnd[i]) inside allTrackedPlaces.
    private readonly int[] subtreeEnd = [];
    // Immediate parent place index (-1 for roots).
    private readonly int[] parentIndex = [];
    // Tracked direct child indices per place (null if none expanded).
    private readonly int[]?[] childIndices = [];
    private readonly HashSet<Symbol> projectedRoots = [];
    private readonly HashSet<Place> projectedContainers = [];
    private readonly SymbolHandle? callerType;
    private readonly ExtensionSymbol? callerExtension;
    private readonly Dictionary<OwnershipBlock, InitializationState[]> incoming = [];
    private readonly Dictionary<OwnershipBlock, InitializationState[]> outgoing = [];
    private readonly Dictionary<OwnershipBlock, bool[]> incomingMoved = [];
    private readonly Dictionary<OwnershipBlock, bool[]> outgoingMoved = [];
    private readonly InitializationState[] defaultInit;

    /// <summary>Initializes move and definite-initialization analysis for a lowered ownership body.</summary>
    public MoveAnalysis(ResolutionContext context, OwnershipBody body, OwnershipTypeClassifier? sharedOwnership = null)
    {
        this.context = context;
        this.body = body;
        ownership = sharedOwnership ?? new OwnershipTypeClassifier(context);
        VisibilityAnalysisPass.ResolveEnclosingContext(context, body.ContainingSymbol, out callerType, out callerExtension);
        CollectProjectedPlaces();
        allTrackedPlaces = DiscoverTrackedPlaces(out var alwaysInitList, out var endList, out var parentList, out var childrenList);
        alwaysInitialized = alwaysInitList.ToArray();
        subtreeEnd = endList.ToArray();
        parentIndex = parentList.ToArray();
        childIndices = childrenList.ToArray();

        defaultInit = new InitializationState[allTrackedPlaces.Count];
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
        var rpoBlocks = ComputeReversePostOrder();
        var reachable = new HashSet<OwnershipBlock>(rpoBlocks);
        bool changed;
        do
        {
            changed = false;
            foreach (var block in rpoBlocks)
            {
                if (!TryJoinPredecessors(block, reachable, out var input, out var inMoved))
                    continue;

                if (!incoming.TryGetValue(block, out var currentInput) || !input.AsSpan().SequenceEqual(currentInput) ||
                    !incomingMoved.TryGetValue(block, out var currentInMoved) || !inMoved.AsSpan().SequenceEqual(currentInMoved))
                {
                    incoming[block] = input;
                    incomingMoved[block] = inMoved;
                    changed = true;
                }

                var (output, outMoved) = Transfer(input, inMoved, block.Statements);
                if (!outgoing.TryGetValue(block, out var currentOutput) || !output.AsSpan().SequenceEqual(currentOutput) ||
                    !outgoingMoved.TryGetValue(block, out var currentOutMoved) || !outMoved.AsSpan().SequenceEqual(currentOutMoved))
                {
                    outgoing[block] = output;
                    outgoingMoved[block] = outMoved;
                    changed = true;
                }
            }
        }
        while (changed);

        ReportInvalidUses(reachable);
        return new OwnershipFacts(body, MaterializeMap(incoming), MaterializeMap(outgoing));
    }

    /// <summary>Discovers all root places and demand-expanded field/dereference projections in the body.</summary>
    private List<Place> DiscoverTrackedPlaces(
        out List<bool> alwaysInitList,
        out List<int> endList,
        out List<int> parentList,
        out List<int[]?> childrenList)
    {
        var result = new List<Place>();
        alwaysInitList = [];
        endList = [];
        parentList = [];
        childrenList = [];
        var visited = new HashSet<SymbolHandle>();

        foreach (var (root, type) in body.PlaceTypes)
        {
            var rootPlace = new Place(root);
            int rootIdx = AddTrackedPlace(rootPlace, type, parent: -1, result, alwaysInitList, endList, parentList, childrenList);
            if (projectedRoots.Contains(root) || NeedsSubfieldExpansion(type))
            {
                visited.Clear();
                CollectFieldPlaces(rootIdx, rootPlace, type, result, alwaysInitList, endList, parentList, childrenList, visited);
            }
            endList[rootIdx] = result.Count;
        }
        return result;
    }

    private int AddTrackedPlace(
        Place place,
        TypeRef type,
        int parent,
        List<Place> result,
        List<bool> alwaysInitList,
        List<int> endList,
        List<int> parentList,
        List<int[]?> childrenList)
    {
        int idx = result.Count;
        result.Add(place);
        placeIds[place] = idx;
        placeTypes[place] = type;
        alwaysInitList.Add(ownership.IsZeroSizedEmptyStruct(type));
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
        List<Place> result,
        List<bool> alwaysInitList,
        List<int> endList,
        List<int> parentList,
        List<int[]?> childrenList,
        HashSet<SymbolHandle> visited)
    {
        if (type.Handle is not { } h)
            return;

        var unwrap = context.UnwrapAlias(h);
        if (!visited.Add(unwrap))
            return;

        List<int>? directChildren = null;

        if (ownership.IsOwningIndirection(type, out var pointeeType))
        {
            var derefPlace = parent.Dereference();
            int derefIdx = AddTrackedPlace(derefPlace, pointeeType, parentIdx, result, alwaysInitList, endList, parentList, childrenList);
            (directChildren ??= []).Add(derefIdx);
            if (projectedContainers.Contains(derefPlace) || NeedsSubfieldExpansion(pointeeType))
                CollectFieldPlaces(derefIdx, derefPlace, pointeeType, result, alwaysInitList, endList, parentList, childrenList, visited);
            endList[derefIdx] = result.Count;
        }

        var fields = GetTypeFields(type);
        if (fields.Count > 0)
        {
            Dictionary<SymbolHandle, TypeRef> genericSubs = BuildGenericSubstitutionMap(type);
            for (int f = 0; f < fields.Count; f++)
            {
                var fieldHandle = fields[f];
                if (context.GetFieldSymbol(fieldHandle) is { } fieldSym)
                {
                    var fieldPlace = parent.ProjectField(fieldHandle);
                    var fieldType = genericSubs.Count > 0 ? fieldSym.Type.Substitute(genericSubs) : fieldSym.Type;
                    int fieldIdx = AddTrackedPlace(fieldPlace, fieldType, parentIdx, result, alwaysInitList, endList, parentList, childrenList);
                    (directChildren ??= []).Add(fieldIdx);

                    // Only recurse into by-value structs without custom Move/Destructor when projected deeper or requiring drop.
                    if ((fieldType.SpecialType is null or GenericSemanticType or TupleSemanticType) &&
                        !ownership.HasExplicitLifecycle(fieldType) &&
                        (projectedContainers.Contains(fieldPlace) || NeedsSubfieldExpansion(fieldType)))
                    {
                        CollectFieldPlaces(fieldIdx, fieldPlace, fieldType, result, alwaysInitList, endList, parentList, childrenList, visited);
                    }
                    endList[fieldIdx] = result.Count;
                }
            }
        }

        if (type.SpecialType is TupleSemanticType tupleType)
        {
            for (int i = 0; i < tupleType.Elements.Count; i++)
            {
                var elemPlace = parent.ProjectTupleElement(i);
                var elemType = tupleType.Elements[i].Type;
                int elemIdx = AddTrackedPlace(elemPlace, elemType, parentIdx, result, alwaysInitList, endList, parentList, childrenList);
                (directChildren ??= []).Add(elemIdx);

                if ((elemType.SpecialType is null or GenericSemanticType or TupleSemanticType) &&
                    !ownership.HasExplicitLifecycle(elemType) &&
                    (projectedContainers.Contains(elemPlace) || NeedsSubfieldExpansion(elemType)))
                {
                    CollectFieldPlaces(elemIdx, elemPlace, elemType, result, alwaysInitList, endList, parentList, childrenList, visited);
                }
                endList[elemIdx] = result.Count;
            }
        }

        if (directChildren is not null)
            childrenList[parentIdx] = directChildren.ToArray();

        visited.Remove(unwrap);
    }

    /// <summary>Builds a generic-parameter-to-type-argument substitution map for a constructed generic <paramref name="targetType"/>.</summary>
    private Dictionary<SymbolHandle, TypeRef> BuildGenericSubstitutionMap(TypeRef targetType)
    {
        var subs = new Dictionary<SymbolHandle, TypeRef>();
        if (targetType.SpecialType is GenericSemanticType gst && targetType.Handle is { } h)
        {
            var sym = context.GetSymbol(context.UnwrapAlias(h));
            IReadOnlyList<SymbolHandle> gpHandles = sym switch
            {
                TypeSymbol ts => ts.GenericParameters,
                NestedTypeSymbol nts => nts.GenericParameters,
                _ => []
            };
            for (int i = 0; i < gpHandles.Count && i < gst.TypeArguments.Count; i++)
                subs[gpHandles[i]] = gst.TypeArguments[i];
        }
        return subs;
    }

    /// <summary>Returns all struct field handles for <paramref name="type"/> in declaration order.</summary>
    private IReadOnlyList<SymbolHandle> GetTypeFields(TypeRef type) =>
        ownership.GetAllStructFields(type);

    /// <summary>Determines whether <paramref name="place"/> is a zero-sized empty struct that is always considered initialized.</summary>
    private bool IsPlaceAlwaysInitialized(Place place) =>
        placeIds.TryGetValue(place, out int idx)
            ? alwaysInitialized[idx]
            : placeTypes.TryGetValue(place, out var type) && ownership.IsZeroSizedEmptyStruct(type);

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
    private List<OwnershipBlock> ComputeReversePostOrder()
    {
        var visited = new HashSet<OwnershipBlock>();
        var postOrder = new List<OwnershipBlock>(body.Blocks.Count);
        var stack = new Stack<(OwnershipBlock Block, int NextSuccIndex)>();

        visited.Add(body.Entry);
        stack.Push((body.Entry, 0));

        while (stack.Count > 0)
        {
            var (block, nextIndex) = stack.Pop();
            if (nextIndex < block.Successors.Count)
            {
                stack.Push((block, nextIndex + 1));
                var successor = block.Successors[nextIndex];
                if (visited.Add(successor))
                    stack.Push((successor, 0));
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
        HashSet<OwnershipBlock> reachable,
        out InitializationState[] init,
        out bool[] mayBeMoved)
    {
        int count = allTrackedPlaces.Count;
        if (ReferenceEquals(block, body.Entry) || block.Predecessors.Count == 0)
        {
            init = CopyState(defaultInit);
            mayBeMoved = new bool[count];
            return true;
        }

        InitializationState[]? result = null;
        var movedResult = new bool[count];
        foreach (var predecessor in block.Predecessors)
        {
            if (!reachable.Contains(predecessor))
                continue;

            if (!outgoing.TryGetValue(predecessor, out var state))
                continue;

            if (outgoingMoved.TryGetValue(predecessor, out var predMoved))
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
        if (!placeIds.TryGetValue(statement.Place, out int idx))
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
    private void ReportInvalidUses(HashSet<OwnershipBlock> reachable)
    {
        foreach (var block in body.Blocks)
        {
            if (!reachable.Contains(block))
                continue;

            var state = CopyState(incoming.TryGetValue(block, out var inState) ? inState : defaultInit);
            var mayBeMoved = incomingMoved.TryGetValue(block, out var inMoved)
                ? CopyBoolArray(inMoved)
                : new bool[allTrackedPlaces.Count];

            foreach (var statement in block.Statements)
            {
                if (statement.Kind == OwnershipStatementKind.Assign &&
                    statement.Origin is not Maho.Syntax.VariableDeclaration &&
                    statement.Place.Root is LocalVariableSymbol lvs &&
                    !lvs.Flags.HasFlag(VariableFlags.Mut) &&
                    !statement.Place.Projections.Any(p => p.Kind == PlaceProjectionKind.Dereference) &&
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

                        var containerPlace = depth == 0
                            ? new Place(statement.Place.Root)
                            : new Place(statement.Place.Root, statement.Place.Projections.Take(depth).ToArray());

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
                    var current = GetEffectiveState(state, mayBeMoved, statement.Place, out var placeMoved);
                    if (statement.IsReturnUse &&
                        ownership.IsAllocationOperatorMethod(body.ContainingSymbol, out var allocTargetType) &&
                        TryHandleAllocationOperatorReturnUse(state, mayBeMoved, statement, current, placeMoved, allocTargetType))
                    {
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

                Apply(state, mayBeMoved, statement);
            }
        }
    }

    /// <summary>Allows returning a matching, unmoved target place from an allocation operator method even when not marked initialized at the whole-place level.</summary>
    private bool TryHandleAllocationOperatorReturnUse(
        InitializationState[] state,
        bool[] mayBeMoved,
        OwnershipStatement statement,
        InitializationState current,
        bool placeMoved,
        TypeRef allocTargetType)
    {
        if (current == InitializationState.Moved || placeMoved)
            return false;

        if (placeIds.TryGetValue(statement.Place, out int idx) && HasMovedDescendant(state, mayBeMoved, idx))
            return false;

        if (current == InitializationState.Initialized)
            return false;

        if (!placeTypes.TryGetValue(statement.Place, out var placeType))
            return false;

        return MatchesAllocationTargetType(placeType, allocTargetType);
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

    /// <summary>Checks whether <paramref name="actual"/> matches <paramref name="target"/> directly or after unwrapping type aliases.</summary>
    private bool MatchesAllocationTargetType(TypeRef actual, TypeRef target)
    {
        if (actual.Equals(target))
            return true;
        if (actual.Handle is { } ah && target.Handle is { } th)
            return context.UnwrapAlias(ah) == context.UnwrapAlias(th);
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

    /// <summary>Materializes array-backed per-block states into the public <see cref="OwnershipFacts"/> dictionary snapshot.</summary>
    private Dictionary<OwnershipBlock, IReadOnlyDictionary<Place, InitializationState>> MaterializeMap(
        IReadOnlyDictionary<OwnershipBlock, InitializationState[]> map)
    {
        var result = new Dictionary<OwnershipBlock, IReadOnlyDictionary<Place, InitializationState>>(map.Count);
        int count = allTrackedPlaces.Count;
        foreach (var (block, arr) in map)
        {
            var dict = new Dictionary<Place, InitializationState>(count);
            for (int i = 0; i < count; i++)
                dict[allTrackedPlaces[i]] = arr[i];
            result[block] = dict;
        }
        return result;
    }
}

/// <summary>Fixed-point ownership states retained for later borrow checking and drop elaboration.</summary>
internal sealed class OwnershipFacts
{
    public OwnershipBody Body { get; }
    public IReadOnlyDictionary<OwnershipBlock, IReadOnlyDictionary<Place, InitializationState>> Incoming { get; }
    public IReadOnlyDictionary<OwnershipBlock, IReadOnlyDictionary<Place, InitializationState>> Outgoing { get; }

    /// <summary>Initializes converged ownership facts for a body with its incoming and outgoing block states.</summary>
    internal OwnershipFacts(
        OwnershipBody body,
        IReadOnlyDictionary<OwnershipBlock, IReadOnlyDictionary<Place, InitializationState>> incoming,
        IReadOnlyDictionary<OwnershipBlock, IReadOnlyDictionary<Place, InitializationState>> outgoing)
    {
        Body = body;
        Incoming = incoming;
        Outgoing = outgoing;
    }
}
