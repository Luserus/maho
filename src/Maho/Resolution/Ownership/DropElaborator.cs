using System;
using System.Collections.Generic;

namespace Maho.Resolution.Ownership;

/// <summary>
/// Adds explicit cleanup operations before storage dies and before an owned value is replaced.
/// For composite types without custom destructors, cleanup is elaborated field-by-field, omitting
/// moved-out fields and generating conditional drops for maybe-initialized fields.
/// </summary>
internal sealed class DropElaborator
{
    private readonly ResolutionContext context;
    private readonly OwnershipBody body;
    private readonly OwnershipFacts facts;
    private readonly OwnershipTypeClassifier ownership;

    /// <summary>Initializes drop elaboration using converged move-analysis facts.</summary>
    public DropElaborator(ResolutionContext context, OwnershipFacts facts, OwnershipTypeClassifier? sharedOwnership = null)
    {
        this.context = context;
        body = facts.Body;
        this.facts = facts;
        ownership = sharedOwnership ?? new OwnershipTypeClassifier(context);
    }

    /// <summary>
    /// Inserts explicit cleanup before whole-place replacement and scope death using converged move
    /// facts captured before elaboration mutates the body.
    /// </summary>
    public void Elaborate()
    {
        if (!facts.HasDropCandidate || facts.DefaultInit.Length == 0)
            return;

        var placeIds = facts.PlaceIds;
        var subtreeEnd = facts.SubtreeEnd;
        var incomingStates = facts.IncomingStates;
        var state = new InitializationState[facts.DefaultInit.Length];
        List<OwnershipStatement>? elaborated = null;

        for (int bi = 0; bi < body.Blocks.Count; bi++)
        {
            var block = body.Blocks[bi];
            var known = (uint)block.Id < (uint)incomingStates.Length ? incomingStates[block.Id] : null;
            if (known is not null)
                Array.Copy(known, state, state.Length);
            else
                Array.Copy(facts.DefaultInit, state, state.Length);

            elaborated?.Clear();
            bool modified = false;

            for (int si = 0; si < block.Statements.Count; si++)
            {
                var statement = block.Statements[si];
                if (statement.Kind == OwnershipStatementKind.Borrow &&
                    statement.BorrowKind == BorrowKind.Out &&
                    body.PlaceTypes.TryGetValue(statement.Place.Root, out var outTargetType) &&
                    ownership.RequiresDrop(outTargetType))
                {
                    var curOutInit = GetState(placeIds, state, statement.Place);
                    if (curOutInit is InitializationState.Initialized or InitializationState.MaybeInitialized)
                    {
                        if (!modified)
                        {
                            elaborated ??= new List<OwnershipStatement>(block.Statements.Count + 4);
                            for (int k = 0; k < si; k++)
                                elaborated.Add(block.Statements[k]);
                            modified = true;
                        }
                        elaborated!.Add(new OwnershipStatement(
                            OwnershipStatementKind.Drop,
                            statement.Place,
                            statement.Span,
                            statement.Source,
                            Conditional: curOutInit == InitializationState.MaybeInitialized,
                            Origin: statement.Origin));
                        SetState(placeIds, state, statement.Place, InitializationState.Uninitialized);
                    }
                }
                if (statement.Place.Projections.Count == 0 &&
                    statement.Kind is OwnershipStatementKind.Assign or OwnershipStatementKind.StorageDead &&
                    body.PlaceTypes.TryGetValue(statement.Place.Root, out var type))
                {
                    bool reqDrop = ownership.RequiresDrop(type);
                    bool isOwning = ownership.IsOwningIndirection(type, out var pointeeType);
                    bool pointeeReqDrop = isOwning && ownership.RequiresDrop(pointeeType);
                    if (reqDrop || pointeeReqDrop)
                    {
                        if (!modified)
                        {
                            elaborated ??= new List<OwnershipStatement>(block.Statements.Count + 4);
                            for (int k = 0; k < si; k++)
                                elaborated.Add(block.Statements[k]);
                            modified = true;
                        }

                        // Case 0: Owning indirection (e.g. Box<T>)
                        if (isOwning)
                        {
                            if (pointeeReqDrop)
                            {
                                var pointeeFields = GetTypeFields(pointeeType);
                                if (pointeeFields.Count > 0)
                                {
                                    foreach (var f in pointeeFields)
                                    {
                                        if (context.GetFieldSymbol(f) is { } fSym && ownership.RequiresDrop(fSym.Type))
                                        {
                                            var fPlace = statement.Place.Dereference().ProjectField(f);
                                            var fInit = GetState(placeIds, state, fPlace);
                                            if (fInit is InitializationState.Initialized or InitializationState.MaybeInitialized)
                                            {
                                                elaborated!.Add(new OwnershipStatement(
                                                    OwnershipStatementKind.Drop,
                                                    fPlace,
                                                    statement.Span,
                                                    statement.Source,
                                                    Conditional: fInit == InitializationState.MaybeInitialized,
                                                    Origin: statement.Origin));
                                                SetState(placeIds, state, fPlace, InitializationState.Uninitialized);
                                            }
                                        }
                                    }
                                }
                                else if (ownership.HasExplicitDestructor(pointeeType))
                                {
                                    var derefPlace = statement.Place.Dereference();
                                    elaborated!.Add(new OwnershipStatement(
                                        OwnershipStatementKind.Drop,
                                        derefPlace,
                                        statement.Span,
                                        statement.Source,
                                        Origin: statement.Origin));
                                }
                            }

                            // Then drop the container itself
                            if (reqDrop)
                            {
                                var init = GetState(placeIds, state, statement.Place);
                                if (init is InitializationState.Initialized or InitializationState.MaybeInitialized)
                                {
                                    elaborated!.Add(new OwnershipStatement(
                                        OwnershipStatementKind.Drop,
                                        statement.Place,
                                        statement.Span,
                                        statement.Source,
                                        Conditional: init == InitializationState.MaybeInitialized,
                                        Origin: statement.Origin));
                                    SetState(placeIds, state, statement.Place, InitializationState.Uninitialized);
                                }
                            }
                        }
                        // Case 1: Monolithic drop if type (or ancestor) has explicit Destructor.
                        // Also elaborate field drops for derived fields whose declaring type has no own Destructor.
                        else if (ownership.HasExplicitDestructor(type))
                        {
                            var init = GetState(placeIds, state, statement.Place);
                            if (init is InitializationState.Initialized or InitializationState.MaybeInitialized)
                            {
                                if (!ownership.HasOwnDestructor(type))
                                {
                                    foreach (var f in GetTypeFields(type))
                                    {
                                        if (context.GetFieldSymbol(f) is { } fSym &&
                                            ownership.RequiresDrop(fSym.Type) &&
                                            (fSym.Parent is not { } fp || !ownership.HasOwnDestructor(TypeRef.Resolved(fp))))
                                        {
                                            var fPlace = statement.Place.ProjectField(f);
                                            var fInit = GetState(placeIds, state, fPlace);
                                            if (fInit is InitializationState.Initialized or InitializationState.MaybeInitialized)
                                            {
                                                elaborated!.Add(new OwnershipStatement(
                                                    OwnershipStatementKind.Drop,
                                                    fPlace,
                                                    statement.Span,
                                                    statement.Source,
                                                    Conditional: fInit == InitializationState.MaybeInitialized,
                                                    Origin: statement.Origin));
                                                SetState(placeIds, state, fPlace, InitializationState.Uninitialized);
                                            }
                                        }
                                    }
                                }

                                elaborated!.Add(new OwnershipStatement(
                                    OwnershipStatementKind.Drop,
                                    statement.Place,
                                    statement.Span,
                                    statement.Source,
                                    Conditional: init == InitializationState.MaybeInitialized,
                                    Origin: statement.Origin));
                                SetState(placeIds, state, statement.Place, InitializationState.Uninitialized);
                            }
                        }
                        // Case 2: Composite struct without explicit Destructor: elaborate field-by-field drops
                        else
                        {
                            var fields = GetTypeFields(type);
                            if (fields.Count > 0)
                            {
                                foreach (var f in fields)
                                {
                                    if (context.GetFieldSymbol(f) is { } fSym && ownership.RequiresDrop(fSym.Type))
                                    {
                                        var fPlace = statement.Place.ProjectField(f);
                                        var fInit = GetState(placeIds, state, fPlace);
                                        if (fInit is InitializationState.Initialized or InitializationState.MaybeInitialized)
                                        {
                                            elaborated!.Add(new OwnershipStatement(
                                                OwnershipStatementKind.Drop,
                                                fPlace,
                                                statement.Span,
                                                statement.Source,
                                                Conditional: fInit == InitializationState.MaybeInitialized,
                                                Origin: statement.Origin));
                                            SetState(placeIds, state, fPlace, InitializationState.Uninitialized);
                                        }
                                    }
                                }
                            }
                            else if (type.SpecialType is TupleSemanticType tup && tup.Elements.Count > 0)
                            {
                                for (int i = 0; i < tup.Elements.Count; i++)
                                {
                                    if (ownership.RequiresDrop(tup.Elements[i].Type))
                                    {
                                        var ePlace = statement.Place.ProjectTupleElement(i);
                                        var eInit = GetState(placeIds, state, ePlace);
                                        if (eInit is InitializationState.Initialized or InitializationState.MaybeInitialized)
                                        {
                                            elaborated!.Add(new OwnershipStatement(
                                                OwnershipStatementKind.Drop,
                                                ePlace,
                                                statement.Span,
                                                statement.Source,
                                                Conditional: eInit == InitializationState.MaybeInitialized,
                                                Origin: statement.Origin));
                                            SetState(placeIds, state, ePlace, InitializationState.Uninitialized);
                                        }
                                    }
                                }
                            }
                            else
                            {
                                var init = GetState(placeIds, state, statement.Place);
                                if (init is InitializationState.Initialized or InitializationState.MaybeInitialized)
                                {
                                    elaborated!.Add(new OwnershipStatement(
                                        OwnershipStatementKind.Drop,
                                        statement.Place,
                                        statement.Span,
                                        statement.Source,
                                        Conditional: init == InitializationState.MaybeInitialized,
                                        Origin: statement.Origin));
                                    SetState(placeIds, state, statement.Place, InitializationState.Uninitialized);
                                }
                            }
                        }
                    }
                }

                if (modified)
                    elaborated!.Add(statement);
                Apply(placeIds, subtreeEnd, state, statement);
            }

            if (modified)
            {
                block.Statements.Clear();
                block.Statements.AddRange(elaborated!);
            }
        }
    }

    /// <summary>Returns all struct field handles for <paramref name="type"/> in declaration order.</summary>
    private IReadOnlyList<SymbolHandle> GetTypeFields(TypeRef type) =>
        ownership.GetAllStructFields(type);

    private static InitializationState GetState(IReadOnlyDictionary<Place, int> placeIds, InitializationState[] state, Place place) =>
        placeIds.TryGetValue(place, out int idx) ? state[idx] : InitializationState.Uninitialized;

    private static void SetState(IReadOnlyDictionary<Place, int> placeIds, InitializationState[] state, Place place, InitializationState value)
    {
        if (placeIds.TryGetValue(place, out int idx))
            state[idx] = value;
    }

    /// <summary>Updates tracked initialization state after applying one ownership statement.</summary>
    private static void Apply(IReadOnlyDictionary<Place, int> placeIds, int[] subtreeEnd, InitializationState[] state, OwnershipStatement statement)
    {
        if (!placeIds.TryGetValue(statement.Place, out int idx))
            return;

        InitializationState newState;
        switch (statement.Kind)
        {
            case OwnershipStatementKind.StorageLive:
            case OwnershipStatementKind.StorageDead:
            case OwnershipStatementKind.Drop:
                newState = InitializationState.Uninitialized;
                break;
            case OwnershipStatementKind.Assign:
                newState = InitializationState.Initialized;
                break;
            case OwnershipStatementKind.Use when statement.UseKind == OwnershipUseKind.Move:
                newState = InitializationState.Moved;
                break;
            default:
                return;
        }

        int end = subtreeEnd[idx];
        for (int i = idx; i < end; i++)
            state[i] = newState;
    }
}
