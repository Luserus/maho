using System;
using System.Collections.Generic;
using System.Linq;

namespace Maho.Resolution;

/// <summary>
/// Represents an unnormalized associated type projection such as <c>self.Item&lt;'a&gt;</c>,
/// <c>T.Item&lt;'a&gt;</c>, or <c>(T as LendingIterator).Item&lt;'a&gt;</c>.
/// </summary>
internal sealed class ProjectionSemanticType : SemanticType
{
    public TypeRef ReceiverType { get; }
    public SymbolHandle TraitHandle { get; }
    public TypeRef? TraitType { get; }
    public SymbolHandle AssociatedTypeHandle { get; }
    public IReadOnlyList<TypeRef> TypeArguments { get; }

    public ProjectionSemanticType(
        TypeRef receiverType,
        SymbolHandle traitHandle,
        TypeRef? traitType,
        SymbolHandle associatedTypeHandle,
        IReadOnlyList<TypeRef> typeArguments)
    {
        ReceiverType = receiverType;
        TraitHandle = traitHandle;
        TraitType = traitType;
        AssociatedTypeHandle = associatedTypeHandle;
        TypeArguments = typeArguments;
    }

    public override SemanticTypeKind Kind => SemanticTypeKind.Projection;
    public override bool IsResolved =>
        ReceiverType.IsResolved &&
        AssociatedTypeHandle.Kind == SymbolKind.Alias &&
        (TraitType is null || TraitType.Value.IsResolved) &&
        TypeArguments.All(static a => a.IsResolved);

    public override bool IsError =>
        ReceiverType.IsError ||
        AssociatedTypeHandle.Kind != SymbolKind.Alias ||
        (TraitType is { IsError: true }) ||
        TypeArguments.Any(static a => a.IsError);

    /// <inheritdoc/>
    public override bool Equals(SemanticType? other)
    {
        if (other is not ProjectionSemanticType p ||
            AssociatedTypeHandle != p.AssociatedTypeHandle ||
            TraitHandle != p.TraitHandle ||
            !ReceiverType.Equals(p.ReceiverType) ||
            TypeArguments.Count != p.TypeArguments.Count)
        {
            return false;
        }

        for (int i = 0; i < TypeArguments.Count; i++)
        {
            if (!TypeArguments[i].Equals(p.TypeArguments[i]))
                return false;
        }
        return true;
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(Kind);
        hc.Add(ReceiverType);
        hc.Add(TraitHandle);
        hc.Add(AssociatedTypeHandle);
        foreach (var arg in TypeArguments)
            hc.Add(arg);
        return hc.ToHashCode();
    }

    /// <inheritdoc/>
    public override string ToString()
    {
        string argsStr = TypeArguments.Count > 0 ? $"<{string.Join(", ", TypeArguments)}>" : string.Empty;
        return $"{ReceiverType}.{AssociatedTypeHandle}{argsStr}";
    }

    /// <inheritdoc/>
    public override string ToDisplayString(ResolutionContext? context = null)
    {
        string recvStr = ReceiverType.ToDisplayString(context);
        string assocName = context?.GetAliasSymbol(AssociatedTypeHandle)?.Name.Text ?? AssociatedTypeHandle.ToString();
        string argsStr = TypeArguments.Count > 0
            ? $"<{string.Join(", ", TypeArguments.Select(a => a.ToDisplayString(context)))}>"
            : string.Empty;
        return $"{recvStr}.{assocName}{argsStr}";
    }
}
