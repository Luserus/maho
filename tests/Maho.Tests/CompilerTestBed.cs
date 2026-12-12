using Maho.Diagnostics;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Tests;

internal static class CompilerTestBed
{
    public const string FullPrelude = """
        intrinsic attribute IntrinsicType(name: Str&);

        intrinsic attribute IntrinsicFunction(signature: Str&);

        intrinsic attribute IntrinsicProperty(signature: Str&);

        intrinsic attribute OperatorFunction(name: Str&);

        [IntrinsicType("Layout")]
        public interface Layout;

        [IntrinsicType("Sized")]
        public interface Sized : Layout;

        [IntrinsicType("Unsized")]
        public interface Unsized : Layout;

        [IntrinsicType("Transfer")]
        public interface Transfer;

        [IntrinsicType("Move")]
        public unsealed noninherit interface Move<T : this = this> : Transfer
        {
            [OperatorFunction("Move")]
            func Move(this mut&, src: T mut&) -> ();
        }

        [IntrinsicType("Copy")]
        public unsealed noninherit interface Copy<T : this = this> : Transfer
        {
            [OperatorFunction("Copy")]
            func Copy(this mut&, src: T&) -> ();
        }

        public unsealed noninherit interface Destructor : Move
        {
            [OperatorFunction("Destructor")]
            func Drop(this mut&) -> ();
        }

        public unsealed interface OwningDeref<TReturn>
        {
            [OperatorFunction("OwningDeref")]
            func OwningDeref(this mut&) -> TReturn;
        }

        public unsealed interface ExplicitCast<TTarget>
        {
            [OperatorFunction("ExplicitCast")]
            func Cast(this&) -> TTarget;
        }

        public unsealed interface IndexerGetter<TIndex, TReturn>
        {
            [OperatorFunction("IndexerGetter")]
            func Get(this&, index: TIndex) -> TReturn;
        }

        public unsealed interface GenericGet<TReturn, TKeys... : any>
        {
            [OperatorFunction("GenericGet")]
            func Get(this&) -> TReturn;
        }

        public unsealed interface GenericGetMut<TReturn, TKeys... : any>
        {
            [OperatorFunction("GenericGetMut")]
            func Get(this mut&) -> TReturn;
        }

        public unsealed interface GenericSet<TValue, TKeys... : any>
        {
            [OperatorFunction("GenericSet")]
            func Set(this mut&, value: TValue);
        }

        [IntrinsicType("UInt8")]
        public struct uint8
        {
            [IntrinsicFunction("UInt8.<u8>")]
            public literal u8(v: int);
        }

        [IntrinsicType("Int8")]
        public struct int8
        {
            [IntrinsicFunction("Int8.<i8>")]
            public literal i8(v: int);
        }

        [IntrinsicType("Int16")]
        public struct int16
        {
            [IntrinsicFunction("Int16.<i16>")]
            public literal i16(v: int);
        }

        [IntrinsicType("Int32")]
        public struct int32
        {
            [IntrinsicFunction("Int32.<i32>")]
            public literal i32(v: int);
        }

        [IntrinsicType("Int64")]
        public struct int64
        {
            [IntrinsicFunction("Int64.<i64>")]
            public literal i64(v: int);
        }

        [IntrinsicType("NUInt")]
        public struct nuint
        {
            [IntrinsicFunction("NUInt.<nu>")]
            public literal nu(v: int);
        }


        [IntrinsicType("Bool")]
        public struct bool;

        [IntrinsicType("Metadata")]
        public struct Metadata<T> : ValType where T : Layout
        {
            [IntrinsicFunction("Metadata.Size()")]
            public func Size(this&) -> nuint;

            [IntrinsicFunction("Metadata.Align()")]
            public func Align(this&) -> nuint;
        }

        public unsealed interface AddressOf<TReturn>
        {
            [OperatorFunction("AddressOf")]
            func AddressOf(this&) -> TReturn;
        }

        public unsealed interface AddressOfMut<TReturn>
        {
            [OperatorFunction("AddressOfMut")]
            func AddressOf(this mut&) -> TReturn;
        }

        public unsealed interface Deref<TReturn>
        {
            [OperatorFunction("Dereference")]
            func Deref(this&) -> TReturn;
        }

        [IntrinsicType("Reference")]
        public struct Reference<T> : ValType, Arrow<T&>, Deref<T&>, ExplicitCast<ValType*> where T : Layout
        {
            public raw: nuint;
            public metadata: Metadata<T>;

            [IntrinsicFunction("Reference.Deref()")]
            func Deref.Deref(this&) -> T&;

            [IntrinsicFunction("Reference.Cast<ValType*>()")]
            func ExplicitCast.Cast(this&) -> ValType*;

            [IntrinsicFunction("Reference.Arrow()")]
            func Arrow.Arrow(this&) -> T&;
        }

        [IntrinsicType("MutableReference")]
        public struct MutableReference<T> : ValType, Arrow<T mut&>, Deref<T mut&>, ExplicitCast<ValType*> where T : Layout
        {
            public raw: nuint;
            public metadata: Metadata<T>;

            [IntrinsicFunction("MutableReference.Deref()")]
            func Deref.Deref(this&) -> T mut&;

            [IntrinsicFunction("MutableReference.Cast<ValType*>()")]
            func ExplicitCast.Cast(this&) -> ValType*;

            [IntrinsicFunction("MutableReference.Arrow()")]
            func Arrow.Arrow(this&) -> T mut&;
        }

        public struct SliceIterator<T, D : int = 1> : Iterator<T>
        {
            public data: T[]&;
            public index: nuint;

            func Iterator.Next(this mut&) -> T
            {
                return (*this->data)[this->index];
            }
        }

        [IntrinsicType("Slice")]
        public struct Slice<T, D : int = 1> : ValType, Iterable<T, SliceIterator<T, D>>
        {
            [IntrinsicProperty("Slice.Length")]
            public Length: nuint { get; }

            func Iterable.Iterate(this&) -> SliceIterator<T, D>
            {
                return new SliceIterator<T, D> { data = this, index = 0 };
            }
        }

        [IntrinsicType("Array")]
        public struct Array<T, N : int, D : int = 1> : ValType, Iterable<T, SliceIterator<T, D>>
        {
            [IntrinsicFunction("Array.AsSlice()")]
            public func AsSlice(this&) -> T[]&;

            func Iterable.Iterate(this&) -> SliceIterator<T, D>
            {
                return new SliceIterator<T, D> { data = this->AsSlice(), index = 0 };
            }
        }

        [IntrinsicType("Str")]
        public struct Str : IndexerGetter<nuint, uint8>
        {
            public data: uint8[];

            [IntrinsicFunction("Str.<s>")]
            public literal s(v: str) -> Str&'static;

            func IndexerGetter.Get(this&, index: nuint) -> uint8
            {
                return this->data[index];
            }
        }

        [IntrinsicType("Pointer")]
        public struct Pointer<T> : ValType, Arrow<T&>, Deref<T&> where T : Layout
        {
            public addr: nuint;
            public metadata: Metadata<T>;

            [IntrinsicFunction("Pointer.Deref()")]
            func Deref.Deref(this&) -> T&;

            [IntrinsicFunction("Pointer.Arrow()")]
            func Arrow.Arrow(this&) -> T&;
        }

        [IntrinsicType("MutablePointer")]
        public struct MutablePointer<T> : ValType, Arrow<T mut&>, Deref<T mut&> where T : Layout
        {
            public addr: nuint;
            public metadata: Metadata<T>;

            [IntrinsicFunction("MutablePointer.Deref()")]
            func Deref.Deref(this&) -> T mut&;

            [IntrinsicFunction("MutablePointer.Arrow()")]
            func Arrow.Arrow(this&) -> T mut&;

            [IntrinsicFunction("MutablePointer.AllocUninit")]
            public func AllocUninit<TVal>() -> TVal mut*;

            [IntrinsicFunction("Ptr.WriteUninit")]
            public func WriteUninit<TVal>(dst: TVal mut*, value: TVal) -> ();

            [IntrinsicFunction("MutablePointer.AsMutRef")]
            public func AsMutRef<TVal>(ptr: TVal mut*) -> TVal mut&;

            [IntrinsicFunction("MutablePointer.AllocSlice")]
            public func AllocSlice<TVal>(len: nuint) -> TVal[] mut&;
        }

        [IntrinsicType("ValueType")]
        public struct ValType : AddressOf<(derive ValType)&>, AddressOfMut<(derive ValType) mut&>
        {
            [IntrinsicFunction("ValueType.AddressOf()")]
            func AddressOf.AddressOf(this&) -> ValType&;

            [IntrinsicFunction("ValueType.AddressOfMut()")]
            func AddressOfMut.AddressOf(this mut&) -> ValType mut&;
        }

        [IntrinsicType("Struct")]
        public struct Struct : ValType;

        [IntrinsicType("Enum")]
        public struct Enum : ValType;

        public unsealed interface Deconstruct<T...>
        {
            [OperatorFunction("Deconstruct")]
            func Deconstruct(this&) -> (T...);
        }

        public unsealed interface DeconstructMut<T...>
        {
            [OperatorFunction("DeconstructMut")]
            func Deconstruct(this mut&) -> (T mut&...);
        }

        [IntrinsicType("Tuple")]
        public struct Tuple<T...> : ValType, Deconstruct<T...>, DeconstructMut<T...>
        {
            public item...: T...;

            [IntrinsicFunction("Tuple.Deconstruct()")]
            func Deconstruct.Deconstruct(this&) -> (T...);

            [IntrinsicFunction("Tuple.DeconstructMut()")]
            func DeconstructMut.Deconstruct(this mut&) -> (T mut&...);
        }

        public extension<TElements..., N : int> Tuple<TElements...> : GenericGet<TElements...[N]&, N>, GenericGetMut<TElements...[N] mut&, N>, GenericSet<TElements...[N], N>
        {
            func GenericGet.Get(this&) -> TElements...[N]& { return &this.item...[N]; }
            func GenericGetMut.Get(this mut&) -> TElements...[N] mut& { return &mut this.item...[N]; }
            func GenericSet.Set(this mut&, value: TElements...[N]) { this.item...[N] = value; }
        }

        public unsealed interface Iterator<TItem>
        {
            [OperatorFunction("Iterator")]
            func Next(this mut&) -> TItem;
        }

        public unsealed interface Iterable<TItem, TIterator>
        {
            [OperatorFunction("Iterable")]
            func Iterate(this&) -> TIterator;
        }

        public unsealed interface Callable<TReturn, TParams...>
        {
            [OperatorFunction("Callable")]
            func Invoke(this&, args: TParams) -> TReturn;
        }

        public unsealed interface CallableMut<TReturn, TParams...>
        {
            [OperatorFunction("CallableMut")]
            func Invoke(this mut&, args: TParams) -> TReturn;
        }

        public unsealed interface CallableOnce<TReturn, TParams...>
        {
            [OperatorFunction("CallableOnce")]
            func Invoke(this, args: TParams) -> TReturn;
        }

        [IntrinsicType("Function")]
        public struct Function<TReturn, TParams...> : ValType, Callable<TReturn, TParams...>, CallableMut<TReturn, TParams...>, CallableOnce<TReturn, TParams...>
        {
            public codeAddress: nuint;
            [IntrinsicFunction("Function.Invoke(TParams...)")]
            func Callable.Invoke(this&, args: TParams) -> TReturn;
            [IntrinsicFunction("Function.Invoke(TParams...)")]
            func CallableMut.Invoke(this mut&, args: TParams) -> TReturn;
            [IntrinsicFunction("Function.Invoke(TParams...)")]
            func CallableOnce.Invoke(this, args: TParams) -> TReturn;
        }

        [IntrinsicType("Delegate")]
        public struct Delegate<TReturn, TParams...> : ValType, Callable<TReturn, TParams...>, CallableMut<TReturn, TParams...>, CallableOnce<TReturn, TParams...>
        {
            public codeAddress: nuint;
            [IntrinsicFunction("Delegate.Invoke(TParams...)")]
            func Callable.Invoke(this&, args: TParams) -> TReturn;
            [IntrinsicFunction("Delegate.Invoke(TParams...)")]
            func CallableMut.Invoke(this mut&, args: TParams) -> TReturn;
            [IntrinsicFunction("Delegate.Invoke(TParams...)")]
            func CallableOnce.Invoke(this, args: TParams) -> TReturn;
        }

        public unsealed interface Allocator
        {
            func Allocate(this mut&, size: nuint, alignment: nuint) -> ValType*;
            func Deallocate(this mut&, ptr: ValType*, size: nuint, alignment: nuint) -> ();
        }

        public struct GlobalAllocator
        {
            public static mut instance: Allocator mut*;

            public func Allocate(size: nuint, alignment: nuint) -> ValType*
            {
                return (*GlobalAllocator.instance).Allocate(size, alignment);
            }

            public func Free(ptr: ValType*, size: nuint, alignment: nuint) -> ()
            {
                (*GlobalAllocator.instance).Deallocate(ptr, size, alignment);
            }
        }

        public unsealed interface Arrow<TReturn>
        {
            [OperatorFunction("IndirectMemberAccess")]
            func Arrow(this&) -> TReturn;
        }

        public struct Box<T> : Destructor, Arrow<T&>, Deref<T&>, OwningDeref<T mut&> where T : Layout
        {
            public pointer: T mut&;

            func Destructor.Drop(this mut&) -> ()
            {
                GlobalAllocator.Free(this->pointer as ValType*, this->pointer.metadata.Size(), this->pointer.metadata.Align());
            }

            func Arrow.Arrow(this&) -> T&
            {
                return this->pointer;
            }

            func Deref.Deref(this&) -> T&
            {
                return this->pointer;
            }

            func OwningDeref.OwningDeref(this mut&) -> T mut&
            {
                return this->pointer;
            }
        }

        public extension<T> Box<T> where T : Sized
        {
            public func Construct(this mut&, value: T) -> ()
            {
                let raw: T mut* = MutablePointer::<T>.AllocUninit::<T>();
                MutablePointer::<T>.WriteUninit::<T>(raw, value);
                this->pointer = MutablePointer::<T>.AsMutRef::<T>(raw);
            }

            public func Emplace<F>(init: F) -> Box<T> where F : CallableOnce<T>
            {
                return new Box<T>(init());
            }
        }

        public extension<T> Box<T[]> where T : Sized
        {
            public func Alloc(len: nuint) -> Box<T[]>
            {
                return new Box<T[]> { pointer = MutablePointer::<T>.AllocSlice::<T>(len) };
            }
        }

        [IntrinsicType("Throwable")]
        public unsealed interface Throwable;

        public unsealed interface StaticConstructor
        {
            [OperatorFunction("StaticConstructor")]
            func Init() -> ();
        }
        """;

    public static (SourceText Text, DiagnosticsManager Diagnostics, Lexer Lexer) Lex(string source)
    {
        SourceText text = new(source);
        DiagnosticsManager diagnostics = new(text);
        Lexer lexer = new(text, diagnostics);
        lexer.Lex();
        return (text, diagnostics, lexer);
    }

    public static (SourceText Text, DiagnosticsManager Diagnostics, Parser Parser, CompilationUnit Root) Parse(string source)
    {
        var (text, diagnostics, lexer) = Lex(source);
        Parser parser = new(text, diagnostics);
        CompilationUnit root = parser.Parse(lexer.Tokens);
        return (text, diagnostics, parser, root);
    }
}
