using Maho.Resolution;

namespace Maho.Tests;

public sealed class ConstantFoldingTests
{
    internal const string ConstantFoldingPrelude = """
        [IntrinsicType("Layout")] public trait Layout;
        [IntrinsicType("Sized")] public trait Sized : Layout;
        [IntrinsicType("Managed")] public trait Managed : Layout;

        intrinsic attribute IntrinsicType(name: Str&);
        intrinsic attribute IntrinsicFunction(signature: Str&);
        intrinsic attribute OperatorFunction(name: Str&);

        [IntrinsicType("Struct")]
        public struct Struct;

        public unsealed noninherit trait New<TReturn, TArgs...>
        {
            [OperatorFunction("New")]
            func New(args: TArgs...) -> TReturn;
        }

        public unsealed noninherit trait Constructor<TParams...>
        {
            [OperatorFunction("Constructor")]
            func Init(this mut&, params: TParams...) -> ();
        }

        public extension<T> T : New<T>, Constructor<> where T : Struct, !Managed, Sized
        {
            [IntrinsicFunction("Struct.New()")]
            func New.New() -> T;

            [IntrinsicFunction("Struct.DefaultInit()")]
            func Constructor.Init(this mut&) -> ();
        }

        [IntrinsicType("Enum")]
        public struct Enum;


        public trait Deref<TReturn>
        {
            [OperatorFunction("Dereference")]
            func Deref(this&) -> TReturn;
        }

        [IntrinsicType("Int8")]
        public struct int8 { [IntrinsicFunction("Int8.<i8>")] public literal i8<v: int>; }

        [IntrinsicType("UInt8")]
        public struct uint8 { [IntrinsicFunction("UInt8.<u8>")] public literal u8<v: int>; }

        [IntrinsicType("Int16")]
        public struct int16 { [IntrinsicFunction("Int16.<i16>")] public literal i16<v: int>; }

        [IntrinsicType("UInt16")]
        public struct uint16 { [IntrinsicFunction("UInt16.<u16>")] public literal u16<v: int>; }

        [IntrinsicType("Int64")]
        public struct int64 { [IntrinsicFunction("Int64.<i64>")] public literal i64<v: int>; }

        [IntrinsicType("UInt64")]
        public struct uint64 { [IntrinsicFunction("UInt64.<u64>")] public literal u64<v: int>; }

        [IntrinsicType("NUInt")]
        public struct nuint { [IntrinsicFunction("NUInt.<nu>")] public literal nu<v: int>; }

        [IntrinsicType("Slice")]
        public struct Slice<T, D : int = 1>;

        [IntrinsicType("Metadata")]
        public struct Metadata<T> where T : ?Sized, ?Managed;

        [IntrinsicType("Pointer")]
        public struct Pointer<T> where T : ?Sized, ?Managed
        {
            public addr: nuint;
            public metadata: Metadata<T>;
        }

        [IntrinsicType("Reference")]
        public struct Reference<T> : Deref<T&> where T : ?Sized, !Managed
        {
            public raw: nuint;
            public metadata: Metadata<T>;
            [IntrinsicFunction("Reference.Deref()")]
            func Deref.Deref(this&) -> T&;
        }

        [IntrinsicType("MutableReference")]
        public struct MutReference<T> : Deref<T mut&> where T : ?Sized, !Managed
        {
            public raw: nuint;
            public metadata: Metadata<T>;
            [IntrinsicFunction("MutableReference.Deref()")]
            func Deref.Deref(this&) -> T mut&;
        }

        public trait LogicalAnd<T> { [OperatorFunction("LogicalAnd")] func And(this, r: bool) -> bool; }
        public trait LogicalOr<T> { [OperatorFunction("LogicalOr")] func Or(this, r: bool) -> bool; }
        public trait LogicalNot<T> { [OperatorFunction("LogicalNot")] func Not(this) -> bool; }

        [IntrinsicType("Bool")]
        public struct bool : LogicalAnd<bool>, LogicalOr<bool>, LogicalNot<bool>
        {
            [IntrinsicFunction("Bool.LogicalAnd(Bool)")] func LogicalAnd.And(this, r: bool) -> bool;
            [IntrinsicFunction("Bool.LogicalOr(Bool)")] func LogicalOr.Or(this, r: bool) -> bool;
            [IntrinsicFunction("Bool.LogicalNot()")] func LogicalNot.Not(this) -> bool;
        }

        public trait Add<T> { [OperatorFunction("Addition")] func Add(this, r: T) -> T; }
        public trait Sub<T> { [OperatorFunction("Subtraction")] func Sub(this, r: T) -> T; }
        public trait Mul<T> { [OperatorFunction("Multiplication")] func Mul(this, r: T) -> T; }
        public trait Div<T> { [OperatorFunction("Division")] func Div(this, r: T) -> T; }
        public trait Rem<T> { [OperatorFunction("Remainder")] func Rem(this, r: T) -> T; }
        public trait Eq<T> { [OperatorFunction("Equality")] func Eq(this, r: T) -> bool; }
        public trait Neq<T> { [OperatorFunction("Inequality")] func Neq(this, r: T) -> bool; }
        public trait Lt<T> { [OperatorFunction("LessThan")] func Lt(this, r: T) -> bool; }
        public trait Le<T> { [OperatorFunction("LessThanOrEqual")] func Le(this, r: T) -> bool; }
        public trait Gt<T> { [OperatorFunction("GreaterThan")] func Gt(this, r: T) -> bool; }
        public trait Ge<T> { [OperatorFunction("GreaterThanOrEqual")] func Ge(this, r: T) -> bool; }

        [IntrinsicType("Str")]
        public struct Str
        {
            public data: uint8[];
            [IntrinsicFunction("Str.<s>")] public literal s<v: str> -> Str&'static;
        }

        public extension Str& : Add<Str&>, Eq<Str&>
        {
            func Add.Add(this, r: Str&) -> Str& { return this; }
            func Eq.Eq(this, r: Str&) -> bool { return true; }
        }

        public trait Callable<TReturn, TParams...>
        {
            [OperatorFunction("Callable")]
            func Invoke(this&, args: TParams) -> TReturn;
        }

        [IntrinsicType("Function")]
        public struct Function<TReturn, TParams...> : Callable<TReturn, TParams...>
        {
            public codeAddress: nuint;
            [IntrinsicFunction("Function.Invoke(TParams...)")]
            func Callable.Invoke(this&, args: TParams) -> TReturn;
        }


        [IntrinsicType("Int32")]
        public struct int32 : Add<int32>, Sub<int32>, Mul<int32>, Div<int32>, Rem<int32>,
                              Eq<int32>, Neq<int32>, Lt<int32>, Le<int32>, Gt<int32>, Ge<int32>
        {
            [IntrinsicFunction("Int32.Add(Int32, Int32)")] func Add.Add(this, r: int32) -> int32;
            [IntrinsicFunction("Int32.Subtract(Int32, Int32)")] func Sub.Sub(this, r: int32) -> int32;
            [IntrinsicFunction("Int32.Multiply(Int32, Int32)")] func Mul.Mul(this, r: int32) -> int32;
            [IntrinsicFunction("Int32.Divide(Int32, Int32)")] func Div.Div(this, r: int32) -> int32;
            [IntrinsicFunction("Int32.Remainder(Int32, Int32)")] func Rem.Rem(this, r: int32) -> int32;
            [IntrinsicFunction("Int32.Equals(Int32, Int32)")] func Eq.Eq(this, r: int32) -> bool;
            [IntrinsicFunction("Int32.NotEquals(Int32, Int32)")] func Neq.Neq(this, r: int32) -> bool;
            [IntrinsicFunction("Int32.LessThan(Int32, Int32)")] func Lt.Lt(this, r: int32) -> bool;
            [IntrinsicFunction("Int32.LessThanOrEqual(Int32, Int32)")] func Le.Le(this, r: int32) -> bool;
            [IntrinsicFunction("Int32.GreaterThan(Int32, Int32)")] func Gt.Gt(this, r: int32) -> bool;
            [IntrinsicFunction("Int32.GreaterThanOrEqual(Int32, Int32)")] func Ge.Ge(this, r: int32) -> bool;
            [IntrinsicFunction("Int32.<i32>")] public literal i32<v: int>;
        }

        [IntrinsicType("Never")]
        public struct Never;
        """;

    [Fact]
    public void IfCondition_EvaluatingToTrue_PrunesFalseBranchAndReturns()
    {
        // 10 - 10 == 0 evaluates to true at compile time.
        // The then branch returns 42. There is no return after the if statement.
        // Because the condition is folded to true, CFG reachability sees the then-branch
        // as unconditionally taken, and does not report MH2017 (MissingReturn).
        var compilation = Compilation.FromSource($$"""
            {{ConstantFoldingPrelude}}

            public struct Evaluator
            {
                public func Test() -> int32
                {
                    if (10 - 10 == 0)
                    {
                        return 42;
                    }
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void IfCondition_EvaluatingToFalse_PrunesTrueBranch()
    {
        // 10 - 10 != 0 evaluates to false at compile time.
        // The else branch returns 42; the then branch is unreachable.
        var compilation = Compilation.FromSource($$"""
            {{ConstantFoldingPrelude}}

            public struct Evaluator
            {
                public func Test() -> int32
                {
                    if (10 - 10 != 0)
                    {
                    }
                    else
                    {
                        return 42;
                    }
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void ShortCircuiting_FalseAndDivByZero_FoldsToFalseWithoutCrashing()
    {
        // false && (1 / 0 == 0) should short-circuit to false without division by zero.
        var compilation = Compilation.FromSource($$"""
            {{ConstantFoldingPrelude}}

            public struct Evaluator
            {
                public func Test() -> int32
                {
                    if (false && (1 / 0 == 0))
                    {
                    }
                    else
                    {
                        return 100;
                    }
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void ShortCircuiting_TrueOrDivByZero_FoldsToTrueWithoutCrashing()
    {
        // true || (1 / 0 == 0) should short-circuit to true.
        var compilation = Compilation.FromSource($$"""
            {{ConstantFoldingPrelude}}

            public struct Evaluator
            {
                public func Test() -> int32
                {
                    if (true || (1 / 0 == 0))
                    {
                        return 200;
                    }
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void StringConcatenation_FoldedAndCompared_AtCompileTime()
    {
        // "hello" + " " + "world" == "hello world" folds to true at compile time.
        var compilation = Compilation.FromSource($$"""
            {{ConstantFoldingPrelude}}

            public struct Evaluator
            {
                public func Test() -> int32
                {
                    if ("hello" + " " + "world" == "hello world")
                    {
                        return 1;
                    }
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void ConstVariable_PropagatesToExpression()
    {
        // const int32 x = 5; if (x * 2 == 10) return 1;
        var compilation = Compilation.FromSource($$"""
            {{ConstantFoldingPrelude}}

            public struct Evaluator
            {
                public func Test() -> int32
                {
                    const x: int32 = 5;
                    if (x * 2 == 10)
                    {
                        return 1;
                    }
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void WhileTrue_RecognizedAsDiverging_ReturnsNever()
    {
        // while (1 == 1) { } never terminates; function returning Never succeeds.
        var compilation = Compilation.FromSource($$"""
            {{ConstantFoldingPrelude}}

            public struct Evaluator
            {
                public func Loop() -> Never
                {
                    while (1 == 1)
                    {
                    }
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void LiteralOverflow_OnAssignment_EmitsMH3001Warning_WithoutFailingTyping()
    {
        // int8 range is [-128, 127]. Assigning 128 should emit MH3001 warning, not error.
        var compilation = Compilation.FromSource($$"""
            {{ConstantFoldingPrelude}}

            public struct Evaluator
            {
                public func Test() -> ()
                {
                    let x: int8 = 128;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH3001" && d.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public void LiteralOverflow_OnUnsignedAssignment_EmitsMH3001Warning()
    {
        // uint8 range is [0, 255]. Assigning 300 should emit MH3001 warning.
        var compilation = Compilation.FromSource($$"""
            {{ConstantFoldingPrelude}}

            public struct Evaluator
            {
                public func Test() -> ()
                {
                    let y: uint8 = 300;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH3001" && d.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public void LiteralInRange_DoesNotEmitMH3001()
    {
        var compilation = Compilation.FromSource($$"""
            {{ConstantFoldingPrelude}}

            public struct Evaluator
            {
                public func Test() -> ()
                {
                    let a: int8 = 127;
                    let c: uint8 = 255;
                    let d: uint8 = 0;
                    let e: int16 = 32767;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.DoesNotContain(compilation.Diagnostics, d => d.Code == "MH3001");
    }

    [Fact]
    public void Const_DivisionByZero_ReportsMH1500_Error()
    {
        var compilation = Compilation.FromSource($$"""
            {{ConstantFoldingPrelude}}

            public struct Evaluator
            {
                public const Val: int32 = 10 / 0;

                public func Test() -> ()
                {
                    const local: int32 = 42 % 0;
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1500" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void NonConst_DivisionByZero_ReportsMH3002_Warning_AndCompiles()
    {
        var compilation = Compilation.FromSource($$"""
            {{ConstantFoldingPrelude}}

            public struct Evaluator
            {
                public func Test() -> ()
                {
                    let x: int32 = 10 / 0;
                    let y: int32 = 20 % 0;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH3002" && d.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public void Const_Untyped_CollapsesLate_IntoDifferentTypes()
    {
        var compilation = Compilation.FromSource($$"""
            {{ConstantFoldingPrelude}}

            public const MaxBufferSize = 1024;

            public struct BufferHolder
            {
                public func Test() -> ()
                {
                    let a: int32 = MaxBufferSize;
                    let b: int64 = MaxBufferSize;
                    const LocalSize = 256;
                    let c: int32 = LocalSize;
                    let d: int64 = LocalSize;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Contains(compilation.Context.ConstantSymbols, c => c.Name.Text == "MaxBufferSize");
    }

    [Fact]
    public void Const_Typed_CollapsesEarly()
    {
        var compilation = Compilation.FromSource($$"""
            {{ConstantFoldingPrelude}}

            public const ExplicitInt: int32 = 100;

            public struct Checker
            {
                public const MemberConst: int64 = 200;

                public func Test() -> ()
                {
                    let a: int32 = ExplicitInt;
                    let b: int64 = MemberConst;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var topConst = compilation.Context.ConstantSymbols.FirstOrDefault(c => c.Name.Text == "ExplicitInt");
        Assert.NotNull(topConst);
        Assert.True(topConst.Type.Handle.HasValue);
        var sym = compilation.Context.GetSymbol(topConst.Type.Handle.Value) as TypeSymbol;
        Assert.NotNull(sym);
        Assert.Equal("int32", sym.Name.Text);
    }

    [Fact]
    public void Const_StringAndCharEscapes_DecodeUnicodeScalars()
    {
        var compilation = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}
            [IntrinsicType("Char")] public struct char;

            public const EscStr = "line1\n\x41\u{1F600}";
            public const EscChar: const char = '\u{1F600}';
            public const NewLine: const char = '\n';
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var escStr = compilation.Context.ConstantSymbols.First(c => c.Name.Text == "EscStr");
        Assert.Equal(ConstantValueKind.Str, escStr.Value.Kind);
        Assert.Equal("line1\nA\U0001F600", escStr.Value.AsStr);

        var escChar = compilation.Context.ConstantSymbols.First(c => c.Name.Text == "EscChar");
        Assert.Equal(ConstantValueKind.Char, escChar.Value.Kind);
        Assert.Equal((uint)0x1F600, escChar.Value.AsChar);

        var newLine = compilation.Context.ConstantSymbols.First(c => c.Name.Text == "NewLine");
        Assert.Equal(ConstantValueKind.Char, newLine.Value.Kind);
        Assert.Equal((uint)'\n', newLine.Value.AsChar);
    }
}
