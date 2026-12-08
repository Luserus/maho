using System.Linq;
using Maho.Diagnostics;
using Maho.Syntax;

namespace Maho.Tests;

public sealed partial class MacroTests
{
    private const string ProcMacroPrelude = """
        intrinsic const attribute IntrinsicConstType(Str& name);
        intrinsic const attribute IntrinsicConstFunc(Str& sig);
        intrinsic attribute IntrinsicMacro(Str& name);

        [IntrinsicConstType("TokenStream")]
        public constonly struct TokenStream;

        [IntrinsicMacro("Concat")]
        public macro $Concat;
        [IntrinsicMacro("Quote")]
        public macro $Quote;
        [IntrinsicMacro("Stringify")]
        public macro $Stringify;
        [IntrinsicMacro("File")]
        public macro $File;
        [IntrinsicMacro("Line")]
        public macro $Line;
        [IntrinsicMacro("Column")]
        public macro $Column;
        [IntrinsicMacro("CompileError")]
        public macro $CompileError;
        [IntrinsicMacro("CompileWarning")]
        public macro $CompileWarning;
        """;

    [Fact]
    public void ProcMacro_FunctionLike_ExpandsExpressionLosslessly()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}
            {{ProcMacroPrelude}}

            public procmacro $plusTen(TokenStream input) -> TokenStream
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

            public interface Serialize;
            public interface Eq;
            public attribute Inline;

            [DeriveHelper(json)]
            public procmacro derive Serialize(TokenStream item) -> TokenStream
            {
                return $Quote {
                    public struct DerivedSerializeMarker;
                };
            }

            public procmacro derive Eq(TokenStream item) -> TokenStream
            {
                return $Quote {
                    public struct DerivedEqMarker;
                };
            }

            [Inline]
            [derive(Serialize, Eq)]
            public struct User
            {
                [json]
                public int32 Id;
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

            public procmacro attr $WrapA(TokenStream args, TokenStream target) -> TokenStream
            {
                return $Quote {
                    public struct MarkerA;
                    $target
                };
            }

            public procmacro attr $WrapB(TokenStream args, TokenStream target) -> TokenStream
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
                Str& s = $Stringify(1 + 2);
                Str& f = $File();
                int32 ln = $Line();
                int32 col = $Column();
                return s;
            }
            """, "CustomSource.mh");

        Assert.False(okCompilation.HasErrors, string.Join("\n", okCompilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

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

            [IntrinsicConstType("MacroSpan")]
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
}

