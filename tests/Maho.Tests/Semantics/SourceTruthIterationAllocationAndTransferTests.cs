using Maho.Resolution;

namespace Maho.Tests;

public sealed class SourceTruthIterationAllocationAndTransferTests
{
    [Fact]
    public void ArrayAndSlice_WithoutIterableConformance_ReportMH0571()
    {
        var compilation = Compilation.FromSource("""
            intrinsic attribute IntrinsicType(name: Str&);
            intrinsic attribute OperatorFunction(name: Str&);

            [IntrinsicType("Layout")] public interface Layout;
            [IntrinsicType("Sized")] public interface Sized : Layout;
            [IntrinsicType("Int32")] public struct int32;
            [IntrinsicType("Slice")] public struct Slice<T, D : int = 1>;
            [IntrinsicType("Array")] public struct Array<T, N : int, D : int = 1>;

            public interface Iterator<TItem>
            {
                [OperatorFunction("Iterator")]
                func Next(this mut&) -> TItem;
            }

            public interface Iterable<TItem, TIterator>
            {
                [OperatorFunction("Iterable")]
                func Iterate(this&) -> TIterator;
            }

            public func Test(arr: int32[2], slice: int32[]) -> ()
            {
                for ( let x in arr) {}
                for ( let y in slice) {}
            }
            """);

        Assert.Equal(2, compilation.Diagnostics.Count(d => d.Code == "MH0571"));
    }

    [Fact]
    public void FullPrelude_ArrayAndSliceIteration_EnforcesSharedBorrowDuringLoop_AndAllowsMutationAfter()
    {
        var sliceIterOk = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func Run(items: int32[]&) -> ()
            {
                let mut arr: int32[3] = [1, 2, 3];
                for ( let x in arr)
                {
                    let copy: int32 = x;
                }
                arr[0] = 99;

                for ( let y in items)
                {
                    let copy2: int32 = y;
                }
            }
            """);

        Assert.False(sliceIterOk.HasErrors, string.Join("\n", sliceIterOk.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var sliceIterType = Assert.Single(sliceIterOk.Context.TypeSymbols, t => t.Name.Text == "SliceIterator");
        Assert.False(sliceIterType.Flags.HasFlag(TypeFlags.Intrinsic));

        var mutateDuringLoop = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func BadLoop() -> ()
            {
                let mut arr: int32[3] = [1, 2, 3];
                for ( let x in arr)
                {
                    arr[0] = 99;
                }
            }
            """);

        Assert.Contains(mutateDuringLoop.Diagnostics, d => d.Code == "MH1003");
    }

    [Fact]
    public void Str_Indexing_ResolvesThroughIndexerGetter()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func FirstByte(s: Str&, idx: nuint) -> uint8
            {
                return s[idx];
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Destructor_WithNonMutReceiver_ReportsMH0560()
    {
        var compilation = Compilation.FromSource("""
            public attribute OperatorFunction(name: &Str);

            public interface BadDtor
            {
                [OperatorFunction("Destructor")]
                func Drop(&this) -> ();
            }
            """);

        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0560");
    }

    [Fact]
    public void NewAndPut_ValueTypeFallback_CustomAllocator_AndDiagnostics()
    {
        var valid = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Item
            {
                public v: int32;
            }

            public struct CustomAlloc : Allocator
            {
                public id: int32;
                public func Allocate(this mut&, size: nuint, alignment: nuint) -> ValType* { return default; }
                public func Deallocate(this mut&, ptr: ValType*, size: nuint, alignment: nuint) -> () {}
            }

            public func CreateItems() -> ()
            {
                let b1: Box<Item> = new Box<Item>(new Item { v = 1 });
                let onStack: Item = new Item { v = 5 };
            }
            """);

        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var implicitAllocFallbackRejected = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Item
            {
                public v: int32;
            }

            public struct CustomAlloc : Allocator
            {
                public id: int32;
                public func Allocate(this mut&, size: nuint, alignment: nuint) -> ValType* { return default; }
                public func Deallocate(this mut&, ptr: ValType*, size: nuint, alignment: nuint) -> () {}
            }

            public func BadAllocArgs() -> ()
            {
                let alloc: CustomAlloc = new CustomAlloc { id = 3 };
                let b2 = new<CustomAlloc> Item { v = 2 };
                let b3 = new(alloc) Item { v = 4 };
            }
            """);

        Assert.Equal(2, implicitAllocFallbackRejected.Diagnostics.Count(d => d.Code == "MH0591"));

        var missingValType = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public class NonVal
            {
                public v: int32;
            }

            public func Bad() -> ()
            {
                let a = new NonVal { v = 1 };
            }
            """);

        Assert.Single(missingValType.Diagnostics, d => d.Code == "MH0589");

        var twoArityReferenceRejected = Compilation.FromSource(
            CompilerTestBed.FullPrelude.Replace(
                "public struct Reference<T> : ValType, Arrow<T&>, Deref<T&>, ExplicitCast<ValType*> where T : Layout",
                "public struct Reference<T, A> : ValType, Arrow<T&>, Deref<T&>, ExplicitCast<ValType*> where T : Layout") + """
            public struct Item
            {
                public v: int32;
            }

            public func BadNew() -> ()
            {
                let x: Item = new Item { v = 1 };
            }
            """);

        Assert.Contains(twoArityReferenceRejected.Diagnostics, d => d.Code == "MH0020");
        Assert.DoesNotContain(twoArityReferenceRejected.Diagnostics, d => d.Code == "MH0588");
    }

    [Fact]
    public void Mutability_NonCoercion_EnforcedForAliasReferenceAndPointer()
    {
        var invalidAlias = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func BadAlias(x: int32) -> ()
            {
                let imm: &int32 = x;
                let mutAlias: mut &int32 = imm;
            }
            """);
        Assert.True(invalidAlias.HasErrors);

        var invalidRef = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func BadRef(imm: int32&) -> int32 mut&
            {
                return imm;
            }
            """);
        Assert.True(invalidRef.HasErrors);

        var invalidPtr = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func BadPtr(imm: int32*) -> int32 mut*
            {
                return imm;
            }
            """);
        Assert.True(invalidPtr.HasErrors);

        var downgradeValid = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func Downgrade(mut x: int32, mr: int32 mut&, mp: int32 mut*) -> ()
            {
                let ma: mut &int32 = x;
                let a: &int32 = ma;
                let r: int32& = mr;
                let p: int32* = mp;
            }
            """);
        Assert.False(downgradeValid.HasErrors, string.Join("\n", downgradeValid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Assignment_DispatchesExplicitOperatorWhenImplemented_ElsePrimitiveCopyOrMove()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface Assign<TRhs>
            {
                [OperatorFunction("Assignment")]
                func Assign(this mut&, rhs: TRhs) -> ();
            }

            public struct CustomTarget : Assign<int32>
            {
                public value: int32;
                func Assign.Assign(this mut&, rhs: int32) -> ()
                {
                    this->value = rhs;
                }
            }

            public func Test() -> ()
            {
                let mut t: CustomTarget = new CustomTarget { value = 0 };
                t = 42;
                let mut n: int32 = 1;
                n = 2;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void TransferHierarchy_DefaultGenericAssumesMove_CopyRejectsMoveAndTransfer_MoveRejectsCopy()
    {
        var genericDefaultMoves = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func TakeTwice<T>(x: T) -> ()
            {
                let a: T = x;
                let b: T = x;
            }
            """);
        Assert.Contains(genericDefaultMoves.Diagnostics, d => d.Code == "MH1001");

        var copyConstraintRejects = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Handle : Move
            {
                public fd: int32;
            }

            public struct WrapMove
            {
                public inner: Handle;
            }

            public func Dup<T>(x: T) -> () where T : Copy
            {
                let a: T = x;
                let b: T = x;
            }

            public func PassUnconstrained<U>(u: U) -> ()
            {
                Dup::<U>(u);
            }

            public func PassMove(h: Handle, w: WrapMove) -> ()
            {
                Dup::<Handle>(h);
                Dup::<WrapMove>(w);
            }
            """);

        Assert.True(copyConstraintRejects.Diagnostics.Count(d => d.Code == "MH0590") >= 3);

        var structuralCopyAndMoveValid = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct PlainPair
            {
                public a: int32;
                public b: int32;
            }

            public struct Handle : Move
            {
                public fd: int32;
            }

            public struct MoveWrapper
            {
                public inner: Handle;
            }

            public func TakeCopy<T>(x: T) -> T where T : Copy
            {
                let a: T = x;
                return x;
            }

            public func TakeMove<T>(x: T) -> () where T : Move {}

            public func Run(p: PlainPair, h: Handle, w: MoveWrapper) -> ()
            {
                let c: PlainPair = TakeCopy::<PlainPair>(p);
                TakeMove::<Handle>(h);
                TakeMove::<MoveWrapper>(w);
            }
            """);

        Assert.False(structuralCopyAndMoveValid.HasErrors, string.Join("\n", structuralCopyAndMoveValid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var moveRejectsCopy = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func OnlyMove<T>(x: T) -> () where T : Move {}

            public func Run(n: int32) -> ()
            {
                OnlyMove::<int32>(n);
            }
            """);
        Assert.Contains(moveRejectsCopy.Diagnostics, d => d.Code == "MH0590");
    }

    [Fact]
    public void Box_ValueConstruction_SliceAlloc_And_UnsizedCoercion_WorkAndEnforceBoxArity()
    {
        var validClean = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface IWidget { func Score(this&) -> int32; }

            public struct Widget : IWidget, Destructor
            {
                public x: int32;
                public y: int32;

                public func Construct(this mut&, x: int32, y: int32) -> ()
                {
                    this->x = x;
                    this->y = y;
                }

                func IWidget.Score(this&) -> int32 { return this->x; }
                func Destructor.Drop(this mut&) -> () {}
            }

            public struct Pool { public id: int32; }
            public interface NewInPool<T : this = this>
            {
                [OperatorFunction("New")]
                func New(p: Pool) -> Box<T>;
            }

            public struct PooledItem : NewInPool
            {
                public v: int32;
                func NewInPool.New(p: Pool) -> Box<PooledItem>
                {
                    return new Box<PooledItem>(new PooledItem { v = p.id });
                }
            }

            public func BuildBox(pool: Pool, count: nuint) -> Box<PooledItem>
            {
                let b1: Box<Widget> = new Box<Widget>(new Widget(10, 20));
                let coerced: Box<IWidget> = new Box<Widget>(new Widget(1, 2));
                let sliceBox: Box<int32[]> = Box::<int32[]>.Alloc(count);
                return new(pool) PooledItem { v = 5 };
            }
            """);

        Assert.False(validClean.HasErrors, string.Join("\n", validClean.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var badTwoArityBox = Compilation.FromSource("""
            intrinsic attribute IntrinsicType(name: Str&);
            intrinsic attribute IntrinsicFunction(signature: Str&);
            intrinsic attribute OperatorFunction(name: Str&);
            [IntrinsicType("Layout")] public interface Layout;
            [IntrinsicType("Sized")] public interface Sized : Layout;
            [IntrinsicType("ValueType")] public struct ValType;
            [IntrinsicType("Struct")] public struct Struct : ValType;
            [IntrinsicType("UInt8")] public struct uint8;
            [IntrinsicType("Int32")] public struct int32;
            [IntrinsicType("NUInt")] public struct nuint;
            [IntrinsicType("Str")] public struct Str;
            [IntrinsicType("Metadata")] public struct Metadata<T> where T : Layout;
            [IntrinsicType("MutableReference")] public struct MutableReference<T> where T : Layout;

            [IntrinsicType("Optional")]
            public enum Optional<T, A>
            {
                Some(value: T),
                None;
            }
            """);

        Assert.Contains(badTwoArityBox.Diagnostics, d => d.Code == "MH0020");
        Assert.DoesNotContain(badTwoArityBox.Diagnostics, d => d.Code == "MH0588");

        var customGenericAllocNeedsNewOp = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct CustomAlloc : Allocator
            {
                public id: int32;
                public func Allocate(this mut&, size: nuint, alignment: nuint) -> ValType* { return default; }
                public func Deallocate(this mut&, ptr: ValType*, size: nuint, alignment: nuint) -> () {}
            }
            public struct Item { public v: int32; }

            public func BadExplicitAlloc() -> ()
            {
                let b = new<CustomAlloc> Item { v = 1 };
            }
            """);

        Assert.Contains(customGenericAllocNeedsNewOp.Diagnostics, d => d.Code == "MH0591");
    }

    [Fact]
    public void StaticStructFields_TypeAccessMutabilityAndSkippedInOwnershipAndNew()
    {
        var valid = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct MoveResource : Destructor
            {
                public handle: int32;
                func Destructor.Drop(this mut&) -> () {}
            }

            public struct Counter
            {
                public static mut mutCount: int32;
                public static immCount: int32;
                public static const constCount: int32 = 42;
                public static mut staticMove: MoveResource;
                public instanceVal: int32;

                public func ResetStatic() -> ()
                {
                    mutCount = 0;
                    Counter.mutCount = 1;
                }

                public func StaticBump() -> int32
                {
                    mutCount = 2;
                    return Counter.immCount;
                }
            }

            public func RequireCopy<T>(v: T) -> () where T : Copy
            {
            }

            public func TestValid(mut c: Counter) -> int32
            {
                Counter.mutCount = 10;
                let r: int32 = Counter.mutCount;
                let imm: int32 = Counter.immCount;
                let cnst: int32 = Counter.constCount;
                let fresh: Counter = new Counter { instanceVal = 7 };
                RequireCopy::<Counter>(fresh);
                return r;
            }
            """);

        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var invalid = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Counter
            {
                public static mut mutCount: int32;
                public static immCount: int32;
                public static const constCount: int32 = 42;
                public instanceVal: int32;

                public func BadThisStatic(this&) -> int32
                {
                    return this->mutCount;
                }
            }

            public func TestInvalid(c: Counter) -> ()
            {
                Counter.immCount = 1;
                Counter.constCount = 2;
                let a = c.mutCount;
                let b = Counter.instanceVal;
            }
            """);

        var allDiags = string.Join("\n", invalid.Diagnostics.Select(d => $"{d.Code}: {d.Message}"));
        Assert.True(invalid.HasErrors, allDiags);
        Assert.True(invalid.Diagnostics.Count(d => d.Code == "MH2020") == 2, allDiags);
        Assert.True(invalid.Diagnostics.Count(d => d.Code == "MH2019") == 1, allDiags);
        Assert.True(invalid.Diagnostics.Count(d => d.Code == "MH2038") == 2, allDiags);
    }
}
