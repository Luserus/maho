using System.Linq;
using EishoCodec;
using Maho.Lowering;
using Maho.Resolution;
using Xunit;

namespace Maho.Tests.Semantics;

public sealed class Phase8AsyncExtensionsAndYieldTests
{
    private static Compilation Compile(string body) => Compilation.FromSource(CompilerTestBed.FullPrelude + body);

    [Fact]
    public void SelectiveExtensionImport_AndQualifiedLookup_WorkAndRejectAmbiguityAndDangling()
    {
        var compOk = Compile("""
            namespace ExtA
            {
                public struct Helper { public v: int32; }
                public extension int32
                {
                    public func Tag(this) -> int32 { return this; }
                }
            }

            namespace ExtB
            {
                public extension int32
                {
                    public func Tag(this) -> int32 { return this; }
                }
            }

            namespace App
            {
                using extension ExtA for int32;

                public func Test(x: int32) -> int32
                {
                    let _a = x.<extension ExtA>.Tag();
                    let _b = x.<extension ExtB>.Tag();
                    return _a;
                }
            }
            """);

        Assert.False(compOk.HasErrors, string.Join("\n", compOk.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var compBad = Compile("""
            namespace ExtA
            {
                public extension int32 { public func Tag(this) -> int32 { return this; } }
            }
            namespace ExtB
            {
                public extension int32 { public func Tag(this) -> int32 { return this; } }
            }
            namespace App
            {
                public func Bad(x: int32) -> ()
                {
                    let _a = x.<extension ExtA, ExtB>.Tag();
                    let _b = x.<extension ExtA>;
                }
            }
            """);

        Assert.Contains(compBad.Diagnostics, d => d.Code == "MH2043");
        Assert.Contains(compBad.Diagnostics, d => d.Code == "MH0653");
    }

    private const string FuturePrelude = """
        public enum Poll<T> { Ready(v: T), Pending; }
        public struct Context { public id: int32; }
        [IntrinsicType("Future")]
        public unsealed trait Future<TOutput>
        {
            func Poll(this mut&, cx: Context mut&) -> Poll<TOutput>;
        }
        public struct IntFuture : Future<int32>
        {
            public val: int32;
            func Future.Poll(this mut&, _cx: Context mut&) -> Poll<int32> { return Poll<int32>.Ready(this->val); }
        }
        """;

    [Fact]
    public void AsyncAwait_AndForAwait_ValidateFutureAndAsyncIteratorStrictly()
    {
        var compOk = Compile(FuturePrelude + """
            [IntrinsicType("Optional")]
            public enum Optional<T> { Some(value: T), None; }
            [IntrinsicType("AsyncIterator")]
            public unsealed trait AsyncIterator<TItem>
            {
                func PollNext(this mut&, cx: Context mut&) -> Poll<TItem?>;
            }
            public struct IntStream : AsyncIterator<int32>
            {
                public done: bool;
                func AsyncIterator.PollNext(this mut&, _cx: Context mut&) -> Poll<int32?> { return Poll<int32?>.Pending; }
            }
            public async func UseAsync(f: IntFuture, s: IntStream) -> int32
            {
                let v: int32 = await f;
                for await (let item in s) { let _ = item; }
                return v;
            }
            """);

        Assert.False(compOk.HasErrors, string.Join("\n", compOk.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var compBad = Compile("""
            public struct NotAsync { public x: int32; }

            public func SyncBad(n: NotAsync) -> ()
            {
                let _a = await n;
                for await (let _x in n) {}
            }

            public async func AsyncBad(n: NotAsync) -> ()
            {
                let _a = await n;
                for await (let _x in n) {}
            }
            """);

        Assert.True(compBad.Diagnostics.Count(d => d.Code == "MH0650") >= 2,
            string.Join("\n", compBad.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Contains(compBad.Diagnostics, d => d.Code == "MH0651");
        Assert.Contains(compBad.Diagnostics, d => d.Code == "MH0652");
    }

    [Fact]
    public void YieldInsideTryCatchFinally_LowersWithoutEI0005()
    {
        var comp = Compile("""
            [IntrinsicType("Optional")]
            public enum Optional<T> { Some(value: T), None; }

            public func GenWithTry() -> some Iterator<int32>
            {
                try
                {
                    yield 1;
                    yield 2;
                }
                finally
                {
                    let _done: int32 = 0;
                }
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        _ = Lowerer.Lower(comp, EishoEmitOptions.AotJit);
        Assert.DoesNotContain(comp.Context.Diagnostics.Diagnostics, d => d.DiagnosticCode == "EI0005");
    }

    [Fact]
    public void SafetyAndUsageAnalysis_WalksAwaitGuardAndExtensionQualified()
    {
        var comp = Compile(FuturePrelude + """
            namespace ExtNs { public extension int32 { public func Tag(this) -> int32 { return this; } } }
            public unsafeonly func Danger() -> IntFuture { return new IntFuture { val = 1 }; }
            public async func UsageClean(f: IntFuture, flag: bool) -> int32
            {
                let localFut = f;
                let v = await localFut;
                let guardFlag = flag;
                let m = match (v) { _ if guardFlag => v, _ => v };
                let target = m;
                return target.<extension ExtNs>.Tag();
            }
            public unsafeonly func DangerBool() -> bool { return true; }
            public async func UnsafeChecks(x: int32) -> int32
            {
                let _a = await Danger();
                let _b = match (x) { _ if DangerBool() => 1, _ => 0 };
                return Danger().val.<extension ExtNs>.Tag();
            }
            """);

        Assert.DoesNotContain(comp.Diagnostics, d => d.Code == "MH3005");
        Assert.DoesNotContain(comp.Diagnostics, d => d.Code != "MH2040");
        Assert.Equal(3, comp.Diagnostics.Count(d => d.Code == "MH2040"));
    }

    [Fact]
    public void AsyncStateMachine_LowersFuturePollDropAndComposableAwait()
    {
        var comp = Compile(FuturePrelude + """
            public async func Step(f: IntFuture) -> int32
            {
                let a: int32 = await f;
                let b: int32 = await new IntFuture { val = a };
                return b;
            }

            public async func Outer(f: IntFuture) -> int32
            {
                let v: int32 = await Step(f);
                return v;
            }

            public func Drive<F>(fut: F) -> int32 where F : Future<int32>, Struct, Sized
            {
                let mut localFut: F = fut;
                let mut cx: Context = new Context { id = 0 };
                return match (localFut.Poll(&mut cx))
                {
                    Ready(v) => v,
                    Pending => 0
                };
            }

            public func Run() -> int32
            {
                return Drive(Outer(new IntFuture { val = 31 }));
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var lowered = Lowerer.Lower(comp, EishoEmitOptions.AotJit, emitIlText: true);
        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.NotNull(lowered.IlText);
        Assert.Contains("Step$AsyncStateMachine", lowered.IlText);
        Assert.Contains("Outer$AsyncStateMachine", lowered.IlText);
    }
}
