using System.Linq;
using EishoCodec;
using Maho.Lowering;
using Maho.Resolution;

namespace Maho.Tests;

public sealed class ReflectionFlagsTests
{
    private const string Prelude = """
        intrinsic attribute IntrinsicType(name: Str&);
        intrinsic attribute IntrinsicFunction(signature: Str&);
        intrinsic attribute OperatorFunction(name: Str&);
        intrinsic attribute ReflectsReadOnly;
        intrinsic attribute ReflectsEmit;

        [IntrinsicType("Layout")]
        public trait Layout;
        [IntrinsicType("Sized")]
        public trait Sized : Layout;
        [IntrinsicType("Managed")]
        public trait Managed : Layout;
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
        public struct Metadata<T> where T : ?Sized, ?Managed;

        [IntrinsicType("Reference")]
        public struct Reference<out T> where T : ?Sized, !Managed
        {
            raw: nuint;
            metadata: Metadata<T>;
        }

        [IntrinsicType("MutableReference")]
        public struct MutReference<T> where T : ?Sized, !Managed
        {
            raw: nuint;
            metadata: Metadata<T>;
        }

        [IntrinsicType("Struct")]
        public struct Struct;

        public unsealed noninherit trait New<TReturn, TArgs...>
        {
            [OperatorFunction("New")]
            func New(args: TArgs...) -> TReturn;
        }

        public unsealed noninherit trait Constructor<TParams...>
        {
            [OperatorFunction("Constructor")]
            func Init(this out&, params: TParams...) -> ();
        }

        public extension<T> T : New<T>, Constructor<> where T : Struct, !Managed, Sized
        {
            [IntrinsicFunction("Struct.New()")]
            func New.New() -> T;

            [IntrinsicFunction("Struct.DefaultInit()")]
            func Constructor.Init(this out&) -> ();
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

        """;

    [Fact]
    public void ReflectionAttributes_PropagateTransitivelyAcrossDirectCallsAndRecursion()
    {
        const string source = Prelude + """
            [ReflectsReadOnly]
            public func LeafRead() -> int32 { return 1; }

            public func MidRead() -> int32 { return LeafRead(); }
            public func TopRead() -> int32 { return MidRead(); }

            [ReflectsEmit]
            public func LeafEmit() -> int32 { return 2; }
            public func CycleA(flag: bool) -> int32 { return if (flag) { CycleB() } else { LeafEmit() }; }
            public func CycleB() -> int32 { return CycleA(false); }

            public func Pure() -> int32 { return 42; }

            public struct Holder
            {
                public ReadProp: int32 => TopRead();
                public func CallProp(this&) -> int32 { return ReadProp; }
            }
            """;

        var comp = Compilation.FromSource(source);
        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics));

        var ctx = comp.Context;
        FunctionSymbol Fn(string name) => ctx.FunctionSymbols.First(f => f.Name.Text == name);
        FunctionSymbol Method(string name) => ctx.FunctionSymbols.First(m => m.Name.Text == name);
        PropertySymbol Prop(string name) => ctx.PropertySymbols.First(p => p.Name.Text == name);

        Assert.True(Fn("LeafRead").Flags.HasFlag(FunctionFlags.ReflectsReadOnly));
        Assert.True(Fn("MidRead").Flags.HasFlag(FunctionFlags.ReflectsReadOnly));
        Assert.True(Fn("TopRead").Flags.HasFlag(FunctionFlags.ReflectsReadOnly));
        Assert.False(Fn("TopRead").Flags.HasFlag(FunctionFlags.ReflectsEmit));

        Assert.True(Fn("LeafEmit").Flags.HasFlag(FunctionFlags.ReflectsEmit));
        Assert.True(Fn("CycleA").Flags.HasFlag(FunctionFlags.ReflectsEmit));
        Assert.True(Fn("CycleB").Flags.HasFlag(FunctionFlags.ReflectsEmit));

        Assert.False(Fn("Pure").Flags.HasFlag(FunctionFlags.ReflectsReadOnly));
        Assert.False(Fn("Pure").Flags.HasFlag(FunctionFlags.ReflectsEmit));

        Assert.True(Prop("ReadProp").Flags.HasFlag(FunctionFlags.ReflectsReadOnly));
        Assert.True(Method("CallProp").Flags.HasFlag(FunctionFlags.ReflectsReadOnly));

        // Verify .eim metadata round-trip writes transitive FuncFlags cleanly.
        var lowered = Lowerer.Lower(comp, EishoEmitOptions.AotJit);
        var reader = new EishoReader(lowered.MetadataBytes);
        bool FoundFlag(string name, FuncFlags flag)
        {
            for (int i = 0; i < reader.FuncDefs.Length; i++)
            {
                var fd = reader.FuncDefs[i];
                if (reader.Strings.GetString(fd.NameStr) == name)
                    return fd.Flags.HasFlag(flag);
            }
            return false;
        }

        Assert.True(FoundFlag("TopRead", FuncFlags.ReflectsReadOnly));
        Assert.True(FoundFlag("CycleB", FuncFlags.ReflectsEmit));
        Assert.True(FoundFlag("CallProp", FuncFlags.ReflectsReadOnly));
        Assert.False(FoundFlag("Pure", FuncFlags.ReflectsReadOnly));
    }

    [Fact]
    public void UnqualifiedLifetimeGenericProperty_SubstitutesReceiverLifetime()
    {
        const string source = Prelude + """
            public struct View<'m>
            {
                public tag: int32;
            }

            public struct Container
            {
                public tag: int32;
            }

            public extension Container
            {
                public Current<'m>: View<'m> { get(this&'m) => new View<'m> { tag = tag }; }

                public func Read<'m>(this&'m) -> View<'m>
                {
                    return Current;
                }
            }
            """;

        var comp = Compilation.FromSource(source);
        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void UnqualifiedSiblingExtensionMethod_ResolvesAndSubstitutesGenerics()
    {
        const string source = Prelude + """
            public struct Pair<T>
            {
                public value: T;
            }

            public extension<T> Pair<T>
            {
                public func GetValue(this&) -> T
                {
                    return value;
                }
            }

            public extension<T> Pair<T>
            {
                public func Forward(this&) -> T
                {
                    return GetValue();
                }
            }
            """;

        var comp = Compilation.FromSource(source);
        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }
}
