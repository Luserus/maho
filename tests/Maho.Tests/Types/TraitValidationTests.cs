using System.Linq;
using Maho.Diagnostics;
using Maho.Resolution;
using Maho.Syntax;
using Xunit;

namespace Maho.Tests;

public sealed class TraitValidationTests
{
    private const string StdPrelude = """
        [IntrinsicType("Layout")] public trait Layout;
        [IntrinsicType("Sized")] public trait Sized : Layout;
        [IntrinsicType("Managed")] public trait Managed : Layout;

        intrinsic attribute IntrinsicType(name: Str&);
        intrinsic attribute IntrinsicFunction(signature: Str&);
        intrinsic attribute OperatorFunction(name: Str&);

        [IntrinsicType("UInt8")] public struct UInt8;
        [IntrinsicType("Int8")] public struct Int8;
        [IntrinsicType("Int32")] public struct Int32;
        [IntrinsicType("Int64")] public struct Int64;
        [IntrinsicType("NUInt")] public struct NUInt;
        [IntrinsicType("Bool")] public struct Bool;

        [IntrinsicType("Slice")] public struct Slice<T, D : int = 1>;
        [IntrinsicType("Metadata")] public struct Metadata<T> where T : ?Sized, ?Managed;

        public trait Arrow<TReturn>
        {
            [OperatorFunction("IndirectMemberAccess")]
            func Arrow(this&) -> TReturn;
        }

        [IntrinsicType("Reference")]
        public struct Reference<T> : Arrow<T&> where T : ?Sized, !Managed
        {
            raw: NUInt;
            metadata: Metadata<T>;

            [IntrinsicFunction("Reference.Arrow()")]
            func Arrow.Arrow(this&) -> T&;
        }

        [IntrinsicType("MutableReference")]
        public struct MutReference<T> : Arrow<T mut&> where T : ?Sized, !Managed
        {
            raw: NUInt;
            metadata: Metadata<T>;

            [IntrinsicFunction("MutableReference.Arrow()")]
            func Arrow.Arrow(this&) -> T mut&;
        }

        [IntrinsicType("Str")]
        public struct Str { data: UInt8[]; }

        [IntrinsicType("Pointer")]
        public struct Pointer<T> where T : ?Sized, ?Managed { addr: NUInt; metadata: Metadata<T>; }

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
            codeAddress: NUInt;
            [IntrinsicFunction("Function.Invoke(TParams...)")]
            func Callable.Invoke(this&, args: TParams) -> TReturn;
        }
        """;

    [Fact]
    public void UnimplementedAbstractMethod_EmitsMH0550()
    {
        var compilation = Compilation.FromSource("""
            public trait IFoo
            {
                func Bar();
            }

            public struct MyStruct : IFoo;
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0550");
        Assert.Contains("'MyStruct' does not implement trait member 'IFoo.Bar'", diag.Message);
    }

    [Fact]
    public void MultipleUnimplementedMethods_EmitsMH0550ForEach()
    {
        var compilation = Compilation.FromSource("""
            public trait IFoo
            {
                func First();
                func Second();
            }

            public struct MyStruct : IFoo;
            """);

        Assert.True(compilation.HasErrors);
        var diags = compilation.Diagnostics.Where(d => d.Code == "MH0550").ToList();
        Assert.Equal(2, diags.Count);
        Assert.Contains(diags, d => d.Message.Contains("IFoo.First"));
        Assert.Contains(diags, d => d.Message.Contains("IFoo.Second"));
    }

    [Fact]
    public void DefaultTraitMethod_WithBlockOrLambda_DoesNotEmitMH0550()
    {
        var compilation = Compilation.FromSource("""
            public struct Int32;

            public trait IFoo
            {
                func MethodWithBlock()
                {
                }

                func MethodWithLambda() => 42;
            }

            public struct MyStruct : IFoo;
            """);

        var diags = compilation.Diagnostics.Where(d => d.Code == "MH0550").ToList();
        Assert.Empty(diags);
    }

    [Fact]
    public void ExplicitTraitMethod_SatisfiesTrait()
    {
        var compilation = Compilation.FromSource("""
            public trait IFoo
            {
                func Bar();
            }

            public struct MyStruct : IFoo
            {
                func IFoo.Bar()
                {
                }
            }
            """);

        var diags = compilation.Diagnostics.Where(d => d.Code == "MH0550").ToList();
        Assert.Empty(diags);
    }

    [Fact]
    public void ImplicitPublicMethod_SatisfiesTrait()
    {
        var compilation = Compilation.FromSource("""
            public trait IFoo
            {
                func Bar();
            }

            public struct MyStruct : IFoo
            {
                public func Bar()
                {
                }
            }
            """);

        var diags = compilation.Diagnostics.Where(d => d.Code == "MH0550").ToList();
        Assert.Empty(diags);
    }

    [Fact]
    public void MethodSignatureMismatch_ParamType_EmitsMH0550()
    {
        var compilation = Compilation.FromSource("""
            public struct Int32;
            public struct Str;

            public trait IFoo
            {
                func Bar(x: Int32) -> Int32;
            }

            public struct MyStruct : IFoo
            {
                public func Bar(x: Str) -> Int32
                {
                    return 0;
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0550");
        Assert.Contains("IFoo.Bar", diag.Message);
    }

    [Fact]
    public void StaticTraitMethod_RequiresStaticImplementation()
    {
        var compilation = Compilation.FromSource("""
            public trait IFoo
            {
                func Bar();
            }

            public struct InstanceStruct : IFoo
            {
                public func Bar(&this)
                {
                }
            }

            public struct StaticStruct : IFoo
            {
                public func Bar()
                {
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diags = compilation.Diagnostics.Where(d => d.Code == "MH0550").ToList();
        var diag = Assert.Single(diags);
        Assert.Contains("InstanceStruct", diag.Message);
        Assert.DoesNotContain("StaticStruct", diag.Message);
    }

    [Fact]
    public void GenericTrait_SubstitutedSignature_SatisfiesTrait()
    {
        var compilation = Compilation.FromSource("""
            public struct Int32;

            public trait IFoo<T>
            {
                func Bar(x: T);
            }

            public struct MyStruct : IFoo<Int32>
            {
                public func Bar(x: Int32)
                {
                }
            }
            """);

        var diags = compilation.Diagnostics.Where(d => d.Code == "MH0550").ToList();
        Assert.Empty(diags);
    }

    [Fact]
    public void GenericTrait_SubstitutedSignatureMismatch_EmitsMH0550()
    {
        var compilation = Compilation.FromSource("""
            public struct Int32;
            public struct Str;

            public trait IFoo<T>
            {
                func Bar(x: T);
            }

            public struct MyStruct : IFoo<Int32>
            {
                public func Bar(x: Str)
                {
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0550");
        Assert.Contains("IFoo.Bar", diag.Message);
    }

    [Fact]
    public void TransitiveTraitInheritance_RequiresAllAbstractMembers()
    {
        var compilation = Compilation.FromSource("""
            public trait IBase
            {
                func A();
            }

            public trait IDerived : IBase
            {
                func B();
            }

            public struct PartialStruct : IDerived
            {
                public func B()
                {
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0550");
        Assert.Contains("IBase.A", diag.Message);
    }

    [Fact]
    public void BaseStructImplementation_SatisfiesTraitOnDerived()
    {
        var compilation = Compilation.FromSource("""
            public trait IFoo
            {
                func Bar();
            }

            public struct Base
            {
                public func Bar()
                {
                }
            }

            public struct Derived : Base, IFoo;
            """);

        var diags = compilation.Diagnostics.Where(d => d.Code == "MH0550").ToList();
        Assert.Empty(diags);
    }

    [Fact]
    public void TraitType_InheritingAnotherTrait_DoesNotRequireImplementingAbstractMembers()
    {
        var compilation = Compilation.FromSource("""
            public trait IBase
            {
                func A();
            }

            public trait IDerived : IBase
            {
                func B();
            }
            """);

        var diags = compilation.Diagnostics.Where(d => d.Code == "MH0550").ToList();
        Assert.Empty(diags);
    }

    [Fact]
    public void UnimplementedTraitProperty_EmitsMH0550()
    {
        var compilation = Compilation.FromSource("""
            public struct Int32;

            public trait IFoo
            {
                public Value: Int32 { get; set; }
            }

            public struct MyStruct : IFoo;
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0550");
        Assert.Contains("'MyStruct' does not implement trait member 'IFoo.Value'", diag.Message);
    }

    [Fact]
    public void AutoProperty_SatisfiesTraitProperty()
    {
        var compilation = Compilation.FromSource("""
            public struct Int32;

            public trait IFoo
            {
                public Value: Int32 { get; set; }
            }

            public struct MyStruct : IFoo
            {
                public Value: Int32 { get; set; }
            }
            """);

        var diags = compilation.Diagnostics.Where(d => d.Code == "MH0550").ToList();
        Assert.Empty(diags);
    }

    [Fact]
    public void CustomPropertyAccessors_SatisfiesTraitProperty()
    {
        var compilation = Compilation.FromSource("""
            public struct Int32;

            public trait IFoo
            {
                public Value: Int32 { get; set; }
            }

            public struct MyStruct : IFoo
            {
                _v: Int32;
                public Value: Int32 {
                    get => _v;
                    set => _v = value;
                }
            }
            """);

        var diags = compilation.Diagnostics.Where(d => d.Code == "MH0550").ToList();
        Assert.Empty(diags);
    }

    [Fact]
    public void ExplicitTraitProperty_SatisfiesTraitProperty()
    {
        var compilation = Compilation.FromSource("""
            public struct Int32;

            public trait IFoo
            {
                public Value: Int32 { get; set; }
            }

            public struct MyStruct : IFoo
            {
                _v: Int32;
                public IFoo.Value: Int32 {
                    get => _v;
                    set => _v = value;
                }
            }
            """);

        var diags = compilation.Diagnostics.Where(d => d.Code == "MH0550").ToList();
        Assert.Empty(diags);
    }

    [Fact]
    public void PropertyMissingSetter_EmitsMH0550()
    {
        var compilation = Compilation.FromSource("""
            public struct Int32;

            public trait IFoo
            {
                public Value: Int32 { get; set; }
            }

            public struct MyStruct : IFoo
            {
                public Value: Int32 { get; }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0550");
        Assert.Contains("IFoo.Value", diag.Message);
    }

    [Fact]
    public void ReadOnlyTraitProperty_SatisfiedByGetterOnly_OrGetSet()
    {
        var compilation = Compilation.FromSource("""
            public struct Int32;

            public trait IFoo
            {
                public Value: Int32 { get; }
            }

            public struct S1 : IFoo
            {
                public Value: Int32 { get; }
            }

            public struct S2 : IFoo
            {
                public Value: Int32 { get; set; }
            }
            """);

        var diags = compilation.Diagnostics.Where(d => d.Code == "MH0550").ToList();
        Assert.Empty(diags);
    }

    [Fact]
    public void DefaultComputedTraitProperty_NotRequiredInImplementingType()
    {
        var compilation = Compilation.FromSource("""
            public struct Int32;

            public trait IFoo
            {
                public Value: Int32 { get => 42; }
            }

            public struct MyStruct : IFoo;
            """);

        var diags = compilation.Diagnostics.Where(d => d.Code == "MH0550").ToList();
        Assert.Empty(diags);
    }

    [Fact]
    public void PropertyThisAndValue_ResolveCleanlyInCustomSetters()
    {
        var compilation = Compilation.FromSource(StdPrelude + """
            public struct Container
            {
                public field: Int32;

                public Prop: Int32 {
                    get { return this.field; }
                    set { this.field = value; }
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }
}

