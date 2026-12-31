using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed class ExtensionSymbol : Symbol
{
    public override SymbolKind Kind => SymbolKind.Extension;
    public Accessibility Accessibility { get; internal set; } = Accessibility.Internal;
    public TypeSyntax TargetTypeSyntax { get; }
    public TypeRef TargetTypeRef { get; internal set; } = TypeRef.Unresolved;
    public SymbolHandle? TargetTypeHandle { get; internal set; }
    public IReadOnlyList<SymbolHandle> GenericParameters { get; internal set; }
    public List<TypeRef> BaseTraits { get; internal set; }
    public List<TypeRef> NegativeBases { get; internal set; }
    public List<SymbolHandle> Methods { get; } = [];
    public List<SymbolHandle> Properties { get; } = [];
    public Scope Scope { get; }
    public ExtensionDeclaration? Syntax { get; }

    /// <summary>
    /// Initializes a new <see cref="ExtensionSymbol"/> representing an <c>extension</c> block targeting a type.
    /// </summary>
    /// <param name="enclosingScope">The enclosing lexical scope.</param>
    /// <param name="extensionScope">The member scope owned by this extension block.</param>
    /// <param name="name">The extension symbol name part.</param>
    /// <param name="targetTypeSyntax">The syntax node describing the extended target type.</param>
    /// <param name="syntax">The declaring extension syntax node, if any.</param>
    public ExtensionSymbol(Scope enclosingScope, Scope extensionScope, SymbolPart name, TypeSyntax targetTypeSyntax, ExtensionDeclaration? syntax)
        : base(name, enclosingScope)
    {
        Scope = extensionScope;
        TargetTypeSyntax = targetTypeSyntax;
        Syntax = syntax;
        GenericParameters = [];
        BaseTraits = [];
        NegativeBases = [];
    }
}

