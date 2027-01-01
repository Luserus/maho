using System;
using System.Collections.Generic;
using EishoCodec;
using EishoCodec.IL;
using Eil2LlvmIr.Graph;
using Eil2LlvmIr.Layout;
using Eil2LlvmIr.Target;

namespace Eil2LlvmIr.Native;

/// <summary>
/// Builds the pure LLVM IR runtime module (<c>eirt</c>) directly via <see cref="LlvmCApi"/>
/// with zero textual serialization. Can be emitted standalone or merged in memory via <c>LLVMLinkModules2</c>.
/// </summary>
internal static class LlvmNativeRuntimeEmitter
{
    public static LlvmModuleRef Build(
        LlvmCApi api,
        LlvmContextRef ctx,
        ModuleGraph graph,
        TargetSpec target,
        SysMode sysMode,
        EhMode ehMode,
        EntryMode entryMode)
    {
        var mod = api.CreateModule("eirt", ctx);
        api.SetDataLayout(mod, target.DataLayout);
        api.SetTarget(mod, target.Triple);

        var types = new LlvmNativeTypeResolver(api, ctx);
        var builder = api.CreateBuilder(ctx);
        try
        {
            var voidTy = api.VoidType(ctx);
            var i1Ty = api.Int1Type(ctx);
            var i8Ty = api.Int8Type(ctx);
            var i32Ty = api.Int32Type(ctx);
            var i64Ty = api.Int64Type(ctx);
            var ptrTy = api.PtrType(ctx);

            var gArgc = api.AddGlobal(mod, i32Ty, "__eisho_argc");
            api.SetInitializer(gArgc, api.ConstInt(i32Ty, 0));
            api.SetAlignment(gArgc, 4);

            var gArgv = api.AddGlobal(mod, ptrTy, "__eisho_argv");
            api.SetInitializer(gArgv, api.ConstNull(ptrTy));
            api.SetAlignment(gArgv, 8);

            var noreturnAttr = api.CreateEnumAttr(ctx, "noreturn");
            var nakedAttr = api.CreateEnumAttr(ctx, "naked");

            LlvmValueRef DeclareFn(string name, LlvmTypeRef fnTy, bool noreturn = false)
            {
                var fn = api.AddFunction(mod, name, fnTy);
                if (noreturn) api.AddAttrAtIndex(fn, uint.MaxValue, noreturnAttr);
                return fn;
            }

            LlvmValueRef fnExit = default;
            LlvmValueRef fnAbort = default;
            LlvmValueRef fnMemcmp = default;
            LlvmValueRef fnMemmove = default;
            LlvmValueRef fnMemset = default;
            LlvmValueRef fnTrap = default;

            var fnVoidToVoidTy = api.FunctionType(voidTy, []);
            var fnI32ToVoidTy = api.FunctionType(voidTy, [i32Ty]);
            var fnMemcmpTy = api.FunctionType(i32Ty, [ptrTy, ptrTy, i64Ty]);
            var fnMemmoveTy = api.FunctionType(voidTy, [ptrTy, ptrTy, i64Ty, i1Ty]);
            var fnMemsetTy = api.FunctionType(voidTy, [ptrTy, i8Ty, i64Ty, i1Ty]);

            if (sysMode == SysMode.Libc)
            {
                fnExit = DeclareFn("_exit", fnI32ToVoidTy, noreturn: true);
                fnAbort = DeclareFn("abort", fnVoidToVoidTy, noreturn: true);
                fnMemcmp = DeclareFn("memcmp", fnMemcmpTy);
                fnMemmove = DeclareFn("llvm.memmove.p0.p0.i64", fnMemmoveTy);
                fnMemset = DeclareFn("llvm.memset.p0.i64", fnMemsetTy);
            }
            else
            {
                fnTrap = DeclareFn("llvm.trap", fnVoidToVoidTy, noreturn: true);
            }

            var initFns = new List<(LlvmValueRef Fn, LlvmTypeRef Ty)>();
            var seenInits = new HashSet<string>(StringComparer.Ordinal);
            foreach (var dep in graph.Dependencies)
            {
                if (dep.FindModuleInitFunc() is not null)
                {
                    string sym = LoadedModule.GetLlvmModuleInitName(dep.ModuleName);
                    if (seenInits.Add(sym))
                        initFns.Add((api.AddFunction(mod, sym, fnVoidToVoidTy), fnVoidToVoidTy));
                }
            }
            if (graph.Root.FindModuleInitFunc() is not null)
            {
                string sym = LoadedModule.GetLlvmModuleInitName(graph.Root.ModuleName);
                if (seenInits.Add(sym))
                    initFns.Add((api.AddFunction(mod, sym, fnVoidToVoidTy), fnVoidToVoidTy));
            }

            LlvmValueRef userMainFn = default;
            LlvmTypeRef userMainFnTy = default;
            LlvmFuncSignature? userMainSig = null;
            if (graph.Root.FindUserMainFunc() is { } mTok)
            {
                var layout = new TargetLayoutEngine(target, graph.Root);
                userMainSig = layout.ResolveFuncSignature((int)mTok.Row);
                string userMainSym = graph.Root.GetFullFuncLlvmName((int)mTok.Row);
                var retTy = userMainSig.ReturnType.IsZst ? voidTy : types.Resolve(userMainSig.ReturnType.LlvmType);
                var pTys = new List<LlvmTypeRef>(userMainSig.ParamTypes.Length);
                foreach (var p in userMainSig.ParamTypes)
                {
                    if (!p.IsZst) pTys.Add(types.Resolve(p.LlvmType));
                }
                userMainFnTy = api.FunctionType(retTy, pTys.ToArray());
                userMainFn = api.AddFunction(mod, userMainSym, userMainFnTy);
            }

            // __eisho_rt_init / __eisho_rt_shutdown
            var rtInit = api.AddFunction(mod, "__eisho_rt_init", fnVoidToVoidTy);
            api.PositionAtEnd(builder, api.AppendBasicBlock(ctx, rtInit, "entry"));
            api.BuildRetVoid(builder);

            var rtShutdown = api.AddFunction(mod, "__eisho_rt_shutdown", fnVoidToVoidTy);
            api.PositionAtEnd(builder, api.AppendBasicBlock(ctx, rtShutdown, "entry"));
            api.BuildRetVoid(builder);

            // __eisho_rt_exit(i32) noreturn
            var rtExit = DeclareFn("__eisho_rt_exit", fnI32ToVoidTy, noreturn: true);
            api.PositionAtEnd(builder, api.AppendBasicBlock(ctx, rtExit, "entry"));
            var codeParam = api.GetParam(rtExit, 0);
            if (sysMode == SysMode.Libc)
            {
                api.BuildCall(builder, fnI32ToVoidTy, fnExit, [codeParam]);
            }
            else if (sysMode == SysMode.Syscall && target.Os == TargetOs.Linux &&
                     (target.Arch == TargetArch.X86_64 || target.Arch == TargetArch.AArch64))
            {
                var code64 = api.BuildSExt(builder, codeParam, i64Ty, "code64");
                var asmTy = api.FunctionType(voidTy, [i64Ty, i64Ty]);
                var (asmStr, constraints, sysNr) = target.Arch == TargetArch.X86_64
                    ? ("syscall", "{rax},{rdi},~{rcx},~{r11},~{memory}", 231UL)
                    : ("svc #0", "{x8},{x0},~{memory}", 94UL);
                var asm = api.GetInlineAsm(asmTy, asmStr, constraints, hasSideEffects: true);
                api.BuildCall(builder, asmTy, asm, [api.ConstInt(i64Ty, sysNr), code64]);
            }
            else
            {
                api.BuildCall(builder, fnVoidToVoidTy, fnTrap, []);
            }
            api.BuildUnreachable(builder);

            // __eisho_rt_abort() noreturn
            var rtAbort = DeclareFn("__eisho_rt_abort", fnVoidToVoidTy, noreturn: true);
            api.PositionAtEnd(builder, api.AppendBasicBlock(ctx, rtAbort, "entry"));
            if (sysMode == SysMode.Libc)
                api.BuildCall(builder, fnVoidToVoidTy, fnAbort, []);
            else
                api.BuildCall(builder, fnVoidToVoidTy, fnTrap, []);
            api.BuildUnreachable(builder);

            // __eisho_rt_argc / __eisho_rt_argv
            var fnVoidToI32Ty = api.FunctionType(i32Ty, []);
            var rtArgc = api.AddFunction(mod, "__eisho_rt_argc", fnVoidToI32Ty);
            api.PositionAtEnd(builder, api.AppendBasicBlock(ctx, rtArgc, "entry"));
            var argcVal = api.BuildLoad(builder, i32Ty, gArgc, "v");
            api.SetAlignment(argcVal, 4);
            api.BuildRet(builder, argcVal);

            var fnVoidToPtrTy = api.FunctionType(ptrTy, []);
            var rtArgv = api.AddFunction(mod, "__eisho_rt_argv", fnVoidToPtrTy);
            api.PositionAtEnd(builder, api.AppendBasicBlock(ctx, rtArgv, "entry"));
            var argvVal = api.BuildLoad(builder, ptrTy, gArgv, "v");
            api.SetAlignment(argvVal, 8);
            api.BuildRet(builder, argvVal);

            if (sysMode == SysMode.Libc)
            {
                string FindIdentity(string modName)
                {
                    if (string.Equals(graph.Root.ModuleName, modName, StringComparison.Ordinal))
                        return graph.Root.GetIdentitySegment();
                    foreach (var dep in graph.Dependencies)
                    {
                        if (string.Equals(dep.ModuleName, modName, StringComparison.Ordinal))
                            return dep.GetIdentitySegment();
                    }
                    return modName;
                }

                string coreId = FindIdentity("StdCore");
                string rtId = FindIdentity("StdRuntime");
                var fnVoidToI64Ty = api.FunctionType(i64Ty, []);

                var metaSize = api.AddFunction(mod, EilMangler.Mangle([coreId, "Std", "Metadata", "SizeOf"]), fnVoidToI64Ty);
                api.PositionAtEnd(builder, api.AppendBasicBlock(ctx, metaSize, "entry"));
                api.BuildRet(builder, api.ConstInt(i64Ty, 8));

                var metaAlign = api.AddFunction(mod, EilMangler.Mangle([coreId, "Std", "Metadata", "AlignOf"]), fnVoidToI64Ty);
                api.PositionAtEnd(builder, api.AppendBasicBlock(ctx, metaAlign, "entry"));
                api.BuildRet(builder, api.ConstInt(i64Ty, 8));

                var memCopyTy = api.FunctionType(voidTy, [ptrTy, ptrTy, i64Ty]);
                var memCopy = api.AddFunction(mod, EilMangler.Mangle([rtId, "Std", "Runtime", "MemoryCopy"]), memCopyTy);
                api.PositionAtEnd(builder, api.AppendBasicBlock(ctx, memCopy, "entry"));
                api.BuildCall(builder, fnMemmoveTy, fnMemmove, [api.GetParam(memCopy, 0), api.GetParam(memCopy, 1), api.GetParam(memCopy, 2), api.ConstInt(i1Ty, 0)]);
                api.BuildRetVoid(builder);

                var memSetTy = api.FunctionType(voidTy, [ptrTy, i8Ty, i64Ty]);
                var memSet = api.AddFunction(mod, EilMangler.Mangle([rtId, "Std", "Runtime", "MemorySet"]), memSetTy);
                api.PositionAtEnd(builder, api.AppendBasicBlock(ctx, memSet, "entry"));
                api.BuildCall(builder, fnMemsetTy, fnMemset, [api.GetParam(memSet, 0), api.GetParam(memSet, 1), api.GetParam(memSet, 2), api.ConstInt(i1Ty, 0)]);
                api.BuildRetVoid(builder);

                var memCmp = api.AddFunction(mod, EilMangler.Mangle([rtId, "Std", "Runtime", "MemoryCompare"]), fnMemcmpTy);
                api.PositionAtEnd(builder, api.AppendBasicBlock(ctx, memCmp, "entry"));
                var cmpRes = api.BuildCall(builder, fnMemcmpTy, fnMemcmp, [api.GetParam(memCmp, 0), api.GetParam(memCmp, 1), api.GetParam(memCmp, 2)], "r");
                api.BuildRet(builder, cmpRes);
            }

            if (entryMode == EntryMode.Lib)
                return mod;

            // __eisho_start_main(i32 %argc, ptr %argv) -> i32
            var mainSigTy = api.FunctionType(i32Ty, [i32Ty, ptrTy]);
            var startMain = api.AddFunction(mod, "__eisho_start_main", mainSigTy);
            api.PositionAtEnd(builder, api.AppendBasicBlock(ctx, startMain, "entry"));
            var stArgc = api.BuildStore(builder, api.GetParam(startMain, 0), gArgc);
            api.SetAlignment(stArgc, 4);
            var stArgv = api.BuildStore(builder, api.GetParam(startMain, 1), gArgv);
            api.SetAlignment(stArgv, 8);
            api.BuildCall(builder, fnVoidToVoidTy, rtInit, []);
            foreach (var (initFn, initTy) in initFns)
                api.BuildCall(builder, initTy, initFn, []);

            LlvmValueRef rcVal = api.ConstInt(i32Ty, 0);
            if (!userMainFn.IsNull && userMainSig is not null)
            {
                if (!userMainSig.ReturnType.IsZst && userMainSig.ReturnType.LlvmType == "i32")
                    rcVal = api.BuildCall(builder, userMainFnTy, userMainFn, [], "main_rc");
                else if (userMainSig.ReturnType.IsZst)
                    api.BuildCall(builder, userMainFnTy, userMainFn, []);
                else
                    api.BuildCall(builder, userMainFnTy, userMainFn, [], "main_ignored");
            }
            api.BuildCall(builder, fnVoidToVoidTy, rtShutdown, []);
            api.BuildRet(builder, rcVal);

            if (entryMode == EntryMode.Exe)
            {
                var mainFn = api.AddFunction(mod, "main", mainSigTy);
                api.PositionAtEnd(builder, api.AppendBasicBlock(ctx, mainFn, "entry"));
                var rc = api.BuildCall(builder, mainSigTy, startMain, [api.GetParam(mainFn, 0), api.GetParam(mainFn, 1)], "rc");
                api.BuildRet(builder, rc);
            }
            else if (entryMode == EntryMode.Freestanding &&
                     target.Os == TargetOs.Linux &&
                     (target.Arch == TargetArch.X86_64 || target.Arch == TargetArch.AArch64))
            {
                var startFn = DeclareFn("_start", fnVoidToVoidTy, noreturn: true);
                api.AddAttrAtIndex(startFn, uint.MaxValue, nakedAttr);
                api.PositionAtEnd(builder, api.AppendBasicBlock(ctx, startFn, "entry"));
                var (asmStr, constraints) = target.Arch == TargetArch.X86_64
                    ? ("mov rdi, [rsp]\nlea rsi, [rsp + 8]\nand rsp, -16\ncall __eisho_start_main\nmov rdi, rax\nmov eax, 231\nsyscall",
                       "~{rax},~{rdi},~{rsi},~{rsp},~{rcx},~{r11},~{memory}")
                    : ("ldr x0, [sp]\nadd x1, sp, #8\nbl __eisho_start_main\nmov x8, #94\nsvc #0",
                       "~{x0},~{x1},~{x8},~{x30},~{memory}");
                var asm = api.GetInlineAsm(fnVoidToVoidTy, asmStr, constraints, hasSideEffects: true);
                api.BuildCall(builder, fnVoidToVoidTy, asm, []);
                api.BuildUnreachable(builder);
            }

            return mod;
        }
        finally
        {
            api.DisposeBuilder(builder);
        }
    }
}

