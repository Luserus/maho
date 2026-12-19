namespace Maho.Tests;

public sealed class DelegateLifetimeTests
{
    [Fact]
    public void Lambda_MultiCapture_SharedAndMutableConflicts_ReportedAndClearedAfterLastUse()
    {
        var sharedConflict = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func Test() -> ()
            {
                let mut x: int32 = 1;
                let y: int32 = 2;
                let f = () => { let a: int32 = x; return y; };
                x = 10;
                f();
            }
            """);
        Assert.Contains(sharedConflict.Diagnostics, d => d.Code == "MH1003");

        var mutableConflict = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func Test() -> ()
            {
                let mut x: int32 = 1;
                let f = () => { x = 2; return x; };
                let reader: &int32 = x;
                f();
                reader;
            }
            """);
        Assert.Contains(mutableConflict.Diagnostics, d => d.Code == "MH1003");

        var sequentialAfterLastUse = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func Test() -> ()
            {
                let mut x: int32 = 1;
                let mut y: int32 = 2;
                let f = () => { let a: int32 = x; return y; };
                f();
                x = 10;
                y = 20;
            }
            """);
        Assert.False(sequentialAfterLastUse.HasErrors, string.Join("\n", sequentialAfterLastUse.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void BoundInstanceMethodClosure_BorrowsReceiverAccordingToThisMutability()
    {
        var mutMethodConflictsWithRead = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Counter
            {
                public val: int32;
                public func Inc(this mut&) -> int32
                {
                    this->val = 1;
                    return this->val;
                }
            }

            public func Test() -> ()
            {
                let mut c: Counter = new Counter { val = 0 };
                let d = c.Inc;
                let view: &Counter = c;
                d();
                view;
            }
            """);
        Assert.Contains(mutMethodConflictsWithRead.Diagnostics, d => d.Code == "MH1003");

        var sharedMethodAllowsSharedBorrow = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Counter
            {
                public val: int32;
                public func Read(this&) -> int32
                {
                    return this->val;
                }

                public func GetUnboundReader() -> func(Counter&) -> int32
                {
                    return Counter.Read;
                }
            }

            public func Test() -> int32
            {
                let c: Counter = new Counter { val = 7 };
                let d = c.Read;
                let view: &Counter = c;
                d();
                return view.val;
            }
            """);
        Assert.False(sharedMethodAllowsSharedBorrow.HasErrors, string.Join("\n", sharedMethodAllowsSharedBorrow.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Closure_MoveTransfer_PreventsUseAfterMove_AndPreservesLoan()
    {
        var useAfterMove = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func Test() -> ()
            {
                let x: int32 = 5;
                let f = () => x;
                let g = f;
                f();
                g();
            }
            """);
        Assert.Contains(useAfterMove.Diagnostics, d => d.Code == "MH1001");

        var loanFollowsMove = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func Test() -> ()
            {
                let x: int32 = 5;
                let f = () => x;
                let g = f;
                x = 99;
                g();
            }
            """);
        Assert.Contains(loanFollowsMove.Diagnostics, d => d.Code == "MH1003");
    }

    [Fact]
    public void ClosureBorrow_OutlivingCapturedBlockLocal_ReportsMH1004()
    {
        var blockLocalClosureBorrow = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func Test() -> int32
            {
                let seed: int32 = 0;
                let initClosure = () => seed;
                let saved: Callable<int32>& = &initClosure;
                {
                    let local: int32 = 42;
                    let localClosure = () => local;
                    saved = &localClosure;
                }
                return saved();
            }
            """);
        Assert.Contains(blockLocalClosureBorrow.Diagnostics, d => d.Code == "MH1004");

        var tempClosureBorrow = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func TestTemp() -> int32
            {
                let local: int32 = 42;
                let saved: Callable<int32>& = &(() => local);
                return saved();
            }
            """);
        Assert.Contains(tempClosureBorrow.Diagnostics, d => d.Code == "MH1008");
        Assert.DoesNotContain(tempClosureBorrow.Diagnostics, d => d.Code == "MH1000");
    }

    [Fact]
    public void ClosureAndCompositeBorrow_EscapeViaReturnAndThrow_ReportMH1004()
    {
        var directReturn = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func EscapeDirect() -> Callable<int32>&
            {
                let local: int32 = 10;
                return &(() => local);
            }
            """);
        Assert.Contains(directReturn.Diagnostics, d => d.Code == "MH1004");

        var varReturn = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func EscapeVar() -> Callable<int32>&
            {
                let local: int32 = 10;
                let fn = () => local;
                let fnRef: Callable<int32>& = &fn;
                return fnRef;
            }
            """);
        Assert.Contains(varReturn.Diagnostics, d => d.Code == "MH1004");

        var compositeReturn = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct BorrowHolder
            {
                public r: int32&;
            }

            public func EscapeStruct() -> BorrowHolder
            {
                let local: int32 = 10;
                return new BorrowHolder { r = &local };
            }
            """);
        Assert.Contains(compositeReturn.Diagnostics, d => d.Code == "MH1004");

        var throwEscape = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct LocalErr : Throwable
            {
                public fn: Callable<int32>&;
            }

            public func EscapeThrow() -> ()
            {
                let local: int32 = 10;
                throw new LocalErr { fn = &(() => local) };
            }
            """);
        Assert.Contains(throwEscape.Diagnostics, d => d.Code == "MH1004");
    }

    [Fact]
    public void Closure_MoveCapture_ConsumesOriginal_AndCallableOnceMovesClosureOnInvoke()
    {
        var moveCaptureThenReuseOriginal = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func ConsumeBox(b: Box<int32>) -> int32 { return *b; }

            public func Test() -> int32
            {
                let b: Box<int32> = new Box<int32>(10);
                let f = () => ConsumeBox(b);
                let first: int32 = *b;
                return f();
            }
            """);
        Assert.Contains(moveCaptureThenReuseOriginal.Diagnostics, d => d.Code == "MH1001");

        var invokeCallableOnceTwice = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func ConsumeBox(b: Box<int32>) -> int32 { return *b; }

            public func Test() -> int32
            {
                let b: Box<int32> = new Box<int32>(10);
                let f = () => ConsumeBox(b);
                let first: int32 = f();
                return f();
            }
            """);
        Assert.Contains(invokeCallableOnceTwice.Diagnostics, d => d.Code == "MH1001");
    }

    [Fact]
    public void MoveCaptureClosure_And_BoxEmplace_EscapeSafely_WithoutMH1004()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func ConsumeBox(b: Box<int32>) -> int32 { return *b; }

            public func MakeBoxedCallableOnce<F>(f: F) -> Box<CallableOnce<int32>> where F : CallableOnce<int32>
            {
                return new Box<F>(f) as Box<CallableOnce<int32>>;
            }

            public func ReturnBoxWithEmplace(start: int32) -> Box<int32>
            {
                let b: Box<int32> = new Box<int32>(start);
                return Box::<int32>.Emplace(() => ConsumeBox(b));
            }

            public func ReturnMoveBoxedClosure(start: int32) -> Box<CallableOnce<int32>>
            {
                let b: Box<int32> = new Box<int32>(start);
                return MakeBoxedCallableOnce(() => ConsumeBox(b));
            }
            """);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void CallableMutClosure_AllowsRepeatedCalls_AndPreventsSharedBorrowConflict()
    {
        var repeatable = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func Test() -> int32
            {
                let mut count: int32 = 0;
                let mut inc = () => { count = 1; return count; };
                let a: int32 = inc();
                return inc();
            }
            """);
        Assert.False(repeatable.HasErrors, string.Join("\n", repeatable.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var mutConflict = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func Test() -> int32
            {
                let mut count: int32 = 0;
                let mut inc = () => { count = 1; return count; };
                count = 10;
                return inc();
            }
            """);
        Assert.Contains(mutConflict.Diagnostics, d => d.Code == "MH1003");
    }

    [Fact]
    public void BoundByValueMethodClosure_MovesReceiver_OnCaptureCreation()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Resource
            {
                public inner: Box<int32>;
                public func Consume(this) -> int32
                {
                    return *this.inner;
                }
            }

            public func Test() -> int32
            {
                let r: Resource = new Resource { inner = new Box<int32>(7) };
                let fn = r.Consume;
                let again: int32 = *r.inner;
                return fn();
            }
            """);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1001");
    }
}
