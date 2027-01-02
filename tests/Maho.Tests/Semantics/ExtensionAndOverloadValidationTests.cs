namespace Maho.Tests;

public sealed class ExtensionAndOverloadValidationTests
{
    private const string Prelude = CompilerTestBed.FullPrelude;

    [Fact]
    public void SpecializedExtension_MethodCallable()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct MyList<T> { public len: int32; }

            public extension MyList<int32>
            {
                public func SumElements(this&) -> int32
                {
                    return this->len;
                }
            }

            public func Main() -> int32
            {
                let list: MyList<int32> = default;
                return list.SumElements();
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void GenericExtension_MethodCallableOnAnyTypeArg()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Container<T> { public count: int32; }

            public extension<T> Container<T>
            {
                public func GetCount(this&) -> int32
                {
                    return this->count;
                }
            }

            public func Main() -> int32
            {
                let c: Container<int32> = default;
                return c.GetCount();
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void ConstrainedGenericExtension_SatisfyingConstraint_Succeeds()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public trait Printable { func Print(this&) -> (); }

            public struct Item : Printable
            {
                public func Print(this&) -> () { }
            }

            public struct Wrapper<T> { }

            public extension<T> Wrapper<T> where T : Printable
            {
                public func Display(this&) -> int32 { return 42; }
            }

            public func Main() -> int32
            {
                let w: Wrapper<Item>;
                return w.Display();
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void ConstrainedGenericExtension_ViolatingConstraint_ReportsMemberNotFound()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public trait Printable { func Print(this&) -> (); }

            public struct Plain { }

            public struct Wrapper<T> { }

            public extension<T> Wrapper<T> where T : Printable
            {
                public func Display(this&) -> int32 { return 42; }
            }

            public func Main() -> int32
            {
                let w: Wrapper<Plain>;
                return w.Display();
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2014");
    }

    [Fact]
    public void PartiallySpecializedExtension_Succeeds()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Pair<T, U> { }

            public extension<T> Pair<T, int32>
            {
                public func IntSecond(this&) -> int32 { return 100; }
            }

            public func Main() -> int32
            {
                let p: Pair<bool, int32>;
                return p.IntSecond();
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void StaticExtensionMethod_VisibleOnTypeItself()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Point { public x: int32; public y: int32; }

            public extension Point
            {
                public func Zero() -> int32 { return 0; }
            }

            public func Main() -> int32
            {
                return Point.Zero();
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void ExtensionImplementsTrait_SatisfiesContract()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public trait Identifiable { func Id(this&) -> int32; }

            public struct Entity { public id: int32; }

            public extension Entity : Identifiable
            {
                public func Id(this&) -> int32 { return this->id; }
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void ExtensionDeclaresField_ReportsMH0170()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Foo { }

            public extension Foo
            {
                public extra: int32;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0170");
    }

    [Fact]
    public void ExtensionSpecifiesBaseStruct_ReportsMH0171()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct BaseStruct { }

            public struct Foo { }

            public extension Foo : BaseStruct
            {
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0171");
    }

    [Fact]
    public void TwoDimensionalEncapsulation_ExtField_AccessibleInExtension()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Encapsulated
            {
                ext secret: int32;
            }

            public extension Encapsulated
            {
                public func GetSecret(this&) -> int32
                {
                    return this->secret;
                }
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void TwoDimensionalEncapsulation_ExtField_InaccessibleDirectlyOutside()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Encapsulated
            {
                ext secret: int32;
            }

            public struct Host
            {
                public func Test(e: Encapsulated) -> int32
                {
                    return e.secret;
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0520");
    }

    [Fact]
    public void TwoDimensionalEncapsulation_InternalExtField_AccessibleDirectlyInModule()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Encapsulated
            {
                internal ext data: int32;
            }

            public struct Host
            {
                public func Test(e: Encapsulated) -> int32
                {
                    return e.data;
                }
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void MethodOverload_SolelyByReceiver_ReportsMH0564()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Foo
            {
                public func Bar(this&) -> () { }
                public func Bar(this mut&) -> () { }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0564");
    }

    [Fact]
    public void MethodOverload_ValueAndAlias_InParams_ReportsMH0592()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Foo
            {
                public func Bar(x: int32) -> () { }
                public func Bar(x: *int32) -> () { }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0592");
    }

    [Fact]
    public void MethodOverload_ReferentMutability_DistinctTypes_Allowed()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Foo
            {
                public func Bar(x: int32&) -> () { }
                public func Bar(x: int32 mut&) -> () { }
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void MethodOverload_GenericOverload_IncludedAlongsideNonGenericOverloads()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public trait Numeric
            {
                func Value(this) -> int32;
            }

            public struct MyNum : Numeric
            {
                public v: int32;
                public func Value(this) -> int32 => this.v;
            }

            public struct Printer
            {
                public func Print(_x: bool) -> () { }
                public func Print<T>(_x: T) -> () where T : Numeric { }
                public func Print() -> () { }
            }

            public func Run(n: MyNum, b: bool) -> ()
            {
                Printer.Print(n);
                Printer.Print(b);
                Printer.Print();
            }
            """);

        Assert.Empty(compilation.Diagnostics);
    }

    [Fact]
    public void FunctionOverload_GenericOverload_IncludedAlongsideNonGenericOverloads()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Box { public v: int32; }

            public func Show(_x: bool) -> () { }
            public func Show<T>(_x: T) -> () { }
            public func Show() -> () { }

            public func Run(n: Box, b: bool) -> ()
            {
                Show(n);
                Show(b);
                Show();
            }
            """);

        Assert.Empty(compilation.Diagnostics);
    }

    [Fact]
    public void ExtensionMethod_UnqualifiedTargetMembers_ResolveWithoutThisPrefix()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Counter
            {
                public count: int32;
                secret: int32;

                public Doubled: int32 => this.count;
                public Value: int32 { get => this.count; set { this.count = value; } }
                public Ref<'a>: int32&'a { get(this&'a) => &this.count; }

                public func GetCount(this&) -> int32 => this.count;
                public func AddOne(this mut&) -> () { this.count = 1; }
            }

            public extension Counter
            {
                public func ReadAll(this&) -> int32
                {
                    let _r: int32& = Ref;
                    let _c: int32 = count;
                    let _d: int32 = Doubled;
                    return GetCount();
                }

                public func Update(this mut&, next: int32) -> ()
                {
                    Value = next;
                    AddOne();
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("; ", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var badStatic = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Vault { public secret: int32; }

            public extension Vault
            {
                public func PeekStatic() -> int32 => secret;
            }
            """);

        Assert.Contains(badStatic.Diagnostics, d => d.Code == "MH2019");
    }

    [Fact]
    public void DotTypeView_CallsTraitMethodOnValueAndReference()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public trait Measurable
            {
                func Measure(this&) -> int32;
            }

            public struct Item : Measurable
            {
                public value: int32;
                func Measurable.Measure(this&) -> int32 => this.value;
            }

            public func Run(item: Item, itemRef: Item&) -> int32
            {
                let _a: int32 = item.<Measurable>.Measure();
                let _b: int32 = itemRef.<Measurable>.Measure();
                let _c: int32 = (*itemRef as Measurable).Measure();
                return _a;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("; ", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void GenericParameterMemberLookup_InExtensionWithSameNameMethod_ResolvesTraitBound()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public unsealed trait MyEq<TOther> where TOther : ?Sized, !Managed
            {
                func Equals(this&, other: TOther&) -> bool;
            }

            public struct Wrapper<T> where T : Struct, Sized
            {
                public value: T;
            }

            public extension<T> Wrapper<T> : MyEq<Wrapper<T>>
                where T : Struct, Sized, MyEq<T>
            {
                public func Equals(this&, other: Wrapper<T>&) -> bool
                {
                    return this.value.Equals(&other.value);
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("; ", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void ExtModifier_OnMethodsAndProperties_EnforcesStrictPrivateAndAllowsExplicitExt()
    {
        var comp = Compilation.FromSource($$"""
            {{Prelude}}

            public struct SecretBox
            {
                private func Hidden() -> int32 => 1;
                private ext internal func ExtOnly() -> int32 => 2;
                private HiddenProp: int32 { get => 3; }
                private ext internal ExtProp: int32 { get => 4; }
            }

            public extension SecretBox
            {
                public func TryAll(this&) -> int32
                {
                    let a: int32 = this.Hidden();
                    let b: int32 = this.ExtOnly();
                    let c: int32 = this.HiddenProp;
                    let d: int32 = this.ExtProp;
                    return a + b + c + d;
                }
            }

            public func Caller(b: SecretBox&) -> int32
            {
                return b.ExtOnly() + b.ExtProp;
            }
            """);

        var errorCodes = comp.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.Contains(errorCodes, d => d.Message.Contains("Hidden", StringComparison.Ordinal));
        Assert.Contains(errorCodes, d => d.Message.Contains("HiddenProp", StringComparison.Ordinal));
        Assert.Contains(errorCodes, d => d.Message.Contains("ExtOnly", StringComparison.Ordinal));
        Assert.Contains(errorCodes, d => d.Message.Contains("ExtProp", StringComparison.Ordinal));
    }

    [Fact]
    public void UnboundedLiteralGenericParam_WarnsAtDeclaration_SilencedByWhereOrCast()
    {
        var comp = Compilation.FromSource($$"""
            {{Prelude}}

            public func Unbounded<N: int>() -> int8
            {
                let x: int8 = N;
                return x;
            }

            public func Bounded<N: int>() -> int8 where N >= -128 && N <= 127
            {
                let x: int8 = N;
                return x;
            }

            public func Casted<N: int>() -> int8
            {
                let x: int8 = N as int8;
                return x;
            }
            """);

        var mh3010 = comp.Diagnostics.Where(d => d.Code == "MH3010").ToList();
        Assert.Single(mh3010);
    }

    [Fact]
    public void BareNewWithoutParens_ReturnsMaybeUninitWithoutCallingCtor()
    {
        var comp = Compilation.FromSource($$"""
            {{Prelude}}

            [IntrinsicType("MaybeUninit")]
            public struct MaybeUninit<T> where T : Struct, Sized
            {
                internal value: T;
            }

            public struct UninitPair
            {
                public a: int32;
                public b: int32;
            }

            public func Make() -> MaybeUninit<UninitPair>
            {
                let x: MaybeUninit<UninitPair> = new UninitPair;
                return x;
            }
            """);

        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void AsyncConstructor_UsesStaticFutureReturn_AndRejectsSyncNew()
    {
        var comp = Compilation.FromSource($$"""
            {{Prelude}}

            public enum Poll<out T>
            {
                Ready(T),
                Pending
            }

            public struct Context { public tag: int32; }

            [IntrinsicType("Future")]
            public unsealed trait Future<out TOutput>
            {
                func Poll(this mut&, cx: Context mut&) -> Poll<TOutput>;
            }

            public unsealed noninherit trait AsyncConstructor<TReturn, TParams...> where TReturn : Future<()>
            {
                [OperatorFunction("AsyncConstructor")]
                func Init(this out&, params: TParams...) -> TReturn;
            }

            public struct ReadyUnitFuture : Future<()>
            {
                public dummy: int32;
                func Future.Poll(this mut&, cx: Context mut&) -> Poll<()>
                {
                    return Poll<()>.Ready(());
                }
            }

            public struct AsyncBox : AsyncConstructor<ReadyUnitFuture, int32>
            {
                public value: int32;

                func AsyncConstructor.Init(this out&, v: int32) -> ReadyUnitFuture
                {
                    this.value = v;
                    return new ReadyUnitFuture { dummy = 0 };
                }
            }

            public async func BuildOk() -> AsyncBox
            {
                return new await AsyncBox(7);
            }

            public func BuildSyncBad() -> AsyncBox
            {
                return new AsyncBox(7);
            }
            """);

        var errors = comp.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.DoesNotContain(errors, d => d.Span.Start > 0 && d.Message.Contains("ReadyUnitFuture", StringComparison.Ordinal));
        Assert.Single(errors, d => d.Message.Contains("no matching constructor", StringComparison.Ordinal) || d.Code == "MH0606");
    }
}
