using Maho.Syntax;

namespace Maho.Resolution;

internal sealed class LocalFunctionSymbol : MethodSymbol
{
    /// <summary>
    /// Initializes a new <see cref="LocalFunctionSymbol"/> declared inside a function or method body.
    /// </summary>
    /// <param name="id">The unique symbol identifier.</param>
    /// <param name="name">The local function name part.</param>
    /// <param name="enclosingScope">The enclosing lexical scope.</param>
    /// <param name="parent">The handle of the enclosing function or method, if any.</param>
    /// <param name="syntax">The declaring function syntax node, if any.</param>
    public LocalFunctionSymbol(SymbolID id, SymbolPart name, Scope enclosingScope, SymbolHandle? parent, FunctionDeclaration? syntax)
    : base(id, enclosingScope, name, parent, syntax)
    {
    }
}