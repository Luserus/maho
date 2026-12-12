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
                func InitVal(this mut&, T arg) -> ();
            }

            public struct Foo : ICtor<int32>
            {
                public int32 val;
                func ICtor.InitVal(this mut&, int32 arg) -> ()
                {
                    this->val = arg;
                }
            }
            """);

        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics));

        var onStruct = Compilation.FromSource(Prelude + """
            public noninherit struct NotAnInterface { public int32 x; }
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
                func InitVal(this mut&, T arg) -> ();
            }

            public interface INormal
            {
                func Tag(this&) -> int32;
            }

            public unsealed struct Base : ICtor<int32>, INormal
            {
                public int32 val;
                func ICtor.InitVal(this mut&, int32 arg) -> () { this->val = arg; }
                func INormal.Tag(this&) -> int32 { return this->val; }
            }

            // Does NOT inherit ICtor<int32>, DOES inherit INormal
            public struct Derived : Base
            {
                public int32 extra;
            }

            public func RequireCtor<T>(mut T x) -> () where T : ICtor<int32> {}
            public func RequireNormal<T>(T& x) -> int32 where T : INormal { return x->Tag(); }

            public func Bad(Derived mut& d) -> ()
            {
                RequireCtor::<Derived>(*d);
            }

            public func Good(Derived& d) -> int32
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
                func InitVal(this mut&, T arg) -> ();
            }

            public unsealed struct Base : ICtor<int32>
            {
                public int32 val;
                func ICtor.InitVal(this mut&, int32 arg) -> () { this->val = arg; }
            }

            public struct Derived : Base, ICtor<int32>
            {
                public int32 extra;
            }
            """);

        Assert.True(derivedDeclaresCtorWithoutImpl.HasErrors);
        Assert.Contains(derivedDeclaresCtorWithoutImpl.Diagnostics, d => d.Code == "MH0550");
    }

    [Fact]
    public void InheritedValueThisMethod_MovesDerivedAndChecksDoubleUse_WhileRefThisBorrowsAndChecksSplitBase()
    {
        var comp = Compilation.FromSource(Prelude + """
            public unsealed struct Root { public int32 root; }
            public unsealed struct Left : Root { public int32 l; }

            public unsealed struct Right : Root
            {
                public int32 r;
                public func GetR(this&) -> int32 { return this->r; }
            }

            public unsealed struct Base
            {
                public int32 id;
                public func Consume(this) -> int32 { return this.id; }
                public func Borrow(this&) -> int32 { return this->id; }
            }

            public struct ChildRes : Base
            {
                public Destructible field;
            }

            public struct Destructible : Destructor
            {
                public int32 handle;
                func Destructor.Drop(this mut&) -> () {}
            }

            public struct Combined : Left, Right;

            public func DoubleBoundConsume(ChildRes c) -> int32
            {
                int32 a = c.Consume();
                int32 b = c.Consume();
                return a;
            }

            public func DoubleUnboundConsume(ChildRes c) -> int32
            {
                int32 a = ChildRes.Consume(c);
                int32 b = ChildRes.Consume(c);
                return a;
            }

            public func BoundBorrowConflict(mut ChildRes c) -> int32
            {
                mut &ChildRes mutRef = c;
                int32 v = c.Borrow();
                mutRef;
                return v;
            }

            public func BoundSplitCall(Combined c) -> int32
            {
                return c.GetR();
            }

            public func UnboundSplitCall(Combined& c) -> int32
            {
                return Combined.GetR(c);
            }

            public func DynSplitCall(Combined& c) -> int32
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
                public int32 x;
                public func Read(this&) -> int32 { return this->x; }
                public func Into(this) -> int32 { return this.x; }
            }

            public struct Child : Base
            {
                public int32 y;
            }

            public func Check() -> ()
            {
                Child c = new Child { x = 1, y = 2 };
                var dBound = c.Read;
                var fUnbound = Child.Read;
                var fVal = Child.Into;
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
                public int32 id;
                public virtual func Consume(this) -> int32 { return this.id; }
            }
            """);
        Assert.Contains(virtualValue.Diagnostics, d => d.Code == "MH0595");

        var childDtorCallsBaseValue = Compilation.FromSource(Prelude + """
            public unsealed struct Base
            {
                public int32 id;
                public func Consume(this) -> int32 { return this.id; }
            }

            public struct ChildDtor : Base, Destructor
            {
                public int32 extra;
                func Destructor.Drop(this mut&) -> () {}
            }

            public func Bad(ChildDtor c) -> int32
            {
                return c.Consume();
            }
            """);
        Assert.Contains(childDtorCallsBaseValue.Diagnostics, d => d.Code == "MH0595");

        var childDtorRedeclaredOk = Compilation.FromSource(Prelude + """
            public unsealed struct Base
            {
                public int32 id;
                public func Consume(this) -> int32 { return this.id; }
            }

            public struct ChildDtor : Base, Destructor
            {
                public int32 extra;
                func Destructor.Drop(this mut&) -> () {}
                public func Consume(this) -> int32 { return this.extra; }
            }

            public func Good(ChildDtor c) -> int32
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
                public int32 handle;
                func Destructor.Drop(this mut&) -> () {}
            }

            public unsealed struct BaseHolder
            {
                public Owned buf;
            }

            public struct DerivedTag : BaseHolder
            {
                public int32 tag;
            }

            public unsealed struct BaseDtor : Destructor
            {
                public int32 id;
                func Destructor.Drop(this mut&) -> () {}
            }

            public struct DerivedExtraDrop : BaseDtor
            {
                public Owned extraOwned;
            }

            public func TestDrop(DerivedTag dt, DerivedExtraDrop ded) -> ()
            {
            }

            public unsealed struct BaseRef<'a>
            {
                public int32&'a ptr;
            }

            public struct ChildRef<'a> : BaseRef<'a>
            {
                public int32 extra;
            }

            public func BadEscape<'a>(int32 localVal) -> ChildRef<'a>
            {
                int32 x = localVal;
                ChildRef<'a> cr = new ChildRef<'a> { ptr = &x, extra = 1 };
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
            public unsealed struct OpenBase { public int32 x; }
            public struct SealedCopy { public int32 x; }
            public struct Unrelated { public int32 y; }

            public struct ChildRes : OpenBase, Destructor
            {
                func Destructor.Drop(this mut&) -> () {}
            }

            public func Dup<T>(T x) -> () where T : Copy {}

            public func BadOpenCopy<T>(T x) -> () where T : OpenBase
            {
                (x as Copy);
            }

            public func BadOpenDup<T>(T x) -> () where T : OpenBase
            {
                Dup::<T>(x);
            }

            public func GoodOpenPlusCopy<T>(T x) -> () where T : OpenBase, Copy
            {
                Dup::<T>(x);
            }

            public func GoodSealed<T>(T x) -> () where T : SealedCopy
            {
                Dup::<T>(x);
            }

            public func AcceptOpen<T>(T x) -> () where T : OpenBase {}

            public struct BoxedOpen<T> where T : OpenBase
            {
                public T item;
            }

            public extension<T> BoxedOpen<T> where T : OpenBase
            {
                public func Id(this&) -> int32 { return 1; }
            }

            public struct BadDefault<T = Unrelated> where T : OpenBase;
            using BadAlias = BoxedOpen<Unrelated>;

            public func TestCalls(ChildRes cr, Unrelated u) -> ()
            {
                AcceptOpen::<ChildRes>(cr);
                AcceptOpen::<Unrelated>(u);
                Dup::<ChildRes>(new ChildRes { x = 1 });
                BoxedOpen<Unrelated> bu;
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
                public int32 id;
            }

            public struct ChildCopyFromMove : MoveBase, Copy;

            public struct Owned : Destructor
            {
                public int32 h;
                func Destructor.Drop(this mut&) -> () {}
            }

            public struct CopyWithMoveField : Copy
            {
                public Owned o;
            }
            """);

        Assert.Equal(2, bad.Diagnostics.Count(d => d.Code == "MH0562"));

        var good = Compilation.FromSource(Prelude + """
            public unsealed struct CopyBase : Copy
            {
                public int32 id;
            }

            public struct MoveChild : CopyBase, Move
            {
                public int32 m;
            }

            public struct DtorChild : CopyBase, Destructor
            {
                public int32 d;
                func Destructor.Drop(this mut&) -> () {}
            }
            """);

        Assert.False(good.HasErrors, string.Join("\n", good.Diagnostics));
    }

    [Fact]
    public void AllByValueSlicing_Rejected_WhileContiguousRefsAndDynSplitRefsSucceed()
    {
        var comp = Compilation.FromSource(Prelude + """
            public unsealed struct Root { public int32 root; }
            public unsealed struct Left : Root { public int32 l; }
            public unsealed struct Right : Root { public int32 r; }

            public struct SingleChild : Left
            {
                public int32 c;
            }

            public struct Diamond : Left, Right;

            public func TakeLeftVal(Left v) -> () {}
            public func TakeLeftRef(Left& r) -> () {}
            public func TakeRightRef(Right& r) -> () {}
            public func TakeDynRightRef(dyn Right& r) -> () {}
            public func TakeRightAlias(&Right a) -> () {}

            public func BadValAssign(SingleChild s) -> Left
            {
                Left b = s;
                return s;
            }

            public func BadValArgAndCast(SingleChild s) -> ()
            {
                TakeLeftVal(s);
                Left c = s as Left;
            }

            public func BadSplitRefAndAlias(Diamond& d) -> ()
            {
                TakeRightRef(d);
                TakeRightAlias(d);
            }

            public func GoodRefs(SingleChild& s, Diamond& d) -> ()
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
                public int32 v;
            }

            public struct Holder : Destructor
            {
                public int32 h;
                func Destructor.Drop(this mut&) -> () {}
            }

            public func GenericCopy<T>(mut T dst, T& src) -> () where T : Copy
            {
                dst.Copy(src);
                (dst as Copy).Copy(src);
            }

            public func Test(Plain pSrc, mut Holder hSrc) -> ()
            {
                mut Plain pDst = new Plain { v = 0 };
                (pDst as Copy).Copy(&pSrc);
                <Plain as Copy>.Copy(&mut pDst, &pSrc);
                GenericCopy::<Plain>(pDst, &pSrc);

                mut Holder hDst = new Holder { h = 0 };
                (hDst as Move).Move(&mut hSrc);
            }
            """);

        Assert.False(good.HasErrors, string.Join("\n", good.Diagnostics));

        var badUnqualified = Compilation.FromSource(Prelude + """
            public struct Plain { public int32 v; }
            public func Bad(mut Plain a, Plain& b) -> ()
            {
                a.Copy(b);
            }
            """);

        Assert.Contains(badUnqualified.Diagnostics, d => d.Code == "MH2014");
    }
}
