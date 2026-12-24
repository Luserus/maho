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
