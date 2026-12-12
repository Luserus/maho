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
                head: T&'a;

                func Get(this&'a) -> T&'a
                {
                    return this->head;
                }
            }

            func Borrow<'a, 'b : 'a, T>(a: T&'a, b: mut &'b T) -> T mut&'a where 'b : 'a where T : 'a
            {
                let view: Span<'a, T> = new Span<'a, T> { head = a };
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
                public id: int32;

                public func IdRef(this&) -> int32&
                {
                    return &this->id;
                }
            }

            public func Identity(x: int32&) -> int32&
            {
                return x;
            }
            """);
        Assert.False(good.HasErrors, string.Join("\n", good.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var ambiguous = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func First(a: int32&, b: int32&) -> int32&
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
            public func PickSecond<'a, 'b>(a: int32&'a, b: int32&'b) -> int32&'a
            {
                return b;
            }
            """);
        Assert.Contains(mismatch.Diagnostics, d => d.Code == "MH1009");

        var bounded = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func PickSecond<'a, 'b>(a: int32&'a, b: int32&'b) -> int32&'a where 'b : 'a
            {
                return b;
            }
            """);
        Assert.False(bounded.HasErrors, string.Join("\n", bounded.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var returningParamAsStatic = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func NotStatic<'a>(x: int32&'a) -> int32&'static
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
            public func First<'a, 'b>(a: int32&'a, b: int32&'b) -> int32&'a
            {
                return a;
            }

            public func UseRef(v: int32&) -> () {}

            public func Test() -> ()
            {
                let mut x: int32 = 1;
                let mut y: int32 = 2;
                let r = First(&x, &y);
                x = 10;
                UseRef(r);
            }
            """);
        Assert.Contains(conflictOnLinked.Diagnostics, d => d.Code == "MH1003");

        var noConflictOnUnlinked = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func First<'a, 'b>(a: int32&'a, b: int32&'b) -> int32&'a
            {
                return a;
            }

            public func UseRef(v: int32&) -> () {}

            public func Test() -> ()
            {
                let x: int32 = 1;
                let mut y: int32 = 2;
                let r = First(&x, &y);
                y = 10;
                UseRef(r);
            }
            """);
        Assert.False(noConflictOnUnlinked.HasErrors, string.Join("\n", noConflictOnUnlinked.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var escapeThroughCall = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func First<'a, 'b>(a: int32&'a, b: int32&'b) -> int32&'a
            {
                return a;
            }

            public func BadEscape(outer: int32&) -> int32&
            {
                let local: int32 = 5;
                return First(&local, outer);
            }
            """);
        Assert.Contains(escapeThroughCall.Diagnostics, d => d.Code == "MH1004");
    }

    [Fact]
    public void CallSite_EnforcesStaticLifetimeRequirement_AndGenericTypeOutlivesBounds()
    {
        var badLocalForStatic = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func NeedStatic(x: int32&'static) -> () {}

            public func Run() -> ()
            {
                let local: int32 = 1;
                NeedStatic(&local);
            }
            """);
        Assert.Contains(badLocalForStatic.Diagnostics, d => d.Code == "MH1009");

        var validStaticStr = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func NeedStaticStr(s: Str&'static) -> Str&'static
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
                public value: T;
            }

            public func Bad<'a>(x: int32&'a) -> Holder<'static, int32&'a>
            {
                return new Holder<'static, int32&'a> { value = x };
            }
            """);
        Assert.Contains(badGenericBound.Diagnostics, d => d.Code == "MH1009");
    }

    [Fact]
    public void TypeSystemLifetimes_Variance_LiteralFunctions_StaticLocalFlow_GenericLtBounds_And_Aggregates()
    {
        // 1. Static lifetime flow through locals & suffixed 'static literals + covariance & mut invariance
        var validComp = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func NeedStatic(s: Str&'static) -> Str&'static => s;
            public func Accept<'a>(s: Str&'a) -> Str&'a => s;

            public func Run<'a>(st: Str&'static) -> ()
            {
                let localRef: Str& = "hello";
                let viaLocal: Str&'static = NeedStatic(localRef);
                let sSuffix: Str& = "world"s;
                NeedStatic(sSuffix);
                Accept::<'a>(st);
            }
            """);
        Assert.False(validComp.HasErrors, string.Join("\n", validComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        // 2. Mutable reference is invariant in pointee lifetime: Box<'static> mut& cannot convert to Box<'a> mut&
        var mutInvariance = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Slot<'a> { public val: Str&'a; }

            public func Swap<'a>(slot: Slot<'a> mut&, val: Str&'a) -> ()
            {
                slot->val = val;
            }

            public func Unsound<'a>(shortVal: Str&'a) -> ()
            {
                let mut staticSlot: Slot<'static> = new Slot<'static> { val = "ok" };
                Swap::<'a>(&mut staticSlot, shortVal);
            }
            """);
        Assert.Contains(mutInvariance.Diagnostics, d => d.Code is "MH2003" or "MH2004" or "MH1009");

        // 3. Literal function returning ungrounded non-'static borrow is rejected, while <'a> & 'static succeed
        var badLiteralFn = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct WrappedText
            {
                raw: uint8[];
                public literal wt(v: str) -> WrappedText& { return default; }
            }
            """);
        Assert.True(badLiteralFn.HasErrors);

        var genericLiteralFn = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct View<'a>
            {
                text: Str&'a;
                public literal vw<'x>(v: str) -> View<'x>
                {
                    return new View<'x> { text = "ok" };
                }
            }

            public func MakeStaticView() -> View<'static>
            {
                let v: View<'static> = "ok"vw;
                return v;
            }
            """);
        Assert.False(genericLiteralFn.HasErrors, string.Join("\n", genericLiteralFn.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        // 4. Generic lifetime parameter outlives bound ('b : 'a / 'a : 'static) on struct & function instantiations
        var badLifetimeArgBound = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct StaticOnly<'a> where 'a : 'static
            {
                ptr: int32&'a;
            }

            public func Use<'x>(r: int32&'x) -> StaticOnly<'x>
            {
                return new StaticOnly<'x> { ptr = r };
            }
            """);
        Assert.Contains(badLifetimeArgBound.Diagnostics, d => d.Code == "MH1009");

        // 5. Aggregate local borrow escape & receiver this&'static check
        var aggregateAndReceiver = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct RefWrap<'a>
            {
                public ptr: int32&'a;
                public func RequireStaticRecv(this&'static) -> () { }
            }

            public func BadInitAndRecv() -> ()
            {
                let local: int32 = 10;
                let w: RefWrap<'static> = new RefWrap<'static> { ptr = &local };
                w.RequireStaticRecv();
            }
            """);
        Assert.Contains(aggregateAndReceiver.Diagnostics, d => d.Code == "MH1009");
    }

    [Fact]
    public void PhaseC_Interfaces_Overrides_Closures_Delegates_Properties_And_Const_EnforceLifetimes()
    {
        // 1. Interface impl & virtual override cannot strengthen return/param/generic lifetimes
        var interfaceMismatch = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface StaticProducer
            {
                func Produce<'a>(this&, fallback: Str&'a) -> Str&'static;
            }

            public struct BadProducer : StaticProducer
            {
                public func Produce<'a>(this&, fallback: Str&'a) -> Str&'a => fallback;
            }
            """);
        Assert.Contains(interfaceMismatch.Diagnostics, d => d.Code is "MH0550" or "MH0518" or "MH1009" or "MH2003");

        var overrideStricter = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public unsealed class BaseHandler
            {
                public virtual func Handle<'a>(this&, s: Str&'a) -> Str&'a => s;
            }

            public class BadDerived : BaseHandler
            {
                public override func Handle<'a>(this&, s: Str&'a) -> Str&'a where 'a : 'static => s;
            }
            """);
        Assert.True(overrideStricter.HasErrors);

        // 2. Closure capturing non-'static borrow cannot coerce to Delegate<Str&'static> / escape local
        var closureBadEscape = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func NeedStaticDel(cb: Delegate<Str&'static>) -> () { }

            public func Run<'a>(s: Str&'a) -> ()
            {
                let c = () => s;
                NeedStaticDel(c);
            }
            """);
        Assert.Contains(closureBadEscape.Diagnostics, d => d.Code is "MH2004" or "MH1009");

        // 3. Function & Delegate variance checks lifetimes (contravariant param, covariant return, invariant Delegate)
        var fnVariance = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func TakeGenericFn<'a>(cb: func(Str&'static) -> Str&'a) -> () { }
            public func MakeShortReturn<'a>(x: Str&'a) -> Str&'a => x;
            public func TakeShortParam<'a>(x: Str&'a) -> Str&'static => "ok";

            public func ValidCoercion() -> ()
            {
                let f1: func(Str&'static) -> Str&'static = MakeShortReturn::<'static>;
            }
            """);
        Assert.False(fnVariance.HasErrors, string.Join("\n", fnVariance.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        // 4. Property getter cannot escape a local variable borrow
        var propEscape = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct PropHolder
            {
                public val: int32;
                public BadProp: int32& {
                    get
                    {
                        let temp: int32 = 5;
                        return &temp;
                    }
                }
            }
            """);
        Assert.Contains(propEscape.Diagnostics, d => d.Code == "MH1004");

        // 5. const binding rejects non-'static borrow lifetime
        var constLifetime = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func BadConst<'a>(r: Str&'a) -> ()
            {
                const BAD: Str&'a = r;
            }
            """);
        Assert.Contains(constLifetime.Diagnostics, d => d.Code == "MH1501");
    }
}
