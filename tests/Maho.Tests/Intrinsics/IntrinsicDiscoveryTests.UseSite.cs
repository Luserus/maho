using Maho.Resolution;

namespace Maho.Tests;

public sealed partial class IntrinsicDiscoveryTests
{
    [Fact]
    public void UseSite_InferredCollection_WithoutArray_EmitsMH0021()
    {
        var compilation = Compilation.FromSource(UseSitePrelude + """
            public struct Host
            {
                public func Test() -> ()
                {
                    let list = [1, 2, 3];
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0021");
        Assert.Contains("Array", diag.Message);
    }

    [Fact]
    public void UseSite_TypedCollection_DoesNotRequireArray()
    {
        var compilation = Compilation.FromSource(UseSitePrelude + """
            public struct Host
            {
                public struct CustomList;
                public func Test() -> ()
                {
                    let list: CustomList = [1, 2, 3];
                }
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void UseSite_UnsuffixedIntegerLiteral_WithoutInt32_EmitsMH0021()
    {
        var compilation = Compilation.FromSource(UseSitePrelude + """
            public struct Host
            {
                public func Test() -> ()
                {
                    let x = 42;
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0021");
        Assert.Contains("Int32", diag.Message);
    }

    [Fact]
    public void UseSite_SuffixedIntegerLiteral_DoesNotRequireInt32()
    {
        var compilation = Compilation.FromSource(UseSitePrelude + """
            public struct Custom64
            {
                public literal i64<v: int> { let res: Custom64; return res; }
            }

            public struct Host
            {
                public func Test() -> ()
                {
                    let x = 42i64;
                }
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void UseSite_UnsuffixedFloatLiteral_WithoutFloat64_EmitsMH0021()
    {
        var compilation = Compilation.FromSource(UseSitePrelude + """
            public struct Host
            {
                public func Test() -> ()
                {
                    let x = 3.14;
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0021");
        Assert.Contains("Float64", diag.Message);
    }

    [Fact]
    public void UseSite_UnsuffixedStringLiteral_WithoutStr_EmitsMH0021()
    {
        var lines = UseSitePrelude.Split(["\r\n", "\n"], StringSplitOptions.None);
        var preludeWithoutStr = string.Join("\n", lines.Where(l => !l.Contains("\"Str\"") && !l.Contains("struct Str") && !l.Contains("UInt8[] data") && !l.Contains("uint8[] data")));

        var compilation = Compilation.FromSource(preludeWithoutStr + """
            public struct Host
            {
                public func Test() -> ()
                {
                    let x = "hello";
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0021" && d.Message.Contains("Str"));
    }

    [Fact]
    public void UseSite_UnsuffixedCharLiteral_WithoutChar_EmitsMH0021()
    {
        var compilation = Compilation.FromSource(UseSitePrelude + """
            public struct Host
            {
                public func Test() -> ()
                {
                    let x = 'c';
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0021");
        Assert.Contains("Char", diag.Message);
    }

    [Fact]
    public void InstanceMethodsAndStaticMembers_DoNotAffectAbiCheck()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """

            [IntrinsicType("Int32")]
            public struct Int32
            {
                public static Zero: Int32;
                public func Create() -> Int32 { return Zero; }
                public func Abs() -> Int32 { return Zero; }
            }
            """);

        Assert.False(compilation.HasErrors);
        Assert.True(compilation.Context.DiscoveredIntrinsics.Contains(KnownIntrinsics.Int32));
    }

    [Fact]
    public void SymbolicResolution_AliasesAndNamespaces_Succeeds()
    {
        var compilation = Compilation.FromSource("""
            namespace Std
            {
                [IntrinsicType("Layout")] public trait Layout;
                [IntrinsicType("Sized")] public trait Sized : Layout;
                [IntrinsicType("Managed")] public trait Managed : Layout;

                intrinsic attribute IntrinsicType(name: MyStr&);

                [IntrinsicType("Struct")]
                public struct Struct;

                [IntrinsicType("UInt8")] public struct UInt8;
                [IntrinsicType("Int8")] public struct Int8;
                [IntrinsicType("Int64")] public struct Int64;
                [IntrinsicType("NUInt")] public struct NUInt;

                alias usize = NUInt;

                [IntrinsicType("Slice")]
                public struct Slice<T, D : int = 1>;

                [IntrinsicType("Metadata")]
                public struct Metadata<T> where T : ?Sized, ?Managed;

                [IntrinsicType("Reference")]
                public struct Reference<T> where T : ?Sized, !Managed
                {
                    addr: usize;
                    metadata: Metadata<T>;
                }

                [IntrinsicType("Pointer")]
                public struct Pointer<T> where T : ?Sized, ?Managed
                {
                    addr: usize;
                    metadata: Metadata<T>;
                }

                [IntrinsicType("Str")]
                public struct MyStr
                {
                    data: UInt8[];
                }
            }
            """);

        Assert.Empty(compilation.Diagnostics);
        Assert.True(compilation.Context.DiscoveredIntrinsics.Contains(KnownIntrinsics.Pointer));
        Assert.True(compilation.Context.DiscoveredIntrinsics.Contains(KnownIntrinsics.Reference));
        Assert.True(compilation.Context.DiscoveredIntrinsics.Contains(KnownIntrinsics.Str));
    }

    [Fact]
    public void ReferencedProject_DeclaresIntrinsics_ConsumerUsesThem_Succeeds()
    {
        var libCompilation = Compilation.FromSource(UseSitePrelude + """
            [IntrinsicType("Int32")] public struct Int32;
            [IntrinsicType("Array")] public struct Array<T, N : int, D : int = 1>;
            """, "Lib.mh");

        Assert.False(libCompilation.HasErrors);

        var consumerCompilation = Compilation.FromSource("""
            public struct Test
            {
                public p: Int32*;
                public r: Int32&;
                public fa: Int32[5];
                public a: Int32[];
            }

            public struct Host
            {
                public func Run() -> ()
                {
                    let x = 42;
                    let s = "hello";
                    let arr = [1, 2, 3];
                }
            }
            """, "Consumer.mh", referencedCompilations: [libCompilation]);

        Assert.False(consumerCompilation.HasErrors, string.Join("\n", consumerCompilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Box_IsNoLongerIntrinsicType_AndWorksAsLibraryStruct()
    {
        var unknownIntrinsic = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            [IntrinsicType("Box")]
            public struct Box<T>;
            """);

        Assert.True(unknownIntrinsic.HasErrors);
        Assert.Contains(unknownIntrinsic.Diagnostics, d => d.Code == "MH0542");

        var libraryStruct = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            public struct Box<T>;
            """);

        Assert.False(libraryStruct.HasErrors, string.Join("\n", libraryStruct.Diagnostics));
    }

    [Fact]
    public void IntrinsicProperty_ValidAndDiagnostics()
    {
        var valid = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func ReadLen(s: int32[]&) -> nuint
            {
                return s->Length;
            }
            """);

        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var lenProp = Assert.Single(valid.Context.PropertySymbols, p => p.Name.Text == "Length");
        Assert.True(lenProp.Flags.HasFlag(FunctionFlags.Intrinsic));
        Assert.Equal("Slice.Length", lenProp.IntrinsicSignature);
        Assert.False(lenProp.HasBacking);

        var outsideIntrinsic = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            intrinsic attribute IntrinsicProperty(signature: Str&);

            public struct NonIntrinsic
            {
                [IntrinsicProperty("Foo.Bar")]
                public Bar: NUInt { get; }
            }
            """);
        Assert.True(outsideIntrinsic.HasErrors);
        Assert.Contains(outsideIntrinsic.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("must be declared in an intrinsic type"));

        var wrongAttrParamType = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            intrinsic attribute IntrinsicProperty(wrong: Int64);
            """);
        Assert.True(wrongAttrParamType.HasErrors);
        Assert.Contains(wrongAttrParamType.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("must be 'Str&'"));

        var nonStringArg = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            intrinsic attribute IntrinsicProperty(signature: Str&);

            [IntrinsicType("Slice")]
            public struct MySlice<T, D : int = 1>
            {
                [IntrinsicProperty(123)]
                public Length: NUInt { get; }
            }
            """);
        Assert.True(nonStringArg.HasErrors);
        Assert.Contains(nonStringArg.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("string literal"));
    }

    [Fact]
    public void OperatorFunction_ValidSignatures_RegisterSuccessfully()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            public attribute OperatorFunction(fullName: Str&);

            public trait Add<TRhs, TResult>
            {
                [OperatorFunction("Addition")]
                func Add(this, right: TRhs) -> TResult;
            }

            public trait Ctor<TArgs...>
            {
                [OperatorFunction("Constructor")]
                func Construct(this mut&, args: TArgs...) -> ();
            }

            public trait Dtor
            {
                [OperatorFunction("Destructor")]
                func Destroy(this mut&) -> ();
            }

            public trait Index<TIndex, TResult>
            {
                [OperatorFunction("IndexerGetter")]
                func Get(this&, index: TIndex) -> TResult;
            }

            public trait Deref<TResult>
            {
                [OperatorFunction("IndirectMemberAccess")]
                func Arrow(this&) -> TResult&;
            }
            """);

        Assert.False(compilation.HasErrors);
        Assert.True(compilation.Context.DiscoveredOperators.TryGetOperators("Addition", out var addOps));
        Assert.Single(addOps);
        Assert.True(compilation.Context.DiscoveredOperators.TryGetOperators("Constructor", out var ctorOps));
        Assert.Single(ctorOps);
        Assert.True(compilation.Context.DiscoveredOperators.TryGetOperators("Destructor", out var dtorOps));
        Assert.Single(dtorOps);
        Assert.True(compilation.Context.DiscoveredOperators.TryGetOperators("IndexerGetter", out var indexOps));
        Assert.Single(indexOps);
        Assert.True(compilation.Context.DiscoveredOperators.TryGetOperators("IndirectMemberAccess", out var arrowOps));
        Assert.Single(arrowOps);
    }

    [Fact]
    public void OperatorFunction_BinaryWithTwoExtraParameters_ReportsMH0560()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            public attribute OperatorFunction(fullName: &Str);

            public trait BadAdd<TRhs, TResult>
            {
                [OperatorFunction("Addition")]
                func Add(this, right: TRhs, extra: TRhs) -> TResult;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0560" && d.Message.Contains("must accept 1 parameter besides 'this'"));
    }

    [Fact]
    public void OperatorFunction_StaticBinary_ReportsMH0560()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            public attribute OperatorFunction(fullName: &Str);

            public trait BadAdd<TLhs, TRhs, TResult>
            {
                [OperatorFunction("Addition")]
                func Add(left: TLhs, right: TRhs) -> TResult;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0560" && d.Message.Contains("must take a 'this' value receiver"));
    }

    [Fact]
    public void OperatorFunction_BinaryWithRefThis_ReportsMH0560()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            public attribute OperatorFunction(fullName: &Str);

            public trait BadAdd<TRhs, TResult>
            {
                [OperatorFunction("Addition")]
                func Add(this&, right: TRhs) -> TResult;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0560" && d.Message.Contains("must take a raw 'this' value receiver"));
    }

    [Fact]
    public void OperatorFunction_UnaryNegationStaticOrRefThis_ReportsMH0560()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            public attribute OperatorFunction(fullName: &Str);

            public trait BadStaticNeg<T>
            {
                [OperatorFunction("UnaryNegation")]
                func Negate(operand: T) -> T;
            }

            public trait BadRefNeg<T>
            {
                [OperatorFunction("UnaryNegation")]
                func Negate(this&) -> T;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0560" && d.Message.Contains("must take a 'this' value receiver"));
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0560" && d.Message.Contains("must take a raw 'this' value receiver"));
    }

    [Fact]
    public void OperatorFunction_IndirectMemberAccessReturningVoid_ReportsMH0560()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            public attribute OperatorFunction(fullName: &Str);

            public trait BadDeref
            {
                [OperatorFunction("IndirectMemberAccess")]
                func Arrow(&this) -> ();
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0560" && d.Message.Contains("return type cannot be void"));
    }

    [Fact]
    public void OperatorFunction_ConstructorStatic_ReportsMH0560()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            public attribute OperatorFunction(fullName: &Str);

            public trait BadCtor
            {
                [OperatorFunction("Constructor")]
                func Construct() -> ();
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0560" && d.Message.Contains("constructors cannot be declared static"));
    }

    [Fact]
    public void OperatorFunction_IndexerGetterWithZeroParams_ReportsMH0560()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            public attribute OperatorFunction(fullName: &Str);

            public trait BadIndex<TResult>
            {
                [OperatorFunction("IndexerGetter")]
                func Get(&this) -> TResult;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0560" && d.Message.Contains("must accept at least 1 index parameter"));
    }

    [Fact]
    public void OperatorFunction_DeclaredInStruct_ReportsMH0560()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            public attribute OperatorFunction(fullName: &Str);

            public struct MyStruct
            {
                [OperatorFunction("Addition")]
                public func Add(this, b: MyStruct) -> MyStruct => this;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0560" && d.Message.Contains("must be declared in an trait"));
    }

    [Fact]
    public void OperatorFunction_UnknownOperatorName_ReportsMH0560()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            public attribute OperatorFunction(fullName: &Str);

            public trait BadOp
            {
                [OperatorFunction("NotARealOperator")]
                func DoSomething() -> ();
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0560" && d.Message.Contains("unknown operator function"));
    }

    [Fact]
    public void OperatorFunction_DuplicateAcrossTraits_ReportsMH0563()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            intrinsic attribute OperatorFunction(name: Str&);

            public trait FirstCallable
            {
                [OperatorFunction("Callable")]
                func Invoke(this&) -> Int8;
            }

            public trait SecondCallable
            {
                [OperatorFunction("Callable")]
                func Call(this&) -> Int8;
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0563");
        Assert.Contains("duplicate operator function declaration for operator 'Callable'", diag.Message);
    }

    [Fact]
    public void IntrinsicFunction_InIntrinsicType_TagsFunctionFlagsIntrinsic()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            intrinsic attribute IntrinsicFunction(target: Str&);

            [IntrinsicType("Int32")]
            public struct Int32
            {
                [IntrinsicFunction("Int32.Add(Int32, Int32)")]
                public func Add(a: Int32, b: Int32) -> Int32;
            }
            """);

        Assert.False(compilation.HasErrors);
        var int32Sym = compilation.Context.TypeSymbols.First(t => t.Name.Text == "Int32");
        var addMethodHandle = ((ProductTypeSymbol)int32Sym).Methods[0];
        var addMethod = compilation.Context.GetFunctionSymbol(addMethodHandle);
        Assert.NotNull(addMethod);
        Assert.True(addMethod.Flags.HasFlag(FunctionFlags.Intrinsic));
        Assert.Equal("Int32.Add(Int32, Int32)", addMethod.IntrinsicSignature);
    }

    [Fact]
    public void IntrinsicFunction_InNonIntrinsicType_ReportsMH0541()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            intrinsic attribute IntrinsicFunction(target: Str&);

            public struct UserType
            {
                [IntrinsicFunction("foo")]
                public func Foo() -> ();
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("must be declared in an intrinsic type"));
    }

    [Fact]
    public void IntrinsicFunction_WrongParameterCount_ReportsMH0541()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            intrinsic attribute IntrinsicFunction;
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("must accept exactly one parameter"));
    }

    [Fact]
    public void IntrinsicFunction_ParameterTypeMismatch_ReportsMH0541()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            [IntrinsicType("Int32")] public struct Int32;
            intrinsic attribute IntrinsicFunction(target: Int32);
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("Str"));
    }

    [Fact]
    public void IntrinsicFunction_ApplicationWithoutArgument_ReportsMH0541()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            intrinsic attribute IntrinsicFunction(target: &Str);

            [IntrinsicType("Int32")]
            public struct Int32
            {
                [IntrinsicFunction]
                public func Add(a: Int32, b: Int32) -> Int32;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("requires exactly one argument"));
    }

    [Fact]
    public void IntrinsicFunction_ApplicationNonStringLiteral_ReportsMH0541()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            intrinsic attribute IntrinsicFunction(target: &Str);

            [IntrinsicType("Int32")]
            public struct Int32
            {
                [IntrinsicFunction(42)]
                public func Add(a: Int32, b: Int32) -> Int32;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("must be a string literal"));
    }

    [Fact]
    public void OperatorFunction_New_ValidAndInvalidSignatures()
    {
        var valid = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            public attribute OperatorFunction(name: Str&);

            public trait New<TTarget, TReturn>
            {
                [OperatorFunction("New")]
                func New() -> TReturn;
            }
            """);
        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => d.Message)));
        Assert.True(valid.Context.DiscoveredOperators.TryGetOperators(OperatorKind.New, out var newOps));
        Assert.Single(newOps);

        var nonStatic = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            public attribute OperatorFunction(name: Str&);

            public trait BadNew<TTarget, TReturn>
            {
                [OperatorFunction("New")]
                func New(this&) -> TReturn;
            }
            """);
        Assert.True(nonStatic.HasErrors);
        Assert.Contains(nonStatic.Diagnostics, d => d.Code == "MH0560" && d.Message.Contains("must be declared static"));

        var voidReturn = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            public attribute OperatorFunction(name: Str&);

            public trait BadNew<TTarget>
            {
                [OperatorFunction("New")]
                func New() -> ();
            }
            """);
        Assert.True(voidReturn.HasErrors);
        Assert.Contains(voidReturn.Diagnostics, d => d.Code == "MH0560" && d.Message.Contains("return type cannot be void"));
    }

    [Fact]
    public void OperatorFunction_RemovedPutAndAllocDeref_ReportMH0560()
    {
        var removed = Compilation.FromSource(IntrinsicBootstrapPrelude + """

            public attribute OperatorFunction(name: Str&);

            public trait RemovedOps<TTarget>
            {
                [OperatorFunction("Put")]
                func Put() -> TTarget;

                [OperatorFunction("AllocDeref")]
                func AllocDeref(this mut&) -> TTarget;
            }
            """);
        Assert.True(removed.HasErrors);
        Assert.Equal(2, removed.Diagnostics.Count(d => d.Code == "MH0560"));
    }

    [Fact]
    public void OperatorFunction_Copy_And_Move_ValidAndInvalidSignatures()
    {
        var valid = Compilation.FromSource(IntrinsicBootstrapPrelude + """

            public attribute OperatorFunction(name: Str&);

            public trait Copy<T>
            {
                [OperatorFunction("Copy")]
                func Copy(dest: T&, src: T&) -> ();
            }

            public trait Move<T>
            {
                [OperatorFunction("Move")]
                func Move(dest: T&, src: T&) -> ();
            }
            """);
        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => d.Message)));
        Assert.True(valid.Context.DiscoveredOperators.TryGetOperators(OperatorKind.Copy, out var copyOps));
        Assert.Single(copyOps);
        Assert.True(valid.Context.DiscoveredOperators.TryGetOperators(OperatorKind.Move, out var moveOps));
        Assert.Single(moveOps);

        var badParamCount = Compilation.FromSource(IntrinsicBootstrapPrelude + """

            public attribute OperatorFunction(name: Str&);

            public trait BadCopy<T>
            {
                [OperatorFunction("Copy")]
                func Copy(dest: T&) -> ();
            }
            """);
        Assert.True(badParamCount.HasErrors);
        Assert.Contains(badParamCount.Diagnostics, d => d.Code == "MH0560" && d.Message.Contains("must accept exactly 2 parameters"));
    }

    [Fact]
    public void OperatorFunction_Callable_ValidSignature()
    {
        var valid = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            public attribute OperatorFunction(name: Str&);

            public trait Callable<TReturn, TArg>
            {
                [OperatorFunction("Callable")]
                func Call(this&, arg: TArg) -> TReturn;
            }
            """);
        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => d.Message)));
        Assert.True(valid.Context.DiscoveredOperators.TryGetOperators(OperatorKind.Callable, out var callOps));
        Assert.Single(callOps);
    }

    [Fact]
    public void Lifecycle_DestructorNandCopy_ReportsMH0561()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """

            public attribute OperatorFunction(name: Str&);

            public trait Destructor
            {
                [OperatorFunction("Destructor")]
                func Drop(this mut&) -> ();
            }

            public trait Copy<T>
            {
                [OperatorFunction("Copy")]
                func Copy(dest: T&, src: T&) -> ();
            }

            public struct Resource : Destructor, Copy<Resource>
            {
                public func Drop(this mut&) -> () {}
                public func Copy(dest: Resource&, src: Resource&) -> () {}
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0561" && d.Message.Contains("cannot implement both 'Destructor' and 'Copy'"));
    }

    [Fact]
    public void Lifecycle_CopyNandMove_ReportsMH0562()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """

            public attribute OperatorFunction(name: Str&);

            public trait Copy<T>
            {
                [OperatorFunction("Copy")]
                func Copy(dest: T&, src: T&) -> ();
            }

            public trait Move<T>
            {
                [OperatorFunction("Move")]
                func Move(dest: T&, src: T&) -> ();
            }

            public struct Conflicted : Copy<Conflicted>, Move<Conflicted>
            {
                public func Copy(dest: Conflicted&, src: Conflicted&) -> () {}
                public func Move(dest: Conflicted&, src: Conflicted&) -> () {}
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0562" && d.Message.Contains("cannot implement both 'Copy' and 'Move'"));
    }

    [Fact]
    public void CallableMut_And_CallableOnce_OperatorContracts_Succeed()
    {
        var compilation = Compilation.FromSource(IntrinsicBootstrapPrelude + """
            intrinsic attribute OperatorFunction(name: Str&);

            public trait CallableMut<TReturn, TParams...>
            {
                [OperatorFunction("CallableMut")]
                func Invoke(this mut&, args: TParams) -> TReturn;
            }

            public trait CallableOnce<TReturn, TParams...>
            {
                [OperatorFunction("CallableOnce")]
                func Invoke(this, args: TParams) -> TReturn;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => d.Message)));
        Assert.True(compilation.Context.DiscoveredOperators.TryGetOperators(OperatorKind.CallableMut, out _));
        Assert.True(compilation.Context.DiscoveredOperators.TryGetOperators(OperatorKind.CallableOnce, out _));
    }

    [Fact]
    public void MustUse_WarnsOnDiscardedPureCalls_AndAllowsExplicitDiscardAndUnit()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public intrinsic attribute MustUse(reason: Str& = "");

            [MustUse("pure math function")]
            public func Square(x: int32) -> int32 => x;

            [MustUse]
            public func Double(x: int32) -> int32 => x;

            [MustUse("generic")]
            public func Identity<T>(x: T) -> T => x;

            public func Run(flag: bool) -> int32
            {
                Square(5);
                Double(3);
                if (flag) Square(2);
                if (flag) Square(1); else Square(4);
                let _ = Square(7);
                Identity(());
                let kept: int32 = Square(8);
                return kept;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var warnings = compilation.Diagnostics.Where(d => d.Code == "MH3009").ToList();
        Assert.Equal(5, warnings.Count);
        Assert.Contains(warnings, w => w.Message.Contains("Square") && w.Message.Contains("pure math function"));
        Assert.Contains(warnings, w => w.Message.Contains("Double") && !w.Message.EndsWith(": "));
        Assert.DoesNotContain(warnings, w => w.Message.Contains("Identity"));
    }

    [Fact]
    public void MustUse_OnModuleTarget_IsRejected()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            [module: MustUse("nope")]
            public intrinsic attribute MustUse(reason: Str& = "");
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Message.Contains("MustUse"));
    }
}
