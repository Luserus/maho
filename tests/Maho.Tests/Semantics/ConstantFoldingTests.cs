using Maho.Resolution;

namespace Maho.Tests;

public sealed class ConstantFoldingTests
{
    private const string ConstantFoldingPrelude = """
        [IntrinsicType("Layout")] public interface Layout;
        [IntrinsicType("Sized")] public interface Sized : Layout;
        [IntrinsicType("Unsized")] public interface Unsized : Layout;

        intrinsic attribute IntrinsicType(Str& name);
        intrinsic attribute IntrinsicFunction(Str& signature);
        intrinsic attribute OperatorFunction(Str& name);

        [IntrinsicType("ValueType")]
        public struct ValType;

        [IntrinsicType("Struct")]
        public struct Struct : ValType;

        [IntrinsicType("Enum")]
        public struct Enum : ValType;


        public interface Deref<TReturn>
        {
            [OperatorFunction("Dereference")]
            func Deref(this&) -> TReturn;
        }

        [IntrinsicType("Int8")]
        public struct int8 { [IntrinsicFunction("Int8.<i8>")] public literal i8(int v); }

        [IntrinsicType("UInt8")]
        public struct uint8 { [IntrinsicFunction("UInt8.<u8>")] public literal u8(int v); }

        [IntrinsicType("Int16")]
        public struct int16 { [IntrinsicFunction("Int16.<i16>")] public literal i16(int v); }

        [IntrinsicType("UInt16")]
        public struct uint16 { [IntrinsicFunction("UInt16.<u16>")] public literal u16(int v); }

        [IntrinsicType("Int64")]
        public struct int64 { [IntrinsicFunction("Int64.<i64>")] public literal i64(int v); }

        [IntrinsicType("UInt64")]
        public struct uint64 { [IntrinsicFunction("UInt64.<u64>")] public literal u64(int v); }

        [IntrinsicType("NUInt")]
        public struct nuint { [IntrinsicFunction("NUInt.<nuint>")] public literal nuint(int v); }

        [IntrinsicType("Slice")]
        public struct Slice<T, D : int = 1>;

        [IntrinsicType("Metadata")]
        public struct Metadata<T> where T : Layout;

        [IntrinsicType("Pointer")]
        public struct Pointer<T> where T : Layout
        {
            public nuint addr;
            public Metadata<T> metadata;
        }

        [IntrinsicType("Reference")]
        public struct Reference<T> : Deref<T&> where T : Layout
        {
            public nuint raw;
            public Metadata<T> metadata;
            [IntrinsicFunction("Reference.Deref()")]
            func Deref.Deref(this&) -> T&;
        }

        public interface LogicalAnd<T> { [OperatorFunction("LogicalAnd")] func And(bool l, bool r) -> bool; }
        public interface LogicalOr<T> { [OperatorFunction("LogicalOr")] func Or(bool l, bool r) -> bool; }
        public interface LogicalNot<T> { [OperatorFunction("LogicalNot")] func Not(bool o) -> bool; }

        [IntrinsicType("Bool")]
        public struct bool : LogicalAnd<bool>, LogicalOr<bool>, LogicalNot<bool>
        {
            [IntrinsicFunction("Bool.LogicalAnd(Bool, Bool)")] func LogicalAnd.And(bool l, bool r) -> bool;
            [IntrinsicFunction("Bool.LogicalOr(Bool, Bool)")] func LogicalOr.Or(bool l, bool r) -> bool;
            [IntrinsicFunction("Bool.LogicalNot(Bool)")] func LogicalNot.Not(bool o) -> bool;
        }

        public interface Add<T> { [OperatorFunction("Addition")] func Add(T l, T r) -> T; }
        public interface Sub<T> { [OperatorFunction("Subtraction")] func Sub(T l, T r) -> T; }
        public interface Mul<T> { [OperatorFunction("Multiplication")] func Mul(T l, T r) -> T; }
        public interface Div<T> { [OperatorFunction("Division")] func Div(T l, T r) -> T; }
        public interface Rem<T> { [OperatorFunction("Remainder")] func Rem(T l, T r) -> T; }
        public interface Eq<T> { [OperatorFunction("Equality")] func Eq(T l, T r) -> bool; }
        public interface Neq<T> { [OperatorFunction("Inequality")] func Neq(T l, T r) -> bool; }
        public interface Lt<T> { [OperatorFunction("LessThan")] func Lt(T l, T r) -> bool; }
        public interface Le<T> { [OperatorFunction("LessThanOrEqual")] func Le(T l, T r) -> bool; }
        public interface Gt<T> { [OperatorFunction("GreaterThan")] func Gt(T l, T r) -> bool; }
        public interface Ge<T> { [OperatorFunction("GreaterThanOrEqual")] func Ge(T l, T r) -> bool; }

        [IntrinsicType("Str")]
        public struct Str : Add<Str&>, Eq<Str&>
        {
            public uint8[] data;
            [IntrinsicFunction("Str.Add(Str&, Str&)")] func Add.Add(Str& l, Str& r) -> Str&;
            [IntrinsicFunction("Str.Eq(Str&, Str&)")] func Eq.Eq(Str& l, Str& r) -> bool;
            [IntrinsicFunction("Str.<str>")] public literal str(str v) -> Str&;
        }

        public interface Callable<TReturn, TParams...>
        {
            [OperatorFunction("Callable")]
            func Invoke(this&, TParams args) -> TReturn;
        }

        [IntrinsicType("Function")]
        public struct Function<TReturn, TParams...> : ValType, Callable<TReturn, TParams...>
        {
            public nuint codeAddress;
            [IntrinsicFunction("Function.Invoke(TParams...)")]
            func Callable.Invoke(this&, TParams args) -> TReturn;
        }


        [IntrinsicType("Int32")]
        public struct int32 : Add<int32>, Sub<int32>, Mul<int32>, Div<int32>, Rem<int32>,
                              Eq<int32>, Neq<int32>, Lt<int32>, Le<int32>, Gt<int32>, Ge<int32>
        {
            [IntrinsicFunction("Int32.Add(Int32, Int32)")] func Add.Add(int32 l, int32 r) -> int32;
            [IntrinsicFunction("Int32.Subtract(Int32, Int32)")] func Sub.Sub(int32 l, int32 r) -> int32;
            [IntrinsicFunction("Int32.Multiply(Int32, Int32)")] func Mul.Mul(int32 l, int32 r) -> int32;
            [IntrinsicFunction("Int32.Divide(Int32, Int32)")] func Div.Div(int32 l, int32 r) -> int32;
            [IntrinsicFunction("Int32.Remainder(Int32, Int32)")] func Rem.Rem(int32 l, int32 r) -> int32;
            [IntrinsicFunction("Int32.Equals(Int32, Int32)")] func Eq.Eq(int32 l, int32 r) -> bool;
            [IntrinsicFunction("Int32.NotEquals(Int32, Int32)")] func Neq.Neq(int32 l, int32 r) -> bool;
            [IntrinsicFunction("Int32.LessThan(Int32, Int32)")] func Lt.Lt(int32 l, int32 r) -> bool;
            [IntrinsicFunction("Int32.LessThanOrEqual(Int32, Int32)")] func Le.Le(int32 l, int32 r) -> bool;
            [IntrinsicFunction("Int32.GreaterThan(Int32, Int32)")] func Gt.Gt(int32 l, int32 r) -> bool;
            [IntrinsicFunction("Int32.GreaterThanOrEqual(Int32, Int32)")] func Ge.Ge(int32 l, int32 r) -> bool;
            [IntrinsicFunction("Int32.<i32>")] public literal i32(int v);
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
                    const int32 x = 5;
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
                    int8 x = 128;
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
                    uint8 y = 300;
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
                    int8 a = 127;
                    uint8 c = 255;
                    uint8 d = 0;
                    int16 e = 32767;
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
                public const int32 Val = 10 / 0;

                public func Test() -> ()
                {
                    const int32 local = 42 % 0;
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
                    int32 x = 10 / 0;
                    int32 y = 20 % 0;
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
                    int32 a = MaxBufferSize;
                    int64 b = MaxBufferSize;
                    const LocalSize = 256;
                    int32 c = LocalSize;
                    int64 d = LocalSize;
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

            public const int32 ExplicitInt = 100;

            public struct Checker
            {
                public const int64 MemberConst = 200;

                public func Test() -> ()
                {
                    int32 a = ExplicitInt;
                    int64 b = MemberConst;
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
            public const char EscChar = '\u{1F600}';
            public const char NewLine = '\n';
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
