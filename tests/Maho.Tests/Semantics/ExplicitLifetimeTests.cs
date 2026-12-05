using System.Linq;
using Maho.Resolution;
using Maho.Syntax;
using Xunit;

namespace Maho.Tests;

public sealed class ExplicitLifetimeTests
{
    [Fact]
    public void Lexer_DistinguishesLifetimeTokensFromCharLiterals()
    {
        var lexer = new Lexer(new Maho.Text.SourceText("func Pick<'a, 'b>(Char c = 'x', Char bad = 'ab') -> Int32&'a &'b 'static"), new Diagnostics.DiagnosticsManager());
        var tokens = lexer.Lex();

        Assert.Contains(tokens, t => t.Kind == TokenKind.Lifetime && t.Value == "'a");
        Assert.Contains(tokens, t => t.Kind == TokenKind.Lifetime && t.Value == "'b");
        Assert.Contains(tokens, t => t.Kind == TokenKind.Lifetime && t.Value == "'static");
        Assert.Contains(tokens, t => t.Kind == TokenKind.Char && t.Value == "'x'");
        Assert.Contains(tokens, t => t.Kind == TokenKind.Char && t.Value == "'ab'");
    }

    [Fact]
    public void Parser_ParsesLifetimesAcrossRefsAliasesReceiversGenericsAndWhereClauses()
    {
        var (_, diagnostics, _, root) = CompilerTestBed.Parse("""
            struct Span<'a, T> where T : 'a
            {
                T&'a head;

                func Get(this&'a) -> T&'a
                {
                    return this->head;
                }
            }

            func Borrow<'a, 'b : 'a, T>(T&'a a, mut &'b T b) -> T mut&'a where 'b : 'a where T : 'a
            {
                Span<'a, T> view = new Span<'a, T> { head = a };
                return Pick::<'a, T>(a, b);
            }
            """);

        Assert.Empty(diagnostics.Diagnostics);
        var spanDecl = Assert.IsType<TopLevelTypeDeclaration>(root.Members[0]);
        var spanGen = Assert.IsType<GenericName>(spanDecl.Type.Name);
        Assert.Equal(GenericParameterKind.Lifetime, spanGen.GenericParameters[0].Kind);
        Assert.Equal("'a", spanGen.GenericParameters[0].Identifier.Value);

        var fnDecl = Assert.IsType<TopLevelFunctionDeclaration>(root.Members[1]);
        var fnGen = Assert.IsType<GenericName>(fnDecl.Function.Signature.Identifier);
        Assert.Equal("'a", fnGen.GenericParameters[0].Identifier.Value);
        Assert.Equal("'b", fnGen.GenericParameters[1].Identifier.Value);
        Assert.Single(fnGen.GenericParameters[1].OutlivesLifetimes);
        Assert.Equal("'a", fnGen.GenericParameters[1].OutlivesLifetimes[0].Value);
        Assert.Equal(2, fnDecl.Function.Signature.Constraints.Count);
    }

    [Fact]
    public void Elision_SingleInputAndReceiver_ResolveCleanly_WhileMultipleInputsRequireAnnotation()
    {
        var good = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Item
            {
                public int32 id;

                public func IdRef(this&) -> int32&
                {
                    return &this->id;
                }
            }

            public func Identity(int32& x) -> int32&
            {
                return x;
            }
            """);
        Assert.False(good.HasErrors, string.Join("\n", good.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var ambiguous = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func First(int32& a, int32& b) -> int32&
            {
                return a;
            }
            """);
        Assert.Contains(ambiguous.Diagnostics, d => d.Code == "MH1009");
    }

    [Fact]
    public void ExplicitReturnOutlives_RejectsMismatchedLifetimes_AndAcceptsWhereBound()
    {
        var mismatch = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func PickSecond<'a, 'b>(int32&'a a, int32&'b b) -> int32&'a
            {
                return b;
            }
            """);
        Assert.Contains(mismatch.Diagnostics, d => d.Code == "MH1009");

        var bounded = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func PickSecond<'a, 'b>(int32&'a a, int32&'b b) -> int32&'a where 'b : 'a
            {
                return b;
            }
            """);
        Assert.False(bounded.HasErrors, string.Join("\n", bounded.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var returningParamAsStatic = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func NotStatic<'a>(int32&'a x) -> int32&'static
            {
                return x;
            }
            """);
        Assert.Contains(returningParamAsStatic.Diagnostics, d => d.Code == "MH1009");
    }

    [Fact]
    public void CallSite_PropagatesLinkedParamLoans_AndIsolatesUnlinkedParam()
    {
        var conflictOnLinked = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func First<'a, 'b>(int32&'a a, int32&'b b) -> int32&'a
            {
                return a;
            }

            public func UseRef(int32& v) -> () {}

            public func Test() -> ()
            {
                mut int32 x = 1;
                mut int32 y = 2;
                var r = First(&x, &y);
                x = 10;
                UseRef(r);
            }
            """);
        Assert.Contains(conflictOnLinked.Diagnostics, d => d.Code == "MH1003");

        var noConflictOnUnlinked = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func First<'a, 'b>(int32&'a a, int32&'b b) -> int32&'a
            {
                return a;
            }

            public func UseRef(int32& v) -> () {}

            public func Test() -> ()
            {
                int32 x = 1;
                mut int32 y = 2;
                var r = First(&x, &y);
                y = 10;
                UseRef(r);
            }
            """);
        Assert.False(noConflictOnUnlinked.HasErrors, string.Join("\n", noConflictOnUnlinked.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var escapeThroughCall = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func First<'a, 'b>(int32&'a a, int32&'b b) -> int32&'a
            {
                return a;
            }

            public func BadEscape(int32& outer) -> int32&
            {
                int32 local = 5;
                return First(&local, outer);
            }
            """);
        Assert.Contains(escapeThroughCall.Diagnostics, d => d.Code == "MH1004");
    }

    [Fact]
    public void CallSite_EnforcesStaticLifetimeRequirement_AndGenericTypeOutlivesBounds()
    {
        var badLocalForStatic = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func NeedStatic(int32&'static x) -> () {}

            public func Run() -> ()
            {
                int32 local = 1;
                NeedStatic(&local);
            }
            """);
        Assert.Contains(badLocalForStatic.Diagnostics, d => d.Code == "MH1009");

        var validStaticStr = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func NeedStaticStr(Str&'static s) -> Str&'static
            {
                return s;
            }

            public func Run() -> Str&'static
            {
                return NeedStaticStr("hello");
            }
            """);
        Assert.False(validStaticStr.HasErrors, string.Join("\n", validStaticStr.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var badGenericBound = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Holder<'a, T> where T : 'a
            {
                public T value;
            }

            public func Bad<'a>(int32&'a x) -> Holder<'static, int32&'a>
            {
                return new Holder<'static, int32&'a> { value = x };
            }
            """);
        Assert.Contains(badGenericBound.Diagnostics, d => d.Code == "MH1009");
    }
}
