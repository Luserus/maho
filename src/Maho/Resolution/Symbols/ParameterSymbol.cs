using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>Controls whether an intrinsic function parameter accepts alias types.</summary>
internal enum AliasAllowance : byte
{
    None = 0,
    SafeOnly = 1,
    All = 2
}

/// <summary>Symbol representing a formal parameter on a function, method, constructor, or lambda.</summary>
internal sealed class ParameterSymbol : Symbol
{
    public override SymbolKind Kind => SymbolKind.Parameter;
    public SymbolHandle? ContainingSymbol { get; }
    public List<SymbolHandle> Attributes { get; internal set; }
    public TypeRef Type { get; internal set; } = TypeRef.Unresolved;
    public VariableFlags Flags { get; internal set; }
    public Parameter? Syntax { get; }
    public ReceiverKind SynthesizedReceiverKind { get; internal set; } = ReceiverKind.None;
    public ReceiverKind ReceiverKind => Syntax?.Declarator.ReceiverKind ?? SynthesizedReceiverKind;
    public bool IsReceiver => ReceiverKind != ReceiverKind.None;
    public bool IsAlias { get; internal set; }
    public bool IsRValueAlias { get; internal set; }

    /// <summary>
    /// Normalizes a safe <c>alias</c> parameter type (including <c>dyn</c>-wrapped aliases) into the corresponding
    /// reference <see cref="TypeRef"/> while preserving any outer <c>dyn</c> wrapper.
    /// </summary>
    /// <param name="paramType">The resolved parameter type to inspect.</param>
    /// <param name="hasMutModifier">Whether the parameter declaration itself carries a <c>mut</c> modifier.</param>
    /// <returns>
    /// The normalized reference type and <see langword="true"/> if <paramref name="paramType"/> is a safe alias;
    /// otherwise the original <paramref name="paramType"/> and <see langword="false"/>.
    /// </returns>
    internal static (TypeRef NormalizedType, bool IsAlias) NormalizeAliasParameterType(TypeRef paramType, bool hasMutModifier = false)
    {
        var (normalized, isAlias, _) = NormalizeAliasParameterTypeEx(paramType, hasMutModifier);
        return (normalized, isAlias);
    }

    internal static (TypeRef NormalizedType, bool IsAlias, bool IsRValue) NormalizeAliasParameterTypeEx(TypeRef paramType, bool hasMutModifier = false)
    {
        bool isDyn = paramType.SpecialType is DynSemanticType;
        bool isExplicitDyn = paramType.SpecialType is DynSemanticType { IsExplicitDyn: true };
        var unwrapped = TypeRef.UnwrapDyn(paramType);
        if (unwrapped.SpecialType is AliasSemanticType { IsUnsafe: false } aliasParam)
        {
            var aliasType = hasMutModifier && !aliasParam.IsMutable
                ? TypeRef.Alias(aliasParam.TargetType, isMutable: true, isUnsafe: false, lifetime: aliasParam.Lifetime, isRValue: aliasParam.IsRValue)
                : unwrapped;
            return (isDyn ? TypeRef.Dyn(aliasType, isExplicitDyn: isExplicitDyn) : aliasType, true, aliasParam.IsRValue);
        }
        return (paramType, false, false);
    }

    /// <summary> Initializes a new parameter symbol with <see cref="SymbolKind.Parameter"/>. </summary>
    public ParameterSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? containingSymbol, Parameter? syntax) : base(name, enclosingScope)
    {
        ContainingSymbol = containingSymbol;
        Attributes = [];
        Syntax = syntax;
    }
}