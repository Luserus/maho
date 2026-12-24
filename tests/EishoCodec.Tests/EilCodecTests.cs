using System.Linq;
using System.Runtime.CompilerServices;
using EishoCodec.IL;
using EishoCodec.Tables;
using Xunit;

namespace EishoCodec.Tests;

public sealed class EilCodecTests
{
    [Fact]
    public void EilBodyHeaderIs16BytesAndPackedFlagsPreserveAllFields()
    {
        Assert.Equal(16, Unsafe.SizeOf<EilBodyHeader>());

        var td = new TypeDefRow();
        var tFlags = TypeFlags.IsCopy | TypeFlags.IsTriviallyCopy | TypeFlags.HasImplicitAddrOf | TypeFlags.IsGenericDef;
        td.SetPacked(tFlags, TypeKind.Enum, (byte)DiscriminantPrim.U16);
        Assert.Equal(tFlags, td.Flags);
        Assert.Equal(TypeKind.Enum, td.TypeKind);
        Assert.Equal((byte)DiscriminantPrim.U16, td.KindFlags);

        var fd = new FuncDefRow();
        var fFlags = FuncFlags.UsesManaged | FuncFlags.HasBody | FuncFlags.AlwaysInline;
        fd.SetPacked(fFlags, SpecialFunctionKind.CopyGlue, CallingConventionKind.SysV64, 0xA);
        Assert.Equal(fFlags, fd.Flags);
        Assert.Equal(SpecialFunctionKind.CopyGlue, fd.SpecialKind);
        Assert.Equal(CallingConventionKind.SysV64, fd.CallingConvention);
        Assert.Equal((byte)0xA, fd.KindSpecific);
    }

    [Fact]
    public void EilManglerCompressesRepeatsAndUsesCollisionProofTags()
    {
        // Back-reference compression: Std reused via S_
        string tuple = EilMangler.Mangle(
            ["Std", "Tuple"],
            [EilMangleArg.Type("Std", "int32"), EilMangleArg.Type("Std", "Str")]);
        Assert.Equal("_E3Std5TupleIS_5int32S_3StrE", tuple);

        // Collision-proof reserved tags
        string getter = EilMangler.MangleGetter(["App", "Box"], "Value");
        string setter = EilMangler.MangleSetter(["App", "Box"], "Value");
        string userGet = EilMangler.Mangle(["App", "Box", "get_Value"]);
        Assert.NotEqual(getter, setter);
        Assert.NotEqual(getter, userGet);
        Assert.Equal("_E3App3BoxG5Value", getter);
        Assert.Equal("_E3App3BoxP5Value", setter);

        string closure = EilMangler.MangleClosure(["App"], 1, isInvoke: true);
        string userClosure = EilMangler.Mangle(["App", "__Closure_1", "Invoke"]);
        Assert.NotEqual(closure, userClosure);

        string copyGlue = EilMangler.MangleGlue(["App", "Outer"], 'c');
        Assert.Equal("_E3App5OuterYc", copyGlue);

        // Large const-generic value (>32B) uses true 128-bit digest (32 hex chars)
        byte[] big = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        string bigMangled = EilMangler.Mangle(["App", "Arr"], [EilMangleArg.Const(["Std", "Bytes"], big)]);
        Assert.Contains("H", bigMangled);
        int hIdx = bigMangled.IndexOf('H');
        int eIdx = bigMangled.LastIndexOf('E');
        Assert.Equal(32, eIdx - hIdx - 1);
    }

    [Fact]
    public void EilBuilderReaderVerifierAndFormatterRoundTrip()
    {
        var boolTok = MetaToken.Make(TableId.TypeDef, 2);
        var i32Tok = MetaToken.Make(TableId.TypeDef, 3);
        var unitTok = MetaToken.Make(TableId.TypeInst, 0);
        var addTok = MetaToken.Make(TableId.FuncDef, 12);
        var fieldTok = MetaToken.Make(TableId.FieldDef, 5);

        var bb = new EilBodyBuilder(paramCount: 2, varCount: 5, EilBodyFlags.HasHiddenDropFlags | EilBodyFlags.HasLoans);
        uint b0 = bb.DefineBlock();
        uint b1 = bb.DefineBlock();
        uint b2 = bb.DefineBlock();

        bb.EmitVarLive(b0, 2);
        bb.EmitVarLive(b0, 3);
        bb.EmitVarLive(b0, 4);
        bb.EmitDropFlagSet(b0, 2, true);
        bb.EmitBorrow(b0, isMut: false, EilPlace.Var(3), EilPlace.Var(1, EilPlaceProj.Field(fieldTok)));
        bb.EmitCall(b0, EilPlace.Var(4), addTok, [EilOperand.CopyVar(0), EilOperand.Constant(EilConst.Int(i32Tok, 1))]);
        bb.EmitBorrowEnd(b0, 3);
        bb.EmitBrIf(b0, EilOperand.Copy(EilPlace.Var(0)), b1, b2);

        bb.EmitDropFlagSet(b1, 2, false);
        bb.EmitBr(b1, b2);

        bb.EmitDropCond(b2, EilPlace.Var(1), 2);
        bb.EmitVarDead(b2, 4);
        bb.EmitVarDead(b2, 3);
        bb.EmitVarDead(b2, 2);
        bb.EmitAggStruct(b2, EilPlace.Var(4), unitTok, []);
        bb.EmitRet(b2, EilOperand.MoveVar(4));

        byte[] bytes = bb.ToBytes();
        var decoded = EilReader.Decode(bytes, out int bytesRead);
        Assert.Equal(bytes.Length, bytesRead);
        Assert.Empty(EilVerifier.Verify(decoded, isConcrete: true, allowManaged: true, isUnsafe: false));

        string text = EilTextFormatter.FormatBody(
            decoded,
            "App::UseMaybe",
            t => t == boolTok ? "Std::bool" : t == i32Tok ? "Std::int32" : t == unitTok ? "Std::Tuple<>" : t == addTok ? "Std::Int32::Add" : "App::Res::x");

        Assert.Contains("func App::UseMaybe ($0, $1)", text);
        Assert.Contains("@0:", text);
        Assert.Contains("call Std::Int32::Add (copy $0, const.int Std::int32, 1)", text);
        Assert.Contains("agg.struct Std::Tuple<> ()", text);
        Assert.Contains("drop.cond $1, $2", text);
        Assert.Contains("ret move $4", text);
    }
}

