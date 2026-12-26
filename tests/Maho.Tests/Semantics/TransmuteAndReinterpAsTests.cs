using System;
using System.Linq;
using Maho.Resolution;

namespace Maho.Tests;

public sealed class TransmuteAndReinterpAsTests
{
    private const string Prelude = $$"""
        {{ConstantFoldingTests.ConstantFoldingPrelude}}

        [IntrinsicType("UInt32")]
        public struct uint32 { [IntrinsicFunction("UInt32.<u32>")] public literal u32(v: int); }

        [IntrinsicType("Float32")]
        public struct float32 { [IntrinsicFunction("Float32.<f32>")] public literal f32(v: float); }

        [IntrinsicType("Float64")]
        public struct float64 { [IntrinsicFunction("Float64.<f64>")] public literal f64(v: float); }

        namespace Std.Memory
        {
            [IntrinsicFunction("Memory.Transmute")]
            public const func Transmute<TSrc, TDst>(value: TSrc) -> TDst where TSrc : Sized where TDst : Sized;

            [IntrinsicFunction("Memory.ReinterpAs")]
            public unsafeonly func ReinterpAs<TSrc, TDst>(value: TSrc) -> TDst where TSrc : Sized where TDst : Sized;
        }
        """;

    [Fact]
    public void Transmute_FoldsEqualWidthScalarPairs_InConstContext()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public const PosInfBits: uint64 = 0x7FF0000000000000u64;
            public const PosInf: float64 = Std.Memory.Transmute::<uint64, float64>(PosInfBits);
            public const NanBits: uint64 = 0x7FF8000000000000u64;
            public const NanVal: float64 = Std.Memory.Transmute::<uint64, float64>(NanBits);
            public const NegZeroBits: uint64 = 0x8000000000000000u64;
            public const NegZero: float64 = Std.Memory.Transmute::<uint64, float64>(NegZeroBits);
            public const F32OneBits: uint32 = 0x3F800000u32;
            public const F32One: float32 = Std.Memory.Transmute::<uint32, float32>(F32OneBits);
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var ctx = compilation.Context!;

        var posInf = ctx.ConstantSymbols.Single(c => c.Name.Text == "PosInf");
        var nanVal = ctx.ConstantSymbols.Single(c => c.Name.Text == "NanVal");
        var negZero = ctx.ConstantSymbols.Single(c => c.Name.Text == "NegZero");
        var f32One = ctx.ConstantSymbols.Single(c => c.Name.Text == "F32One");

        Assert.Equal(ConstantValueKind.Float, posInf.Value.Kind);
        Assert.True(double.IsPositiveInfinity(posInf.Value.AsFloat));
        Assert.Equal(ConstantValueKind.Float, nanVal.Value.Kind);
        Assert.True(double.IsNaN(nanVal.Value.AsFloat));
        Assert.Equal(ConstantValueKind.Float, negZero.Value.Kind);
        Assert.Equal(0x8000000000000000UL, BitConverter.DoubleToUInt64Bits(negZero.Value.AsFloat));
        Assert.Equal(ConstantValueKind.Float, f32One.Value.Kind);
        Assert.Equal(1.0, f32One.Value.AsFloat);
    }

    [Fact]
    public void Transmute_RejectsMismatchedWidthAndNonScalarTypes_AndReinterpAsRequiresUnsafe()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public func BadWidth(v: uint32) -> float64
            {
                return Std.Memory.Transmute::<uint32, float64>(v);
            }

            public func BadNonScalar(b: bool) -> uint8
            {
                return Std.Memory.Transmute::<bool, uint8>(b);
            }

            public func BadReinterpOutsideUnsafe(v: uint64) -> float64
            {
                return Std.Memory.ReinterpAs::<uint64, float64>(v);
            }

            public func OkReinterpInsideUnsafe(v: uint64) -> float64
            {
                unsafe { return Std.Memory.ReinterpAs::<uint64, float64>(v); }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2048" && d.Message.Contains("uint32") && d.Message.Contains("float64"));
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2048" && d.Message.Contains("bool") && d.Message.Contains("uint8"));
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2040" && d.Message.Contains("ReinterpAs"));
    }
}
