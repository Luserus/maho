namespace Maho.Tests.Semantics;

public sealed class DefiniteInitializationTests
{
    private const string StructPrelude = CompilerTestBed.FullPrelude + """
        public struct Empty
        {
            public func Ping(this&) -> int32 { return 7; }
        }

        public struct Pair
        {
            public a: int32;
            public b: int32;

            public func First(this&) -> int32 { return this->a; }
            public func Second(this&) -> int32 { return this->b; }
        }

        public struct Cell<T>
        {
            public val: T;
        }
        """;

    [Fact]
    public void UninitializedScalarLocal_Read_ReportsMH1000()
    {
        var compilation = Compilation.FromSource(StructPrelude + """
            public func Test() -> int32
            {
                let x: int32;
                return x;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1000");
    }

    [Fact]
    public void UninitializedStruct_MethodCallOrPartialRead_ReportsMH1000()
    {
        var wholeCall = Compilation.FromSource(StructPrelude + """
            public func Test() -> int32
            {
                let p: Pair;
                return p.First();
            }
            """);

        Assert.True(wholeCall.HasErrors);
        Assert.Contains(wholeCall.Diagnostics, d => d.Code == "MH1000");

        var partialCall = Compilation.FromSource(StructPrelude + """
            public func Test() -> int32
            {
                let p: Pair;
                p.a = 10;
                return p.First();
            }
            """);

        Assert.True(partialCall.HasErrors);
        Assert.Contains(partialCall.Diagnostics, d => d.Code == "MH1000");

        var unreadField = Compilation.FromSource(StructPrelude + """
            public func Test() -> int32
            {
                let p: Pair;
                p.a = 10;
                return p.b;
            }
            """);

        Assert.True(unreadField.HasErrors);
        Assert.Contains(unreadField.Diagnostics, d => d.Code == "MH1000");
    }

    [Fact]
    public void ZeroSizedEmptyStruct_AndEmptyTuple_AlwaysInitialized_Succeeds()
    {
        var compilation = Compilation.FromSource(StructPrelude + """
            public func Test() -> int32
            {
                let e: Empty;
                let u: ();
                let d: Empty = default;
                let c: Empty = new Empty();
                return e.Ping();
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void PiecewiseFieldInitialization_PromotesStructWhenAllFieldsAssigned()
    {
        var compilation = Compilation.FromSource(StructPrelude + """
            public func Test() -> int32
            {
                let p: Pair;
                p.a = 10;
                let first: int32 = p.a;
                p.b = 20;
                let second: int32 = p.Second();
                return first;
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void DirectStructInitializer_ValidAndMissingOrDuplicateFields_ChecksMH0578()
    {
        var valid = Compilation.FromSource(StructPrelude + """
            public func Test() -> int32
            {
                let p: Pair = new Pair { a = 3, b = 4 };
                let bx: Cell<int32> = new Cell<int32> { val = 5 };
                return p.First();
            }
            """);

        Assert.False(valid.HasErrors);

        var missing = Compilation.FromSource(StructPrelude + """
            public func Test() -> Pair
            {
                return new Pair { a = 3 };
            }
            """);

        Assert.True(missing.HasErrors);
        Assert.Contains(missing.Diagnostics, d => d.Code == "MH0578");

        var duplicate = Compilation.FromSource(StructPrelude + """
            public func Test() -> Pair
            {
                return new Pair { a = 3, a = 4, b = 5 };
            }
            """);

        Assert.True(duplicate.HasErrors);
        Assert.Contains(duplicate.Diagnostics, d => d.Code == "MH0578");
    }

    [Fact]
    public void PiecewiseOrDirectInit_WithInaccessibleField_ReportsMH0574()
    {
        const string sourceWithSecret = StructPrelude + """
            public struct Secret
            {
                private hidden: int32;
                public shown: int32;

                public func MakeInside(this&) -> Secret
                {
                    let s: Secret;
                    s.hidden = 1;
                    s.shown = 2;
                    return s;
                }
            }
            """;

        var validInside = Compilation.FromSource(sourceWithSecret + """
            public func Test() -> int32
            {
                let s: Secret = default;
                let inside: Secret = s.MakeInside();
                return inside.shown;
            }
            """);

        Assert.False(validInside.HasErrors);

        var piecewiseOutside = Compilation.FromSource(sourceWithSecret + """
            public func BadPiecewise() -> int32
            {
                let s: Secret;
                s.shown = 1;
                return 0;
            }
            """);

        Assert.True(piecewiseOutside.HasErrors);
        Assert.Contains(piecewiseOutside.Diagnostics, d => d.Code == "MH0574");

        var directInitOutside = Compilation.FromSource(sourceWithSecret + """
            public func BadDirect() -> Secret
            {
                return new Secret { hidden = 1, shown = 2 };
            }
            """);

        Assert.True(directInitOutside.HasErrors);
        Assert.Contains(directInitOutside.Diagnostics, d => d.Code == "MH0574");
    }

    [Fact]
    public void ConditionalInitialization_ReportsMH1002_WhileMoveReportsMH1001()
    {
        var uninitBranch = Compilation.FromSource(StructPrelude + """
            public func Test(cond: bool) -> int32
            {
                let x: int32;
                if (cond)
                {
                    x = 1;
                }
                return x;
            }
            """);

        Assert.True(uninitBranch.HasErrors);
        Assert.Contains(uninitBranch.Diagnostics, d => d.Code == "MH1002");

        var bothBranches = Compilation.FromSource(StructPrelude + """
            public func Test(cond: bool) -> int32
            {
                let x: int32;
                if (cond)
                {
                    x = 1;
                }
                else
                {
                    x = 2;
                }
                return x;
            }
            """);

        Assert.False(bothBranches.HasErrors);

        var conditionalMove = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Handle : Move
            {
                public id: int32;
            }

            public func Consume(h: Handle) -> () {}

            public func Test(cond: bool) -> ()
            {
                let h: Handle = new Handle { id = 1 };
                if (cond)
                {
                    Consume(h);
                }
                Consume(h);
            }
            """);

        Assert.True(conditionalMove.HasErrors);
        Assert.Contains(conditionalMove.Diagnostics, d => d.Code == "MH1001");
    }

    [Fact]
    public void UninitializedTupleDestructuring_TracksDefiniteInit_ReportsMH1002WhenPartial()
    {
        var okComp = Compilation.FromSource(StructPrelude + """
            public func ValidInit() -> int32
            {
                let (a, b): (int32, int32);
                a = 1;
                b = 2;
                return a;
            }
            """);

        Assert.False(okComp.HasErrors, string.Join("\n", okComp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var partialComp = Compilation.FromSource(StructPrelude + """
            public func PartialInit() -> int32
            {
                let (mut a, b): (int32, int32);
                a = 1;
                a = 2;
                return b;
            }
            """);

        Assert.True(partialComp.HasErrors);
        Assert.Contains(partialComp.Diagnostics, d => d.Code == "MH1000");
    }
}
