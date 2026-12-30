namespace Maho.Resolution;

/// <summary>Pairs a <see cref="SymbolHandle"/> with its <see cref="Symbol"/> instance for zero-lookup name resolution.</summary>
internal readonly record struct SymbolEntry(SymbolHandle Handle, Symbol Symbol);

