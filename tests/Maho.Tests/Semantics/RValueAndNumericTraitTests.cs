using System.Linq;
using Xunit;

namespace Maho.Tests.Semantics;

public sealed class RValueAndNumericTraitTests
{
    private const string Prelude = CompilerTestBed.FullPrelude;

    [Fact]
    public void SafeRValueReference_AllowsTemporariesAndRejectsLValues()
    {
        var valid = Compilation.FromSource($$"""
            {{Prelude}}

            func Consume(x: &&int32) -> int32 => x;

            public func Main() -> int32
            {
                let a: &&int32 = 42;
                let b: mut &&int32 = 7;
                let _c: int32 = Consume(10);
                let _x: int32 = a;
                let _y: int32 = b;
                return _x;
            }
            """);

        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var invalid = Compilation.FromSource($$"""
            {{Prelude}}

            func Consume(x: &&int32) -> int32 => x;

            public func Main() -> int32
            {
                let local: int32 = 5;
                let bad: &&int32 = local;
                return Consume(local);
            }
            """);

        Assert.Equal(2, invalid.Diagnostics.Count(d => d.Code == "MH0595"));
    }

    [Fact]
    public void UnsafeRValueReference_AllowsTemporariesAndRejectsLValues()
    {
        var valid = Compilation.FromSource($$"""
            {{Prelude}}

            public func Main() -> int32
            {
                unsafe
                {
                    let p: **int32 = 42;
                    let q: mut **int32 = 7;
                    let _x: int32 = p;
                    let _y: int32 = q;
                    return _x;
                }
            }
            """);

        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var invalid = Compilation.FromSource($$"""
            {{Prelude}}

            public func Main() -> int32
            {
                let local: int32 = 7;
                unsafe
                {
                    let bad: **int32 = local;
                    return bad;
                }
            }
            """);

        Assert.Contains(invalid.Diagnostics, d => d.Code == "MH0595");
    }

    [Fact]
    public void PostfixDoubleRefAndDoublePtr_StillParseAsNestedIndirections()
    {
        var comp = Compilation.FromSource($$"""
            {{Prelude}}

            public func DoubleRef(r: int32&&) -> int32 => **r;
            public unsafeonly func DoublePtr(p: int32**) -> int32 => **p;
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void SupertraitOperatorConstraints_ResolveInGenericFunctions()
    {
        var comp = Compilation.FromSource($$"""
            {{Prelude}}

            public unsealed trait MyAdd<TResult, TRight>
            {
                [OperatorFunction("Addition")]
                func Add(this, rhs: TRight) -> TResult;
            }

            public unsealed trait MySub<TResult, TRight>
            {
                [OperatorFunction("Subtraction")]
                func Sub(this, rhs: TRight) -> TResult;
            }

            public unsealed trait MyLt<TResult, TRight>
            {
                [OperatorFunction("LessThan")]
                func Lt(this, rhs: TRight) -> TResult;
            }

            public unsealed trait MyNeg<TResult>
            {
                [OperatorFunction("UnaryNegation")]
                func Neg(this) -> TResult;
            }

            public unsealed trait MyNumeric :
                MyAdd<self, self>,
                MySub<self, self>,
                MyLt<bool, self>
            {
                func Zero() -> self;
            }

            public unsealed trait MyFloat : MyNumeric, MyNeg<self> { }

            public func MyAbs<T>(value: T) -> T where T : MyNumeric, Copy =>
                if (value < T.Zero()) { T.Zero() - value } else { value };

            public func MyNegate<T>(value: T) -> T where T : MyFloat, Copy => -value;
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void DirectAliasParameterPassing_SupportsSharedAndMutableAndRejectsImmutable()
    {
        var valid = Compilation.FromSource($$"""
            {{Prelude}}

            func ReadAlias(x: &int32) -> int32 => x;
            func MutAlias(x: mut &int32) -> () { x = 99; }

            public func Main() -> int32
            {
                let a: int32 = 10;
                let mut b: int32 = 20;
                let r: int32 = ReadAlias(a);
                MutAlias(b);
                return r;
            }
            """);

        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var invalid = Compilation.FromSource($$"""
            {{Prelude}}

            func MutAlias(x: mut &int32) -> () { x = 99; }

            public func Main() -> ()
            {
                let imm: int32 = 10;
                MutAlias(imm);
            }
            """);

        Assert.Contains(invalid.Diagnostics, d => d.Code == "MH2038");
    }

    [Fact]
    public void StorageAlias_EncodesAndRoundTripsInEishoMetadata()
    {
        var comp = Compilation.FromSource($$"""
            {{Prelude}}

            public func TakeShared(x: &int32) -> int32 => x;
            public func TakeMut(x: mut &int32) -> () { x = 1; }
            public func TakeRVal(x: &&int32) -> int32 => x;
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var lowerResult = Maho.Lowering.Lowerer.Lower(comp, EishoCodec.EishoEmitOptions.Dev);
        Assert.NotEmpty(lowerResult.MetadataBytes);

        var reader = new EishoCodec.EishoReader(lowerResult.MetadataBytes);
        Assert.Empty(reader.Validate());
        bool sawShared = false, sawMut = false, sawRVal = false;
        for (int i = 0; i < reader.FuncDefs.Length; i++)
        {
            var fd = reader.FuncDefs[i];
            string name = reader.Strings.GetString(fd.NameStr);
            if (name is not ("TakeShared" or "TakeMut" or "TakeRVal"))
                continue;
            var ps = reader.GetParamsOfFunc(i);
            Assert.Equal(1, ps.Length);
            var blob = reader.Blobs.GetBlob(ps[0].TypeBlob);
            Assert.Equal((byte)EishoCodec.Heaps.TypeSigTag.StorageAlias, blob[0]);
            if (name == "TakeShared")
            {
                Assert.True(ps[0].Flags.HasFlag(EishoCodec.VarFlags.IsAlias));
                Assert.False(ps[0].Flags.HasFlag(EishoCodec.VarFlags.IsRValueAlias));
                sawShared = true;
            }
            else if (name == "TakeMut")
            {
                Assert.True(ps[0].Flags.HasFlag(EishoCodec.VarFlags.IsAlias));
                Assert.True((blob[1] & 1) != 0);
                sawMut = true;
            }
            else if (name == "TakeRVal")
            {
                Assert.True(ps[0].Flags.HasFlag(EishoCodec.VarFlags.IsAlias));
                Assert.True(ps[0].Flags.HasFlag(EishoCodec.VarFlags.IsRValueAlias));
                Assert.True((blob[1] & 8) != 0);
                sawRVal = true;
            }
        }
        Assert.True(sawShared && sawMut && sawRVal);
    }

    [Fact]
    public void MixedWidthMinMax_UseImplicitCastWithoutExplicitAs()
    {
        var comp = Compilation.FromSource($$"""
            {{Prelude}}

            public unsealed trait MyAdd<TResult, TRight>
            {
                [OperatorFunction("Addition")]
                func Add(this, rhs: TRight) -> TResult;
            }

            public unsealed trait MyLt<TResult, TRight>
            {
                [OperatorFunction("LessThan")]
                func Lt(this, rhs: TRight) -> TResult;
            }

            public unsealed trait MyImplicit<TTarget>
            {
                [OperatorFunction("ImplicitCast")]
                func Cast(this&) -> TTarget;
            }

            public func MyMin<TLeft, TRight, TResult>(a: TLeft, b: TRight) -> TResult
                where TLeft : Copy, MyAdd<TResult, TRight>, MyLt<bool, TRight>, MyImplicit<TResult>
                where TRight : Copy, MyImplicit<TResult>
                where TResult : Copy =>
                if (a < b) { a } else { b };

            public func MyClamp<TVal, TMin, TMax, TResult>(v: TVal, lo: TMin, hi: TMax) -> TResult
                where TVal : Copy, MyAdd<TResult, TMin>, MyAdd<TResult, TMax>, MyLt<bool, TMin>, MyImplicit<TResult>
                where TMin : Copy, MyImplicit<TResult>
                where TMax : Copy, MyLt<bool, TVal>, MyImplicit<TResult>
                where TResult : Copy
            {
                if (v < lo) return lo;
                if (hi < v) return hi;
                return v;
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void FixedSizeArrays_ValidateSizeExpressions_InitializerLength_AndEncodeTrueLength()
    {
        var undef = Compilation.FromSource($$"""
            {{Prelude}}

            public func Main() -> ()
            {
                const num: int32 = 4;
                let buf: int32[nu] = [1];
            }
            """);
        Assert.Contains(undef.Diagnostics, d => d.Code == "MH2017");

        var mismatch = Compilation.FromSource($$"""
            {{Prelude}}

            public func Main() -> ()
            {
                const num = 4;
                let buf: int32[num] = [1];
            }
            """);
        Assert.Contains(mismatch.Diagnostics, d => d.Code == "MH2050");

        var typedConst = Compilation.FromSource($$"""
            {{Prelude}}

            public func Main() -> ()
            {
                const num: int32 = 4;
                let buf: int32[num] = [1, 2, 3, 4];
            }
            """);
        Assert.Contains(typedConst.Diagnostics, d => d.Code == "MH2042");

        var nonConst = Compilation.FromSource($$"""
            {{Prelude}}

            public func Main() -> ()
            {
                let n: int32 = 4;
                let buf: int32[n] = [1, 2, 3, 4];
            }
            """);
        Assert.Contains(nonConst.Diagnostics, d => d.Code == "MH2042");

        var negLen = Compilation.FromSource($$"""
            {{Prelude}}

            public func Main() -> ()
            {
                let buf: int32[-1] = [];
            }
            """);
        Assert.Contains(negLen.Diagnostics, d => d.Code == "MH2051");

        var valid = Compilation.FromSource($$"""
            {{Prelude}}

            public static mut gBuf: int32[64] = default;
            """);
        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var lowered = Maho.Lowering.Lowerer.Lower(valid, EishoCodec.EishoEmitOptions.Dev);
        var reader = new EishoCodec.EishoReader(lowered.MetadataBytes);
        Assert.True(reader.GlobalDefs.Length >= 1);
        var blob = reader.Blobs.GetBlob(reader.GlobalDefs[0].TypeBlob);
        Assert.Equal((byte)EishoCodec.Heaps.TypeSigTag.Array, blob[0]);
        Assert.Equal((byte)0, blob[1]); // literal length
        int pos = 2;
        uint encodedLen = EishoCodec.Heaps.VarInt.ReadUInt32(blob, ref pos);
        Assert.Equal(64u, encodedLen);
    }

    [Fact]
    public void ArrayLsp_ConstantHover_SizeCompletion_AndMemberCompletion()
    {
        var source = $$"""
            {{Prelude}}

            public extension<T, N : int, D : int> Array<T, N, D>
            {
                public func LenExt(this&) -> NUInt => N as NUInt;
            }

            const num = 2;

            public func Main() -> ()
            {
                let buf: int32[num] = [1, 2];
                let _x = buf.;
            }
            """;
        var comp = Compilation.FromSource(source);
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0].FilePath)!;
        var srcText = comp.SyntaxTrees[0].SourceText;
        var lines = srcText.Lines;

        int constLine = -1, arrLine = -1, dotLine = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            string t = srcText.ToString(lines[i].Span);
            if (t.Contains("const num = 2;")) constLine = i + 1;
            if (t.Contains("let buf: int32[num]")) arrLine = i + 1;
            if (t.Contains("let _x = buf.")) dotLine = i + 1;
        }

        // 1. Constant hover must NOT show "(Alias, 0)."
        string constText = srcText.ToString(lines[constLine - 1].Span);
        var hover = model.GetHover(constLine, constText.IndexOf("num") + 2);
        Assert.NotNull(hover);
        Assert.DoesNotContain("(Alias, 0)", hover!.DisplayString);
        Assert.Contains("num", hover.DisplayString);
        Assert.Contains("= 2", hover.DisplayString);

        // 2. Completion inside int32[num] must suggest constants/locals (not only types)
        //    and hovering over `num` inside int32[num] must show the constant hover with `= 2`.
        string arrText = srcText.ToString(lines[arrLine - 1].Span);
        var sizeComps = model.GetCompletions(arrLine, arrText.IndexOf("num") + 2);
        Assert.Contains(sizeComps, c => c.Label == "num");
        var sizeHover = model.GetHover(arrLine, arrText.IndexOf("num") + 2);
        Assert.NotNull(sizeHover);
        Assert.Contains("num", sizeHover!.DisplayString);
        Assert.Contains("= 2", sizeHover.DisplayString);

        // 3. Completion after `buf.` must suggest Array members & extensions
        string dotText = srcText.ToString(lines[dotLine - 1].Span);
        var memberComps = model.GetCompletions(dotLine, dotText.IndexOf("buf.") + 5);
        Assert.Contains(memberComps, c => c.Label == "LenExt");
    }

    [Fact]
    public void TopLevelArray_ConstAndLocalSizes_DiagnosticsHoverDefAndTokens()
    {
        var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "maho_toplevel_arr_" + System.Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(tempDir);
        try
        {
            var programPath = System.IO.Path.Combine(tempDir, "Program.mh");
            var otherPath = System.IO.Path.Combine(tempDir, "Other.mh");
            System.IO.File.WriteAllText(programPath, $$"""
                const num = 100;
                let buf: int32[num] = [123];
                """);
            System.IO.File.WriteAllText(otherPath, $$"""
                {{Prelude}}

                public func Helper() -> int32
                {
                    let firstLocal: int32 = 42;
                    return firstLocal;
                }
                """);

            var comp = Compilation.FromFiles([programPath, otherPath]);
            Assert.Contains(comp.Diagnostics, d => d.Code == "MH2050");

            var model = comp.GetSemanticModel(programPath)!;
            var hover = model.GetHover(2, 17);
            Assert.NotNull(hover);
            Assert.Contains("num", hover!.DisplayString);
            Assert.Contains("= 100", hover.DisplayString);

            var def = model.FindDefinition(2, 17);
            Assert.NotNull(def);
            Assert.Equal(1, def!.SelectionSpan.StartLocation.Line);

            var tokens = model.GetSemanticTokens();
            Assert.Contains(tokens, t => t.Line == 2 && t.Column == 16 && t.Length == 3);
        }
        finally
        {
            if (System.IO.Directory.Exists(tempDir))
                System.IO.Directory.Delete(tempDir, true);
        }

        // Top-level local variable used as array size must resolve and report MH2042 (not MH2017).
        var localComp = Compilation.FromSource($$"""
            {{Prelude}}

            let num = 100;
            let buf: int32[num] = [123];
            """);
        Assert.DoesNotContain(localComp.Diagnostics, d => d.Code == "MH2017");
        Assert.Contains(localComp.Diagnostics, d => d.Code == "MH2042");

        var localModel = localComp.GetSemanticModel(localComp.SyntaxTrees[0].FilePath)!;
        var localLines = localComp.SyntaxTrees[0].SourceText.Lines;
        int arrLine = -1;
        for (int i = 0; i < localLines.Length; i++)
        {
            if (localComp.SyntaxTrees[0].SourceText.ToString(localLines[i].Span).Contains("let buf: int32[num]"))
                arrLine = i + 1;
        }
        string arrLineText = localComp.SyntaxTrees[0].SourceText.ToString(localLines[arrLine - 1].Span);
        var localHover = localModel.GetHover(arrLine, arrLineText.IndexOf("num") + 2);
        Assert.NotNull(localHover);
        Assert.Contains("num", localHover!.DisplayString);
    }

    [Fact]
    public void GenericConstArguments_ArraySyntax_MultidimLengthCheck_AndConstIntrinsicNames()
    {
        // 1. Array<int32, num> accepts const identifier (no unresolved-type error) and checks MH2050 + LSP hover/def.
        var arrGenComp = Compilation.FromSource($$"""
            {{Prelude}}

            const num = 100;
            let buf: Array<int32, num> = [123];
            """);
        Assert.DoesNotContain(arrGenComp.Diagnostics, d => d.Code is "MH2017" or "MH2002");
        Assert.Contains(arrGenComp.Diagnostics, d => d.Code == "MH2050");

        var arrModel = arrGenComp.GetSemanticModel(arrGenComp.SyntaxTrees[0].FilePath)!;
        var arrLines = arrGenComp.SyntaxTrees[0].SourceText.Lines;
        int genLine = -1;
        for (int i = 0; i < arrLines.Length; i++)
        {
            if (arrGenComp.SyntaxTrees[0].SourceText.ToString(arrLines[i].Span).Contains("let buf: Array<int32, num>"))
                genLine = i + 1;
        }
        string genText = arrGenComp.SyntaxTrees[0].SourceText.ToString(arrLines[genLine - 1].Span);
        var genHover = arrModel.GetHover(genLine, genText.IndexOf("num") + 2);
        Assert.NotNull(genHover);
        Assert.Contains("num", genHover!.DisplayString);
        Assert.Contains("= 100", genHover.DisplayString);

        // 2. Multi-dimensional fixed array length checking (flat and nested).
        var mdFlatMismatch = Compilation.FromSource($$"""
            {{Prelude}}

            const rows = 2;
            let buf: int32[rows, 3] = [123];
            """);
        Assert.Contains(mdFlatMismatch.Diagnostics, d => d.Code == "MH2050" && d.Message.Contains("expects 6"));

        var mdFlatOk = Compilation.FromSource($$"""
            {{Prelude}}

            const rows = 2;
            let buf: int32[rows, 3] = [1, 2, 3, 4, 5, 6];
            """);
        Assert.DoesNotContain(mdFlatOk.Diagnostics, d => d.Code == "MH2050");

        var mdNestedMismatch = Compilation.FromSource($$"""
            {{Prelude}}

            let buf: int32[2, 3] = [[1, 2], [3, 4, 5]];
            """);
        Assert.Contains(mdNestedMismatch.Diagnostics, d => d.Code == "MH2050" && d.Message.Contains("expects 3"));

        // 3. Non-constant / wrong-kind / typed-const / suffixed-literal passed to user generic <N : int> reports unified MH2042.
        var userGenBad = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Fixed<N : int> { }
            const typedN: int32 = 4;
            public func Main() -> ()
            {
                let x = 4;
                let a: Fixed<x> = default;
                let b: Fixed<"hi"> = default;
                let c: Fixed<int32> = default;
                let d: Fixed<typedN> = default;
                let e: Fixed<4i32> = default;
            }
            """);
        Assert.True(userGenBad.Diagnostics.Count(d => d.Code == "MH2042") >= 5,
            string.Join("\n", userGenBad.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        // 4. Intrinsic attribute accepts const string identifier.
        var constAttr = Compilation.FromSource("""
            public intrinsic attribute IntrinsicType(name: Str&);
            [IntrinsicType("Reference")]
            public struct Reference<T> { }
            [IntrinsicType("Str")]
            public struct Str { }
            const I32_NAME = "Int32";
            [IntrinsicType(I32_NAME)]
            public struct MyInt32 { }
            """);
        Assert.True(constAttr.Context.DiscoveredIntrinsics.TryGet("Int32", out _),
            string.Join("\n", constAttr.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.DoesNotContain(constAttr.Diagnostics, d => d.Message.Contains("I32_NAME"));
    }

    [Fact]
    public void WhereValueConstraints_ArrayWith_RedundantHint_AndMemoryUninit()
    {
        // 1. Literal where value constraints on user generics and Array<T, N, D>
        var valConstraints = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Bounded<N : int, D : int = 1> where N >= 0 where D >= 1 { }
            public struct Matrix<R : int, C : int> where R > 0 && C > 0 { }

            public func Main() -> ()
            {
                let a: Bounded<4> = default;
                let b: Bounded<-1> = default;
                let c: Bounded<4, 0> = default;
                let m: Matrix<0, 3> = default;
            }
            """);
        Assert.True(valConstraints.Diagnostics.Count(d => d.Code == "MH2052") >= 3,
            string.Join("\n", valConstraints.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        // Verify MH2052 underlines the offending argument (-1), not an earlier argument (num).
        var badRank = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Bounded2<N : int, D : int = 1> where N >= 0 where D >= 1 { }
            const num = 5;
            let b: Bounded2<num, -1> = default;
            """);
        var badRankDiag = Assert.Single(badRank.Diagnostics, d => d.Code == "MH2052");
        var badRankSrc = badRank.SyntaxTrees[0].SourceText;
        var underlinedText = badRankSrc.ToString(new Maho.Text.TextSpan(badRankDiag.Span.Start, badRankDiag.Span.Length));
        Assert.Equal("-1", underlinedText);
        Assert.Contains("'-1'", badRankDiag.Message);

        // Comma-separated value constraints are no longer accepted; require separate `where` clauses.
        var commaWhere = Compilation.FromSource($$"""
            {{Prelude}}

            public struct BadCommaWhere<N : int, D : int = 1> where N >= 0, D >= 1 { }
            """);
        Assert.True(commaWhere.HasErrors);

        // 2. Array with(...) partial init, empty repeat init, full init hint (MH4005), and overflow (MH2050)
        var arrWithOk = Compilation.FromSource($$"""
            {{Prelude}}

            public func Main() -> ()
            {
                let a: int32[4] = [] with(10);
                let b: int32[4] = [1, 2] with(default);
                let c: int32[2] = [1, 2] with(9);
                let d: int32[2] = [1, 2, 3] with(0);
            }
            """);
        Assert.Contains(arrWithOk.Diagnostics, d => d.Code == "MH4005" && d.Severity == DiagnosticSeverity.Hint);
        Assert.Contains(arrWithOk.Diagnostics, d => d.Code == "MH2050");

        // Lower partial array with(...) and verify single-init (prefix [0..2) from elements, [2..4) from fill)
        var arrWithLower = Compilation.FromSource($$"""
            {{Prelude}}

            public func Main() -> ()
            {
                let a: int32[4] = [] with(10);
                let b: int32[4] = [123, 456] with(0);
            }
            """);
        Assert.False(arrWithLower.HasErrors, string.Join("\n", arrWithLower.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var lowered = Maho.Lowering.Lowerer.Lower(arrWithLower, EishoCodec.EishoEmitOptions.Dev);
        Assert.NotEmpty(lowered.MetadataBytes);

        // 3. Memory.Uninit intrinsic lowers cleanly (requires unsafe), and with(unsafe { Uninit() }) emits agg.array_with preserving Uninit.
        var uninitComp = Compilation.FromSource($$"""
            {{Prelude}}

            [IntrinsicFunction("Memory.Uninit")]
            public unsafeonly func Uninit<T>() -> T;

            public func Main() -> ()
            {
                let mut buf: int32[4] = unsafe { Uninit::<int32[4]>() };
                buf[0] = 1;
                let partial: int32[4] = [123] with(unsafe { Uninit() });
            }
            """);
        Assert.False(uninitComp.HasErrors, string.Join("\n", uninitComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var uninitLowered = Maho.Lowering.Lowerer.Lower(uninitComp, EishoCodec.EishoEmitOptions.Dev, emitIlText: true);
        Assert.NotEmpty(uninitLowered.MetadataBytes);
        var uninitText = uninitLowered.IlText ?? "";
        Assert.Contains("agg.array_with", uninitText);
        Assert.Matches(@"Uninit<[^>\n]*int32>", uninitText);
        Assert.Contains("Tuple<>", uninitText);
    }

    [Fact]
    public void UnitIfAndEmptyTuple_EmitTypeSpecAndSkipJoinTemp()
    {
        var comp = Compilation.FromSource($$"""
            {{Prelude}}

            public func Check(ok: bool) -> ()
            {
                if (ok) { let _a = 1; } else { let _b = 2; }
            }
            """);
        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var lowered = Maho.Lowering.Lowerer.Lower(comp, EishoCodec.EishoEmitOptions.Dev, emitIlText: true);
        var il = lowered.IlText ?? "";
        Assert.DoesNotContain("const.null", il);
        Assert.DoesNotMatch(@"agg\.tuple [^\s]+Tuple \(", il);
        Assert.Contains("Tuple<>", il);
    }

    [Fact]
    public void MatchLastArm_ReusesFallthroughBlock_NoTrampoline()
    {
        var comp = Compilation.FromSource($$"""
            {{Prelude}}

            public enum MyOpt { Some, None }

            public func IsSome(opt: MyOpt) -> bool
            {
                return match (opt)
                {
                    MyOpt.Some => true,
                    MyOpt.None => false
                };
            }
            """);
        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var lowered = Maho.Lowering.Lowerer.Lower(comp, EishoCodec.EishoEmitOptions.Dev, emitIlText: true);
        var il = lowered.IlText ?? "";
        Assert.DoesNotMatch(@"@(\d+):\r?\n\s*br @\d+", il);
    }

    [Fact]
    public void GenericStaticTraitProperty_ResolvesHoverVisibilityAndMethodSpec()
    {
        string source = $$"""
            {{Prelude}}

            public unsealed trait MyNum
            {
                static Zero: self { get; }
                static One: self { get; }
            }

            public extension int32 : MyNum
            {
                static MyNum.Zero: int32 => 0;
                static MyNum.One: int32 => 1;
            }

            public func GetSecondOne<A, B>() -> B
                where A : MyNum, Copy
                where B : MyNum, Copy
            {
                let z: B = B.Zero;
                let o: B = B.One;
                return if (false) { z } else { o };
            }
            """;

        var comp = Compilation.FromSource(source);
        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var model = comp.GetSemanticModel(comp.SyntaxTrees[0]);
        int zeroIdx = source.IndexOf("B.Zero", System.StringComparison.Ordinal);
        Assert.True(zeroIdx >= 0);
        int line = 1, col = 1;
        for (int i = 0; i < zeroIdx + 2; i++)
        {
            if (source[i] == '\n') { line++; col = 1; }
            else col++;
        }

        var hover = model!.GetHover(line, col);
        Assert.NotNull(hover);
        Assert.DoesNotContain("<error>", hover.DisplayString);
        Assert.Contains("MyNum.Zero", hover.DisplayString);

        var lowered = Maho.Lowering.Lowerer.Lower(comp, EishoCodec.EishoEmitOptions.Dev, emitIlText: true);
        var il = lowered.IlText ?? "";
        Assert.Contains("MyNum::<get:Zero><!M1> ()", il);
        Assert.Contains("MyNum::<get:One><!M1> ()", il);
        Assert.Matches(@"func\s+[^\r\n]*<get:Zero>\s*\(\)", il);
        Assert.Matches(@"func\s+[^\r\n]*<get:One>\s*\(\)", il);
        Assert.DoesNotContain("const.null", il);
    }

    [Fact]
    public void StaticTraitProperty_RequiresStaticOnImplicitAndExplicitImplementations()
    {
        var implicitComp = Compilation.FromSource($$"""
            {{Prelude}}

            public unsealed trait MyNum
            {
                static Zero: self { get; }
            }

            public extension int32 : MyNum
            {
                public Zero: int32 => 0;
            }
            """);
        Assert.True(implicitComp.HasErrors);

        var explicitComp = Compilation.FromSource($$"""
            {{Prelude}}

            public unsealed trait MyNum
            {
                static Zero: self { get; }
            }

            public extension int32 : MyNum
            {
                MyNum.Zero: int32 => 0;
            }
            """);
        Assert.True(explicitComp.HasErrors);
    }

    [Fact]
    public void AssociatedConstInTrait_SupportsAbstractDefaultDependentExplicitImplicitAndArraySize()
    {
        string source = $$"""
            {{Prelude}}

            public unsealed trait MyAdd<TR, TRhs>
            {
                [OperatorFunction("Addition")]
                const func Add(this, rhs: TRhs) -> TR;
            }

            public extension int32 : MyAdd<int32, int32>
            {
                const func MyAdd.Add(this, rhs: int32) -> int32 => this;
            }

            public unsealed trait MyNum
            {
                const Zero: self;
                const One: self;
                const AliasOne: self = self.One;
                const BitWidth: int32 = 32;
                const DoubleWidth: int32 = self.BitWidth + self.BitWidth;
            }

            public extension int32 : MyNum
            {
                const MyNum.Zero: int32 = 0;
                const MyNum.One: int32 = 1;
            }

            public struct CustomNum : MyNum
            {
                public const Zero: CustomNum = default(CustomNum);
                public const One: CustomNum = default(CustomNum);
                public const BitWidth: int32 = 16;
            }

            public func GetSecondOne<A, B>() -> B
                where A : MyNum, Copy
                where B : MyNum, Copy
            {
                let _arr: uint8[B.BitWidth];
                let z: B = B.Zero;
                let o: B = B.One;
                return if (false) { z } else { o };
            }
            """;

        var comp = Compilation.FromSource(source);
        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var lowered = Maho.Lowering.Lowerer.Lower(comp, EishoCodec.EishoEmitOptions.Dev, emitIlText: true);
        var il = lowered.IlText ?? "";
        Assert.Contains("const.def", il);
        Assert.Contains("Zero<!M1>", il);
        Assert.Contains("One<!M1>", il);
        Assert.DoesNotContain("const.null", il);
    }

    [Fact]
    public void AssociatedConstInTrait_MissingOrMismatchedType_IsRejected()
    {
        var missing = Compilation.FromSource($$"""
            {{Prelude}}

            public unsealed trait HasVal
            {
                const Val: int32;
            }

            public struct Empty : HasVal { }
            """);
        Assert.True(missing.HasErrors);
        Assert.Contains(missing.Diagnostics, d => d.Message.Contains("Val"));

        var mismatch = Compilation.FromSource($$"""
            {{Prelude}}

            public unsealed trait HasVal
            {
                const Val: int32;
            }

            public struct Bad : HasVal
            {
                public const Val: bool = true;
            }
            """);
        Assert.True(mismatch.HasErrors);
    }

    [Fact]
    public void Float128ConstantValue_RoundTripsExactBitPatternInEisho()
    {
        UInt128 nanBits = ((UInt128)0x7FFF800000000000UL << 64) | 0x0123456789ABCDEFUL;
        var cv = Maho.Resolution.ConstantValue.FromFloat128Bits(nanBits);
        Assert.Equal(EishoCodec.ConstantValueKind.Float128, cv.Kind);
        Assert.Equal(nanBits, cv.AsFloat128Bits);

        var c = EishoCodec.IL.EilConst.Float128(EishoCodec.MetaToken.Null, nanBits);
        Assert.Equal((byte)16, c.FloatWidth);
        Assert.Equal(nanBits, c.FloatBits128);
    }

    [Fact]
    public void C3Linearizer_IgnoresTraitOrderingConflicts_WhilePreservingNonTraitConflicts()
    {
        var traitsOk = Compilation.FromSource($$"""
            {{Prelude}}

            public unsealed trait A { }
            public unsealed trait B { }
            public unsealed trait SubAB : A, B { }
            public unsealed trait SubBA : B, A { }
            public struct S : B, A, SubAB, SubBA { }
            """);
        Assert.False(traitsOk.HasErrors, string.Join("\n", traitsOk.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var classConflict = Compilation.FromSource($$"""
            {{Prelude}}

            public unsealed class BaseA { }
            public unsealed class BaseB { }
            public unsealed class Left : BaseA, BaseB { }
            public unsealed class Right : BaseB, BaseA { }
            public class Bad : Left, Right { }
            """);
        Assert.Contains(classConflict.Diagnostics, d => d.Code == "MH0539");
    }
}
