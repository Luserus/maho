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
    private readonly Dictionary<Symbol, List<Place>> placesByRoot = [];
    private readonly Dictionary<Place, TypeRef> placeTypes = [];
    private readonly SymbolHandle? callerType;
    private readonly ExtensionSymbol? callerExtension;
    private readonly Dictionary<OwnershipBlock, Dictionary<Place, InitializationState>> incoming = [];
    private readonly Dictionary<OwnershipBlock, Dictionary<Place, InitializationState>> outgoing = [];
    private readonly Dictionary<OwnershipBlock, HashSet<Place>> incomingMoved = [];
    private readonly Dictionary<OwnershipBlock, HashSet<Place>> outgoingMoved = [];

    /// <summary>Initializes move and definite-initialization analysis for a lowered ownership body.</summary>
    public MoveAnalysis(ResolutionContext context, OwnershipBody body, OwnershipTypeClassifier? sharedOwnership = null)
    {
        this.context = context;
        this.body = body;
        ownership = sharedOwnership ?? new OwnershipTypeClassifier(context);
        VisibilityAnalysisPass.ResolveEnclosingContext(context, body.ContainingSymbol, out callerType, out callerExtension);
        allTrackedPlaces = DiscoverTrackedPlaces();
    }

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

                if (!incoming.TryGetValue(block, out var currentInput) || !StatesEqual(currentInput, input) ||
                    !incomingMoved.TryGetValue(block, out var currentInMoved) || !currentInMoved.SetEquals(inMoved))
                {
                    incoming[block] = input;
                    incomingMoved[block] = inMoved;
                    changed = true;
                }

                var (output, outMoved) = Transfer(input, inMoved, block.Statements);
                if (!outgoing.TryGetValue(block, out var currentOutput) || !StatesEqual(currentOutput, output) ||
                    !outgoingMoved.TryGetValue(block, out var currentOutMoved) || !currentOutMoved.SetEquals(outMoved))
                {
                    outgoing[block] = output;
                    outgoingMoved[block] = outMoved;
                    changed = true;
                }
            }
        }
        while (changed);

        ReportInvalidUses(reachable);
        return new OwnershipFacts(body, CloneMap(incoming), CloneMap(outgoing));
    }

    /// <summary>Discovers all root places and trackable field/dereference projections in the body.</summary>
    private List<Place> DiscoverTrackedPlaces()
    {
        var result = new List<Place>();
        var visited = new HashSet<SymbolHandle>();
        foreach (var (root, type) in body.PlaceTypes)
        {
            var rootPlace = new Place(root);
            int startIdx = result.Count;
            result.Add(rootPlace);
            placeTypes[rootPlace] = type;
            visited.Clear();
            CollectFieldPlaces(rootPlace, type, result, visited);
            var rootPlaces = new List<Place>(result.Count - startIdx);
            for (int i = startIdx; i < result.Count; i++)
                rootPlaces.Add(result[i]);
            placesByRoot[root] = rootPlaces;
        }
        return result;
    }

    /// <summary>Recursively collects dereference and field projection places beneath <paramref name="parent"/> for by-value composites.</summary>
    private void CollectFieldPlaces(Place parent, TypeRef type, List<Place> result, HashSet<SymbolHandle> visited)
    {
        if (type.Handle is not { } h)
            return;

        var unwrap = context.UnwrapAlias(h);
        if (!visited.Add(unwrap))
            return;

        if (ownership.IsOwningIndirection(type, out var pointeeType))
        {
            var derefPlace = parent.Dereference();
            result.Add(derefPlace);
            placeTypes[derefPlace] = pointeeType;
            CollectFieldPlaces(derefPlace, pointeeType, result, visited);
        }

        Dictionary<SymbolHandle, TypeRef> genericSubs = BuildGenericSubstitutionMap(type);
        foreach (var fieldHandle in GetTypeFields(type))
        {
            if (context.GetFieldSymbol(fieldHandle) is { } fieldSym)
            {
                var fieldPlace = parent.ProjectField(fieldHandle);
                var fieldType = genericSubs.Count > 0 ? fieldSym.Type.Substitute(genericSubs) : fieldSym.Type;
                result.Add(fieldPlace);
                placeTypes[fieldPlace] = fieldType;

                // Only recurse into by-value structs that do not have custom Move/Destructor
                if ((fieldType.SpecialType is null or GenericSemanticType or TupleSemanticType) && !ownership.HasExplicitLifecycle(fieldType))
                {
                    CollectFieldPlaces(fieldPlace, fieldType, result, visited);
                }
            }
        }

        if (type.SpecialType is TupleSemanticType tupleType)
        {
            for (int i = 0; i < tupleType.Elements.Count; i++)
            {
                var elemPlace = parent.ProjectTupleElement(i);
                var elemType = tupleType.Elements[i].Type;
                result.Add(elemPlace);
                placeTypes[elemPlace] = elemType;

                if ((elemType.SpecialType is null or GenericSemanticType or TupleSemanticType) && !ownership.HasExplicitLifecycle(elemType))
                    CollectFieldPlaces(elemPlace, elemType, result, visited);
            }
        }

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
        placeTypes.TryGetValue(place, out var type) && ownership.IsZeroSizedEmptyStruct(type);

    /// <summary>Looks up the initialization and moved state of <paramref name="place"/>, falling back to its nearest tracked ancestor prefix.</summary>
    private static InitializationState GetEffectiveState(
        IReadOnlyDictionary<Place, InitializationState> state,
        IReadOnlySet<Place> mayBeMoved,
        Place place,
        out bool placeMayBeMoved)
    {
        if (state.TryGetValue(place, out var exact))
        {
            placeMayBeMoved = mayBeMoved.Contains(place);
            return exact;
        }

        for (int depth = place.Projections.Count - 1; depth >= 0; depth--)
        {
            var prefix = depth == 0
                ? new Place(place.Root)
                : new Place(place.Root, place.Projections.Take(depth).ToArray());

            if (state.TryGetValue(prefix, out var prefixState))
            {
                placeMayBeMoved = mayBeMoved.Contains(prefix);
                return prefixState;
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
        out Dictionary<Place, InitializationState> init,
        out HashSet<Place> mayBeMoved)
    {
        if (ReferenceEquals(block, body.Entry) || block.Predecessors.Count == 0)
        {
            init = NewDefaultState();
            mayBeMoved = [];
            return true;
        }

        Dictionary<Place, InitializationState>? result = null;
        var movedResult = new HashSet<Place>();
        foreach (var predecessor in block.Predecessors)
        {
            if (!reachable.Contains(predecessor))
                continue;

            if (!outgoing.TryGetValue(predecessor, out var state))
                continue;

            var predMoved = outgoingMoved.GetValueOrDefault(predecessor);
            if (predMoved is not null)
                movedResult.UnionWith(predMoved);

            if (result is null)
            {
                result = CopyState(state);
                continue;
            }

            foreach (var place in allTrackedPlaces)
                result[place] = Join(result.GetValueOrDefault(place), state.GetValueOrDefault(place));
        }

        if (result is null)
        {
            init = NewDefaultState();
            mayBeMoved = movedResult;
            return false;
        }

        init = result;
        mayBeMoved = movedResult;
        return true;
    }

    /// <summary>Applies all statements in a block sequentially to produce its outgoing initialization and moved sets.</summary>
    private (Dictionary<Place, InitializationState> Init, HashSet<Place> MayBeMoved) Transfer(
        IReadOnlyDictionary<Place, InitializationState> input,
        IReadOnlyCollection<Place> inMoved,
        IReadOnlyList<OwnershipStatement> statements)
    {
        var result = CopyState(input);
        var moved = new HashSet<Place>(inMoved);
        foreach (var statement in statements)
            Apply(result, moved, statement);
        return (result, moved);
    }

    /// <summary>Updates initialization and may-be-moved state for a single ownership statement.</summary>
    private void Apply(Dictionary<Place, InitializationState> state, HashSet<Place> mayBeMoved, OwnershipStatement statement)
    {
        var targetPlace = statement.Place;
        switch (statement.Kind)
        {
            case OwnershipStatementKind.StorageLive:
                SetPlaceAndDescendantsForStorageLive(state, mayBeMoved, targetPlace);
                break;

            case OwnershipStatementKind.StorageDead:
            case OwnershipStatementKind.Drop:
                SetPlaceAndDescendants(state, mayBeMoved, targetPlace, InitializationState.Uninitialized, markMoved: false);
                break;

            case OwnershipStatementKind.Assign:
                SetPlaceAndDescendants(state, mayBeMoved, targetPlace, InitializationState.Initialized, markMoved: false);
                UpdateAncestorStates(state, mayBeMoved, targetPlace);
                break;

            case OwnershipStatementKind.Use when statement.UseKind == OwnershipUseKind.Move:
                SetPlaceAndDescendants(state, mayBeMoved, targetPlace, InitializationState.Moved, markMoved: true);
                break;
        }
    }

    /// <summary>Resets <paramref name="target"/> and all strict descendants on storage birth, treating zero-sized empty structs as initialized.</summary>
    private void SetPlaceAndDescendantsForStorageLive(
        Dictionary<Place, InitializationState> state,
        HashSet<Place> mayBeMoved,
        Place target)
    {
        state[target] = IsPlaceAlwaysInitialized(target) ? InitializationState.Initialized : InitializationState.Uninitialized;
        mayBeMoved.Remove(target);
        if (!placesByRoot.TryGetValue(target.Root, out var rootPlaces))
            return;
        for (int i = 0; i < rootPlaces.Count; i++)
        {
            var place = rootPlaces[i];
            if (IsStrictDescendant(place, target))
            {
                state[place] = IsPlaceAlwaysInitialized(place) ? InitializationState.Initialized : InitializationState.Uninitialized;
                mayBeMoved.Remove(place);
            }
        }
    }

    /// <summary>Sets the initialization state and moved flag on <paramref name="target"/> and all strict descendant places.</summary>
    private void SetPlaceAndDescendants(
        Dictionary<Place, InitializationState> state,
        HashSet<Place> mayBeMoved,
        Place target,
        InitializationState newState,
        bool markMoved)
    {
        state[target] = newState;
        if (markMoved) mayBeMoved.Add(target);
        else mayBeMoved.Remove(target);

        if (!placesByRoot.TryGetValue(target.Root, out var rootPlaces))
            return;
        for (int i = 0; i < rootPlaces.Count; i++)
        {
            var place = rootPlaces[i];
            if (IsStrictDescendant(place, target))
            {
                state[place] = newState;
                if (markMoved) mayBeMoved.Add(place);
                else mayBeMoved.Remove(place);
            }
        }
    }

    /// <summary>Determines whether <paramref name="candidate"/> has the same root as <paramref name="ancestor"/> with strictly more projections.</summary>
    private static bool IsStrictDescendant(Place candidate, Place ancestor)
    {
        if (!ReferenceEquals(candidate.Root, ancestor.Root))
            return false;
        if (candidate.Projections.Count <= ancestor.Projections.Count)
            return false;

        for (int i = 0; i < ancestor.Projections.Count; i++)
        {
            if (!candidate.Projections[i].Equals(ancestor.Projections[i]))
                return false;
        }
        return true;
    }

    /// <summary>Promotes ancestor composite places to <see cref="InitializationState.Initialized"/> once all of their fields are initialized.</summary>
    private void UpdateAncestorStates(Dictionary<Place, InitializationState> state, HashSet<Place> mayBeMoved, Place target)
    {
        for (int depth = target.Projections.Count - 1; depth >= 0; depth--)
        {
            var ancestor = depth == 0
                ? new Place(target.Root)
                : new Place(target.Root, target.Projections.Take(depth).ToArray());

            if (!placeTypes.TryGetValue(ancestor, out var ancestorType))
                continue;

            var fields = GetTypeFields(ancestorType);
            if (fields.Count > 0)
            {
                bool allInit = true;
                foreach (var f in fields)
                {
                    var fPlace = ancestor.ProjectField(f);
                    if (state.GetValueOrDefault(fPlace) != InitializationState.Initialized)
                    {
                        allInit = false;
                        break;
                    }
                }
                if (allInit)
                {
                    state[ancestor] = InitializationState.Initialized;
                    mayBeMoved.Remove(ancestor);
                }
            }
            else if (ancestorType.SpecialType is TupleSemanticType ancTup && ancTup.Elements.Count > 0)
            {
                bool allInit = true;
                for (int i = 0; i < ancTup.Elements.Count; i++)
                {
                    var elemPlace = ancestor.ProjectTupleElement(i);
                    if (state.GetValueOrDefault(elemPlace) != InitializationState.Initialized)
                    {
                        allInit = false;
                        break;
                    }
                }
                if (allInit)
                {
                    state[ancestor] = InitializationState.Initialized;
                    mayBeMoved.Remove(ancestor);
                }
            }
        }
    }

    /// <summary>Replays converged data-flow states across reachable blocks to report invalid assignments, partial moves, and uninitialized or post-move uses.</summary>
    private void ReportInvalidUses(HashSet<OwnershipBlock> reachable)
    {
        foreach (var block in body.Blocks)
        {
            if (!reachable.Contains(block))
                continue;

            var state = CopyState(GetOrEmpty(incoming, block));
            var mayBeMoved = new HashSet<Place>(incomingMoved.GetValueOrDefault(block) ?? []);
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
                             body.PlaceTypes.TryGetValue(statement.Place.Root, out var wholeType))
                    {
                        var fields = GetTypeFields(wholeType);
                        bool isOwning = false;
                        if (ownership.IsOwningIndirection(wholeType, out var pType))
                        {
                            fields = GetTypeFields(pType);
                            isOwning = true;
                        }

                        if (fields.Count > 0)
                        {
                            bool hasPartialMove = false;
                            foreach (var f in fields)
                            {
                                var fPlace = isOwning
                                    ? statement.Place.Dereference().ProjectField(f)
                                    : statement.Place.ProjectField(f);
                                var fState = state.GetValueOrDefault(fPlace, InitializationState.Uninitialized);
                                if (fState is InitializationState.Moved ||
                                    (fState == InitializationState.MaybeInitialized && mayBeMoved.Contains(fPlace)))
                                {
                                    hasPartialMove = true;
                                    break;
                                }
                            }
                            if (hasPartialMove)
                            {
                                context.Diagnostics.ReportCannotMovePartiallyMoved(
                                    statement.Span,
                                    statement.Place.Root.Name.Text,
                                    statement.Source);
                            }
                        }
                        else if ((isOwning ? pType : wholeType).SpecialType is TupleSemanticType partialTup && partialTup.Elements.Count > 0)
                        {
                            bool hasPartialMove = false;
                            for (int i = 0; i < partialTup.Elements.Count; i++)
                            {
                                var ePlace = isOwning
                                    ? statement.Place.Dereference().ProjectTupleElement(i)
                                    : statement.Place.ProjectTupleElement(i);
                                var eState = state.GetValueOrDefault(ePlace, InitializationState.Uninitialized);
                                if (eState is InitializationState.Moved ||
                                    (eState == InitializationState.MaybeInitialized && mayBeMoved.Contains(ePlace)))
                                {
                                    hasPartialMove = true;
                                    break;
                                }
                            }
                            if (hasPartialMove)
                            {
                                context.Diagnostics.ReportCannotMovePartiallyMoved(
                                    statement.Span,
                                    statement.Place.Root.Name.Text,
                                    statement.Source);
                            }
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
        Dictionary<Place, InitializationState> state,
        HashSet<Place> mayBeMoved,
        OwnershipStatement statement,
        InitializationState current,
        bool placeMoved,
        TypeRef allocTargetType)
    {
        if (current == InitializationState.Moved || placeMoved || HasMovedDescendant(state, mayBeMoved, statement.Place))
            return false;

        if (current == InitializationState.Initialized)
            return false;

        if (!placeTypes.TryGetValue(statement.Place, out var placeType))
            return false;

        return MatchesAllocationTargetType(placeType, allocTargetType);
    }

    /// <summary>Determines whether any strict descendant of <paramref name="ancestor"/> is currently moved or may be moved.</summary>
    private bool HasMovedDescendant(
        Dictionary<Place, InitializationState> state,
        HashSet<Place> mayBeMoved,
        Place ancestor)
    {
        foreach (var candidate in allTrackedPlaces)
        {
            if (!IsStrictDescendant(candidate, ancestor))
                continue;
            if (GetEffectiveState(state, mayBeMoved, candidate, out var moved) == InitializationState.Moved || moved)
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

    /// <summary>Creates a fresh state map initializing zero-sized empty structs to initialized and all other tracked places to uninitialized.</summary>
    private Dictionary<Place, InitializationState> NewDefaultState()
    {
        var dict = new Dictionary<Place, InitializationState>(allTrackedPlaces.Count);
        foreach (var place in allTrackedPlaces)
        {
            dict[place] = IsPlaceAlwaysInitialized(place)
                ? InitializationState.Initialized
                : InitializationState.Uninitialized;
        }
        return dict;
    }

    /// <summary>Creates a shallow copy of an initialization-state dictionary.</summary>
    private static Dictionary<Place, InitializationState> CopyState(IReadOnlyDictionary<Place, InitializationState> state) =>
        new(state);

    /// <summary>Returns the recorded state dictionary for <paramref name="block"/>, or a fresh default state if absent.</summary>
    private IReadOnlyDictionary<Place, InitializationState> GetOrEmpty(
        IReadOnlyDictionary<OwnershipBlock, Dictionary<Place, InitializationState>> map,
        OwnershipBlock block) => map.TryGetValue(block, out var state) ? state : NewDefaultState();

    /// <summary>Determines whether two place-state dictionaries contain identical mappings.</summary>
    private static bool StatesEqual(IReadOnlyDictionary<Place, InitializationState> left, IReadOnlyDictionary<Place, InitializationState> right) =>
        left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var value) && value == pair.Value);

    /// <summary>Joins two initialization states across control-flow merge points.</summary>
    private static InitializationState Join(InitializationState left, InitializationState right)
    {
        if (left == right)
            return left;
        if (left == InitializationState.Moved && right == InitializationState.Moved)
            return InitializationState.Moved;
        return InitializationState.MaybeInitialized;
    }

    /// <summary>Deep-clones a per-block state map into an immutable-value snapshot dictionary.</summary>
    private static Dictionary<OwnershipBlock, IReadOnlyDictionary<Place, InitializationState>> CloneMap(
        IReadOnlyDictionary<OwnershipBlock, Dictionary<Place, InitializationState>> map) =>
        map.ToDictionary(static pair => pair.Key, static pair => (IReadOnlyDictionary<Place, InitializationState>)new Dictionary<Place, InitializationState>(pair.Value));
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
