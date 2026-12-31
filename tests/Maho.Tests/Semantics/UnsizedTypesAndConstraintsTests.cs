using System.Linq;
using Maho.Resolution;
using Maho.Syntax;
using Xunit;

namespace Maho.Tests.Semantics;

public sealed class UnsizedTypesAndConstraintsTests
{
    private const string Prelude = CompilerTestBed.FullPrelude;

    [Fact]
    public void Intrinsics_LayoutSizedUnsized_SliceArrayStr_And_LiteralsCollapseToRefStr()
    {
        var source = Prelude + """
            public attribute CustomTag(tag: Str&);

            public struct Packet
            {
                public header: int32;
                public payload: uint8[];
            }

            [CustomTag("v1")]
            public func Run() -> Str&
            {
                let literal = "hello";
                let named = nameof(Packet);
                return literal;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var ctx = compilation.Context!;
        Assert.True(ctx.DiscoveredIntrinsics.TryGet(KnownIntrinsics.Layout, out _));
        Assert.True(ctx.DiscoveredIntrinsics.TryGet(KnownIntrinsics.Sized, out _));
        Assert.True(ctx.DiscoveredIntrinsics.TryGet(KnownIntrinsics.Str, out var strH));
        Assert.False(TypeRef.Resolved(strH).IsSized(ctx));
        Assert.True(TypeRef.Reference(TypeRef.Resolved(strH)).IsSized(ctx));

        var runFn = Assert.Single(ctx.FunctionSymbols, f => f.Name.Text == "Run");
        var litVar = Assert.Single(runFn.LocalVariables, v => v.Name.Text == "literal");
        var namedVar = Assert.Single(runFn.LocalVariables, v => v.Name.Text == "named");

        var litRef = Assert.IsType<ReferenceSemanticType>(litVar.Type.SpecialType);
        Assert.Equal(strH, litRef.ElementType.Handle);
        var namedRef = Assert.IsType<ReferenceSemanticType>(namedVar.Type.SpecialType);
        Assert.Equal(strH, namedRef.ElementType.Handle);
    }

    [Fact]
    public void Attribute_WithBareUnsizedStrParameter_ReportsMH0541AndMH0580()
    {
        var intrinsicBadSource = """
            [IntrinsicType("Struct")]
            public struct Struct;
            [IntrinsicType("Layout")] public trait Layout;
            [IntrinsicType("Sized")] public trait Sized : Layout;
            [IntrinsicType("Managed")] public trait Managed : Layout;
            [IntrinsicType("UInt8")] public struct uint8;
            [IntrinsicType("Slice")] public struct Slice<T, D : int = 1>;
            [IntrinsicType("Str")] public struct Str { public data: uint8[]; [IntrinsicFunction("Str.<s>")] public literal s<v: str> -> Str&'static; }
            intrinsic attribute IntrinsicType(name: Str&);
            intrinsic attribute OperatorFunction(name: Str);
            """;

        var intrinsicComp = Compilation.FromSource(intrinsicBadSource);
        Assert.True(intrinsicComp.HasErrors);
        Assert.Contains(intrinsicComp.Diagnostics, d => d.Code == "MH0541");
        Assert.Contains(intrinsicComp.Diagnostics, d => d.Code == "MH0580");

        var userBadComp = Compilation.FromSource(Prelude + """
            public attribute BadTag(name: Str);
            """);
        Assert.True(userBadComp.HasErrors);
        Assert.Contains(userBadComp.Diagnostics, d => d.Code == "MH0580");
    }

    [Fact]
    public void PostfixBeforePrefix_And_GroupedType_Precedence_AndStatementDisambiguation()
    {
        var source = Prelude + """
            public trait MulOp { [OperatorFunction("Multiplication")] func Mul(this, r: Num) -> Num; }

            public struct Num : MulOp, BitwiseAnd<Num, Num>
            {
                public val: int32;
                func MulOp.Mul(this, r: Num) -> Num { return this; }
                func BitwiseAnd.BitwiseAnd(this, r: Num) -> Num { return this; }
            }

            public trait IGreetable
            {
                func Greet(this&) -> int32;
            }

            public union Choice { v0: int32, v1: bool }

            public struct PtrFields
            {
                public ptrToInt: (int32)*;
                public untaggedChoicePtr: (untagged Choice)*;
                public untaggedAnonUnionPtr: (untagged (int32 | bool))*;
            }

            public struct SliceOfInt { public data: (int32)[]; }
            public struct SliceOfIntRef { public data: (int32&)[]; }
            public struct SliceOfIfaceRef { public data: (IGreetable&)[]; }
            public struct SliceOfStrRef { public data: (Str&)[]; }

            public func AcceptRef(r: int32[]&, args: ((Str&)[])&, d: ((IGreetable&)[])&, grouped: ((int32&)[])&) -> ()
            {
                let localAlias: &int32[] = *r;
            }

            public func StatementsDisambiguation() -> Num
            {
                let a: Num = default;
                let b: Num = default;
                (a) * b;
                (a) & b;
                let ptr: (int32)* = default;
                let slicePtr: ((int32&)[])* = default;
                return (a) * b;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var ctx = compilation.Context!;
        var ptrSym = Assert.IsAssignableFrom<ProductTypeSymbol>(Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "PtrFields"));
        var ptrFields = ptrSym.Fields.Select(h => ctx.GetFieldSymbol(h)!).ToDictionary(f => f.Name.Text, f => f.Type);

        Assert.IsType<PointerSemanticType>(ptrFields["ptrToInt"].SpecialType);
        var uPtr = Assert.IsType<PointerSemanticType>(ptrFields["untaggedChoicePtr"].SpecialType);
        var untaggedChoice = Assert.IsType<UntaggedSemanticType>(uPtr.ElementType.SpecialType);
        var choiceSym = Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "Choice");
        Assert.Equal(ResolutionContext.FindHandleInScope(choiceSym), untaggedChoice.InnerType.Handle);

        var anonPtr = Assert.IsType<PointerSemanticType>(ptrFields["untaggedAnonUnionPtr"].SpecialType);
        var unionSem = Assert.IsType<UnionSemanticType>(anonPtr.ElementType.SpecialType);
        Assert.True(unionSem.IsUntagged);

        var sliceIntRefSym = Assert.IsAssignableFrom<ProductTypeSymbol>(Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "SliceOfIntRef"));
        var sliceIntRefType = ctx.GetFieldSymbol(sliceIntRefSym.Fields[0])!.Type;
        var sliceOfIntRef = Assert.IsType<SliceSemanticType>(sliceIntRefType.SpecialType);
        Assert.IsType<ReferenceSemanticType>(sliceOfIntRef.ElementType.SpecialType);
        Assert.False(sliceIntRefType.IsSized(ctx));

        var sliceStrRefSym = Assert.IsAssignableFrom<ProductTypeSymbol>(Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "SliceOfStrRef"));
        var sliceOfStrRef = Assert.IsType<SliceSemanticType>(ctx.GetFieldSymbol(sliceStrRefSym.Fields[0])!.Type.SpecialType);
        Assert.IsType<ReferenceSemanticType>(sliceOfStrRef.ElementType.SpecialType);

        var sliceIfaceRefSym = Assert.IsAssignableFrom<ProductTypeSymbol>(Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "SliceOfIfaceRef"));
        var sliceOfIfaceRef = Assert.IsType<SliceSemanticType>(ctx.GetFieldSymbol(sliceIfaceRefSym.Fields[0])!.Type.SpecialType);
        Assert.IsType<ReferenceSemanticType>(sliceOfIfaceRef.ElementType.SpecialType);

        var acceptFn = Assert.Single(ctx.FunctionSymbols, f => f.Name.Text == "AcceptRef");
        var pRef = ctx.GetParameterSymbol(acceptFn.Parameters[0])!.Type;
        var refOfSlice = Assert.IsType<ReferenceSemanticType>(pRef.SpecialType);
        Assert.IsType<SliceSemanticType>(refOfSlice.ElementType.SpecialType);
        Assert.True(pRef.IsSized(ctx));

        var localAlias = Assert.Single(acceptFn.LocalVariables, v => v.Name.Text == "localAlias");
        var aliasOfSlice = Assert.IsType<AliasSemanticType>(localAlias.Type.SpecialType);
        Assert.IsType<SliceSemanticType>(aliasOfSlice.TargetType.SpecialType);
        Assert.True(localAlias.Type.IsSized(ctx));

        var pGrouped = ctx.GetParameterSymbol(acceptFn.Parameters[3])!.Type;
        var groupedRef = Assert.IsType<ReferenceSemanticType>(pGrouped.SpecialType);
        var groupedSlice = Assert.IsType<SliceSemanticType>(groupedRef.ElementType.SpecialType);
        Assert.IsType<ReferenceSemanticType>(groupedSlice.ElementType.SpecialType);
        Assert.True(pGrouped.IsSized(ctx));

        // Verify alias elements in slices and unsafe alias in params are rejected with MH0592.
        var badAliasLocations = Compilation.FromSource(Prelude + """
            public struct BadAliasSliceField { public data: (&int32)[]; }
            public func BadAliasParam(a: *int32[]) -> () {}
            """);
        Assert.Equal(2, badAliasLocations.Diagnostics.Count(d => d.Code == "MH0592"));

        // Verify '(a) * b;' and '(a) & b;' parsed as expression statements rather than declarations.
        var disambigFn = Assert.Single(ctx.FunctionSymbols, f => f.Name.Text == "StatementsDisambiguation");
        var body = Assert.IsType<FunctionBlockBody>(disambigFn.Syntax!.Body);
        var exprStmts = body.Locals.OfType<LocalExpressionStatement>().ToList();
        Assert.Equal(2, exprStmts.Count);
        Assert.All(exprStmts, s => Assert.IsType<BinaryExpression>(s.Expression));
    }

    [Fact]
    public void CanonicalDyn_AliasAndRefEquivalence_BoxInterop_And_InvalidOrderings()
    {
        const string dynContractPrelude = """
            intrinsic attribute IntrinsicType(name: Str&);
            intrinsic attribute IntrinsicFunction(signature: Str&);
            intrinsic attribute OperatorFunction(name: Str&);

            [IntrinsicType("Layout")] public trait Layout;
            [IntrinsicType("Sized")] public trait Sized : Layout;
            [IntrinsicType("Managed")] public trait Managed : Layout;

            [IntrinsicType("UInt8")] public struct uint8 { [IntrinsicFunction("UInt8.<u8>")] public literal u8<v: int>; }
            [IntrinsicType("Int32")] public struct int32 { [IntrinsicFunction("Int32.<i32>")] public literal i32<v: int>; }
            [IntrinsicType("NUInt")] public struct nuint { [IntrinsicFunction("NUInt.<nu>")] public literal nu<v: int>; }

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
                [IntrinsicFunction("Struct.AddressOf()")] func AddressOf.AddressOf(this&) -> self&;
                [IntrinsicFunction("Struct.AddressOfMut()")] func AddressOfMut.AddressOf(this mut&) -> self mut&;
            }


            [IntrinsicType("Slice")] public struct Slice<T, D : int = 1>;
            [IntrinsicType("Str")] public struct Str { public data: uint8[]; [IntrinsicFunction("Str.<s>")] public literal s<v: str> -> Str&'static; }
            [IntrinsicType("Metadata")] public struct Metadata<T> where T : ?Sized, ?Managed;

            public trait Deref<TReturn>
            {
                [OperatorFunction("Dereference")]
                func Deref(this&) -> TReturn;
            }

            public trait Arrow<TReturn>
            {
                [OperatorFunction("IndirectMemberAccess")]
                func Arrow(this&) -> TReturn;
            }

            [IntrinsicType("Reference")]
            public struct Reference<T> : Arrow<T&>, Deref<T&> where T : ?Sized, !Managed
            {
                public raw: nuint;
                public metadata: Metadata<T>;
                [IntrinsicFunction("Reference.Deref()")] func Deref.Deref(this&) -> T&;
                [IntrinsicFunction("Reference.Arrow()")] func Arrow.Arrow(this&) -> T&;
            }

            [IntrinsicType("MutableReference")]
            public struct MutReference<T> : Arrow<T mut&>, Deref<T mut&> where T : ?Sized, !Managed
            {
                public raw: nuint;
                public metadata: Metadata<T>;
                [IntrinsicFunction("MutableReference.Deref()")] func Deref.Deref(this&) -> T mut&;
                [IntrinsicFunction("MutableReference.Arrow()")] func Arrow.Arrow(this&) -> T mut&;
            }

            [IntrinsicType("Pointer")]
            public struct Pointer<T> : Arrow<T&>, Deref<T&> where T : ?Sized, !Managed
            {
                public addr: nuint;
                public metadata: Metadata<T>;
                [IntrinsicFunction("Pointer.Deref()")] func Deref.Deref(this&) -> T&;
                [IntrinsicFunction("Pointer.Arrow()")] func Arrow.Arrow(this&) -> T&;
            }

            [IntrinsicType("MutablePointer")]
            public struct MutPointer<T> : Arrow<T mut&>, Deref<T mut&> where T : ?Sized, !Managed
            {
                public addr: nuint;
                public metadata: Metadata<T>;
                [IntrinsicFunction("MutablePointer.Deref()")] func Deref.Deref(this&) -> T mut&;
                [IntrinsicFunction("MutablePointer.Arrow()")] func Arrow.Arrow(this&) -> T mut&;
            }

            public trait Allocator { func Allocate(this mut&, size: nuint, alignment: nuint) -> Struct*; }
            public struct GlobalAllocator
            {
                public static mut instance: Allocator mut*;
                public func Allocate(size: nuint, alignment: nuint) -> Struct* { return default; }
            }

            public struct Box<T> : Arrow<T&>, Deref<T&> where T : ?Sized, !Managed
            {
                public pointer: T mut&;
                func Arrow.Arrow(this&) -> T& { return this->pointer; }
                func Deref.Deref(this&) -> T& { return this->pointer; }
            }

            public trait Callable<TReturn, TParams...>
            {
                [OperatorFunction("Callable")]
                func Invoke(this&, args: TParams) -> TReturn;
            }

            [IntrinsicType("Function")]
            public struct Function<TReturn, TParams...> : Callable<TReturn, TParams...>
            {
                public codeAddress: nuint;
                [IntrinsicFunction("Function.Invoke(TParams...)")] func Callable.Invoke(this&, args: TParams) -> TReturn;
            }

            """;

        var validSource = dynContractPrelude + """
            public trait IGreetable
            {
                func Greet(this&) -> int32;
            }

            public struct Greeter : IGreetable
            {
                public func Greet(this&) -> int32 { return 7; }
            }

            public func TakeRef(r: IGreetable&) -> int32 { return r->Greet(); }
            public func TakeRefDeref(r: IGreetable&) -> int32 { return (*r).Greet(); }

            public func CrossConvert(r: IGreetable&, p: IGreetable*, mp: IGreetable mut*) -> int32
            {
                let a: &IGreetable = *r;
                let rFromR: IGreetable& = r;
                let aFromRImplicit: &IGreetable = r;
                let y: int32 = TakeRef(r);
                let boxed: Box<IGreetable> = default;
                let fromBox: &IGreetable = *boxed;
                let z: int32 = boxed->Greet();
                return fromBox.Greet();
            }
            """;

        var validComp = Compilation.FromSource(validSource);
        Assert.False(validComp.HasErrors, string.Join("\n", validComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        string[] invalidTypes =
        [
            "x: dyn IGreetable&",
            "x: dyn uint8[]&",
            "x: (dyn StructPoint)&",
            "x: (dyn StructPoint)*"
        ];

        foreach (var decl in invalidTypes)
        {
            var invalidSource = dynContractPrelude + $$"""
                public trait IGreetable
                {
                    func Greet(this&) -> int32;
                }

                public struct StructPoint
                {
                    public v: int32;
                }

                public func Test({{decl}}) -> ()
                {
                }
                """;

            var comp = Compilation.FromSource(invalidSource);
            Assert.True(comp.HasErrors, $"Expected MH0583 for: {decl}");
            Assert.Contains(comp.Diagnostics, d => d.Code == "MH0583");
        }

        string[] invalidLocalDynAliases =
        [
            "let x: dyn &IGreetable = *g;",
            "let s: dyn &Str = \"hi\";",
            "let sp: &dyn StructPoint = pt;",
            "let msp: mut &dyn StructPoint = pt;",
            "let usp: *dyn StructPoint = pt;"
        ];

        foreach (var localStmt in invalidLocalDynAliases)
        {
            var invalidSource = dynContractPrelude + $$"""
                public trait IGreetable { func Greet(this&) -> int32; }
                public struct StructPoint { public v: int32; }
                public func Test(g: IGreetable&, pt: StructPoint) -> ()
                {
                    {{localStmt}}
                }
                """;
            var comp = Compilation.FromSource(invalidSource);
            Assert.True(comp.HasErrors, $"Expected MH0583 for local: {localStmt}");
            Assert.Contains(comp.Diagnostics, d => d.Code == "MH0583");
        }
    }

    [Fact]
    public void TailUnsizedStruct_ValidAndInvalidPlacements_EnforcedByMH0580AndMH0582()
    {
        var validSource = Prelude + """
            public closed struct Packet
            {
                public length: int32;
                public data: uint8[];
            }

            public struct OuterPacket
            {
                public tag: int32;
                public inner: Packet;
            }

            public struct ZeroFieldDerived : Packet;

            public func Inspect(p: Packet&, r: Packet&, op: OuterPacket&, zd: ZeroFieldDerived&) -> uint8
            {
                return p->data[0];
            }
            """;

        var validComp = Compilation.FromSource(validSource);
        Assert.False(validComp.HasErrors, string.Join("\n", validComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var ctx = validComp.Context!;
        var packetSym = Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "Packet");
        var outerSym = Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "OuterPacket");
        var derivedSym = Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "ZeroFieldDerived");
        Assert.False(TypeRef.Resolved(ResolutionContext.FindHandleInScope(packetSym)).IsSized(ctx));
        Assert.False(TypeRef.Resolved(ResolutionContext.FindHandleInScope(outerSym)).IsSized(ctx));
        Assert.False(TypeRef.Resolved(ResolutionContext.FindHandleInScope(derivedSym)).IsSized(ctx));

        var invalidSource = Prelude + """
            public struct Packet : Throwable
            {
                public length: int32;
                public data: uint8[];
            }

            public struct SecondUnsized
            {
                public bytes: uint8[];
            }

            public struct BadNonTail
            {
                public head: uint8[];
                public tail: int32;
            }

            public struct BadTransitiveNonTail
            {
                public p: Packet;
                public after: int32;
            }

            public struct BadWithStatic
            {
                public static shared: Packet;
            }

            public struct BadDerivedAddsField : Packet
            {
                public extra: int32;
            }

            public struct BadMultipleUnsizedBases : Packet, SecondUnsized;

            public enum BadEnum
            {
                Payload(p: Packet);
            }

            public static let gStr: Str;
            public const cPkt: Packet = default;

            public func BadSignatures(s: Str) -> Packet
            {
                let local: Packet;
                let badUnion: (Packet | int32);
                let d = default(Str);
                let p = new Packet { length = 1, data = default };
                try
                {
                }
                catch (e: Str)
                {
                }
            }
            """;

        var invalidComp = Compilation.FromSource(invalidSource);
        Assert.True(invalidComp.HasErrors);
        Assert.True(invalidComp.Diagnostics.Count(d => d.Code == "MH0580") >= 9);
        Assert.Equal(2, invalidComp.Diagnostics.Count(d => d.Code == "MH0582"));
    }

    [Fact]
    public void BareTrait_RejectedOutsideConstraintsAndDyn_WhileConstraintAndConformanceAllowed()
    {
        var source = Prelude + """
            public trait IRun
            {
                func Run(this&) -> int32;
            }

            public struct Runner : IRun
            {
                public func Run(this&) -> int32 { return 1; }
            }

            public struct Holder<T> where T : ?Sized, ?Managed
            {
                public tag: int32;
            }

            public func ValidConstraint<T : IRun>(item: T&) -> int32 { return 1; }
            public func ValidHolder(h: Holder<IRun&>) -> () {}
            public func ValidBox(b: Box<IRun>) -> int32 { return b->Run(); }
            public func ValidConformance(r: Runner) -> int32 { return (r as IRun).Run(); }

            public func BadBare(v: IRun, r: dyn IRun&, s: IRun[], b: Box<dyn IRun>) -> IRun
            {
                let local: IRun;
                let a: dyn &IRun = local;
                let ma: dyn mut &IRun = local;
                return local;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.True(compilation.HasErrors);
        Assert.True(compilation.Diagnostics.Count(d => d.Code == "MH0583") >= 4);
        Assert.True(compilation.Diagnostics.Count(d => d.Code == "MH0580") >= 3);
    }

    [Fact]
    public void GenericConstraints_DefaultSized_Layout_Unsized_And_UnsizingCoercions()
    {
        var validAndCoercionSource = Prelude + """
            public struct Wrapper<T> where T : ?Sized, !Managed
            {
                public tag: int32;
                public payload: T;
            }

            public func RequireSized<T>(v: T&) -> int32 { return 1; }
            public func AllowAnyLayout<T>(v: T&) -> int32 where T : ?Sized, !Managed { return 2; }
            public func RequireUnsized<T>(v: T&) -> int32 where T : !Sized, !Managed { return 3; }

            public extension<T> Wrapper<T> where T : Sized
            {
                public func ExtractSized(this&) -> T { return this->payload; }
            }

            public func TakeByteSlice(s: uint8[]&) -> int32 { return 1; }
            public func TakeByteSliceRef(s: uint8[]&) -> int32 { return 2; }
            public func TakeUnsizedWrapper(w: Wrapper<uint8[]>&) -> int32 { return 3; }

            public func Test(fixedArr: uint8[4]&, wrappedArr: Wrapper<uint8[4]>&, boxedNum: Wrapper<int32>&, text: Str&, num: int32&) -> int32
            {
                let a: int32 = RequireSized::<int32>(num);
                let b: int32 = AllowAnyLayout::<int32>(num);
                let c: int32 = AllowAnyLayout::<Str>(text);
                let d: int32 = AllowAnyLayout::<uint8[4]>(fixedArr);
                let e: int32 = RequireUnsized::<Str>(text);
                let f: int32 = boxedNum->ExtractSized();

                let sliceAlias: &uint8[] = *fixedArr;
                let sliceRef: uint8[]& = fixedArr;
                let wAlias: &Wrapper<uint8[]> = *wrappedArr;

                let s1: int32 = TakeByteSlice(fixedArr);
                let s2: int32 = TakeByteSliceRef(fixedArr);
                return TakeUnsizedWrapper(wrappedArr);
            }
            """;

        var validComp = Compilation.FromSource(validAndCoercionSource);
        Assert.False(validComp.HasErrors, string.Join("\n", validComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var invalidSource = Prelude + """
            public trait SizedOnly : Sized
            {
                func SizeTag(this&) -> int32;
            }

            public struct BadUnsizedImpl : SizedOnly
            {
                public bytes: uint8[];
                public func SizeTag(this&) -> int32 { return 0; }
            }

            public func NeedSized<T>(x: T&) -> int32 { return 1; }
            public func NeedUnsized<T>(x: T&) -> int32 where T : !Sized { return 2; }

            public func ForwardLayout<T>(x: T&) -> int32 where T : ?Sized, ?Managed
            {
                let a: int32 = NeedSized::<T>(x);
                let b: int32 = NeedUnsized::<T>(x);
                return a;
            }

            public func TestConcrete(text: Str&, num: int32&) -> ()
            {
                NeedSized::<Str>(text);
                NeedUnsized::<int32>(num);
            }
            """;

        var invalidComp = Compilation.FromSource(invalidSource);
        Assert.True(invalidComp.HasErrors);
        Assert.Equal(5, invalidComp.Diagnostics.Count(d => d.Code == "MH0581"));
    }

    [Fact]
    public void Main_EntryPoint_ValidUnsizedStrSliceSignatures_Succeed_AndRawStrSliceFails()
    {
        string[] validMainSignatures =
        [
            "public func Main(args: Str&[]&) -> int32 { return 0; }",
            "public func Main(args: (Str&)[]&) -> int32 { return 0; }"
        ];

        foreach (var sig in validMainSignatures)
        {
            var comp = Compilation.FromSource(Prelude + "\n" + sig);
            Assert.False(comp.HasErrors, $"{sig}: " + string.Join("; ", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
            Assert.NotNull(comp.Context.EntryPoint);
        }

        var invalidComp = Compilation.FromSource(Prelude + """
            public func Main(args: Str[]) -> int32 { return 0; }
            """);
        Assert.True(invalidComp.HasErrors);
        Assert.Contains(invalidComp.Diagnostics, d => d.Code is "MH0580" or "MH0163");
    }

    [Fact]
    public void PolarityBounds_RelaxationNegationContradictions_AndClosedWorldStructEntailment()
    {
        var validComp = Compilation.FromSource(Prelude + """
            public trait Send;
            public trait Super : Send;
            public struct Plain { public x: int32; }
            public struct RawHandle : !Send { public fd: int32; }
            public struct TailDst<T> where T : ?Sized
            {
                public header: int32;
                public tail: T;
            }

            public func RequireStruct<U>(u: U) -> int32 where U : Struct { return 0; }
            public func ForwardDefault<T>(t: T) -> int32 { return RequireStruct::<T>(t); }
            public func RequireNotSend<T>(t: T&) -> int32 where T : !Send { return 1; }
            public func RequireAnySize<T>(t: T&) -> int32 where T : ?Sized { return 2; }
            public func RequireAnyManaged<T>(t: T) -> int32 where T : ?Managed { return 3; }
            public func RequireUnsized<T>(t: T&) -> int32 where T : !Sized { return 4; }
            public func UseManagedStruct<T>(t: T) -> int32 where T : Struct, Managed { return 5; }
            public func ForwardUnsized<T>(t: T&) -> int32 where T : !Sized { return RequireAnySize::<T>(t); }
            public func ForwardSizedToAny<T>(t: T&) -> int32 { return RequireAnySize::<T>(t); }
            public func ForwardDefaultToStruct<T>(t: T) -> int32 { return RequireStruct::<T>(t); }

            public func Run(h: RawHandle&, s: Str&, p: Plain) -> int32
            {
                let _a = RequireNotSend::<RawHandle>(h);
                let _b = RequireUnsized::<Str>(s);
                let _c = RequireAnySize::<Plain>(&p);
                let _d = RequireAnySize::<Str>(s);
                let _e = RequireAnyManaged::<Plain>(p);
                let _f = ForwardDefault::<Plain>(p);
                return 0;
            }
            """);
        Assert.False(validComp.HasErrors, string.Join("\n", validComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var contradictions = Compilation.FromSource(Prelude + """
            public trait Send;
            public trait Sub;
            public trait Super : Sub;
            public struct Plain { public x: int32; }
            public struct BadBase : Send, !Send;
            public struct BadRelaxedBase : ?Sized;
            public func BadSized<T>(x: T&) -> () where T : Sized, !Sized {}
            public func BadManaged<T>(x: T&) -> () where T : Managed, !Managed {}
            public func BadClass<T>(x: T&) -> () where T : Class, !Managed {}
            public func BadSuper<T>(x: T&) -> () where T : Super, !Sub {}
            public func BadNonTrait<T>(x: T&) -> () where T : ?Plain {}
            public func BadDouble<T>(x: T&) -> () where T : ??Sized {}
            """);
        Assert.True(contradictions.HasErrors);
        Assert.True(contradictions.Diagnostics.Count(d => d.Code == "MH0632") >= 5,
            string.Join("\n", contradictions.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Contains(contradictions.Diagnostics, d => d.Code == "MH0631");

        var tightChecks = Compilation.FromSource(Prelude + """
            public unsealed trait Send;
            public struct Plain { public x: int32; }
            public func NeedSized<T>(x: T&) -> () where T : Sized {}
            public func NeedUnsized<T>(x: T&) -> () where T : !Sized {}
            public func NeedUnmanaged<T>(x: T&) -> () where T : !Managed {}
            public func NeedStruct<T>(x: T&) -> () where T : Struct {}
            public func NeedNotSend<T>(x: T&) -> () where T : !Send {}

            public func FromMaybeSized<T>(x: T&) -> () where T : ?Sized
            {
                NeedSized::<T>(x);
                NeedUnsized::<T>(x);
                NeedStruct::<T>(x);
            }
            public func FromMaybeManaged<T>(x: T&) -> () where T : ?Managed
            {
                NeedUnmanaged::<T>(x);
                NeedStruct::<T>(x);
            }
            public func NoImplNotProof<T>(p: Plain&) -> ()
            {
                NeedNotSend::<Plain>(p);
            }
            """);
        Assert.Contains(tightChecks.Diagnostics, d => d.Code == "MH0581" && d.Message.Contains("Sized") && d.Message.Contains("NeedSized"));
        Assert.Contains(tightChecks.Diagnostics, d => d.Code == "MH0581" && d.Message.Contains("!Sized") && d.Message.Contains("NeedUnsized"));
        Assert.Contains(tightChecks.Diagnostics, d => d.Code == "MH0581" && d.Message.Contains("Sized") && d.Message.Contains("NeedStruct"));
        Assert.Contains(tightChecks.Diagnostics, d => d.Code == "MH0621" && d.Message.Contains("!Managed") && d.Message.Contains("NeedUnmanaged"));
        Assert.Contains(tightChecks.Diagnostics, d => d.Code == "MH0621" && d.Message.Contains("!Managed") && d.Message.Contains("NeedStruct"));
        Assert.Contains(tightChecks.Diagnostics, d => d.Code == "MH0621" && d.Message.Contains("!Send") && d.Message.Contains("NeedNotSend"));
    }
}
