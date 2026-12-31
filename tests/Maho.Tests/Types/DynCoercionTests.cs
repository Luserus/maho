using Maho.Resolution;

namespace Maho.Tests;

public sealed class DynCoercionTests
{
    private const string PreludeAndHierarchy = """
        intrinsic attribute IntrinsicType(name: Str&);
        intrinsic attribute IntrinsicFunction(signature: Str&);
        intrinsic attribute OperatorFunction(name: Str&);

        [IntrinsicType("Layout")]
        public trait Layout;
        [IntrinsicType("Sized")]
        public trait Sized : Layout;
        [IntrinsicType("Managed")]
        public trait Managed : Layout;

        [IntrinsicType("UInt8")]
        public struct uint8 { [IntrinsicFunction("UInt8.<u8>")] public literal u8<v: int>; }
        [IntrinsicType("Int8")]
        public struct int8 { [IntrinsicFunction("Int8.<i8>")] public literal i8<v: int>; }
        [IntrinsicType("Int32")]
        public struct Int32 { [IntrinsicFunction("Int32.<i32>")] public literal i32<v: int>; }
        [IntrinsicType("NUInt")]
        public struct nuint { [IntrinsicFunction("NUInt.<nu>")] public literal nu<v: int>; }

        public trait Arrow<TReturn>
        {
            [OperatorFunction("IndirectMemberAccess")]
            func Arrow(this&) -> TReturn;
        }

        public trait Deref<TReturn>
        {
            [OperatorFunction("Dereference")]
            func Deref(this&) -> TReturn;
        }

        [IntrinsicType("Metadata")]
        public struct Metadata<T> where T : ?Sized, ?Managed;

        [IntrinsicType("Reference")]
        public struct Reference<T> : Arrow<T&>, Deref<T&> where T : ?Sized, !Managed
        {
            raw: nuint;
            metadata: Metadata<T>;

            [IntrinsicFunction("Reference.Deref()")]
            func Deref.Deref(this&) -> T&;

            [IntrinsicFunction("Reference.Arrow()")]
            func Arrow.Arrow(this&) -> T&;
        }

        [IntrinsicType("MutableReference")]
        public struct MutReference<T> : Arrow<T mut&>, Deref<T mut&> where T : ?Sized, !Managed
        {
            raw: nuint;
            metadata: Metadata<T>;

            [IntrinsicFunction("MutableReference.Deref()")]
            func Deref.Deref(this&) -> T mut&;

            [IntrinsicFunction("MutableReference.Arrow()")]
            func Arrow.Arrow(this&) -> T mut&;
        }

        [IntrinsicType("Slice")]
        public struct Slice<T, D : int = 1>;

        [IntrinsicType("Str")]
        public struct Str
        {
            data: uint8[];
        }

        [IntrinsicType("Pointer")]
        public struct Pointer<T> where T : ?Sized, ?Managed
        {
            addr: nuint;
            metadata: Metadata<T>;
        }

        public trait AddressOf<TReturn>
        {
            [OperatorFunction("AddressOf")]
            func AddressOf(this&) -> TReturn;
        }

        public trait AddressOfMut<TReturn>
        {
            [OperatorFunction("AddressOfMut")]
            func AddressOf(this mut&) -> TReturn;
        }

        [IntrinsicType("Struct")]
        public unsealed struct Struct : AddressOf<self&>, AddressOfMut<self mut&>
        {
            [IntrinsicFunction("Struct.AddressOf()")]
            func AddressOf.AddressOf(this&) -> self&;

            [IntrinsicFunction("Struct.AddressOfMut()")]
            func AddressOfMut.AddressOf(this mut&) -> self mut&;
        }

        public trait Callable<TReturn, TParams...>
        {
            [OperatorFunction("Callable")]
            func Invoke(this&, args: TParams) -> TReturn;
        }

        [IntrinsicType("Function")]
        public struct Function<TReturn, TParams...> : Callable<TReturn, TParams...>
        {
            codeAddress: nuint;
            [IntrinsicFunction("Function.Invoke(TParams...)")]
            func Callable.Invoke(this&, args: TParams) -> TReturn;
        }

        public closed struct Base
        {
            public id: Int32;
        }

        public closed struct MiddleA : Base
        {
            public a: Int32;
        }

        public closed struct MiddleB : Base
        {
            public b: Int32;
        }

        public struct Derived : MiddleA, MiddleB
        {
            public d: Int32;
        }
        """;

    [Fact]
    public void ContiguousBase_ThinReference_Succeeds()
    {
        var source = PreludeAndHierarchy + """
            public func Test(d: Derived&) -> MiddleA&
            {
                let refA: MiddleA& = d;
                return refA;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void SplitBase_ThinReference_FailsWithMH0555()
    {
        var source = PreludeAndHierarchy + """
            public func Test(d: Derived&) -> ()
            {
                let refB: MiddleB& = d;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0555" && d.Message.Contains("MiddleB"));
    }

    [Fact]
    public void SplitBase_DynReference_Succeeds()
    {
        var source = PreludeAndHierarchy + """
            public func Test(d: Derived&) -> dyn MiddleB&
            {
                let refB: dyn MiddleB& = d;
                return refB;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void SplitBase_MethodArgument_ThinFailsMH0555_DynSucceeds()
    {
        var thinSource = PreludeAndHierarchy + """
            public func ConsumeThin(b: MiddleB&) -> () {}

            public func Test(d: Derived&) -> ()
            {
                ConsumeThin(d);
            }
            """;

        var thinComp = Compilation.FromSource(thinSource);
        Assert.True(thinComp.HasErrors);
        Assert.Contains(thinComp.Diagnostics, d => d.Code == "MH0555");

        var dynSource = PreludeAndHierarchy + """
            public func ConsumeDyn(b: dyn MiddleB&) -> () {}

            public func Test(d: Derived&) -> ()
            {
                ConsumeDyn(d);
            }
            """;

        var dynComp = Compilation.FromSource(dynSource);
        Assert.False(dynComp.HasErrors, string.Join("\n", dynComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void SplitBase_AsCast_ThinFailsMH0555_DynSucceeds()
    {
        var thinSource = PreludeAndHierarchy + """
            public func Test(d: Derived&) -> ()
            {
                let b = d as MiddleB&;
            }
            """;

        var thinComp = Compilation.FromSource(thinSource);
        Assert.True(thinComp.HasErrors);
        Assert.Contains(thinComp.Diagnostics, d => d.Code == "MH0555");

        var dynSource = PreludeAndHierarchy + """
            public func Test(d: Derived&) -> ()
            {
                let b = d as dyn MiddleB&;
            }
            """;

        var dynComp = Compilation.FromSource(dynSource);
        Assert.False(dynComp.HasErrors, string.Join("\n", dynComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void TraitIndirection_WithoutDyn_Succeeds_WhileDynOnUnsized_ReportsMH0583()
    {
        var unsizedWithDynSource = PreludeAndHierarchy + """
            public trait IGreetable
            {
                func Greet(this&) -> Int32;
            }

            public func TestDynOnTrait(ok: IGreetable&, badRef: dyn IGreetable&) -> Int32
            {
                let badLocalAlias: dyn &IGreetable = *ok;
                return ok->Greet();
            }
            """;

        var badComp = Compilation.FromSource(unsizedWithDynSource);
        Assert.True(badComp.HasErrors);
        Assert.Equal(2, badComp.Diagnostics.Count(d => d.Code == "MH0583"));

        var bareValComp = Compilation.FromSource(PreludeAndHierarchy + """
            public trait IGreetable
            {
                func Greet(this&) -> Int32;
            }

            public func BadBare(g: IGreetable) -> Int32 { return 0; }
            """);
        Assert.Contains(bareValComp.Diagnostics, d => d.Code == "MH0580");

        var traitIndirectionSource = PreludeAndHierarchy + """
            public trait IGreetable
            {
                func Greet(this&) -> Int32;
            }

            public struct Greeter : IGreetable
            {
                public func Greet(this&) -> Int32 { return 42; }
            }

            public func TestLocalAlias(g: Greeter) -> Int32
            {
                let localAlias: &Greeter = g;
                return localAlias.Greet();
            }

            public func TestRef(g: IGreetable&) -> Int32
            {
                return g->Greet();
            }

            public func TestRefDeref(g: IGreetable&) -> Int32
            {
                return (*g).Greet();
            }
            """;

        var comp = Compilation.FromSource(traitIndirectionSource);
        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var greetableSym = comp.Context.TypeSymbols.First(t => t.Name.Text == "IGreetable");
        var greeterTypeSym = comp.Context.TypeSymbols.First(t => t.Name.Text == "Greeter");
        var testAliasSym = comp.Context.FunctionSymbols.First(f => f.Name.Text == "TestLocalAlias");
        var localAlias = Assert.Single(testAliasSym.LocalVariables, v => v.Name.Text == "localAlias");
        var aliasType = Assert.IsType<AliasSemanticType>(localAlias.Type.SpecialType);
        Assert.Equal(ResolutionContext.FindHandleInScope(greeterTypeSym), aliasType.TargetType.Handle);

        var testRefSym = comp.Context.FunctionSymbols.First(f => f.Name.Text == "TestRef");
        var paramRef = comp.Context.GetParameterSymbol(testRefSym.Parameters[0])!;
        var refType = Assert.IsType<ReferenceSemanticType>(paramRef.Type.SpecialType);
        Assert.Equal(ResolutionContext.FindHandleInScope(greetableSym), refType.ElementType.Handle);

        // Verify struct base type is trait bound, NOT dyn
        var greeterSym = comp.Context.TypeSymbols.First(t => t.Name.Text == "Greeter");
        var ifaceBase = greeterSym.BaseTypes.First(b => b.Handle == ResolutionContext.FindHandleInScope(greetableSym));
        Assert.False(ifaceBase.SpecialType is DynSemanticType);
    }

    [Fact]
    public void GenericConstraint_Trait_RemainsStaticTraitBound()
    {
        var source = PreludeAndHierarchy + """
            public trait IWorker
            {
                func Work(this&) -> Int32;
            }

            public func Execute<T>(item: T) -> Int32 where T : IWorker
            {
                return 1;
            }
            """;

        var comp = Compilation.FromSource(source);
        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var executeFn = comp.Context.FunctionSymbols.First(f => f.Name.Text == "Execute");
        var tParam = comp.Context.GenericParameterSymbols[executeFn.GenericParameters[0].RowIndex];
        Assert.Single(tParam.Constraints);
        Assert.False(tParam.Constraints[0].SpecialType is DynSemanticType);
    }
}
