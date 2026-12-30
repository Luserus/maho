using System;
using System.Collections.Generic;
using Eil2LlvmIr.Target;

namespace Eil2LlvmIr.Native;

/// <summary>
/// High-level direct <c>llvm-c</c> IR builder wrapping <see cref="LlvmCApi"/>.
/// Manages context, module, type cache, named structs, globals, functions, basic blocks,
/// SSA values, and attribute attachment without ever producing textual LLVM IR.
/// </summary>
internal sealed class LlvmNativeBuilder : IDisposable
{
    public LlvmCApi Api { get; }
    public LlvmContextRef Context { get; }
    public LlvmModuleRef Module { get; }
    public LlvmBuilderRef Builder { get; }
    public LlvmNativeTypeResolver Types { get; }

    public LlvmTypeRef VoidTy { get; }
    public LlvmTypeRef I1Ty { get; }
    public LlvmTypeRef I8Ty { get; }
    public LlvmTypeRef I16Ty { get; }
    public LlvmTypeRef I32Ty { get; }
    public LlvmTypeRef I64Ty { get; }
    public LlvmTypeRef I128Ty { get; }
    public LlvmTypeRef F16Ty { get; }
    public LlvmTypeRef F32Ty { get; }
    public LlvmTypeRef F64Ty { get; }
    public LlvmTypeRef F128Ty { get; }
    public LlvmTypeRef PtrTy { get; }

    private readonly Dictionary<string, LlvmValueRef> globals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (LlvmValueRef Fn, LlvmTypeRef FnTy)> functions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LlvmValueRef> stringConstants = new(StringComparer.Ordinal);
    private readonly bool ownsContext;
    private bool detached;

    public LlvmNativeBuilder(LlvmCApi api, LlvmContextRef ctx, string moduleName, TargetSpec target, bool ownsContext = false)
    {
        Api = api;
        Context = ctx;
        this.ownsContext = ownsContext;
        Module = api.CreateModule(moduleName, ctx);
        api.SetDataLayout(Module, target.DataLayout);
        api.SetTarget(Module, target.Triple);
        Builder = api.CreateBuilder(ctx);
        Types = new LlvmNativeTypeResolver(api, ctx);

        VoidTy = api.VoidType(ctx);
        I1Ty = api.Int1Type(ctx);
        I8Ty = api.Int8Type(ctx);
        I16Ty = api.Int16Type(ctx);
        I32Ty = api.Int32Type(ctx);
        I64Ty = api.Int64Type(ctx);
        I128Ty = api.Int128Type(ctx);
        F16Ty = api.HalfType(ctx);
        F32Ty = api.FloatType(ctx);
        F64Ty = api.DoubleType(ctx);
        F128Ty = api.FP128Type(ctx);
        PtrTy = api.PtrType(ctx);
    }

    public LlvmModuleRef DetachModule()
    {
        detached = true;
        Api.DisposeBuilder(Builder);
        return Module;
    }

    public void Dispose()
    {
        if (!detached)
        {
            Api.DisposeBuilder(Builder);
            Api.DisposeModule(Module);
        }
        if (ownsContext)
            Api.DisposeContext(Context);
    }

    public LlvmTypeRef DefineNamedStruct(string name, ReadOnlySpan<LlvmTypeRef> fields, bool packed = false)
    {
        var st = Api.CreateNamedStruct(Context, name);
        Api.StructSetBody(st, fields, packed);
        Types.RegisterNamed(name, st);
        return st;
    }

    public LlvmValueRef GetOrAddGlobal(string name, LlvmTypeRef type, LlvmLinkage linkage = LlvmLinkage.Internal)
    {
        if (globals.TryGetValue(name, out var existing))
            return existing;
        var named = Api.GetNamedGlobal(Module, name);
        if (!named.IsNull)
        {
            globals[name] = named;
            return named;
        }
        var g = Api.AddGlobal(Module, type, name);
        Api.SetLinkage(g, linkage);
        globals[name] = g;
        return g;
    }

    public LlvmValueRef DefineGlobalConst(string name, LlvmTypeRef type, LlvmValueRef init, LlvmLinkage linkage = LlvmLinkage.Internal, uint align = 0, LlvmUnnamedAddr unnamedAddr = LlvmUnnamedAddr.NoUnnamedAddr)
    {
        var g = GetOrAddGlobal(name, type, linkage);
        if (Api.GlobalGetValueType(g) != type)
        {
            string tmpName = name + ".__typed";
            var replacement = Api.AddGlobal(Module, type, tmpName);
            Api.ReplaceAllUsesWith(g, replacement);
            Api.DeleteGlobal(g);
            globals[name] = replacement;
            g = replacement;
            // Re-add under exact name when safe (LLVM cleared old name on delete).
            var named = Api.AddGlobal(Module, type, name);
            Api.ReplaceAllUsesWith(g, named);
            Api.DeleteGlobal(g);
            globals[name] = named;
            g = named;
        }
        Api.SetLinkage(g, linkage);
        Api.SetGlobalConstant(g, true);
        Api.SetInitializer(g, init);
        if (align > 0) Api.SetAlignment(g, align);
        if (unnamedAddr != LlvmUnnamedAddr.NoUnnamedAddr) Api.SetUnnamedAddr(g, unnamedAddr);
        return g;
    }

    public LlvmValueRef DefineGlobalVar(string name, LlvmTypeRef type, LlvmValueRef init, LlvmLinkage linkage = LlvmLinkage.Internal, uint align = 0)
    {
        var g = GetOrAddGlobal(name, type, linkage);
        Api.SetLinkage(g, linkage);
        Api.SetGlobalConstant(g, false);
        Api.SetInitializer(g, init);
        if (align > 0) Api.SetAlignment(g, align);
        return g;
    }

    public LlvmValueRef DefineStringConstant(string name, byte[] utf8, bool appendNull = true)
    {
        if (stringConstants.TryGetValue(name, out var existing))
            return existing;
        int arrLen = utf8.Length + (appendNull ? 1 : 0);
        var arrTy = Api.ArrayType(I8Ty, (ulong)arrLen);
        var init = Api.ConstString(Context, utf8, appendNull);
        var g = DefineGlobalConst(name, arrTy, init, LlvmLinkage.Private, align: 1, unnamedAddr: LlvmUnnamedAddr.GlobalUnnamedAddr);
        stringConstants[name] = g;
        return g;
    }

    public (LlvmValueRef Fn, LlvmTypeRef FnTy) GetOrAddFunction(
        string name,
        LlvmTypeRef retTy,
        ReadOnlySpan<LlvmTypeRef> paramTypes,
        bool isVarArg = false,
        LlvmCallConv callConv = LlvmCallConv.C)
    {
        if (functions.TryGetValue(name, out var existing))
            return existing;
        var fnTy = Api.FunctionType(retTy, paramTypes, isVarArg);
        var existingFn = Api.GetNamedFunction(Module, name);
        var fn = existingFn.IsNull ? Api.AddFunction(Module, name, fnTy) : existingFn;
        if (callConv != LlvmCallConv.C)
            Api.SetFunctionCallConv(fn, callConv);
        functions[name] = (fn, fnTy);
        return (fn, fnTy);
    }

    public bool TryGetFunction(string name, out (LlvmValueRef Fn, LlvmTypeRef FnTy) entry)
        => functions.TryGetValue(name, out entry);

    public LlvmValueRef ZeroValue(LlvmTypeRef ty) => Api.ConstNull(ty);
    public LlvmValueRef DefaultValue(LlvmTypeRef ty) => Api.ConstNull(ty);

    public LlvmValueRef ConstIntValue(LlvmTypeRef ty, ulong val, bool signExtend = false)
        => Api.ConstInt(ty, val, signExtend);

    public LlvmValueRef ConstFloatValue(LlvmTypeRef ty, double val)
        => Api.ConstReal(ty, val);

    public void AttachAttrString(LlvmValueRef fn, uint attrIndex, string attrSpec)
    {
        if (string.IsNullOrWhiteSpace(attrSpec)) return;
        var parts = attrSpec.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i];
            if (p is "align" && i + 1 < parts.Length && ulong.TryParse(parts[++i], out ulong alignVal))
            {
                Api.AddAttrAtIndex(fn, attrIndex, Api.CreateEnumAttr(Context, "align", alignVal));
            }
            else if (p.StartsWith("dereferenceable(", StringComparison.Ordinal) && p.EndsWith(')') &&
                     ulong.TryParse(p.AsSpan("dereferenceable(".Length, p.Length - "dereferenceable(".Length - 1), out ulong derefBytes))
            {
                Api.AddAttrAtIndex(fn, attrIndex, Api.CreateEnumAttr(Context, "dereferenceable", derefBytes));
            }
            else if (p.StartsWith("allocsize(", StringComparison.Ordinal) && p.EndsWith(')'))
            {
                string inner = p["allocsize(".Length..^1];
                if (uint.TryParse(inner, out uint sizeIdx))
                {
                    ulong packed = ((ulong)sizeIdx << 32) | 0xFFFF_FFFFUL;
                    Api.AddAttrAtIndex(fn, attrIndex, Api.CreateEnumAttr(Context, "allocsize", packed));
                }
            }
            else if (p.StartsWith("allockind(\"", StringComparison.Ordinal) && p.EndsWith("\")", StringComparison.Ordinal))
            {
                string kindStr = p["allockind(\"".Length..^2];
                ulong mask = 0;
                foreach (string k in kindStr.Split(','))
                {
                    mask |= k.Trim() switch
                    {
                        "alloc" => 1UL << 0,
                        "realloc" => 1UL << 1,
                        "free" => 1UL << 2,
                        "uninitialized" => 1UL << 3,
                        "zeroed" => 1UL << 4,
                        "aligned" => 1UL << 5,
                        _ => 0UL
                    };
                }
                if (mask != 0)
                    Api.AddAttrAtIndex(fn, attrIndex, Api.CreateEnumAttr(Context, "allockind", mask));
            }
            else
            {
                var attr = Api.CreateEnumAttr(Context, p);
                if (!attr.IsNull)
                    Api.AddAttrAtIndex(fn, attrIndex, attr);
            }
        }
    }

    public static LlvmLinkage ParseLinkage(string linkagePrefix)
        => linkagePrefix.Trim() switch
        {
            "internal" => LlvmLinkage.Internal,
            "weak" => LlvmLinkage.WeakAny,
            "linkonce_odr" => LlvmLinkage.LinkOnceOdr,
            "private" => LlvmLinkage.Private,
            _ => LlvmLinkage.External
        };
}

