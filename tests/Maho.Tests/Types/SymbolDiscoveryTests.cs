using System.Runtime.CompilerServices;
using Maho.Resolution;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Tests;

public sealed class SymbolDiscoveryTests
{
    [Fact]
    public void Resolve_TopLevelPragmaCreatesImplicitMainAndLocalVariables()
    {
        var (_, diagnostics, _, root) = CompilerTestBed.Parse("""
            #pragma toplevel enable
            let scriptValue: int = 1;
            call();
            """);

        Assert.Empty(diagnostics.Diagnostics);

        ResolutionContext context = new Resolver().Resolve(SyntaxTree.CreateSingleRoot(root));

        FunctionSymbol moduleInit = Assert.Single(context.FunctionSymbols);
        Assert.Equal("<ModuleInit>", moduleInit.Name.ToString());
        Assert.Equal(SpecialFunctionKind.ModuleInit, moduleInit.SpecialKind);
        Assert.Null(moduleInit.Syntax);
        Assert.Empty(context.GlobalVariableSymbols);

        LocalVariableSymbol scriptValue = Assert.Single(context.LocalVariableSymbols);
        Assert.Equal("scriptValue", scriptValue.Name.ToString());
        Assert.Equal(ResolutionContext.FindHandleInScope(moduleInit), scriptValue.Parent);
        Assert.Same(scriptValue, Assert.Single(moduleInit.LocalVariables));
        Assert.Same(scriptValue, moduleInit[0]);
    }

    [Fact]
    public void Resolve_TopLevelPragmaAppliesOnlyToItsCompilationUnit()
    {
        var (_, enabledDiagnostics, _, enabledRoot) = CompilerTestBed.Parse("""
            #pragma toplevel enable
            let scriptValue: int = 1;
            """);
        var (_, ordinaryDiagnostics, _, ordinaryRoot) = CompilerTestBed.Parse("""
            let globalValue: int = 1;
            """);

        Assert.Empty(enabledDiagnostics.Diagnostics);
        Assert.Empty(ordinaryDiagnostics.Diagnostics);

        ResolutionContext context = new Resolver().Resolve([
            SyntaxTree.CreateSingleRoot(enabledRoot, "enabled.mh"),
            SyntaxTree.CreateSingleRoot(ordinaryRoot, "ordinary.mh")
        ]);

        Assert.Single(context.FunctionSymbols, symbol => symbol.SpecialKind == SpecialFunctionKind.ModuleInit && symbol.Syntax is null);
        Assert.Single(context.LocalVariableSymbols, symbol => symbol.Name.ToString() == "scriptValue");
        Assert.Single(context.GlobalVariableSymbols, symbol => symbol.Name.ToString() == "globalValue");
    }

    [Fact]
    public void Resolve_GlobalModifiedBlockKeepsVariablesOutOfImplicitMain()
    {
        var (_, diagnostics, _, root) = CompilerTestBed.Parse("""
            #pragma toplevel enable
            let localValue: int = 1;
            global
            {
                let globalValue: int = 2;
            }
            """);

        Assert.Empty(diagnostics.Diagnostics);

        ResolutionContext context = new Resolver().Resolve(SyntaxTree.CreateSingleRoot(root));

        Assert.Single(context.LocalVariableSymbols, symbol => symbol.Name.ToString() == "localValue");
        Assert.Single(context.GlobalVariableSymbols, symbol => symbol.Name.ToString() == "globalValue");
    }

    [Fact]
    public void Resolve_NamespaceDirectivesApplyToTheirContainingTopLevelScope()
    {
        var (_, diagnostics, _, root) = CompilerTestBed.Parse("""
            namespace A;

            {
                namespace B;
                namespace C;
                struct ScopedTest;
            }

            struct AfterBlock;
            struct A.B.C.QualifiedTest;
            """);

        Assert.Empty(diagnostics.Diagnostics);

        ResolutionContext context = new Resolver().Resolve(SyntaxTree.CreateSingleRoot(root));

        NamespaceTrieNode namespaceA = Assert.Single(context.GlobalNamespace.Next, entry => entry.Key.ToString() == "A").Value;
        NamespaceTrieNode namespaceB = Assert.Single(namespaceA.Next, entry => entry.Key.ToString() == "B").Value;
        NamespaceTrieNode namespaceC = Assert.Single(namespaceB.Next, entry => entry.Key.ToString() == "C").Value;

        Assert.Equal(3, context.TypeSymbols.Count);
        Assert.Same(namespaceA, Assert.Single(context.TypeSymbols, symbol => symbol.Name.ToString() == "AfterBlock").ContainingNamespace);
        Assert.Same(namespaceC, Assert.Single(context.TypeSymbols, symbol => symbol.Name.ToString() == "ScopedTest").ContainingNamespace);
        Assert.Same(namespaceC, Assert.Single(context.TypeSymbols, symbol => symbol.Name.ToString() == "QualifiedTest").ContainingNamespace);
    }

    [Fact]
    public void Resolve_DiscoversParsedDeclarationsAndGenericParameters()
    {
        var (_, diagnostics, _, root) = CompilerTestBed.Parse("""
            namespace Example
            {
                public struct Outer<T>
                {
                    public field: int;
                    public Property: int { get; set; }

                    public func Method<U>(parameter: int) -> int
                    {
                        public struct LocalType<W>;
                        public func Nested<V>() -> int { return 0; }
                        let local: int = 0;
                        return local;
                    }

                    { public struct MemberType<X>; }
                }
            }

            public static let g2: int;

            {
                public static let global: int;
                public func Function<Y>() -> int { return 0; }
                public struct TopLevelType<Z>;
            }

            alias ExampleAlias = Example.Outer<int>;
            """);

        Assert.Empty(diagnostics.Diagnostics);

        ResolutionContext context = new Resolver().Resolve(SyntaxTree.CreateSingleRoot(root));

        Assert.Equal(2, context.TypeSymbols.Count(t => !t.IsNested));
        Assert.Equal(2, context.TypeSymbols.Count(t => t.IsNested));
        Assert.Single(context.FunctionSymbols, f => f.IsFreeFunction);
        Assert.Equal(2, context.FunctionSymbols.Count(m => !m.IsFreeFunction));
        Assert.Equal(2, context.GlobalVariableSymbols.Count);
        Assert.Single(context.FieldSymbols, f => !f.Name.Text.StartsWith('<'));
        Assert.Single(context.PropertySymbols);
        Assert.Single(context.ParameterSymbols, p => !p.IsReceiver && p.Syntax is not null);
        Assert.Single(context.LocalVariableSymbols);
        Assert.Single(context.AliasSymbols);
        Assert.Equal("ExampleAlias", context.AliasSymbols[0].Name.ToString());
        Assert.All(context.GenericParameterSymbols, parameter => Assert.NotNull(parameter.GenericSymbol));
        Assert.True(context.GlobalNamespace.Next.ContainsKey(new SymbolPart("Example")));
    }

    [Fact]
    public void Resolve_DiscoversAliasSymbolsAcrossAllBlockScopesAndGenericParameters()
    {
        var (_, diagnostics, _, root) = CompilerTestBed.Parse("""
            public struct Target;
            public struct Constraint;

            namespace RootNs
            {
                alias NsAlias = Target;
                alias GenericNsAlias<T> = Target;

                public struct Container<C>
                {
                    alias MemberAlias = Target;
                    alias GenericMemberAlias<M> = Target;

                    {
                        alias MemberBlockAlias = Target;
                    }

                    public func Method<U>() -> ()
                    {
                        alias LocalAlias = Target;
                        alias GenericLocalAlias<L> = Target;

                        {
                            alias InnerBlockAlias = Target;
                        }
                    }
                }
            }

            alias TopAlias = Target;
            alias GenericTopAlias<T> where T : Constraint = Target;

            global
            {
                alias GlobalBlockAlias = Target;
            }

            {
                alias ScopedBlockAlias = Target;
            }
            """);

        Assert.Empty(diagnostics.Diagnostics);

        ResolutionContext context = new Resolver().Resolve(SyntaxTree.CreateSingleRoot(root));

        Assert.Equal(12, context.AliasSymbols.Count);

        NamespaceTrieNode rootNs = Assert.Single(context.GlobalNamespace.Next, entry => entry.Key.ToString() == "RootNs").Value;
        TypeSymbol container = Assert.Single(context.TypeSymbols, symbol => symbol.Name.ToString() == "Container");
        FunctionSymbol method = Assert.Single(context.FunctionSymbols, symbol => symbol.Name.ToString() == "Method");
        var containerHandle = ResolutionContext.FindHandleInScope(container);
        var methodHandle = ResolutionContext.FindHandleInScope(method);

        // 1. Namespace-level aliases
        AliasSymbol nsAlias = Assert.Single(context.AliasSymbols, a => a.Name.ToString() == "NsAlias");
        Assert.Same(rootNs, nsAlias.ContainingNamespace);
        Assert.Null(nsAlias.ContainingSymbol);
        Assert.Empty(nsAlias.GenericParameters);
        Assert.NotNull(nsAlias.Syntax);

        AliasSymbol genericNsAlias = Assert.Single(context.AliasSymbols, a => a.Name.ToString() == "GenericNsAlias");
        Assert.Same(rootNs, genericNsAlias.ContainingNamespace);
        Assert.Null(genericNsAlias.ContainingSymbol);
        Assert.Single(genericNsAlias.GenericParameters);
        GenericParameterSymbol nsParam = context.GenericParameterSymbols[genericNsAlias.GenericParameters[0].RowIndex];
        Assert.Equal("T", nsParam.Name.ToString());
        Assert.Same(genericNsAlias, nsParam.GenericSymbol);

        // 2. Member-level aliases (including member blocks)
        AliasSymbol memberAlias = Assert.Single(context.AliasSymbols, a => a.Name.ToString() == "MemberAlias");
        Assert.Equal(containerHandle, memberAlias.ContainingSymbol);
        Assert.Null(memberAlias.ContainingNamespace);
        Assert.Empty(memberAlias.GenericParameters);

        AliasSymbol genericMemberAlias = Assert.Single(context.AliasSymbols, a => a.Name.ToString() == "GenericMemberAlias");
        Assert.Equal(containerHandle, genericMemberAlias.ContainingSymbol);
        Assert.Single(genericMemberAlias.GenericParameters);
        GenericParameterSymbol memberParam = context.GenericParameterSymbols[genericMemberAlias.GenericParameters[0].RowIndex];
        Assert.Equal("M", memberParam.Name.ToString());
        Assert.Same(genericMemberAlias, memberParam.GenericSymbol);

        AliasSymbol memberBlockAlias = Assert.Single(context.AliasSymbols, a => a.Name.ToString() == "MemberBlockAlias");
        Assert.Equal(containerHandle, memberBlockAlias.ContainingSymbol);

        // 3. Local-level aliases (including local block statements)
        AliasSymbol localAlias = Assert.Single(context.AliasSymbols, a => a.Name.ToString() == "LocalAlias");
        Assert.Equal(methodHandle, localAlias.ContainingSymbol);
        Assert.Null(localAlias.ContainingNamespace);
        Assert.Empty(localAlias.GenericParameters);

        AliasSymbol genericLocalAlias = Assert.Single(context.AliasSymbols, a => a.Name.ToString() == "GenericLocalAlias");
        Assert.Equal(methodHandle, genericLocalAlias.ContainingSymbol);
        Assert.Single(genericLocalAlias.GenericParameters);
        GenericParameterSymbol localParam = context.GenericParameterSymbols[genericLocalAlias.GenericParameters[0].RowIndex];
        Assert.Equal("L", localParam.Name.ToString());
        Assert.Same(genericLocalAlias, localParam.GenericSymbol);

        AliasSymbol innerBlockAlias = Assert.Single(context.AliasSymbols, a => a.Name.ToString() == "InnerBlockAlias");
        Assert.Equal(methodHandle, innerBlockAlias.ContainingSymbol);

        // 4. Top-level aliases (including top-level blocks)
        AliasSymbol topAlias = Assert.Single(context.AliasSymbols, a => a.Name.ToString() == "TopAlias");
        Assert.Same(context.GlobalNamespace, topAlias.ContainingNamespace);
        Assert.Null(topAlias.ContainingSymbol);
        Assert.Empty(topAlias.GenericParameters);

        AliasSymbol genericTopAlias = Assert.Single(context.AliasSymbols, a => a.Name.ToString() == "GenericTopAlias");
        Assert.Same(context.GlobalNamespace, genericTopAlias.ContainingNamespace);
        Assert.Null(genericTopAlias.ContainingSymbol);
        Assert.Single(genericTopAlias.GenericParameters);
        GenericParameterSymbol topParam = context.GenericParameterSymbols[genericTopAlias.GenericParameters[0].RowIndex];
        Assert.Equal("T", topParam.Name.ToString());
        Assert.Same(genericTopAlias, topParam.GenericSymbol);

        AliasSymbol globalBlockAlias = Assert.Single(context.AliasSymbols, a => a.Name.ToString() == "GlobalBlockAlias");
        Assert.Same(context.GlobalNamespace, globalBlockAlias.ContainingNamespace);

        AliasSymbol scopedBlockAlias = Assert.Single(context.AliasSymbols, a => a.Name.ToString() == "ScopedBlockAlias");
        Assert.Same(context.GlobalNamespace, scopedBlockAlias.ContainingNamespace);

        // All aliases have their syntax scopes registered in context
        Assert.All(context.AliasSymbols, alias =>
        {
            Assert.NotNull(alias.Syntax);
            Scope aliasScope = context.GetSyntaxScope(alias.Syntax, Scope.GlobalScope);
            Assert.NotSame(Scope.GlobalScope, aliasScope);
        });
    }

    [Fact]
    public void SymbolPart_CompactLayoutAndSemantics()
    {
        Assert.Equal(16, Unsafe.SizeOf<SymbolPart>());

        var src = new SourceText("alpha beta " + new string('z', 600));
        var tok = new Token(src, new TextSpan(6, 4), TokenKind.Identifier, [], [], MatchingKeywordKind.None);
        var fromTok = new SymbolPart(tok, arity: 3, syntaxContext: new SyntaxContextId(42));
        var fromStr = new SymbolPart("beta", arity: 3, syntaxContext: new SyntaxContextId(42));
        var rootCopy = fromTok.WithoutSyntaxContext();

        Assert.Equal(4, fromTok.Length);
        Assert.Equal(3, fromTok.Arity);
        Assert.Equal(new SyntaxContextId(42), fromTok.SyntaxContext);
        Assert.True(fromTok.AsSpan().SequenceEqual("beta"u8));
        Assert.Equal(fromStr, fromTok);
        Assert.Equal(fromStr.GetHashCode(), fromTok.GetHashCode());

        Assert.Equal(SyntaxContextId.Root, rootCopy.SyntaxContext);
        Assert.Equal(3, rootCopy.Arity);
        Assert.Equal("beta", rootCopy.Text);
        Assert.NotEqual(fromTok, rootCopy);
        Assert.True(fromTok.MatchesName(rootCopy));

        // Token with CustomValue overrides source span without losing text
        var customTok = Token.Create(src, new TextSpan(0, 5), TokenKind.Identifier, [], [], MatchingKeywordKind.None, customValue: "customId");
        var fromCustom = new SymbolPart(customTok, arity: 1);
        Assert.Equal("customId", fromCustom.Text);
        Assert.Equal(8, fromCustom.Length);
        Assert.Equal(1, fromCustom.Arity);

        // Fallback when identifier length exceeds 9-bit packed length (> 511)
        var longTok = new Token(src, new TextSpan(11, 600), TokenKind.Identifier, [], [], MatchingKeywordKind.None);
        var fromLong = new SymbolPart(longTok, arity: 2, syntaxContext: new SyntaxContextId(7));
        Assert.Equal(600, fromLong.Length);
        Assert.Equal(2, fromLong.Arity);
        Assert.Equal(new SyntaxContextId(7), fromLong.SyntaxContext);
        Assert.Equal(new string('z', 600), fromLong.Text);
    }
}
