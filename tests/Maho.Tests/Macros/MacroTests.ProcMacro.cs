using System.Linq;
using Maho.Diagnostics;
using Maho.Resolution;
using Maho.Syntax;

namespace Maho.Tests;

public sealed partial class MacroTests
{
    private const string ProcMacroPrelude = """
        intrinsic const attribute IntrinsicConstType(name: Str&);
        intrinsic const attribute IntrinsicConstFunc(sig: Str&);
        intrinsic const attribute IntrinsicConstProperty(sig: Str&);
        intrinsic attribute IntrinsicMacro(name: Str&);
        public intrinsic const attribute DeriveHelper;

        [IntrinsicMacro("Concat")]
        public macro $Concat;
        [IntrinsicMacro("Quote")]
        public macro $Quote;
        [IntrinsicMacro("File")]
        public macro $File;
        [IntrinsicMacro("Line")]
        public macro $Line;
        [IntrinsicMacro("Column")]
        public macro $Column;
        [IntrinsicMacro("Derive")]
        public procmacro attribute $Derive(traits: TokenStream, item: TokenStream) -> TokenStream;

        [IntrinsicConstType("MacroSpan")]
        public constonly struct MacroSpan
        {
            [IntrinsicConstFunc("MacroSpan.CallSite()")]
            public constonly func CallSite() -> MacroSpan;
            [IntrinsicConstFunc("MacroSpan.Error(Str&)")]
            public constonly func Error(this&, message: Str&) -> DiagnosticBuilder;
            [IntrinsicConstFunc("MacroSpan.Warning(Str&)")]
            public constonly func Warning(this&, message: Str&) -> DiagnosticBuilder;
        }

        [IntrinsicConstType("DiagnosticBuilder")]
        public constonly struct DiagnosticBuilder
        {
            [IntrinsicConstFunc("DiagnosticBuilder.Emit()")]
            public constonly func Emit(this&) -> ();
        }

        [IntrinsicConstType("TokenTree")]
        public constonly struct TokenTree
        {
            [IntrinsicConstFunc("TokenTree.LiteralStr(Str&, MacroSpan)")]
            public constonly func LiteralStr(value: Str&, span: MacroSpan) -> TokenTree;
            [IntrinsicConstProperty("TokenTree.StringValue")]
            public constonly StringValue: Str& { get; }
        }

        [IntrinsicConstType("TokenStream")]
        public constonly struct TokenStream
        {
            [IntrinsicConstFunc("TokenStream.Empty()")]
            public constonly func Empty() -> TokenStream;
            [IntrinsicConstProperty("TokenStream.Len")]
            public constonly Len: const int { get; }
            [IntrinsicConstProperty("TokenStream.Trees")]
            public constonly Trees: TokenTree[]& { get; }
            [IntrinsicConstFunc("TokenStream.Push(TokenTree)")]
            public constonly func Push(this mut&, tree: TokenTree) -> ();
            [IntrinsicConstFunc("TokenStream.ToString()")]
            public constonly func ToString(this&) -> const str;
        }

        public procmacro $Stringify(input: TokenStream) -> TokenStream
        {
            let mut outStream: TokenStream = TokenStream.Empty();
            outStream.Push(TokenTree.LiteralStr(input.ToString(), MacroSpan.CallSite()));
            return outStream;
        }

        public procmacro $CompileError(input: TokenStream) -> TokenStream
        {
            if (input.Len > 0)
            {
                MacroSpan.CallSite().Error(input.Trees[0].StringValue).Emit();
            }
            else
            {
                MacroSpan.CallSite().Error("compile error").Emit();
            }
            return TokenStream.Empty();
        }

        public procmacro $CompileWarning(input: TokenStream) -> TokenStream
        {
            if (input.Len > 0)
            {
                MacroSpan.CallSite().Warning(input.Trees[0].StringValue).Emit();
            }
            else
            {
                MacroSpan.CallSite().Warning("compile warning").Emit();
            }
            return TokenStream.Empty();
        }
        """;

    [Fact]
    public void ProcMacro_FunctionLike_ExpandsExpressionLosslessly()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}
            {{ProcMacroPrelude}}

            public procmacro $plusTen(input: TokenStream) -> TokenStream
            {
                return $Quote { ($input + 10i32) };
            }

            public func Main() -> int32
            {
                return $plusTen(32i32);
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void ProcMacro_Derive_MultipleTraitsAndHelpers_PreservesTargetAndExpandsSiblings()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}
            {{ProcMacroPrelude}}

            public trait Serialize;
            public trait Eq;
            public attribute Inline;

            [DeriveHelper(json)]
            public procmacro derive Serialize(item: TokenStream) -> TokenStream
            {
                return $Quote {
                    public struct DerivedSerializeMarker;
                };
            }

            public procmacro derive Eq(item: TokenStream) -> TokenStream
            {
                return $Quote {
                    public struct DerivedEqMarker;
                };
            }

            [Inline]
            [$Derive(Serialize, Eq)]
            public struct User
            {
                [json]
                public Id: int32;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var structs = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>()
            .Select(t => t.Type.Name.ToString())
            .ToList();
        Assert.Contains("User", structs);
        Assert.Contains("DerivedSerializeMarker", structs);
        Assert.Contains("DerivedEqMarker", structs);

        var userDecl = Assert.Single(compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>(), t => t.Type.Name.ToString() == "User");
        // [derive(...)] stripped cleanly while [Inline] remains intact losslessly
        Assert.Single(userDecl.Type.Attributes);
        Assert.Equal("Inline", userDecl.Type.Attributes[0].Attributes[0].Name.ToString());
    }

    [Fact]
    public void ProcMacro_StackedAttributes_ConsumesOneByOnePreservingOrdinaryAttributes()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}
            {{ProcMacroPrelude}}

            public attribute Tag;

            public procmacro attribute $WrapA(args: TokenStream, target: TokenStream) -> TokenStream
            {
                return $Quote {
                    public struct MarkerA;
                    $target
                };
            }

            public procmacro attribute $WrapB(args: TokenStream, target: TokenStream) -> TokenStream
            {
                return $Quote {
                    public struct MarkerB;
                    $target
                };
            }

            [Tag, $WrapA, $WrapB]
            public struct CoreItem;
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var structs = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>().ToList();
        Assert.Contains(structs, s => s.Type.Name.ToString() == "MarkerA");
        Assert.Contains(structs, s => s.Type.Name.ToString() == "MarkerB");
        var core = Assert.Single(structs, s => s.Type.Name.ToString() == "CoreItem");
        Assert.Single(core.Type.Attributes);
        Assert.Equal("Tag", core.Type.Attributes[0].Attributes[0].Name.ToString());
    }

    [Fact]
    public void BuiltinIntrinsicMacros_StringifyFileLineColumnAndDiagnostics_WorkCleanly()
    {
        var okCompilation = Compilation.FromSource($$"""
            {{MacroPrelude}}
            {{ProcMacroPrelude}}

            public func Inspect() -> Str&
            {
                let s: Str& = $Stringify(1 + 2);
                let f: Str& = $File();
                let ln: int32 = $Line();
                let col: int32 = $Column();
                return s;
            }
            """, "CustomSource.mh");

        Assert.False(okCompilation.HasErrors, string.Join("\n", okCompilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var lowered = Maho.Lowering.Lowerer.Lower(okCompilation, EishoCodec.EishoEmitOptions.Dev);
        Assert.Contains("1 + 2", System.Text.Encoding.UTF8.GetString(lowered.MetadataBytes));

        var topComp = Compilation.FromSource($$"""
            #pragma toplevel enable
            {{MacroPrelude}}
            {{ProcMacroPrelude}}
            public func RunDemo() -> int32 { return 42; }
            let exprText: Str& = $Stringify(RunDemo());
            """, "TopLevel.mh");
        Assert.False(topComp.HasErrors, string.Join("\n", topComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var topLowered = Maho.Lowering.Lowerer.Lower(topComp, EishoCodec.EishoEmitOptions.Dev);
        var topMeta = new EishoCodec.EishoReader(topLowered.MetadataBytes);
        Assert.Equal("RunDemo()", topMeta.UserStrings.GetString(1));

        var errCompilation = Compilation.FromSource($$"""
            {{MacroPrelude}}
            {{ProcMacroPrelude}}

            public func Trigger() -> ()
            {
                $CompileWarning("check this");
                $CompileError("hard failure");
            }
            """);

        Assert.Contains(errCompilation.Diagnostics, d => d.Code == "MH0607" && d.Severity == DiagnosticSeverity.Warning && d.Message.Contains("check this"));
        Assert.Contains(errCompilation.Diagnostics, d => d.Code == "MH0606" && d.Severity == DiagnosticSeverity.Error && d.Message.Contains("hard failure"));
    }

    [Fact]
    public void IntrinsicConstAttributes_RequireConstModifiers()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}
            {{ProcMacroPrelude}}

            [IntrinsicConstType("MacroDelimiter")]
            public struct NonConstSpan;

            public struct Host
            {
                [IntrinsicConstFunc("MacroSpan.CallSite()")]
                public func BadMethod() -> () { }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("NonConstSpan") && d.Message.Contains("constonly"));
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("BadMethod") && d.Message.Contains("constonly"));
    }

    [Fact]
    public void EmptyAndMinimalCompilations_WithoutIntrinsics_CompileCleanly()
    {
        var emptySource = Compilation.FromSource("");
        Assert.False(emptySource.HasErrors, string.Join("\n", emptySource.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var commentOnly = Compilation.FromSource("// zero declarations\n");
        Assert.False(commentOnly.HasErrors, string.Join("\n", commentOnly.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var emptyFiles = Compilation.FromFiles([]);
        Assert.False(emptyFiles.HasErrors, string.Join("\n", emptyFiles.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var minimalCode = Compilation.FromSource("""
            public struct Leaf;
            public struct Holder
            {
                public leaf: Leaf;
            }
            """);
        Assert.False(minimalCode.HasErrors, string.Join("\n", minimalCode.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void ProcMacro_Derive_StdCoreAndValidation_ChecksAttributesAndArguments()
    {
        var valid = CompilerTestBed.CompileWithStdCore("""
            using Std;

            [DeriveHelper(tag)]
            public procmacro derive AutoTag(item: TokenStream) -> TokenStream
            {
                return $Quote {
                    public struct AutoTagMarker;
                };
            }

            [$Derive(AutoTag)]
            public struct Item
            {
                [tag]
                public id: Int32;
            }
            """);

        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var deriveHelperAttr = CompilerTestBed.CachedStdCoreComp.Context!.DiscoveredOperators.DeriveHelperAttribute;
        Assert.NotNull(deriveHelperAttr);
        Assert.True(deriveHelperAttr!.Flags.HasFlag(AttributeFlags.Const));
        Assert.True(CompilerTestBed.CachedStdCoreComp.Context.IsCompileTimeOnlySymbol(deriveHelperAttr));

        var structs = valid.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>()
            .Select(t => t.Type.Name.ToString())
            .ToList();
        Assert.Contains("Item", structs);
        Assert.Contains("AutoTagMarker", structs);

        var invalid = Compilation.FromSource($$"""
            {{MacroPrelude}}
            {{ProcMacroPrelude}}

            public procmacro derive Good(item: TokenStream) -> TokenStream
            {
                return $Quote {
                    public struct GoodMarker;
                };
            }

            [$Derive()]
            public struct EmptyDerive;

            [$Derive(123)]
            public struct BadArgDerive;

            [derive(Good)]
            public struct LegacySyntaxRejected;

            [IntrinsicMacro("DoesNotExist")]
            public macro $UnknownKind;
            """);

        Assert.Contains(invalid.Diagnostics, d => d.Code == "MH0612" && d.Message.Contains("procmacro derive"));
        Assert.Contains(invalid.Diagnostics, d => d.Code == "MH0612" && d.Message.Contains("identifier"));
        Assert.Contains(invalid.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("DoesNotExist"));
        Assert.True(invalid.HasErrors);
        Assert.DoesNotContain(invalid.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>(), t => t.Type.Name.ToString() == "GoodMarker");
    }
}

