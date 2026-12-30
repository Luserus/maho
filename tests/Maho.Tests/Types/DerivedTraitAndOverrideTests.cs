using Maho.Resolution;
using Maho.Syntax;

namespace Maho.Tests;

public sealed class DerivedTraitAndOverrideTests
{
    private const string Prelude = CompilerTestBed.FullPrelude;

    [Fact]
    public void UnsealedType_DefaultInheritance_DoesNotRebindTraitGenericArgs()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public trait IAdd<TResult, TRight>
            {
                [OperatorFunction("Addition")]
                func Add(this, rhs: TRight) -> TResult;
            }

            public unsealed struct Base : IAdd<Base, Base>
            {
                public val: int32;

                func IAdd.Add(this, rhs: Base) -> Base
                {
                    return new Base { val = this.val };
                }
            }

            public struct Child : Base;

            public func Check() -> ()
            {
                return ();
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics));
        var ctx = compilation.Context!;
        var childSym = Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "Child");
        var childHandle = ResolutionContext.FindHandleInScope(childSym);
        var addSym = Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "IAdd");
        var addHandle = ResolutionContext.FindHandleInScope(addSym);

        var childConfs = new List<TraitConformance>();
        ctx.CollectConformancesForTarget(childHandle, childConfs);
        Assert.DoesNotContain(childConfs, c => c.TraitHandle == addHandle && c.InheritedFromTypeHandle is not null);
    }

    [Fact]
    public void DerivedMarker_ZeroFieldSubclass_SynthesizesReboundConformanceAndInheritsBaseMethod()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public trait IAdd<TResult, TRight>
            {
                [OperatorFunction("Addition")]
                func Add(this, rhs: TRight) -> TResult;
            }

            public unsealed struct Base : IAdd<self, self>
            {
                public val: int32;

                func IAdd.Add(this, rhs: Base) -> Base
                {
                    return new Base { val = this.val };
                }
            }

            public struct EmptyChild : Base;

            public func AddTwo<T>(a: T, b: T) -> T where T : IAdd<T, T>
            {
                return a + b;
            }

            public func Test(a: EmptyChild, b: EmptyChild) -> EmptyChild
            {
                let c: EmptyChild = a + b;
                return AddTwo::<EmptyChild>(c, b);
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics));
        var ctx = compilation.Context!;
        var baseSym = Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "Base");
        var childSym = Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "EmptyChild");
        var addSym = Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "IAdd");

        var childConfs = new List<TraitConformance>();
        ctx.CollectConformancesForTarget(ResolutionContext.FindHandleInScope(childSym), childConfs);
        var synth = Assert.Single(childConfs, c => c.TraitHandle == ResolutionContext.FindHandleInScope(addSym));
        Assert.Equal(ResolutionContext.FindHandleInScope(baseSym), synth.InheritedFromTypeHandle);
        var gen = Assert.IsType<GenericSemanticType>(synth.TraitType.SpecialType);
        Assert.All(gen.TypeArguments, arg => Assert.Equal(ResolutionContext.FindHandleInScope(childSym), arg.Handle));
    }

    [Fact]
    public void DerivedMarker_PartialMarking_OnlyRebindsMarkedPositions()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public trait IMix<TFirst, TSecond>
            {
                func Mix(this&, a: TFirst, b: TSecond&) -> int32;
            }

            public unsealed struct Base : IMix<Base, self>
            {
                public v: int32;

                public func Mix(this&, a: Base, b: Base&) -> int32
                {
                    return this->v;
                }
            }

            public struct Child : Base
            {
                public extra: int32;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics));
        var ctx = compilation.Context!;
        var baseSym = Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "Base");
        var childSym = Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "Child");
        var mixSym = Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "IMix");

        var childConfs = new List<TraitConformance>();
        ctx.CollectConformancesForTarget(ResolutionContext.FindHandleInScope(childSym), childConfs);
        var synth = Assert.Single(childConfs, c => c.TraitHandle == ResolutionContext.FindHandleInScope(mixSym));
        var gen = Assert.IsType<GenericSemanticType>(synth.TraitType.SpecialType);
        Assert.Equal(ResolutionContext.FindHandleInScope(baseSym), gen.TypeArguments[0].Handle);
        Assert.Equal(ResolutionContext.FindHandleInScope(childSym), gen.TypeArguments[1].Handle);
    }

    [Fact]
    public void DerivedMarker_FieldAddingSubclass_AllowsContravariantRefInputsOnNonSelfReturn()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public trait IEq<TRhs>
            {
                func Eq(this&, other: TRhs&) -> bool;
            }

            public unsealed struct Base : IEq<self>
            {
                public id: int32;

                public func Eq(this&, other: Base&) -> bool
                {
                    return true;
                }
            }

            public struct FieldChild : Base
            {
                public tag: int32;
            }

            public func AreEqual<T>(a: T&, b: T&) -> bool where T : IEq<T>
            {
                return (a as IEq<T>)->Eq(b);
            }

            public func Test(a: FieldChild&, b: FieldChild&) -> bool
            {
                return AreEqual::<FieldChild>(a, b);
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics));
    }

    [Fact]
    public void DerivedMarker_FieldAddingSubclass_WithoutOverrideOnSelfReturn_ReportsMH0594()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public trait ICloneable<TSelf>
            {
                func Clone(this&) -> TSelf;
            }

            public unsealed struct Base : ICloneable<self>
            {
                public id: int32;

                public virtual func Clone(this&) -> Base
                {
                    return new Base { id = this->id };
                }
            }

            public struct FieldChild : Base
            {
                public extra: int32;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0594");
    }

    [Fact]
    public void DerivedMarker_MultiLevel_IntermediateAddsFields_LeafWithoutOverride_ReportsMH0594()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public trait ICloneable<TSelf>
            {
                func Clone(this&) -> TSelf;
            }

            public unsealed struct Base : ICloneable<self>
            {
                public id: int32;

                public virtual func Clone(this&) -> Base
                {
                    return new Base { id = this->id };
                }
            }

            public unsealed struct Mid : Base
            {
                public extra: int32;
            }

            public struct Leaf : Mid;
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0594");
    }

    [Fact]
    public void DerivedMarker_FieldAddingSubclass_WithOverride_Succeeds()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public trait ICloneable<TSelf>
            {
                unsafe func Clone(this&) -> TSelf*;
            }

            public unsealed struct Base : ICloneable<self>
            {
                public id: int32;

                public virtual unsafe func Clone(this&) -> Base*
                {
                    return default;
                }
            }

            public struct FieldChild : Base
            {
                public extra: int32;

                public override unsafe func Clone(this&) -> FieldChild*
                {
                    return default;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics));
    }

    [Fact]
    public void OverrideMethod_ValidationErrors_ReportMH0595()
    {
        var nonVirtualCompilation = Compilation.FromSource(Prelude + """
            public unsealed struct Base
            {
                public func Foo(this&) -> int32 { return 1; }
            }
            public struct Child : Base
            {
                public override func Foo(this&) -> int32 { return 2; }
            }
            """);
        Assert.Contains(nonVirtualCompilation.Diagnostics, d => d.Code == "MH0595");

        var missingBaseCompilation = Compilation.FromSource(Prelude + """
            public unsealed struct Base;
            public struct Child : Base
            {
                public override func Missing(this&) -> int32 { return 2; }
            }
            """);
        Assert.Contains(missingBaseCompilation.Diagnostics, d => d.Code == "MH0595");

        var badReturnCompilation = Compilation.FromSource(Prelude + """
            public unsealed struct Base
            {
                public virtual func Foo(this&) -> int32 { return 1; }
            }
            public struct Child : Base
            {
                public override func Foo(this&) -> bool { return true; }
            }
            """);
        Assert.Contains(badReturnCompilation.Diagnostics, d => d.Code == "MH0595");

        var staticOverrideCompilation = Compilation.FromSource(Prelude + """
            public unsealed struct Base;
            public struct Child : Base
            {
                public static override func Foo() -> int32 { return 2; }
            }
            """);
        Assert.Contains(staticOverrideCompilation.Diagnostics, d => d.Code == "MH0595");
    }

    [Fact]
    public void SelfInBaseClause_DefaultedAndNonGenericTraits_RebindOnDerivedTypes()
    {
        var defaultedEq = Compilation.FromSource(Prelude + """
            public trait IEq<TRhs = self>
            {
                func Eq(this&, r: TRhs&) -> bool;
            }
            public unsealed struct Base : IEq
            {
                public id: int32;
                public func Eq(this&, r: Base&) -> bool { return true; }
            }
            public struct Child : Base
            {
                public extra: int32;
            }
            """);
        Assert.False(defaultedEq.HasErrors, string.Join("\n", defaultedEq.Diagnostics));
        var ctx = defaultedEq.Context!;
        var childSym = Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "Child");
        var eqSym = Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "IEq");
        var confs = new List<TraitConformance>();
        ctx.CollectConformancesForTarget(ResolutionContext.FindHandleInScope(childSym), confs);
        var childEq = Assert.Single(confs, c => c.TraitHandle == ResolutionContext.FindHandleInScope(eqSym));
        var gen = Assert.IsType<GenericSemanticType>(childEq.TraitType.SpecialType);
        Assert.Equal(ResolutionContext.FindHandleInScope(childSym), Assert.Single(gen.TypeArguments).Handle);

        var nonGenericSelfMissingOverride = Compilation.FromSource(Prelude + """
            public trait IClone
            {
                func Clone(this&) -> self;
            }
            public unsealed struct Base : IClone
            {
                public id: int32;
                public virtual func Clone(this&) -> self { return new Base { id = this->id }; }
            }
            public struct FieldChild : Base
            {
                public extra: int32;
            }
            """);
        Assert.Contains(nonGenericSelfMissingOverride.Diagnostics, d => d.Code == "MH0594");

        var nonGenericSelfWithOverride = Compilation.FromSource(Prelude + """
            public trait IClone
            {
                func Clone(this&) -> self;
            }
            public unsealed struct Base : IClone
            {
                public id: int32;
                public func Clone(this&) -> self { return new Base { id = this->id }; }
            }
            public struct EmptyChild : Base;
            public struct FieldChild : Base
            {
                public extra: int32;
                func IClone.Clone(this&) -> self { return new FieldChild { id = this->id, extra = this->extra }; }
            }
            """);
        Assert.False(nonGenericSelfWithOverride.HasErrors, string.Join("\n", nonGenericSelfWithOverride.Diagnostics));

        var inExtension = Compilation.FromSource(Prelude + """
            public trait IEq<TRhs>;
            public struct Target;
            public extension Target : IEq<self> { }
            """);
        Assert.False(inExtension.HasErrors, string.Join("\n", inExtension.Diagnostics));

        var removedDeriveSyntax = Compilation.FromSource(Prelude + """
            public trait IEq<TRhs> { func Eq(this&, r: TRhs&) -> bool; }
            public unsealed struct Base : IEq<derive Base>
            {
                public func Eq(this&, r: Base&) -> bool { return true; }
            }
            """);
        Assert.True(removedDeriveSyntax.HasErrors);
    }

    [Fact]
    public void ContextualDerived_RemainsValidTypeAndVariableIdentifier()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public trait IWrap<T>;
            public struct derive : IWrap<derive>
            {
                public val: int32;
            }

            public struct derived : IWrap<derived>
            {
                public val: int32;
            }

            public func UseDerived(derive: derive&) -> IWrap<derive>&
            {
                return derive;
            }

            public func UseLegacyDerivedIdent(derived: derived&) -> IWrap<derived>&
            {
                return derived;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics));
    }

    [Fact]
    public void DerivedMarker_GenericBaseWithConcreteInheritance_SubstitutesTypeArgsAndDerivedSelf()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public trait IEq<TRhs>
            {
                func Eq(this&, other: TRhs&) -> bool;
            }

            public unsealed struct Boxed<T> : IEq<self>
            {
                public item: T;

                public func Eq(this&, other: Boxed<T>&) -> bool
                {
                    return true;
                }
            }

            public struct IntBox : Boxed<int32>
            {
                public extra: int32;
            }

            public func Check(a: IntBox&, b: IntBox&) -> bool
            {
                return a->Eq(b);
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics));
        var ctx = compilation.Context!;
        var intBoxSym = Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "IntBox");
        var eqSym = Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "IEq");

        var confs = new List<TraitConformance>();
        ctx.CollectConformancesForTarget(ResolutionContext.FindHandleInScope(intBoxSym), confs);
        var synth = Assert.Single(confs, c => c.TraitHandle == ResolutionContext.FindHandleInScope(eqSym));
        var gen = Assert.IsType<GenericSemanticType>(synth.TraitType.SpecialType);
        Assert.Equal(ResolutionContext.FindHandleInScope(intBoxSym), Assert.Single(gen.TypeArguments).Handle);
    }
}
