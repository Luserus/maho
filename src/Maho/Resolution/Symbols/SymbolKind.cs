namespace Maho.Resolution;

/// <summary> Broad semantic categories used by the symbol model. </summary>
internal enum SymbolKind : byte
{
    Alias,
    /// <summary> Namespace container symbol. </summary>
    Namespace,
    /// <summary> Attribute declaration symbol (top-level, nested, or local). </summary>
    Attribute,
    /// <summary> Type declaration symbol (top-level, nested, or local). </summary>
    Type,
    /// <summary> Callable declaration symbol (free function, member method, extension method, or local function). </summary>
    Function,
    /// <summary> Property declaration symbol. </summary>
    Property,
    /// <summary> Function parameter symbol. </summary>
    Parameter,
    /// <summary> Generic parameter symbol. </summary>
    GenericParameter,
    /// <summary> Variable or field declaration symbol. </summary>
    Variable,
    /// <summary> Future label symbol category for statement-level control flow. </summary>
    Field,
    GlobalVariable,
    Constant,
    Label,
    Macro,
    ProcMacro,
    EnumVariant,
    UnionVariant,
    Extension,
    /// <summary> Symbolic module identity (<c>ModA::</c> or <c>extern using Disamb;</c>). </summary>
    Module
}