global using SymbolHandle = Maho.Resolution.SymbolHandle;

using System;
using EishoCodec;

namespace Maho.Resolution;

/// <summary>
/// Compact 8-byte handle uniquely identifying a symbol across projects and tables.
/// Persisted/reflection symbols store their exact <see cref="EishoCodec.TableId"/> and 24-bit row index
/// inside <see cref="Token"/>; frontend-only and throwaway sink symbols live under
/// <see cref="TableId.RuntimeSynthetic"/>.
/// </summary>
internal readonly record struct SymbolHandle(MetaToken Token, int ProjectId = 0) : IEquatable<SymbolHandle>
{
    private const uint SinkBit = 0x0080_0000u;
    private const int SyntheticKindShift = 18;
    private const uint SyntheticKindMask = 0x1Fu;
    private const uint StandaloneVariableKind = 0x1Fu;
    private const uint SyntheticRowMask = 0x0003_FFFFu;

    /// <summary> Initializes a <see cref="SymbolHandle"/> from a <see cref="SymbolKind"/>, signed row ID, and project ID. </summary>
    public SymbolHandle(SymbolKind kind, int id, int projectId = 0)
        : this(MakeToken(kind, id), projectId)
    {
    }

    /// <summary> Creates a handle for a standalone (non-callable-owned) local variable stored in <c>ResolutionContext.standaloneLocalVariables</c>. </summary>
    public static SymbolHandle MakeStandaloneVariable(int row, int projectId = 0)
        => new(MetaToken.Make(TableId.RuntimeSynthetic, (StandaloneVariableKind << SyntheticKindShift) | ((uint)row & SyntheticRowMask)), projectId);

    /// <summary> Gets whether this handle is the uninitialized null sentinel. </summary>
    public bool IsNull => Token.IsNull && ProjectId == 0;

    /// <summary> Gets whether this handle references a throwaway sink symbol. </summary>
    public bool IsSink => Token.Table == TableId.RuntimeSynthetic && (Token.Row & SinkBit) != 0;

    /// <summary> Gets whether this handle references a module-level standalone local variable (property/const local). </summary>
    public bool IsStandaloneVariable =>
        Token.Table == TableId.RuntimeSynthetic &&
        (Token.Row & SinkBit) == 0 &&
        ((Token.Row >> SyntheticKindShift) & SyntheticKindMask) == StandaloneVariableKind;

    /// <summary> Gets the Eisho metadata table identifier backing this handle. </summary>
    public TableId Table => Token.Table;

    /// <summary> Gets the 0-based table row index (or negative sink ID for sink symbols). </summary>
    public int RowIndex => Token.Table == TableId.RuntimeSynthetic
        ? (IsSink ? -(int)(Token.Row & SyntheticRowMask) : (int)(Token.Row & SyntheticRowMask))
        : (int)Token.Row;

    /// <summary> Gets the semantic <see cref="SymbolKind"/> decoded from <see cref="Token"/>. </summary>
    public SymbolKind Kind => Token.Table switch
    {
        TableId.AliasDef => SymbolKind.Alias,
        TableId.Namespace => SymbolKind.Namespace,
        TableId.AttrDef => SymbolKind.Attribute,
        TableId.TypeDef => SymbolKind.Type,
        TableId.FuncDef => SymbolKind.Function,
        TableId.PropertyDef => SymbolKind.Property,
        TableId.ParamDef => SymbolKind.Parameter,
        TableId.GenericParamDef => SymbolKind.GenericParameter,
        TableId.FieldDef => SymbolKind.Field,
        TableId.GlobalDef => SymbolKind.GlobalVariable,
        TableId.ConstDef => SymbolKind.Constant,
        TableId.VariantDef => SymbolKind.EnumVariant,
        TableId.ExtensionDef => SymbolKind.Extension,
        TableId.ModuleRef => SymbolKind.Module,
        TableId.RuntimeSynthetic => ((Token.Row >> SyntheticKindShift) & SyntheticKindMask) is var k && k == StandaloneVariableKind
            ? SymbolKind.Variable
            : (SymbolKind)k,
        _ => SymbolKind.Alias
    };

    /// <summary> Encodes a <see cref="SymbolKind"/> and signed row index into a 32-bit <see cref="MetaToken"/>. </summary>
    public static MetaToken MakeToken(SymbolKind kind, int id)
    {
        if (id < 0)
        {
            uint sinkRow = SinkBit | (((uint)kind & SyntheticKindMask) << SyntheticKindShift) | ((uint)(-id) & SyntheticRowMask);
            return MetaToken.Make(TableId.RuntimeSynthetic, sinkRow);
        }

        uint row = (uint)id;
        return kind switch
        {
            SymbolKind.Alias => MetaToken.Make(TableId.AliasDef, row),
            SymbolKind.Namespace => MetaToken.Make(TableId.Namespace, row),
            SymbolKind.Attribute => MetaToken.Make(TableId.AttrDef, row),
            SymbolKind.Type => MetaToken.Make(TableId.TypeDef, row),
            SymbolKind.Function => MetaToken.Make(TableId.FuncDef, row),
            SymbolKind.Property => MetaToken.Make(TableId.PropertyDef, row),
            SymbolKind.Parameter => MetaToken.Make(TableId.ParamDef, row),
            SymbolKind.GenericParameter => MetaToken.Make(TableId.GenericParamDef, row),
            SymbolKind.Field => MetaToken.Make(TableId.FieldDef, row),
            SymbolKind.GlobalVariable => MetaToken.Make(TableId.GlobalDef, row),
            SymbolKind.Constant => MetaToken.Make(TableId.ConstDef, row),
            SymbolKind.EnumVariant => MetaToken.Make(TableId.VariantDef, row),
            SymbolKind.Extension => MetaToken.Make(TableId.ExtensionDef, row),
            SymbolKind.Module => MetaToken.Make(TableId.ModuleRef, row),
            _ => MetaToken.Make(TableId.RuntimeSynthetic, (((uint)kind & SyntheticKindMask) << SyntheticKindShift) | (row & SyntheticRowMask))
        };
    }

    /// <summary> Exact equality on both <see cref="Token"/> and <see cref="ProjectId"/> (fixes prior wildcard transitivity bug). </summary>
    public bool Equals(SymbolHandle other) => Token.Raw == other.Token.Raw && ProjectId == other.ProjectId;

    /// <summary> Computes a hash code from both <see cref="Token"/> and <see cref="ProjectId"/>. </summary>
    public override int GetHashCode() => HashCode.Combine(Token.Raw, ProjectId);

    /// <summary> Returns a readable representation of this handle. </summary>
    public override string ToString()
        => IsNull ? "Null" : (ProjectId == 0 ? $"({Kind}, {RowIndex})" : $"({Kind}, {RowIndex}, Project {ProjectId})");
}
