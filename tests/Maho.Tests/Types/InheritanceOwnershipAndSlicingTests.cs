using System.Linq;
using Maho.Resolution;
using Maho.Resolution.Ownership;

namespace Maho.Tests;

public sealed class InheritanceOwnershipAndSlicingTests
{
    private const string Prelude = CompilerTestBed.FullPrelude;

    [Fact]
    public void NonInheritModifier_ValidOnInterfacesAndRejectedOnStructsAndOutOfOrder()
    {
        var valid = Compilation.FromSource(Prelude + """
            public unsealed noninherit interface ICtor<T>
            {
                func InitVal(this mut&, arg: T) -> ();
            }

            public struct Foo : ICtor<int32>
            {
                public val: int32;
                func ICtor.InitVal(this mut&, arg: int32) -> ()
                {
                    this->val = arg;
                }
            }
            """);

        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics));

        var onStruct = Compilation.FromSource(Prelude + """
            public noninherit struct NotAnInterface { public x: int32; }
            """);
        Assert.Contains(onStruct.Diagnostics, d => d.Code is "MH0128" or "MH0129");

        var wrongOrder = Compilation.FromSource(Prelude + """
            public noninherit unsealed interface BadOrder;
            """);
        Assert.Contains(wrongOrder.Diagnostics, d => d.Code == "MH0129");
    }

    [Fact]
    public void NonInheritInterface_StopsConformancePropagationAcrossStructs_WhileNormalInterfacesInherit()
    {
        var rejected = Compilation.FromSource(Prelude + """
            public unsealed noninherit interface ICtor<T>
            {
                func InitVal(this mut&, arg: T) -> ();
            }

            public interface INormal
            {
                func Tag(this&) -> int32;
            }

            public unsealed struct Base : ICtor<int32>, INormal
            {
                public val: int32;
                func ICtor.InitVal(this mut&, arg: int32) -> () { this->val = arg; }
                func INormal.Tag(this&) -> int32 { return this->val; }
            }

            // Does NOT inherit ICtor<int32>, DOES inherit INormal
            public struct Derived : Base
            {
                public extra: int32;
            }

            public func RequireCtor<T>(mut x: T) -> () where T : ICtor<int32> {}
            public func RequireNormal<T>(x: T&) -> int32 where T : INormal { return x->Tag(); }

            public func Bad(d: Derived mut&) -> ()
            {
                RequireCtor::<Derived>(*d);
            }

            public func Good(d: Derived&) -> int32
            {
                return RequireNormal::<Derived>(d);
            }
            """);

        Assert.Contains(rejected.Diagnostics, d => d.Code == "MH0590" && d.Message.Contains("ICtor"));
        Assert.DoesNotContain(rejected.Diagnostics, d => d.Message.Contains("INormal"));

        // Even when Derived declares `: Base, ICtor<int32>`, it cannot satisfy ICtor using Base's method
        var derivedDeclaresCtorWithoutImpl = Compilation.FromSource(Prelude + """
            public unsealed noninherit interface ICtor<T>
            {
                func InitVal(this mut&, arg: T) -> ();
            }

            public unsealed struct Base : ICtor<int32>
            {
                public val: int32;
                func ICtor.InitVal(this mut&, arg: int32) -> () { this->val = arg; }
            }

            public struct Derived : Base, ICtor<int32>
            {
                public extra: int32;
            }
            """);

        Assert.True(derivedDeclaresCtorWithoutImpl.HasErrors);
        Assert.Contains(derivedDeclaresCtorWithoutImpl.Diagnostics, d => d.Code == "MH0550");
    }

    [Fact]
    public void InheritedValueThisMethod_MovesDerivedAndChecksDoubleUse_WhileRefThisBorrowsAndChecksSplitBase()
    {
        var comp = Compilation.FromSource(Prelude + """
            public unsealed struct Root { public root: int32; }
            public unsealed struct Left : Root { public l: int32; }

            public unsealed struct Right : Root
            {
                public r: int32;
                public func GetR(this&) -> int32 { return this->r; }
            }

            public unsealed struct Base
            {
                public id: int32;
                public func Consume(this) -> int32 { return this.id; }
                public func Borrow(this&) -> int32 { return this->id; }
            }

            public struct ChildRes : Base
            {
                public field: Destructible;
            }

            public struct Destructible : Destructor
            {
                public handle: int32;
                func Destructor.Drop(this mut&) -> () {}
            }

            public struct Combined : Left, Right;

            public func DoubleBoundConsume(c: ChildRes) -> int32
            {
                let a: int32 = c.Consume();
                let b: int32 = c.Consume();
                return a;
            }

            public func DoubleUnboundConsume(c: ChildRes) -> int32
            {
                let a: int32 = ChildRes.Consume(c);
                let b: int32 = ChildRes.Consume(c);
                return a;
            }

            public func BoundBorrowConflict(mut c: ChildRes) -> int32
            {
                let mutRef: mut &ChildRes = c;
                let v: int32 = c.Borrow();
                mutRef;
                return v;
            }

            public func BoundSplitCall(c: Combined) -> int32
            {
                return c.GetR();
            }

            public func UnboundSplitCall(c: Combined&) -> int32
            {
                return Combined.GetR(c);
            }

            public func DynSplitCall(c: Combined&) -> int32
            {
                return (c as dyn Right&)->GetR();
            }
            """);

        Assert.Equal(2, comp.Diagnostics.Count(d => d.Code == "MH1001"));
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH1003");
        Assert.Equal(2, comp.Diagnostics.Count(d => d.Code == "MH0555"));
    }

    [Fact]
    public void DeducingThis_DeducesDerivedTypeOnDelegatesAndUnboundFunctions()
    {
        var comp = Compilation.FromSource(Prelude + """
            public unsealed struct Base
            {
                public x: int32;
                public func Read(this&) -> int32 { return this->x; }
                public func Into(this) -> int32 { return this.x; }
            }

            public struct Child : Base
            {
                public y: int32;
            }

            public func Check() -> ()
            {
                let c: Child = new Child { x = 1, y = 2 };
                let dBound = c.Read;
                let fUnbound = Child.Read;
                let fVal = Child.Into;
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics));
        var ctx = comp.Context!;
        var childH = ResolutionContext.GetHandle(Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "Child"));
        var dBoundSym = Assert.Single(ctx.LocalVariableSymbols, l => l.Name.Text == "dBound");
        var fUnboundSym = Assert.Single(ctx.LocalVariableSymbols, l => l.Name.Text == "fUnbound");
        var fValSym = Assert.Single(ctx.LocalVariableSymbols, l => l.Name.Text == "fVal");

        var dBoundFn = Assert.IsType<FunctionSemanticType>(dBoundSym.Type.SpecialType);
        Assert.True(dBoundFn.IsDelegate);
        Assert.Equal(TypeRef.Reference(TypeRef.Resolved(childH)), dBoundFn.ParameterTypes[0]);

        var fUnboundFn = Assert.IsType<FunctionSemanticType>(fUnboundSym.Type.SpecialType);
        Assert.False(fUnboundFn.IsDelegate);
        Assert.Equal(TypeRef.Reference(TypeRef.Resolved(childH)), fUnboundFn.ParameterTypes[0]);

        var fValFn = Assert.IsType<FunctionSemanticType>(fValSym.Type.SpecialType);
        Assert.Equal(TypeRef.Resolved(childH), fValFn.ParameterTypes[0]);
    }

    [Fact]
    public void VirtualValueThisAndChildDestructorInheritedValueThis_ReportMH0595()
    {
        var virtualValue = Compilation.FromSource(Prelude + """
            public unsealed struct Base
            {
                public id: int32;
                public virtual func Consume(this) -> int32 { return this.id; }
            }
            """);
        Assert.Contains(virtualValue.Diagnostics, d => d.Code == "MH0595");

        var childDtorCallsBaseValue = Compilation.FromSource(Prelude + """
            public unsealed struct Base
            {
                public id: int32;
                public func Consume(this) -> int32 { return this.id; }
            }

            public struct ChildDtor : Base, Destructor
            {
                public extra: int32;
                func Destructor.Drop(this mut&) -> () {}
            }

            public func Bad(c: ChildDtor) -> int32
            {
                return c.Consume();
            }
            """);
        Assert.Contains(childDtorCallsBaseValue.Diagnostics, d => d.Code == "MH0595");

        var childDtorRedeclaredOk = Compilation.FromSource(Prelude + """
            public unsealed struct Base
            {
                public id: int32;
                public func Consume(this) -> int32 { return this.id; }
            }

            public struct ChildDtor : Base, Destructor
            {
                public extra: int32;
                func Destructor.Drop(this mut&) -> () {}
                public func Consume(this) -> int32 { return this.extra; }
            }

            public func Good(c: ChildDtor) -> int32
            {
                return c.Consume();
            }
            """);
        Assert.False(childDtorRedeclaredOk.HasErrors, string.Join("\n", childDtorRedeclaredOk.Diagnostics));
    }

    [Fact]
    public void InheritedMoveAndDroppableFields_PropagateToClassifierBorrowEscapeAndDropElaborator()
    {
        var comp = Compilation.FromSource(Prelude + """
            public struct Owned : Destructor
            {
                public handle: int32;
                func Destructor.Drop(this mut&) -> () {}
            }

            public unsealed struct BaseHolder
            {
                public buf: Owned;
            }

            public struct DerivedTag : BaseHolder
            {
                public tag: int32;
            }

            public unsealed struct BaseDtor : Destructor
            {
                public id: int32;
                func Destructor.Drop(this mut&) -> () {}
            }

            public struct DerivedExtraDrop : BaseDtor
            {
                public extraOwned: Owned;
            }

            public func TestDrop(dt: DerivedTag, ded: DerivedExtraDrop) -> ()
            {
            }

            public unsealed struct BaseRef<'a>
            {
                public ptr: int32&'a;
            }

            public struct ChildRef<'a> : BaseRef<'a>
            {
                public extra: int32;
            }

            public func BadEscape<'a>(localVal: int32) -> ChildRef<'a>
            {
                let x: int32 = localVal;
                let cr: ChildRef<'a> = new ChildRef<'a> { ptr = &x, extra = 1 };
                return cr;
            }
            """);

        Assert.Contains(comp.Diagnostics, d => d.Code == "MH1004");

        var ctx = comp.Context!;
        var classifier = new OwnershipTypeClassifier(ctx);
        var derivedTagSym = Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "DerivedTag");
        var derivedTagRef = TypeRef.Resolved(ResolutionContext.GetHandle(derivedTagSym));
        Assert.Equal(OwnershipKind.Move, classifier.Classify(derivedTagRef));
        Assert.True(classifier.RequiresDrop(derivedTagRef));

        var testDropFn = Assert.Single(ctx.FunctionSymbols, f => f.Name.Text == "TestDrop");
        Assert.True(ctx.TryGetOwnershipFacts(ResolutionContext.GetHandle(testDropFn), out var facts));
        var dropFields = facts!.Body.Blocks.SelectMany(b => b.Statements)
            .Where(s => s.Kind == OwnershipStatementKind.Drop)
            .SelectMany(s => s.Place.Projections)
            .Where(p => p.Kind == PlaceProjectionKind.Field && p.Field is not null)
            .Select(p => ctx.GetFieldSymbol(p.Field!.Value)?.Name.Text)
            .ToList();
        Assert.Contains("buf", dropFields);
        Assert.Contains("extraOwned", dropFields);
    }

    [Fact]
    public void GenericBaseConstraint_ConservativeMoveAndSealedCopy_AndConcreteConstraintChecks()
    {
        var comp = Compilation.FromSource(Prelude + """
            public unsealed struct OpenBase { public x: int32; }
            public struct SealedCopy { public x: int32; }
            public struct Unrelated { public y: int32; }

            public struct ChildRes : OpenBase, Destructor
            {
                func Destructor.Drop(this mut&) -> () {}
            }

            public func Dup<T>(x: T) -> () where T : Copy {}

            public func BadOpenCopy<T>(x: T) -> () where T : OpenBase
            {
                (x as Copy);
            }

            public func BadOpenDup<T>(x: T) -> () where T : OpenBase
            {
                Dup::<T>(x);
            }

            public func GoodOpenPlusCopy<T>(x: T) -> () where T : OpenBase, Copy
            {
                Dup::<T>(x);
            }

            public func GoodSealed<T>(x: T) -> () where T : SealedCopy
            {
                Dup::<T>(x);
            }

            public func AcceptOpen<T>(x: T) -> () where T : OpenBase {}

            public struct BoxedOpen<T> where T : OpenBase
            {
                public item: T;
            }

            public extension<T> BoxedOpen<T> where T : OpenBase
            {
                public func Id(this&) -> int32 { return 1; }
            }

            public struct BadDefault<T = Unrelated> where T : OpenBase;
            using BadAlias = BoxedOpen<Unrelated>;

            public func TestCalls(cr: ChildRes, u: Unrelated) -> ()
            {
                AcceptOpen::<ChildRes>(cr);
                AcceptOpen::<Unrelated>(u);
                Dup::<ChildRes>(new ChildRes { x = 1 });
                let bu: BoxedOpen<Unrelated>;
            }
            """);

        // (x as Copy) on T : OpenBase -> MH2045
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH2045");
        // Dup::<T>(x) where T : OpenBase -> MH0590
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH0590" && d.Message.Contains("Copy"));
        // BadDefault -> MH0125 (DefaultGenericConstraintViolation)
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH0125");
        // BadAlias has HasCompatibleConstraints == false
        var badAlias = Assert.Single(comp.Context!.AliasSymbols, a => a.Name.Text == "BadAlias");
        Assert.False(badAlias.HasCompatibleConstraints);
        // AcceptOpen::<Unrelated>(u) & BoxedOpen<Unrelated> -> MH0590 on OpenBase
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH0590" && d.Message.Contains("OpenBase"));
        // GoodOpenPlusCopy::<ChildRes> is not called, while GoodSealed & AcceptOpen::<ChildRes> work without Copy error on OpenBase
        Assert.DoesNotContain(comp.Diagnostics, d => d.Message.Contains("GoodOpenPlusCopy"));
        Assert.DoesNotContain(comp.Diagnostics, d => d.Message.Contains("GoodSealed"));
    }

    [Fact]
    public void OneWayMoveLock_ForbidsCopyAfterMoveBaseOrField_WhileAllowingCopyBaseToMoveChild()
    {
        var bad = Compilation.FromSource(Prelude + """
            public unsealed struct MoveBase : Move
            {
                public id: int32;
            }

            public struct ChildCopyFromMove : MoveBase, Copy;

            public struct Owned : Destructor
            {
                public h: int32;
                func Destructor.Drop(this mut&) -> () {}
            }

            public struct CopyWithMoveField : Copy
            {
                public o: Owned;
            }
            """);

        Assert.Equal(2, bad.Diagnostics.Count(d => d.Code == "MH0562"));

        var good = Compilation.FromSource(Prelude + """
            public unsealed struct CopyBase : Copy
            {
                public id: int32;
            }

            public struct MoveChild : CopyBase, Move
            {
                public m: int32;
            }

            public struct DtorChild : CopyBase, Destructor
            {
                public d: int32;
                func Destructor.Drop(this mut&) -> () {}
            }
            """);

        Assert.False(good.HasErrors, string.Join("\n", good.Diagnostics));
    }

    [Fact]
    public void AllByValueSlicing_Rejected_WhileContiguousRefsAndDynSplitRefsSucceed()
    {
        var comp = Compilation.FromSource(Prelude + """
            public unsealed struct Root { public root: int32; }
            public unsealed struct Left : Root { public l: int32; }
            public unsealed struct Right : Root { public r: int32; }

            public struct SingleChild : Left
            {
                public c: int32;
            }

            public struct Diamond : Left, Right;

            public func TakeLeftVal(v: Left) -> () {}
            public func TakeLeftRef(r: Left&) -> () {}
            public func TakeRightRef(r: Right&) -> () {}
            public func TakeDynRightRef(r: dyn Right&) -> () {}
            public func TakeRightAlias(a: &Right) -> () {}

            public func BadValAssign(s: SingleChild) -> Left
            {
                let b: Left = s;
                return s;
            }

            public func BadValArgAndCast(s: SingleChild) -> ()
            {
                TakeLeftVal(s);
                let c: Left = s as Left;
            }

            public func BadSplitRefAndAlias(d: Diamond&) -> ()
            {
                TakeRightRef(d);
                TakeRightAlias(d);
            }

            public func GoodRefs(s: SingleChild&, d: Diamond&) -> ()
            {
                TakeLeftRef(s);
                TakeDynRightRef(d as dyn Right&);
                TakeLeftRef(d);
            }
            """);

        Assert.Contains(comp.Diagnostics, d => d.Code == "MH2003");
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH2006");
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH2004");
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH2045");
        Assert.Equal(2, comp.Diagnostics.Count(d => d.Code == "MH0555"));
    }

    [Fact]
    public void ImplicitCopyAndMoveConformances_RequireQualifiedCalls_AndForbidUnqualifiedDotCalls()
    {
        var good = Compilation.FromSource(Prelude + """
            public struct Plain
            {
                public v: int32;
            }

            public struct Holder : Destructor
            {
                public h: int32;
                func Destructor.Drop(this mut&) -> () {}
            }

            public func GenericCopy<T>(mut dst: T, src: T&) -> () where T : Copy
            {
                dst.Copy(src);
                (dst as Copy).Copy(src);
            }

            public func Test(pSrc: Plain, mut hSrc: Holder) -> ()
            {
                let mut pDst: Plain = new Plain { v = 0 };
                (pDst as Copy).Copy(&pSrc);
                <Plain as Copy>.Copy(&mut pDst, &pSrc);
                GenericCopy::<Plain>(pDst, &pSrc);

                let mut hDst: Holder = new Holder { h = 0 };
                (hDst as Move).Move(&mut hSrc);
            }
            """);

        Assert.False(good.HasErrors, string.Join("\n", good.Diagnostics));

        var badUnqualified = Compilation.FromSource(Prelude + """
            public struct Plain { public v: int32; }
            public func Bad(mut a: Plain, b: Plain&) -> ()
            {
                a.Copy(b);
            }
            """);

        Assert.Contains(badUnqualified.Diagnostics, d => d.Code == "MH2014");
    }
}
