using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Maho.Diagnostics;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Tests;

internal static partial class CompilerTestBed
{
    private static readonly Lazy<Compilation> cachedFullPrelude = new(static () =>
        Compilation.FromSource(FullPrelude, filePath: "__prelude__/FullPrelude.mh", options: CompilationOptions.Default with { AllowManaged = true }));

    private static readonly Lazy<Compilation> cachedStdCore = new(static () =>
    {
        string stdCorePath = TestWorkspaceHelper.GetFile("Std.Core.mh");
        string source = File.ReadAllText(stdCorePath);
        // Make top-level intrinsic types/traits/enums/extensions public in the cached reference copy so
        // downstream test compilations can reuse CachedStdCoreComp without hitting MH0523.
        string publicized = PublicizedTopLevelDeclRegex.Replace(source, "public $1");
        return Compilation.FromSource(publicized, filePath: stdCorePath, options: CompilationOptions.Default with { AllowManaged = true });
    });

    [GeneratedRegex(@"^((?:(?:unsealed|sealed|noninherit|managed|constonly|const|unsafe|unsafeonly|partial|untagged)\s+)*(?:struct|enum|trait|class|union|extension)\b)", RegexOptions.Multiline)]
    private static partial Regex PublicizedTopLevelDeclRegex { get; }

    private static readonly ConcurrentDictionary<string, Compilation> cachedCustomPreludes = new(StringComparer.Ordinal);

    /// <summary>Gets a lazily compiled, immutable, thread-safe <see cref="Compilation"/> of <see cref="FullPrelude"/>.</summary>
    public static Compilation CachedFullPrelude => cachedFullPrelude.Value;

    /// <summary>Gets a lazily compiled, immutable, thread-safe <see cref="Compilation"/> of <c>Std.Core.mh</c>.</summary>
    public static Compilation CachedStdCoreComp => cachedStdCore.Value;

    /// <summary>Gets or compiles a cached <see cref="Compilation"/> for an arbitrary prelude source string.</summary>
    public static Compilation GetCachedPrelude(string preludeSource, string filePath = "__prelude__/CustomPrelude.mh", CompilationOptions? options = null)
    {
        string key = $"{filePath}|{options?.AllowManaged}|{options?.GlobalUnsafeEnabled}|{preludeSource}";
        return cachedCustomPreludes.GetOrAdd(key, _ =>
            Compilation.FromSource(preludeSource, filePath: filePath, options: options ?? CompilationOptions.Default with { AllowManaged = true }));
    }

    /// <summary>Compiles <paramref name="source"/> referencing the shared <see cref="CachedFullPrelude"/> instead of re-parsing it.</summary>
    public static Compilation CompileWithPrelude(
        string source,
        string filePath = "source.mh",
        CompilationOptions? options = null,
        IReadOnlyList<Compilation>? extraReferences = null,
        Compilation? cachedCompilation = null)
    {
        IReadOnlyList<Compilation> refs = extraReferences is { Count: > 0 }
            ? [CachedFullPrelude, .. extraReferences]
            : [CachedFullPrelude];
        return Compilation.FromSource(source, filePath, options, refs, cachedCompilation);
    }

    /// <summary>Compiles <paramref name="source"/> referencing the shared <see cref="CachedStdCoreComp"/> instead of re-parsing <c>Std.Core.mh</c>.</summary>
    public static Compilation CompileWithStdCore(
        string source,
        string filePath = "source.mh",
        CompilationOptions? options = null,
        IReadOnlyList<Compilation>? extraReferences = null)
    {
        string effectiveSource = source.Contains("using Std;", StringComparison.Ordinal)
            ? source
            : "using Std;\n" + source;
        IReadOnlyList<Compilation> refs = extraReferences is { Count: > 0 }
            ? [CachedStdCoreComp, .. extraReferences]
            : [CachedStdCoreComp];
        return Compilation.FromSource(effectiveSource, filePath, options, refs);
    }

    /// <summary>Compiles <paramref name="source"/> referencing a cached compilation of <paramref name="preludeSource"/>.</summary>
    public static Compilation CompileWithCachedPrelude(
        string preludeSource,
        string source,
        string filePath = "source.mh",
        CompilationOptions? options = null,
        string preludeFilePath = "__prelude__/CustomPrelude.mh") =>
        Compilation.FromSource(source, filePath, options, [GetCachedPrelude(preludeSource, preludeFilePath)]);

    public const string FullPrelude = """
        intrinsic attribute IntrinsicType(name: Str&);

        intrinsic attribute IntrinsicFunction(signature: Str&);

        intrinsic attribute IntrinsicProperty(signature: Str&);

        intrinsic attribute OperatorFunction(name: Str&);

        [IntrinsicType("Layout")]
        public trait Layout;

        [IntrinsicType("Sized")]
        public trait Sized : Layout;


        [IntrinsicType("Managed")]
        public trait Managed : Layout;


        [IntrinsicType("Transfer")]
        public trait Transfer;

        [IntrinsicType("Move")]
        public unsealed noninherit trait Move : Transfer
        {
            [OperatorFunction("Move")]
            func Move(this mut&, src: self mut&) -> ();
        }

        [IntrinsicType("Copy")]
        public unsealed noninherit trait Copy : Transfer
        {
            [OperatorFunction("Copy")]
            func Copy(this mut&, src: self&) -> ();
        }

        public unsealed noninherit trait Destructor
        {
            [OperatorFunction("Destructor")]
            func Drop(this mut&) -> ();
        }

        public unsealed noninherit managed trait Finalizer
        {
            [OperatorFunction("Finalizer")]
            func Finalize(ref mut this) -> ();
        }

        public unsealed trait OwningDeref<TReturn>
        {
            [OperatorFunction("OwningDeref")]
            func OwningDeref(this mut&) -> TReturn;
        }

        public unsealed trait ExplicitCast<TTarget>
        {
            [OperatorFunction("ExplicitCast")]
            func Cast(this&) -> TTarget;
        }

        public unsealed trait IndexerGetter<TIndex, TReturn>
        {
            [OperatorFunction("IndexerGetter")]
            func Get(this&, index: TIndex) -> TReturn;
        }

        public unsealed trait GenericGet<TReturn, TKeys... : any>
        {
            [OperatorFunction("GenericGet")]
            func Get(this&) -> TReturn;
        }

        public unsealed trait GenericGetMut<TReturn, TKeys... : any>
        {
            [OperatorFunction("GenericGetMut")]
            func Get(this mut&) -> TReturn;
        }

        public unsealed trait GenericSet<TValue, TKeys... : any>
        {
            [OperatorFunction("GenericSet")]
            func Set(this mut&, value: TValue);
        }

        [IntrinsicType("UInt8")]
        public struct uint8
        {
            [IntrinsicFunction("UInt8.<u8>")]
            public literal u8<v: int>;
        }

        [IntrinsicType("Int8")]
        public struct int8
        {
            [IntrinsicFunction("Int8.<i8>")]
            public literal i8<v: int>;
        }

        [IntrinsicType("Int16")]
        public struct int16
        {
            [IntrinsicFunction("Int16.<i16>")]
            public literal i16<v: int>;
        }

        [IntrinsicType("Int32")]
        public struct int32
        {
            [IntrinsicFunction("Int32.<i32>")]
            public literal i32<v: int>;
        }

        [IntrinsicType("Int64")]
        public struct int64
        {
            [IntrinsicFunction("Int64.<i64>")]
            public literal i64<v: int>;
        }

        [IntrinsicType("NUInt")]
        public struct nuint
        {
            [IntrinsicFunction("NUInt.<nu>")]
            public literal nu<v: int>;
        }


        public unsealed trait BitwiseAnd<TResult, TRight>
        {
            [OperatorFunction("BitwiseAnd")]
            func BitwiseAnd(this, rhs: TRight) -> TResult;
        }

        public unsealed trait BitwiseOr<TResult, TRight>
        {
            [OperatorFunction("BitwiseOr")]
            func BitwiseOr(this, rhs: TRight) -> TResult;
        }

        public unsealed trait BitwiseXor<TResult, TRight>
        {
            [OperatorFunction("BitwiseXor")]
            func BitwiseXor(this, rhs: TRight) -> TResult;
        }

        public unsealed trait BitwiseNot<TResult>
        {
            [OperatorFunction("BitwiseNot")]
            func BitwiseNot(this) -> TResult;
        }

        public unsealed trait LogicalAnd<TResult, TRight>
        {
            [OperatorFunction("LogicalAnd")]
            func LogicalAnd(this, rhs: TRight) -> TResult;
        }

        public unsealed trait LogicalOr<TResult, TRight>
        {
            [OperatorFunction("LogicalOr")]
            func LogicalOr(this, rhs: TRight) -> TResult;
        }

        public unsealed trait LogicalNot<TResult>
        {
            [OperatorFunction("LogicalNot")]
            func LogicalNot(this) -> TResult;
        }

        public unsealed trait Equality<TResult = bool, TRight>
        {
            [OperatorFunction("Equality")]
            func Equality(this, rhs: TRight) -> TResult;
        }

        public unsealed trait Inequality<TResult = bool, TRight>
        {
            [OperatorFunction("Inequality")]
            func Inequality(this, rhs: TRight) -> TResult;
        }

        [IntrinsicType("Bool")]
        public struct bool : BitwiseAnd<bool, bool>,
                           BitwiseOr<bool, bool>,
                           BitwiseXor<bool, bool>,
                           BitwiseNot<bool>,
                           LogicalAnd<bool, bool>,
                           LogicalOr<bool, bool>,
                           LogicalNot<bool>,
                           Equality<bool, bool>,
                           Inequality<bool, bool>
        {
            [IntrinsicFunction("Bool.BitwiseAnd(Bool)")]
            func BitwiseAnd.BitwiseAnd(this, rhs: bool) -> bool;

            [IntrinsicFunction("Bool.BitwiseOr(Bool)")]
            func BitwiseOr.BitwiseOr(this, rhs: bool) -> bool;

            [IntrinsicFunction("Bool.BitwiseXor(Bool)")]
            func BitwiseXor.BitwiseXor(this, rhs: bool) -> bool;

            [IntrinsicFunction("Bool.BitwiseNot()")]
            func BitwiseNot.BitwiseNot(this) -> bool;

            [IntrinsicFunction("Bool.LogicalAnd(Bool)")]
            func LogicalAnd.LogicalAnd(this, rhs: bool) -> bool;

            [IntrinsicFunction("Bool.LogicalOr(Bool)")]
            func LogicalOr.LogicalOr(this, rhs: bool) -> bool;

            [IntrinsicFunction("Bool.LogicalNot()")]
            func LogicalNot.LogicalNot(this) -> bool;

            [IntrinsicFunction("Bool.Equality(Bool)")]
            func Equality.Equality(this, rhs: bool) -> bool;

            [IntrinsicFunction("Bool.Inequality(Bool)")]
            func Inequality.Inequality(this, rhs: bool) -> bool;
        }

        [IntrinsicType("Metadata")]
        public struct Metadata<T> where T : ?Sized, ?Managed
        {
            [IntrinsicFunction("Metadata.Size()")]
            public func Size(this&) -> nuint;

            [IntrinsicFunction("Metadata.Align()")]
            public func Align(this&) -> nuint;
        }

        public unsealed trait AddressOf<TReturn>
        {
            [OperatorFunction("AddressOf")]
            func AddressOf(this&) -> TReturn;
        }

        public unsealed trait AddressOfMut<TReturn>
        {
            [OperatorFunction("AddressOfMut")]
            func AddressOf(this mut&) -> TReturn;
        }

        public unsealed trait Deref<TReturn>
        {
            [OperatorFunction("Dereference")]
            func Deref(this&) -> TReturn;
        }

        public unsealed managed trait ManagedDeref<TReturn> where TReturn : ?Managed
        {
            [OperatorFunction("ManagedDereference")]
            func Deref(ref this) -> TReturn;
        }

        public unsealed managed trait ManagedArrow<TReturn> where TReturn : ?Managed
        {
            [OperatorFunction("ManagedIndirectMemberAccess")]
            func Arrow(ref this) -> TReturn;
        }

        public unsealed managed trait ManagedArrowMut<TReturn> where TReturn : ?Managed
        {
            [OperatorFunction("ManagedIndirectMemberAccessMut")]
            func ArrowMut(ref mut this) -> TReturn;
        }

        [IntrinsicType("Reference")]
        public struct Reference<T> : Arrow<T&>, Deref<T&>, ExplicitCast<Struct*> where T : ?Sized, !Managed
        {
            public raw: nuint;
            public metadata: Metadata<T>;

            [IntrinsicFunction("Reference.Deref()")]
            func Deref.Deref(this&) -> T&;

            [IntrinsicFunction("Reference.Cast<Struct*>()")]
            func ExplicitCast.Cast(this&) -> Struct*;

            [IntrinsicFunction("Reference.Arrow()")]
            func Arrow.Arrow(this&) -> T&;
        }

        [IntrinsicType("MutableReference")]
        public struct MutReference<T> : Arrow<T mut&>, Deref<T mut&>, ExplicitCast<Struct*> where T : ?Sized, !Managed
        {
            public raw: nuint;
            public metadata: Metadata<T>;

            [IntrinsicFunction("MutableReference.Deref()")]
            func Deref.Deref(this&) -> T mut&;

            [IntrinsicFunction("MutableReference.Cast<Struct*>()")]
            func ExplicitCast.Cast(this&) -> Struct*;

            [IntrinsicFunction("MutableReference.Arrow()")]
            func Arrow.Arrow(this&) -> T mut&;
        }

        [IntrinsicType("OutReference")]
        public struct OutReference<T> : Arrow<T out&>, Deref<T out&>, ExplicitCast<T mut*> where T : ?Sized, !Managed
        {
            public raw: nuint;
            public metadata: Metadata<T>;

            [IntrinsicFunction("OutReference.Deref()")]
            func Deref.Deref(this&) -> T out&;

            [IntrinsicFunction("OutReference.Arrow()")]
            func Arrow.Arrow(this&) -> T out&;

            [IntrinsicFunction("OutReference.Cast<T mut*>()")]
            unsafeonly func ExplicitCast.Cast(this&) -> T mut*;
        }

        [IntrinsicType("ManagedReference")]
        public managed struct ManagedReference<T> : ManagedArrow<ref T>, ManagedDeref<ref T> where T : Object
        {
            internal address: nuint;

            [IntrinsicFunction("ManagedReference.Deref()")]
            func ManagedDeref.Deref(ref this) -> ref T;

            [IntrinsicFunction("ManagedReference.Arrow()")]
            func ManagedArrow.Arrow(ref this) -> ref T;
        }

        [IntrinsicType("MutableManagedReference")]
        public managed struct MutManagedReference<T> : ManagedArrow<ref mut T>, ManagedDeref<ref mut T> where T : Object
        {
            internal address: nuint;

            [IntrinsicFunction("MutableManagedReference.Deref()")]
            func ManagedDeref.Deref(ref this) -> ref mut T;

            [IntrinsicFunction("MutableManagedReference.Arrow()")]
            func ManagedArrow.Arrow(ref this) -> ref mut T;
        }

        [IntrinsicType("ManagedOutReference")]
        public managed struct ManagedOutReference<T> where T : Object
        {
            internal address: nuint;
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
        public struct Slice<T, D : int = 1> : Iterable<T, SliceIterator<T, D>>
        {
            [IntrinsicProperty("Slice.Length")]
            public Length: nuint { get; }

            func Iterable.Iterate(this&) -> SliceIterator<T, D>
            {
                return new SliceIterator<T, D> { data = this, index = 0 };
            }
        }

        [IntrinsicType("Array")]
        public struct Array<T, N : int, D : int = 1> : Iterable<T, SliceIterator<T, D>>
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
            public literal s<v: str> -> Str&'static;

            func IndexerGetter.Get(this&, index: nuint) -> uint8
            {
                return this->data[index];
            }
        }

        [IntrinsicType("Pointer")]
        public struct Pointer<T> : Arrow<T*>, Deref<T*> where T : ?Sized, ?Managed
        {
            public addr: nuint;
            public metadata: Metadata<T>;
            [IntrinsicFunction("Pointer.Deref()")] func Deref.Deref(this&) -> T*;
            [IntrinsicFunction("Pointer.Arrow()")] func Arrow.Arrow(this&) -> T*;
        }
        public extension<U> Pointer<Struct> : ExplicitCast<U*> where U : ?Sized, ?Managed
        { [IntrinsicFunction("Pointer.Cast<U*>()")] unsafeonly func ExplicitCast.Cast(this&) -> U*; }

        [IntrinsicType("MutablePointer")]
        public struct MutPointer<T> : Arrow<T mut*>, Deref<T mut*>, ExplicitCast<T*> where T : ?Sized, ?Managed
        {
            public addr: nuint;
            public metadata: Metadata<T>;
            [IntrinsicFunction("MutablePointer.Deref()")] func Deref.Deref(this&) -> T mut*;
            [IntrinsicFunction("MutablePointer.Arrow()")] func Arrow.Arrow(this&) -> T mut*;
            [IntrinsicFunction("MutablePointer.Cast<T*>()")] func ExplicitCast.Cast(this&) -> T*;
            [IntrinsicFunction("MutablePointer.AllocUninit")] public func AllocUninit<TVal>() -> TVal mut*;
            [IntrinsicFunction("Ptr.WriteUninit")] public func WriteUninit<TVal>(dst: TVal mut*, value: TVal) -> ();
            [IntrinsicFunction("MutablePointer.AsMutRef")] public func AsMutRef<TVal>(ptr: TVal mut*) -> TVal mut&;
            [IntrinsicFunction("MutablePointer.AllocSlice")] public func AllocSlice<TVal>(len: nuint) -> TVal[] mut&;
        }

        [IntrinsicType("Object")]
        public unsealed class Object;

        [IntrinsicType("Class")]
        public unsealed class Class : Object;

        public extension<T> T : ManagedNew<>, ManagedConstructor<> where T : Class
        {
            [IntrinsicFunction("Class.New()")]
            func ManagedNew.New() -> T;

            [IntrinsicFunction("Class.DefaultInit()")]
            func ManagedConstructor.Init(out this) -> ();
        }

        [IntrinsicType("Struct")]
        public struct Struct : Object;

        public extension<T> T : AddressOf<T&>, AddressOfMut<T mut&> where T : ?Sized, !Managed
        {
            [IntrinsicFunction("Struct.AddressOf()")]
            func AddressOf.AddressOf(this&) -> T&;

            [IntrinsicFunction("Struct.AddressOfMut()")]
            func AddressOfMut.AddressOf(this mut&) -> T mut&;
        }

        public extension<T> T : New<T>, Constructor<> where T : Struct, !Managed, Sized
        {
            [IntrinsicFunction("Struct.New()")]
            func New.New() -> T;

            [IntrinsicFunction("Struct.DefaultInit()")]
            func Constructor.Init(this out&) -> ();
        }

        public extension<T> T : ManagedNew<>, ManagedConstructor<> where T : Struct, Managed, Sized
        {
            [IntrinsicFunction("Class.New()")]
            func ManagedNew.New() -> T;

            [IntrinsicFunction("Class.DefaultInit()")]
            func ManagedConstructor.Init(out this) -> ();
        }

        [IntrinsicType("Enum")]
        public struct Enum;

        public unsealed trait Deconstruct<T...>
        {
            [OperatorFunction("Deconstruct")]
            func Deconstruct(this&) -> (T...);
        }

        public unsealed trait DeconstructMut<T...>
        {
            [OperatorFunction("DeconstructMut")]
            func Deconstruct(this mut&) -> (T mut&...);
        }

        [IntrinsicType("Tuple")]
        public struct Tuple<T...> : Struct, Deconstruct<T...>, DeconstructMut<T...>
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

        public unsealed trait Iterator<TItem>
        {
            [OperatorFunction("Iterator")]
            func Next(this mut&) -> TItem;
        }

        public unsealed trait Iterable<TItem, TIterator>
        {
            [OperatorFunction("Iterable")]
            func Iterate(this&) -> TIterator;
        }

        public unsealed trait Callable<TReturn, TParams...>
        {
            [OperatorFunction("Callable")]
            func Invoke(this&, args: TParams) -> TReturn;
        }

        public unsealed trait CallableMut<TReturn, TParams...>
        {
            [OperatorFunction("CallableMut")]
            func Invoke(this mut&, args: TParams) -> TReturn;
        }

        public unsealed trait CallableOnce<TReturn, TParams...>
        {
            [OperatorFunction("CallableOnce")]
            func Invoke(this, args: TParams) -> TReturn;
        }

        [IntrinsicType("Function")]
        public struct Function<TReturn, TParams...> : Callable<TReturn, TParams...>, CallableMut<TReturn, TParams...>, CallableOnce<TReturn, TParams...>
        {
            public codeAddress: nuint;
            [IntrinsicFunction("Function.Invoke(TParams...)")]
            func Callable.Invoke(this&, args: TParams) -> TReturn;
            [IntrinsicFunction("Function.Invoke(TParams...)")]
            func CallableMut.Invoke(this mut&, args: TParams) -> TReturn;
            [IntrinsicFunction("Function.Invoke(TParams...)")]
            func CallableOnce.Invoke(this, args: TParams) -> TReturn;
        }

        [IntrinsicType("Method")]
        public struct Method<TReturn, TParams...> : Callable<TReturn, TParams...>, CallableMut<TReturn, TParams...>, CallableOnce<TReturn, TParams...>
        {
            public codeAddress: nuint;
            [IntrinsicFunction("Method.Invoke(TParams...)")]
            func Callable.Invoke(this&, args: TParams) -> TReturn;
            [IntrinsicFunction("Method.Invoke(TParams...)")]
            func CallableMut.Invoke(this mut&, args: TParams) -> TReturn;
            [IntrinsicFunction("Method.Invoke(TParams...)")]
            func CallableOnce.Invoke(this, args: TParams) -> TReturn;
        }

        public unsealed trait Allocator
        {
            func Allocate(this mut&, size: nuint, alignment: nuint) -> Struct*;
            func Deallocate(this mut&, ptr: Struct*, size: nuint, alignment: nuint) -> ();
        }

        public struct GlobalAllocator
        {
            public static mut instance: Allocator mut*;

            public func Allocate(size: nuint, alignment: nuint) -> Struct*
            {
                return (*GlobalAllocator.instance).Allocate(size, alignment);
            }

            public func Free(ptr: Struct*, size: nuint, alignment: nuint) -> ()
            {
                (*GlobalAllocator.instance).Deallocate(ptr, size, alignment);
            }
        }

        public unsealed trait Arrow<TReturn>
        {
            [OperatorFunction("IndirectMemberAccess")]
            func Arrow(this&) -> TReturn;
        }

        public struct Box<out T> : Destructor, Arrow<T&>, Deref<T&>, OwningDeref<T mut&> where T : ?Sized, !Managed
        {
            internal pointer: T mut&;

            func Destructor.Drop(this mut&) -> ()
            {
                GlobalAllocator.Free(this->pointer as Struct*, this->pointer.metadata.Size(), this->pointer.metadata.Align());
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

        public extension<T> Box<T> : Constructor<T> where T : Sized
        {
            func Constructor.Init(this out&, value: T) -> ()
            {
                let raw: T mut* = MutPointer::<T>.AllocUninit::<T>();
                MutPointer::<T>.WriteUninit::<T>(raw, value);
                this->pointer = MutPointer::<T>.AsMutRef::<T>(raw);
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
                return new Box<T[]> { pointer = MutPointer::<T>.AllocSlice::<T>(len) };
            }
        }

        [IntrinsicType("Throwable")]
        public unsealed trait Throwable;

        public unsealed noninherit trait New<TReturn, TArgs...>
        {
            [OperatorFunction("New")]
            func New(args: TArgs...) -> TReturn;
        }

        public unsealed noninherit trait Constructor<TParams...>
        {
            [OperatorFunction("Constructor")]
            func Init(this out&, params: TParams...) -> ();
        }

        public unsealed noninherit managed trait ManagedNew<TArgs...>
        {
            [OperatorFunction("ManagedNew")]
            func New(args: TArgs...) -> self;
        }

        public unsealed noninherit managed trait ManagedConstructor<TParams...>
        {
            [OperatorFunction("ManagedConstructor")]
            func Init(out this, params: TParams...) -> ();
        }

        public unsealed noninherit trait StaticConstructor
        {
            [OperatorFunction("StaticConstructor")]
            func Init() -> ();
        }

        public unsealed noninherit managed trait ManagedStaticConstructor
        {
            [OperatorFunction("ManagedStaticConstructor")]
            func StaticInit() -> ();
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
