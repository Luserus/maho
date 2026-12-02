using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

internal enum AliasAllowance : byte
{
    None = 0,
    SafeOnly = 1,
    All = 2
}

internal sealed class ParameterSymbol : Symbol
{
    public SymbolHandle? ContainingSymbol { get; }
    public List<SymbolHandle> Attributes { get; internal set; }
    public TypeRef Type { get; internal set; } = TypeRef.Unresolved;
    public VariableFlags Flags { get; internal set; }
    public Parameter? Syntax { get; }
    public ReceiverKind SynthesizedReceiverKind { get; internal set; } = ReceiverKind.None;
    public ReceiverKind ReceiverKind => Syntax?.Declarator.ReceiverKind ?? SynthesizedReceiverKind;
    public bool IsReceiver => ReceiverKind != ReceiverKind.None;
    public bool IsAlias { get; internal set; }

    internal static (TypeRef NormalizedType, bool IsAlias) NormalizeAliasParameterType(TypeRef paramType, bool hasMutModifier = false)
    {
        bool isDyn = paramType.SpecialType is DynSemanticType;
        bool isExplicitDyn = paramType.SpecialType is DynSemanticType { IsExplicitDyn: true };
        var unwrapped = TypeRef.UnwrapDyn(paramType);
        if (unwrapped.SpecialType is AliasSemanticType { IsUnsafe: false } aliasParam)
        {
            var refType = TypeRef.Reference(aliasParam.TargetType, isMutable: aliasParam.IsMutable || hasMutModifier);
            return (isDyn ? TypeRef.Dyn(refType, isExplicitDyn: isExplicitDyn) : refType, true);
        }
        return (paramType, false);
    }

    public ParameterSymbol(SymbolID id, Scope enclosingScope, SymbolPart name, SymbolHandle? containingSymbol, Parameter? syntax) : base(id, name, enclosingScope)
    {
        Kind = SymbolKind.Parameter;
        ContainingSymbol = containingSymbol;
        Attributes = [];
        Syntax = syntax;
    }
}