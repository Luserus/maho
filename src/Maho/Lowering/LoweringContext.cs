using System.Collections.Generic;
using EishoCodec;
using Maho.Diagnostics;
using Maho.Resolution;

namespace Maho.Lowering;

/// <summary>
/// Shared state and lookup tables produced and consumed across lowering stages.
/// </summary>
internal sealed class LoweringContext
{
    public ResolutionContext Resolution { get; }
    public EishoEmitOptions Options { get; }
    public EishoBuilder Builder { get; } = new();
    public DiagnosticsManager Diagnostics { get; }

    public Dictionary<NamespaceTrieNode, uint> NamespaceRows { get; } = [with(ReferenceEqualityComparer.Instance)];
    public Dictionary<SymbolHandle, MetaToken> SymbolTokens { get; } = [];
    public Dictionary<SymbolHandle, MetaToken> ExternalTypeRefs { get; } = [];
    public Dictionary<SymbolHandle, MetaToken> ExternalMemberRefs { get; } = [];
    public Dictionary<int, MetaToken> ModuleRefTokens { get; } = [];
    public Dictionary<SymbolHandle, uint> GenericParamIndices { get; } = [];
    public List<(MetaToken Token, Symbol Symbol)> LoweredFunctions { get; } = [];
    public List<(MetaToken FuncTok, PropertySymbol Property, Maho.Syntax.PropertyAccessorDeclaration Accessor, bool IsSetter)> PropertyAccessorBodies { get; } = [];
    public Dictionary<SymbolHandle, (MetaToken Getter, MetaToken Setter)> PropertyAccessors { get; } = [];
    public Dictionary<SymbolHandle, (MetaToken TraitToken, ushort Slot)> MemberDispatchMap { get; } = [];
    public Dictionary<uint, MetaToken> TypeSpecCache { get; } = [];
    public Dictionary<(uint MethodRaw, uint InstBlob), MetaToken> MethodSpecCache { get; } = [];
    public Dictionary<(uint OwnerRaw, uint FieldRaw, uint InstBlob), MetaToken> FieldSpecCache { get; } = [];
    public Dictionary<(uint OwnerRaw, uint ConstRaw, uint InstBlob), MetaToken> ConstSpecCache { get; } = [];
    public Dictionary<string, MetaToken> IntrinsicTypesByOp { get; } = new(System.StringComparer.Ordinal);
    public Dictionary<uint, MetaToken> IntrinsicFuncsByOpId { get; } = [];
    public MetaToken ModuleInitFuncToken { get; set; } = MetaToken.Null;
    public FunctionSymbol? ModuleInitSymbol { get; set; }
    public MetaToken TupleTypeDefToken { get; set; } = MetaToken.Null;
    public MetaToken UnitTypeSpecToken { get; set; } = MetaToken.Null;
    public MetaToken NeverTypeToken { get; set; } = MetaToken.Null;
    public MetaToken BoolTypeToken { get; set; } = MetaToken.Null;
    public MetaToken I32TypeToken { get; set; } = MetaToken.Null;
    public MetaToken I64TypeToken { get; set; } = MetaToken.Null;
    public MetaToken U64TypeToken { get; set; } = MetaToken.Null;
    public MetaToken F64TypeToken { get; set; } = MetaToken.Null;
    public MetaToken StrTypeToken { get; set; } = MetaToken.Null;
    public MetaToken CharTypeToken { get; set; } = MetaToken.Null;
    public MetaToken USizeTypeToken { get; set; } = MetaToken.Null;
    public MetaToken USizeAddFuncToken { get; set; } = MetaToken.Null;
    public MetaToken USizeSubFuncToken { get; set; } = MetaToken.Null;
    public Dictionary<MetaToken, IL.GeneratorLoweringInfo> Generators { get; } = [];
    public Dictionary<MetaToken, IL.AsyncLoweringInfo> AsyncStateMachines { get; } = [];
    public Dictionary<SymbolHandle, (MetaToken StateMachineTypeToken, IReadOnlyList<SymbolHandle> GenericParameters)> PendingStateMachineTypes { get; } = [];
    public Dictionary<Maho.Syntax.LambdaExpression, MetaToken> LambdaFuncTokens { get; } = [];
    public List<(MetaToken FuncTok, Maho.Syntax.LambdaExpression Lambda, Scope Scope, TypeRef ReturnType, IReadOnlyList<TypeRef> ParamTypes)> LoweredLambdas { get; } = [];

    public LoweringContext(
        ResolutionContext resolution,
        EishoEmitOptions? options = null,
        DiagnosticsManager? diagnostics = null)
    {
        Resolution = resolution;
        Options = options ?? EishoEmitOptions.Dev;
        Diagnostics = diagnostics ?? resolution.Diagnostics;
    }
}
