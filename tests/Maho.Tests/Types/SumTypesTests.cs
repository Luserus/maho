using Maho.Resolution;
using Maho.Syntax;

namespace Maho.Tests;

public sealed class SumTypesTests
{
    private static readonly string Prelude = CompilerTestBed.FullPrelude;

    // ==========================================
    // 1. Enum Declaration & Symbol Discovery
    // ==========================================

    [Fact]
    public void Enum_UnitVariants_DiscoveredCorrectly()
    {
        var compilation = Compilation.FromSource("""
            public enum Color
            {
                Red,
                Green = 2,
                Blue
            }
            """);

        Assert.Empty(compilation.Diagnostics);
        var sumType = Assert.IsType<SumTypeSymbol>(
            Assert.Single(compilation.Context!.TypeSymbols, s => s.Name.Text == "Color"));

        Assert.Equal(3, sumType.EnumVariants.Count);

        var red = compilation.Context.GetEnumVariantSymbol(sumType.EnumVariants[0])!;
        Assert.Equal("Red", red.Name.Text);
        Assert.Equal(EnumVariantKind.Unit, red.VariantKind);
        Assert.Null(red.ExplicitValue);

        var green = compilation.Context.GetEnumVariantSymbol(sumType.EnumVariants[1])!;
        Assert.Equal("Green", green.Name.Text);
        Assert.Equal(EnumVariantKind.Unit, green.VariantKind);
        Assert.NotNull(green.ExplicitValue);

        var blue = compilation.Context.GetEnumVariantSymbol(sumType.EnumVariants[2])!;
        Assert.Equal("Blue", blue.Name.Text);
        Assert.Equal(EnumVariantKind.Unit, blue.VariantKind);
    }

    [Fact]
    public void Enum_TupleVariants_DiscoveredWithParameters()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public enum Event
            {
                KeyPress(code: int32),
                MouseMove(x: int32, y: int32)
            }
            """);

        Assert.Empty(compilation.Diagnostics);
        var sumType = Assert.IsType<SumTypeSymbol>(
            Assert.Single(compilation.Context!.TypeSymbols, s => s.Name.Text == "Event"));

        Assert.Equal(2, sumType.EnumVariants.Count);

        var keyPress = compilation.Context.GetEnumVariantSymbol(sumType.EnumVariants[0])!;
        Assert.Equal("KeyPress", keyPress.Name.Text);
        Assert.Equal(EnumVariantKind.Tuple, keyPress.VariantKind);
        Assert.Single(keyPress.Parameters);

        var mouseMove = compilation.Context.GetEnumVariantSymbol(sumType.EnumVariants[1])!;
        Assert.Equal("MouseMove", mouseMove.Name.Text);
        Assert.Equal(EnumVariantKind.Tuple, mouseMove.VariantKind);
        Assert.Equal(2, mouseMove.Parameters.Count);
    }

    [Fact]
    public void Enum_StructVariants_DiscoveredWithFields()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public enum Message
            {
                Quit,
                Move { x: int32; y: int32; } = 5
            }
            """);

        Assert.Empty(compilation.Diagnostics);
        var sumType = Assert.IsType<SumTypeSymbol>(
            Assert.Single(compilation.Context!.TypeSymbols, s => s.Name.Text == "Message"));

        Assert.Equal(2, sumType.EnumVariants.Count);

        var move = compilation.Context.GetEnumVariantSymbol(sumType.EnumVariants[1])!;
        Assert.Equal("Move", move.Name.Text);
        Assert.Equal(EnumVariantKind.Struct, move.VariantKind);
        Assert.Equal(2, move.Fields.Count);
        Assert.NotNull(move.ExplicitValue);
    }

    [Fact]
    public void Enum_WithDiscriminantType_AndBaseClause()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public trait IDisplay;
            public enum Status with uint8 : IDisplay
            {
                Ok = 0,
                Fail = 1
            }
            """);

        Assert.Empty(compilation.Diagnostics);
        var sumType = Assert.IsType<SumTypeSymbol>(
            Assert.Single(compilation.Context.TypeSymbols, s => s.Name.Text == "Status"));

        Assert.NotNull(sumType.DiscriminantType);
        Assert.Equal(2, sumType.BaseTypes.Count);
        Assert.True(compilation.Context.DiscoveredIntrinsics.TryGet(KnownIntrinsics.Enum, out var enumH));
        Assert.Contains(sumType.BaseTypes, b => b.Handle == enumH);
    }

    [Fact]
    public void Enum_InPlaceStructVariantCreation_Succeeds()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public enum Shape
            {
                Circle { radius: int32; }
            }
            public struct Test
            {
                public func Run() -> ()
                {
                    Shape.Circle { radius = 10 };
                }
            }
            """);

        Assert.Empty(compilation.Diagnostics);
    }

    [Fact]
    public void VariantCreation_OnStructWithoutNew_ReportsMH0630_AndTracksParameterUsage()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct Vector2
            {
                public x: int32;
                public y: int32;
            }
            public func Add(left: Vector2, right: Vector2) -> Vector2
            {
                return Vector2{ x = left.x + right.x, y = left.y + right.y };
            }
            """);

        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0630" && d.Message.Contains("Vector2"));
        Assert.DoesNotContain(compilation.Diagnostics, d => d.Code == "MH4001");
    }

    [Fact]
    public void VariantCreation_OnNonStructVariant_ReportsMH0630()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public enum Shape
            {
                Point;
            }
            public func Run() -> ()
            {
                Shape.Point { x = 1 };
            }
            """);

        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0630" && d.Message.Contains("Point"));
    }

    [Fact]
    public void VariantCreation_StructVariant_ValidatesMissingUnknownAndTypeMismatchFields()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public enum Shape
            {
                Circle { radius: int32; }
            }
            public func Run() -> ()
            {
                Shape.Circle { unknown = 1 };
                Shape.Circle { radius = true };
            }
            """);

        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0578" && d.Message.Contains("radius"));
        Assert.Contains(compilation.Diagnostics, d => d.Message.Contains("unknown"));
        Assert.Contains(compilation.Diagnostics, d => d.Message.Contains("bool"));
    }

    // ==========================================
    // 2. Union Declaration & Algebraic Laws
    // ==========================================

    [Fact]
    public void Union_NominalDeclaration_DiscoveredCorrectly()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct A;
            public struct B;
            public struct C;
            public union U {
                v0: A, v1: B, v2: C;
                public func Foo() -> () { }
            }
            """);

        Assert.Empty(compilation.Diagnostics);
        var sumType = Assert.IsType<SumTypeSymbol>(
            Assert.Single(compilation.Context.TypeSymbols, s => s.Name.Text == "U"));

        Assert.Equal(3, sumType.UnionConstituents.Count);
        Assert.Single(sumType.Methods);
    }

    [Fact]
    public void Union_AnonymousType_Resolved()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct A;
            public struct B;
            public struct Test
            {
                public field: (A | B);
            }
            """);

        Assert.Empty(compilation.Diagnostics);
        var field = Assert.Single(compilation.Context.FieldSymbols, f => f.Name.Text == "field");
        Assert.Equal(TypeRefKind.Union, field.Type.Kind);
        var union = Assert.IsType<UnionSemanticType>(field.Type.SpecialType);
        Assert.Equal(2, union.Variants.Count);
    }

    [Fact]
    public void Union_AlgebraicLaws_Associativity_Idempotence_Commutativity()
    {
        var compilation = Compilation.FromSource("""
            public struct A;
            public struct B;
            public struct C;
            """);

        var typeA = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.Text == "A");
        var typeB = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.Text == "B");
        var typeC = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.Text == "C");

        TypeRef refA = TypeRef.Resolved(ResolutionContext.FindHandleInScope(typeA));
        TypeRef refB = TypeRef.Resolved(ResolutionContext.FindHandleInScope(typeB));
        TypeRef refC = TypeRef.Resolved(ResolutionContext.FindHandleInScope(typeC));

        // 1. Commutativity: (A | B) == (B | A)
        TypeRef u1 = TypeRef.Union([refA, refB]);
        TypeRef u2 = TypeRef.Union([refB, refA]);
        Assert.Equal(u1, u2);
        Assert.Equal(u1.GetHashCode(), u2.GetHashCode());

        // 2. Idempotence: (A | A) == (A |), (A | B | A) == (A | B)
        TypeRef uIdem1 = TypeRef.Union([refA, refA]);
        TypeRef uSingle = TypeRef.Union([refA]);
        Assert.Equal(uSingle, uIdem1);
        Assert.NotEqual(refA, uIdem1);
        Assert.Equal("(A |)", uIdem1.ToDisplayString(compilation.Context));

        TypeRef uIdem2 = TypeRef.Union([refA, refB, refA]);
        Assert.Equal(u1, uIdem2);

        // 3. Associativity: (A | (B | C)) == (A | B | C)
        TypeRef uBC = TypeRef.Union([refB, refC]);
        TypeRef uNested = TypeRef.Union([refA, uBC]);
        TypeRef uFlat = TypeRef.Union([refA, refB, refC]);
        Assert.Equal(uFlat, uNested);
    }

    [Fact]
    public void Union_Subtyping_WideningAllowed()
    {
        var compilation = Compilation.FromSource("""
            public struct A;
            public struct B;
            """);

        var typeA = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.Text == "A");
        var typeB = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.Text == "B");

        TypeRef refA = TypeRef.Resolved(ResolutionContext.FindHandleInScope(typeA));
        TypeRef refB = TypeRef.Resolved(ResolutionContext.FindHandleInScope(typeB));
        TypeRef uAB = TypeRef.Union([refA, refB]);

        Assert.True(uAB.IsAssignableFrom(refA, compilation.Context));
        Assert.True(uAB.IsAssignableFrom(refB, compilation.Context));
        Assert.False(refA.IsAssignableFrom(uAB, compilation.Context));
    }

    // ==========================================
    // 3. Pattern Matching
    // ==========================================

    [Fact]
    public void Match_EnumVariants_Exhaustive_CompilesCleanly()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public enum E
            {
                A,
                B(x: int32),
                C { x: int32; }
            }
            public struct Test
            {
                public func Check(e: E) -> ()
                {
                    match (e)
                    {
                        A => 1,
                        B(x) => 2,
                        C { x } => 3
                    };
                }
            }
            """);

        Assert.Empty(compilation.Diagnostics);
    }

    [Fact]
    public void Match_EnumVariants_Wildcard_Exhaustive()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public enum E
            {
                A,
                B,
                C
            }
            public struct Test
            {
                public func Check(e: E) -> ()
                {
                    match (e)
                    {
                        A => 1,
                        _ => 0
                    };
                }
            }
            """);

        Assert.Empty(compilation.Diagnostics);
    }

    [Fact]
    public void Match_EnumVariants_MissingVariant_EmitsMH0605()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public enum E
            {
                A,
                B,
                C
            }
            public struct Test
            {
                public func Check(e: E) -> ()
                {
                    match (e)
                    {
                        A => 1
                    };
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0605");
        Assert.Contains("missing variant 'B'", diag.Message);
    }

    [Fact]
    public void Match_EnumVariants_InvalidPattern_EmitsMH0607()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public enum E
            {
                A,
                B
            }
            public struct Test
            {
                public func Check(e: E) -> ()
                {
                    match (e)
                    {
                        A => 1,
                        Unknown => 2,
                        _ => 0
                    };
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0607");
        Assert.Contains("pattern 'Unknown' is not a valid variant or constituent of sum type 'E'", diag.Message);
    }

    [Fact]
    public void Match_Union_Exhaustive_CompilesCleanly()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct A;
            public struct B;
            public struct Test
            {
                public func Check(u: (A | B)) -> ()
                {
                    match (u)
                    {
                        a: A => 1,
                        b: B => 2
                    };
                }
            }
            """);

        Assert.Empty(compilation.Diagnostics);
    }

    [Fact]
    public void Match_Union_MissingConstituent_EmitsMH0605()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct A;
            public struct B;
            public struct Test
            {
                public func Check(u: (A | B)) -> ()
                {
                    match (u)
                    {
                        a: A => 1
                    };
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0605");
        Assert.Contains("missing variant 'B'", diag.Message);
    }

    // ==========================================
    // 4. Untagged Sum Types
    // ==========================================

    [Fact]
    public void UntaggedUnion_Definition_DisallowTaggedUsage_EmitsMH0610()
    {
        var compilation = Compilation.FromSource("""
            public struct A;
            public struct B;
            public untagged union RawU { v0: A, v1: B }
            public struct Test
            {
                public field: RawU;
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0610");
        Assert.Contains("'untagged' type 'RawU' must be declared with 'untagged' modifier", diag.Message);
    }

    [Fact]
    public void UntaggedUnion_Definition_UntaggedUsage_Succeeds()
    {
        var compilation = Compilation.FromSource("""
            public struct A;
            public struct B;
            public untagged union RawU { v0: A, v1: B }
            public struct Test
            {
                public field: untagged RawU;
            }
            """);

        Assert.Empty(compilation.Diagnostics);
    }

    [Fact]
    public void Untagged_OnEnum_Rejected()
    {
        var declComp = Compilation.FromSource("""
            public untagged enum BadEnum { A, B }
            """);
        Assert.True(declComp.HasErrors);

        var usageComp = Compilation.FromSource(Prelude + """
            public enum E { A, B; public func Bad(untagged this&) -> () { } }
            public struct Test { public field: untagged E; }
            """);
        Assert.True(usageComp.HasErrors);
    }

    [Fact]
    public void UntaggedUnion_MatchDisallowed_EmitsMH0606()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct A;
            public struct B;
            public struct Test
            {
                public func Check(u: untagged (A | B)) -> ()
                {
                    match (u)
                    {
                        _ => 0
                    };
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0606");
        Assert.Contains("cannot match on untagged sum type", diag.Message);
    }

    // ==========================================
    // 5. Method Dispatch on Sum Types
    // ==========================================

    [Fact]
    public void TaggedInstance_CanCall_OrdinaryAndUntaggedMethods()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct A;
            public struct B;
            public union U {
                v0: A, v1: B;
                public func NormalMethod(this&) -> () { }
                public func UntaggedMethod(untagged this&) -> () { }
            }
            public struct Test
            {
                public func Run(u: U) -> ()
                {
                    u.NormalMethod();
                    u.UntaggedMethod();
                }
            }
            """);

        Assert.Empty(compilation.Diagnostics);
    }

    [Fact]
    public void UntaggedInstance_CallingOrdinaryMethod_EmitsMH0608()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct A;
            public struct B;
            public union U {
                v0: A, v1: B;
                public func NormalMethod(this&) -> () { }
                public func UntaggedMethod(untagged this&) -> () { }
            }
            public struct Test
            {
                public func Run(u: untagged U) -> ()
                {
                    u.NormalMethod();
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0608");
        Assert.Contains("cannot invoke ordinary instance method 'NormalMethod' on untagged sum type 'untagged U'", diag.Message);
    }

    [Fact]
    public void UntaggedInstance_CallingUntaggedMethod_Succeeds()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct A;
            public struct B;
            public union U {
                v0: A, v1: B;
                public func NormalMethod(this&) -> () { }
                public func UntaggedMethod(untagged this&) -> () { }
            }
            public struct Test
            {
                public func Run(u: untagged U) -> ()
                {
                    u.UntaggedMethod();
                }
            }
            """);

        Assert.Empty(compilation.Diagnostics);
    }

    [Fact]
    public void SumType_CallingReceiverlessMethodOnInstance_EmitsMH2020()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public enum E
            {
                A,
                B;
                public func StaticHelper() -> () { }
            }
            public struct Test
            {
                public func Run(e: E) -> ()
                {
                    e.StaticHelper();
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH2020");
        Assert.Contains("static member 'StaticHelper' cannot be accessed with an instance reference", diag.Message);
    }

    [Fact]
    public void SumType_CallingReceiverlessMethodOnTypeName_Succeeds()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public enum E
            {
                A,
                B;
                public func StaticHelper() -> () { }
            }
            public struct Test
            {
                public func Run() -> ()
                {
                    E.StaticHelper();
                }
            }
            """);

        Assert.Empty(compilation.Diagnostics);
    }

    [Fact]
    public void SumType_DirectVariantMethodInvocation_EmitsMH0609()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct A
            {
                public func MethodOnA(&this) -> () { }
            }
            public struct B;
            public struct Test
            {
                public func Run(u: (A | B)) -> ()
                {
                    u.MethodOnA();
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0609");
        Assert.Contains("'MethodOnA' is a variant of sum type '(A | B)'; invoke methods via pattern matching", diag.Message);
    }

    [Fact]
    public void IdempotentUnion_RetainsUnionSemantics_DirectVariantMethodInvocation_EmitsMH0609()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct A
            {
                public func MethodOnA(&this) -> () { }
            }
            public struct Test
            {
                public func Run(u: (A | A)) -> ()
                {
                    u.MethodOnA();
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0609");
        Assert.Contains("'MethodOnA' is a variant of sum type '(A |)'; invoke methods via pattern matching", diag.Message);
    }

    [Fact]
    public void Union_WideningCasts_AnonymousAndNominal_SucceedsAndRejectsNonSuperset()
    {
        var okComp = Compilation.FromSource(Prelude + """
            public struct A;
            public struct B;
            public struct C;
            public union U2 { v0: A, v1: B }
            public union U3 { v0: A, v1: B, v2: C }

            public struct Test
            {
                public func Convert(anon2: (A | B), nom2: U2) -> U3
                {
                    let exact: U2 = anon2 as U2;
                    let widerFromAnon: U3 = anon2 as U3;
                    let widerFromNom: U3 = nom2 as U3;
                    let widenAnon: (A | B | C) = exact as (A | B | C);
                    return widerFromAnon;
                }
            }
            """);

        Assert.False(okComp.HasErrors, string.Join("\n", okComp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var badComp = Compilation.FromSource(Prelude + """
            public struct A;
            public struct B;
            public struct C;
            public union U2 { v0: A, v1: B }

            public func Bad(ac: (A | C)) -> U2
            {
                return ac as U2;
            }
            """);

        Assert.True(badComp.HasErrors);
        Assert.Contains(badComp.Diagnostics, d => d.Code == "MH2045");
    }

    [Fact]
    public void NominalBracedUnion_VariantConstruction_MatchPatterns_And_Members_Succeed()
    {
        var comp = Compilation.FromSource(Prelude + """
            public struct A { public x: int32; }
            public struct B { public y: int32; }

            public union Data
            {
                a: A,
                b: B;

                public func TagCode(this&) -> int32
                {
                    return 7;
                }
            }

            public func Inspect(d1: Data, d2: Data) -> int32
            {
                let v1: Data = Data.a = new A { x = 10 };
                let v2: Data = Data.b = new B { y = 20 };
                let t: int32 = v1.TagCode();
                let r1: int32 = match (d1)
                {
                    Data.a(va) => va.x,
                    xb: Data.b => xb.y
                };
                let r2: int32 = match (d2)
                {
                    _: A => 1,
                    _: B => 2
                };
                return t;
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void NominalBracedUnion_UntaggedDirectAccess_RequiresUnsafe_And_DiagnosticChecks()
    {
        var okUntagged = Compilation.FromSource(Prelude + """
            public struct A { public x: int32; }
            public struct B { public y: int32; }

            public untagged union RawData
            {
                a: A,
                b: B;
            }

            public func ReadUnsafe(u: untagged RawData) -> int32
            {
                unsafe
                {
                    return u.a.x;
                }
            }
            """);

        Assert.False(okUntagged.HasErrors, string.Join("\n", okUntagged.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var badComp = Compilation.FromSource(Prelude + """
            public struct A { public x: int32; }
            public struct B { public y: int32; }

            public union TaggedData { a: A, b: B }
            public untagged union RawData { a: A, b: B }

            public func BadUsage(td: TaggedData, rd: untagged RawData) -> ()
            {
                let badTagged: A = td.a;
                let badBare = TaggedData.a;
                let badSafeUntagged: int32 = rd.a.x;
            }
            """);

        Assert.True(badComp.HasErrors);
        Assert.Contains(badComp.Diagnostics, d => d.Code == "MH0611");
        Assert.Contains(badComp.Diagnostics, d => d.Code == "MH0612");
        Assert.Contains(badComp.Diagnostics, d => d.Code == "MH2040");
    }
}
