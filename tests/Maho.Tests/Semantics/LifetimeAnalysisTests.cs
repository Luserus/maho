using Maho.Resolution.Ownership;
using Maho.Resolution;

namespace Maho.Tests;

public sealed class LifetimeAnalysisTests
{
    [Fact]
    public void Parameters_StartInitialized_InOwnershipBody()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func Read(value: int32) -> int32 { return value; }
            """);

        var function = Assert.Single(compilation.Context.FunctionSymbols, f => f.Name.Text == "Read");
        Assert.True(compilation.Context.TryGetOwnershipFacts(ResolutionContext.GetHandle(function), out var facts));
        var parameter = compilation.Context.GetParameterSymbol(Assert.Single(function.Parameters))!;
        Assert.Contains(facts!.Body.Entry.Statements, statement =>
            statement.Kind == OwnershipStatementKind.Assign && ReferenceEquals(statement.Place.Root, parameter));
        Assert.DoesNotContain(compilation.Diagnostics, d => d.Code == "MH1002");
    }

    [Fact]
    public void ImplicitMove_ReportsSecondUse()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Resource : Move;

            public func Consume(resource: Resource) -> () {}

            public func Test()
            {
                let value: Resource;
                Consume(value);
                Consume(value);
            }
            """);

        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1001");
    }

    [Fact]
    public void ConditionalMove_ReportsPossibleSecondUse()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Resource : Move;

            public func Consume(resource: Resource) -> () {}

            public func Test(choose: bool)
            {
                let value: Resource;
                if (choose) Consume(value);
                Consume(value);
            }
            """);

        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1001");
    }

    [Fact]
    public void SafeAlias_PreventsMovingItsReferent()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Resource : Move;

            public func Consume(resource: Resource) -> () {}

            public func Test(value: Resource)
            {
                let view: &Resource = value;
                Consume(value);
                view;
            }
            """);

        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1003");
    }

    [Fact]
    public void SafeAlias_EndsAfterItsLastUse()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Resource : Move;

            public func Consume(resource: Resource) -> () {}

            public func Test(value: Resource)
            {
                let view: &Resource = value;
                view;
                Consume(value);
            }
            """);

        Assert.DoesNotContain(compilation.Diagnostics, d => d.Code == "MH1003");
    }

    [Fact]
    public void SafeReference_UsesIntrinsicDeref_AndKeepsReferentBorrowed()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Resource : Move;

            public func Consume(resource: Resource) -> () {}

            public func ReadThroughReference(value: int32) -> int32
            {
                let reference: int32& = &value;
                return *reference;
            }

            public func ReferencePreventsMove(value: Resource) -> ()
            {
                let reference: Resource& = &value;
                Consume(value);
                *reference;
            }
            """);

        Assert.DoesNotContain(compilation.Diagnostics, d => d.Code == "MH2013");
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1003");
    }

    [Fact]
    public void AliasToValue_ImplicitlyCopiesTheReferent()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func CopyAlias(value: int32) -> int32
            {
                let alias: &int32 = value;
                let copy: int32 = alias;
                return copy;
            }

            public func CopyDeref(value: int32) -> int32
            {
                let reference: int32& = &value;
                let copy: int32 = *reference;
                return copy;
            }
            """);

        Assert.DoesNotContain(compilation.Diagnostics, diagnostic => diagnostic.Code is "MH1001" or "MH1003" or "MH1005");
    }

    [Fact]
    public void AliasToMoveOnlyValue_ReportsCopyErrorWithoutMovingReferent()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Resource : Move;

            public func CannotCopy(value: Resource) -> ()
            {
                let alias: &Resource = value;
                let copy: Resource = alias;
                alias;
            }
            """);

        Assert.Contains(compilation.Diagnostics, diagnostic => diagnostic.Code == "MH1005");
        Assert.DoesNotContain(compilation.Diagnostics, diagnostic => diagnostic.Code == "MH1001");
    }

    [Fact]
    public void Reborrow_KeepsOriginalReferentBorrowed()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Resource : Move;

            public func Consume(resource: Resource) -> () {}

            public func Test(value: Resource)
            {
                let first: &Resource = value;
                let second: &Resource = first;
                Consume(value);
                second;
            }
            """);

        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1003");
    }

    [Fact]
    public void DestructorValue_GetsDropBeforeStorageDeath()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Resource : Destructor
            {
                public func Drop(this mut&) -> () {}
            }

            public func Consume(resource: Resource) -> () {}
            """);

        var function = Assert.Single(compilation.Context.FunctionSymbols, f => f.Name.Text == "Consume");
        Assert.True(compilation.Context.TryGetOwnershipFacts(ResolutionContext.GetHandle(function), out var facts));
        Assert.Contains(facts!.Body.Entry.Statements, statement => statement.Kind == OwnershipStatementKind.Drop);
    }

    [Fact]
    public void ReturningAliasOfLocal_ReportsEscape()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Box { value: int32; }

            public func Escape() -> Box&
            {
                let local: Box;
                let alias: &Box = local;
                return &alias;
            }
            """);

        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1004");
    }

    [Fact]
    public void PartialMove_CompositeStruct_AllowsIndividualFieldMove()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Resource : Move;

            public struct Pair
            {
                public a: Resource;
                public b: Resource;
            }

            public func Consume(r: Resource) -> () {}

            public func Test() -> ()
            {
                let p: Pair;
                Consume(p.a);
                Consume(p.b);
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void PartialMove_ReuseMovedField_ReportsMH1001()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Resource : Move;

            public struct Pair
            {
                public a: Resource;
                public b: Resource;
            }

            public func Consume(r: Resource) -> () {}

            public func Test() -> ()
            {
                let p: Pair;
                Consume(p.a);
                Consume(p.a);
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1001");
    }

    [Fact]
    public void PartialMove_WholeObjectMoveInvariant_ReportsMH1007()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Resource : Move;

            public struct Pair
            {
                public a: Resource;
                public b: Resource;
            }

            public func Consume(r: Resource) -> () {}
            public func ConsumePair(p: Pair) -> () {}

            public func Test() -> ()
            {
                let p: Pair;
                Consume(p.a);
                ConsumePair(p);
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1007");
    }

    [Fact]
    public void PartialMove_Reinitialization_AllowsWholeObjectMove()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Resource : Move;

            public struct Pair
            {
                public a: Resource;
                public b: Resource;
            }

            public func Consume(r: Resource) -> () {}
            public func ConsumePair(p: Pair) -> () {}

            public func Test() -> ()
            {
                let p: Pair;
                let r1: Resource;
                let r2: Resource;
                p.a = r1;
                p.b = r2;
                Consume(p.a);
                let replacement: Resource;
                p.a = replacement;
                ConsumePair(p);
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void MonolithicType_PartialMoveDisallowed_ReportsMH1006()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Resource : Move;

            public struct Monolithic : Move
            {
                public res: Resource;
            }

            public func Consume(r: Resource) -> () {}

            public func Test() -> ()
            {
                let m: Monolithic;
                Consume(m.res);
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1006");
    }

    [Fact]
    public void DisjointFieldBorrows_DistinctFields_DoNotConflict()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Pair
            {
                public a: int32;
                public b: int32;
            }

            public func Test() -> ()
            {
                let mut p: Pair = default;
                let refA: mut &int32 = p.a;
                let refB: mut &int32 = p.b;
                refA = 10;
                refB = 20;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void DropElaborator_EmitsConditionalDrop_WhenFieldConditionallyMoved()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Resource : Destructor
            {
                public func Drop(this mut&) -> () {}
            }

            public struct Pair
            {
                public a: Resource;
                public b: Resource;
            }

            public func Consume(r: Resource) -> () {}

            public func Test(cond: bool) -> ()
            {
                let p: Pair;
                let r1: Resource;
                let r2: Resource;
                p.a = r1;
                p.b = r2;
                if (cond)
                {
                    Consume(p.a);
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var function = Assert.Single(compilation.Context.FunctionSymbols, f => f.Name.Text == "Test");
        Assert.True(compilation.Context.TryGetOwnershipFacts(ResolutionContext.GetHandle(function), out var facts));

        var fieldA = Assert.Single(compilation.Context.FieldSymbols, f => f.Name.Text == "a");
        var fieldB = Assert.Single(compilation.Context.FieldSymbols, f => f.Name.Text == "b");
        var handleA = ResolutionContext.GetHandle(fieldA);
        var handleB = ResolutionContext.GetHandle(fieldB);

        var allDrops = facts!.Body.Blocks.SelectMany(b => b.Statements)
            .Where(s => s.Kind == OwnershipStatementKind.Drop)
            .ToList();

        // Field 'a' was conditionally moved in 'if (cond)', so on scope exit it is conditionally dropped
        Assert.Contains(allDrops, d => d.Conditional && d.Place.Projections.Any(p => p.Field == handleA));
        // Field 'b' was never moved, so on scope exit it is unconditionally dropped
        Assert.Contains(allDrops, d => !d.Conditional && d.Place.Projections.Any(p => p.Field == handleB));
    }

    [Fact]
    public void TemporaryMaterialization_MutThisReceiver_Succeeds()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Counter
            {
                public count: int32;
                public func Increment(this mut&) -> ()
                {
                    this->count = 42;
                }
            }

            public func MakeCounter() -> Counter
            {
                let c: Counter = default;
                return c;
            }

            public func Test() -> ()
            {
                let mut c: Counter = default;
                c.Increment();
                MakeCounter().Increment();
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void TemporaryBorrow_EscapingToLocal_ReportsMH1008()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func Test() -> ()
            {
                let addr = &42;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1008");
    }

    [Fact]
    public void TemporaryBorrow_EscapingReturn_ReportsMH1008()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func Test() -> int32&
            {
                return &42;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1008");
    }
}
