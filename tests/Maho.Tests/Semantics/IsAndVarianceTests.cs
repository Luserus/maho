using System.Linq;
using EishoCodec;
using Maho.Lowering;
using Maho.Resolution;
using Maho.Syntax;

namespace Maho.Tests;

public sealed class IsAndVarianceTests
{
    private const string Prelude = """
        intrinsic attribute IntrinsicType(name: Str&);
        intrinsic attribute IntrinsicFunction(signature: Str&);
        intrinsic attribute OperatorFunction(name: Str&);

        [IntrinsicType("Layout")]
        public trait Layout;
        [IntrinsicType("Sized")]
        public trait Sized : Layout;
        [IntrinsicType("Unsized")]
        public trait Unsized : Layout;
        [IntrinsicType("Unmanaged")]
        public trait Unmanaged : Layout;
        [IntrinsicType("Copy")]
        public trait Copy;

        [IntrinsicType("UInt8")]
        public struct uint8;
        [IntrinsicType("Bool")]
        public struct bool;
        [IntrinsicType("Int32")]
        public struct int32 { [IntrinsicFunction("Int32.<i32>")] public literal i32<v: int>; }
        [IntrinsicType("NUInt")]
        public struct nuint { [IntrinsicFunction("NUInt.<nu>")] public literal nu<v: int>; }
        [IntrinsicType("Tuple")]
        public struct Tuple<TArgs...>;
        [IntrinsicType("Slice")]
        public struct Slice<T, D : int = 1>;

        [IntrinsicType("Str")]
        public struct Str
        {
            data: uint8[];
            [IntrinsicFunction("Str.<s>")]
            public literal s<v: str> -> Str&'static;
        }

        [IntrinsicType("Metadata")]
        public struct Metadata<T> where T : Layout;

        [IntrinsicType("Reference")]
        public struct Reference<out T> where T : Layout, Unmanaged
        {
            raw: nuint;
            metadata: Metadata<T>;
        }

        [IntrinsicType("MutableReference")]
        public struct MutReference<T> where T : Layout, Unmanaged
        {
            raw: nuint;
            metadata: Metadata<T>;
        }

        [IntrinsicType("Struct")]
        public struct Struct;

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
        """;

    [Fact]
    public void Variance_DefaultInvariant_RejectsGenericSubtyping()
    {
        var comp = Compilation.FromSource(Prelude + """
            public trait Base;
            public trait Derived : Base;
            public struct InvariantBox<T> where T : Layout;

            public func Test(d: InvariantBox<Derived>) -> ()
            {
                let b: InvariantBox<Base> = d;
                let _ = b;
            }
            """);

        Assert.True(comp.HasErrors);
    }

    [Fact]
    public void Variance_OutCovariantAndInContravariant_RespectDirectionAndMetadata()
    {
        var comp = Compilation.FromSource(Prelude + """
            public trait Base;
            public trait Derived : Base;
            public struct Producer<out T> where T : Layout;
            public struct Consumer<in T> where T : Layout;

            public func Test(p: Producer<Derived>, c: Consumer<Base>) -> ()
            {
                let p2: Producer<Base> = p;
                let c2: Consumer<Derived> = c;
                let _ = p2;
                let _ = c2;
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var lowered = Lowerer.Lower(comp, EishoEmitOptions.AotJit);
        var reader = new EishoReader(lowered.MetadataBytes);
        bool sawCovariant = false;
        bool sawContravariant = false;
        for (int i = 0; i < reader.GenericParamDefs.Length; i++)
        {
            var flags = reader.GenericParamDefs[i].ExtraFlags;
            if (flags.HasFlag(GenericParamExtraFlags.Covariant)) sawCovariant = true;
            if (flags.HasFlag(GenericParamExtraFlags.Contravariant)) sawContravariant = true;
        }
        Assert.True(sawCovariant);
        Assert.True(sawContravariant);
    }

    [Fact]
    public void Variance_CovariantMutRef_StillInvariant()
    {
        var comp = Compilation.FromSource(Prelude + """
            public trait Base;
            public trait Derived : Base;
            public struct Box<out T> where T : Layout, Unmanaged;

            public func Replace(b: Box<Base> mut&) -> () { let _ = b; }

            public func Test(d: Box<Derived> mut&) -> ()
            {
                Replace(d);
            }
            """);

        Assert.True(comp.HasErrors);
    }

    [Fact]
    public void Variance_CovariantValueStructs_RejectedForAbiMismatch()
    {
        var comp = Compilation.FromSource(Prelude + """
            public struct A { public x: int32; }
            public struct B { public x: int32; public y: int32; }
            public struct Box<out T> where T : Layout, Unmanaged;

            public func Test(a: Box<A>) -> ()
            {
                let b: Box<B> = a;
                let _ = b;
            }
            """);

        Assert.True(comp.HasErrors);
    }

    [Fact]
    public void IsExpression_DisjointConcreteWarns_GenericDoesNotWarn()
    {
        var comp = Compilation.FromSource(Prelude + """
            public func Concrete(x: int32) -> bool
            {
                return x is bool;
            }

            public func Generic<T, U>(x: T) -> bool
            {
                return x is U;
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var mh3008 = comp.Diagnostics.Where(d => d.Code == "MH3008").ToList();
        Assert.Single(mh3008);
        Assert.Contains("never", mh3008[0].Message);
    }

    [Fact]
    public void IsExpression_TraitCheckAndBindings_ThinVsFat()
    {
        var comp = Compilation.FromSource(Prelude + """
            public trait Animal;
            public trait Pet : Animal;
            public struct Dog : Pet;

            public func CheckTrait(a: Animal&) -> bool
            {
                return a is Pet;
            }

            public func BindThinAndFat(a: Animal&) -> ()
            {
                if (a is Dog& thinDog)
                {
                    let _ = thinDog;
                }
                if (a is dyn Dog& fatDog)
                {
                    let _ = fatDog;
                }
                if (a is Pet p)
                {
                    let _ = p;
                }
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.DoesNotContain(comp.Diagnostics, d => d.Code == "MH3008");

        var fn = Assert.Single(comp.Context!.MethodSymbols.Cast<Symbol>().Concat(comp.Context.FunctionSymbols), f => f.Name.Text == "BindThinAndFat");
        var bindFn = Assert.IsType<FunctionSymbol>(fn);
        var thinVar = Assert.Single(bindFn.LocalVariables, v => v.Name.Text == "thinDog");
        var fatVar = Assert.Single(bindFn.LocalVariables, v => v.Name.Text == "fatDog");
        var petVar = Assert.Single(bindFn.LocalVariables, v => v.Name.Text == "p");

        var thinRef = Assert.IsType<ReferenceSemanticType>(thinVar.Type.SpecialType);
        Assert.False(thinRef.ElementType.SpecialType is DynSemanticType);

        var fatRef = Assert.IsType<ReferenceSemanticType>(fatVar.Type.SpecialType);
        Assert.IsType<DynSemanticType>(fatRef.ElementType.SpecialType);

        var petRef = Assert.IsType<ReferenceSemanticType>(petVar.Type.SpecialType);
        Assert.IsType<DynSemanticType>(petRef.ElementType.SpecialType);

        var lowered = Lowerer.Lower(comp, EishoEmitOptions.AotJit, emitIlText: true);
        Assert.NotNull(lowered.IlText);
        Assert.Contains("cast.is_type", lowered.IlText!);
        Assert.Contains("cast.downcast", lowered.IlText!);
    }

    [Fact]
    public void IsExpression_MultipleMetadataFields_ReportsMH0580()
    {
        var comp = Compilation.FromSource(Prelude + """
            public trait Base;
            public trait Derived : Base;
            public struct Ambiguous<T, U> where T : Layout where U : Layout
            {
                public m1: Metadata<T>;
                public m2: Metadata<U>;
            }

            public func Test(x: Ambiguous<Base, Derived>) -> bool
            {
                return x is Derived;
            }
            """);

        Assert.True(comp.HasErrors);
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH0580");
    }

    [Fact]
    public void IsExpression_MetadataItself_IsStaticNotDynamic()
    {
        var comp = Compilation.FromSource(Prelude + """
            public trait Base;
            public trait Derived : Base;

            public func Test(m: Metadata<Base>) -> bool
            {
                return m is Derived&;
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH3008");
    }

    [Fact]
    public void VarianceValidation_OutInInputAndInInOutput_ReportsMH0591()
    {
        var comp = Compilation.FromSource(Prelude + """
            public trait BadOut<out T> where T : Layout
            {
                func Take(this&, item: T) -> ();
            }

            public trait BadIn<in T> where T : Layout
            {
                func Give(this&) -> T&;
            }
            """);

        Assert.True(comp.HasErrors);
        Assert.Equal(2, comp.Diagnostics.Count(d => d.Code == "MH0591"));
    }

    [Fact]
    public void VarianceValidation_BoxAndReferencePattern_Allowed()
    {
        var comp = Compilation.FromSource(Prelude + """
            public struct SafeRef<out T> where T : Layout, Unmanaged
            {
                raw: nuint;
                metadata: Metadata<T>;

                public unsafeonly func SetMeta(this mut&, m: Metadata<T>) -> () { let _ = m; }
                public func Get(this&) -> T& => unsafe { *(this.raw as T*) };
            }

            public struct SafeBox<out T> where T : Layout, Unmanaged
            {
                internal ptr: T mut&;

                public func Get(this&) -> T& => this.ptr;
                public func GetMut(this mut&) -> T mut& => this.ptr;
            }
            """);

        Assert.DoesNotContain(comp.Diagnostics, d => d.Code == "MH0591");
    }

    [Fact]
    public void IsExpression_CustomMetadataCarrier_ExtractsMetadataFieldInIl()
    {
        var comp = Compilation.FromSource(Prelude + """
            public trait Base;
            public trait Derived : Base;

            public struct CustomHandle<T> where T : Layout
            {
                public offset: nuint;
                public meta: Metadata<T>;
            }

            public func Check(h: CustomHandle<Base>) -> bool
            {
                return h is Derived;
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var lowered = Lowerer.Lower(comp, EishoEmitOptions.AotJit, emitIlText: true);
        Assert.NotNull(lowered.IlText);
        Assert.True(lowered.IlText!.Contains("FieldDef#") || lowered.IlText.Contains(".meta"), lowered.IlText);
        Assert.Contains("cast.is_type", lowered.IlText);
    }

    [Fact]
    public void TypeInfo_ExtensionsAndStaticOf_CompileWithoutConflict()
    {
        var comp = Compilation.FromSource(Prelude + """
            [IntrinsicType("Object")]
            public unsealed class Object;
            [IntrinsicType("Class")]
            public unsealed class Class : Object;
            [IntrinsicType("Managed")]
            public trait Managed : Layout;

            [IntrinsicType("TypeInfo")]
            public struct TypeInfo
            {
                public Id: nuint;
                public Size: nuint;
                public Align: nuint;
                public DropFn: nuint;

                [IntrinsicFunction("TypeInfo.Of()")]
                public func Of<T>() -> TypeInfo where T : Layout;
            }

            public extension<T> T where T : Layout, Struct, Unmanaged
            {
                [IntrinsicFunction("TypeInfo.GetTypeInfo()")]
                public func GetTypeInfo(this&) -> TypeInfo;
            }

            public extension<T> T where T : Layout, Struct, Managed
            {
                [IntrinsicFunction("TypeInfo.GetTypeInfo()")]
                public func GetTypeInfo(ref this) -> TypeInfo;
            }

            public extension<T> T where T : Class
            {
                [IntrinsicFunction("TypeInfo.GetTypeInfo()")]
                public func GetTypeInfo(this) -> TypeInfo;
            }

            public extension Object
            {
                [IntrinsicFunction("TypeInfo.GetTypeInfo()")]
                public func GetTypeInfo(this) -> TypeInfo;
            }

            public struct Plain { public x: int32; }

            public func Test(p: Plain&, o: Object) -> TypeInfo
            {
                let _a = TypeInfo.Of::<Plain>();
                let _b = o.GetTypeInfo();
                return p.GetTypeInfo();
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }
}
