using System.Linq;
using EishoCodec;
using Maho.Diagnostics;
using Maho.Lowering;
using Xunit;

namespace Maho.Tests.Syntax;

public sealed class ConditionalDirectiveTests
{
    [Fact]
    public void DefineUndefAndIfElifElse_TypeCheckBranchScopes_AndEmitTargetDefined()
    {
        string source = """
            #define LOCAL_ON
            #undef LOCAL_OFF
            """ + "\n" + CompilerTestBed.FullPrelude + """

            namespace CondDemo {
                public func Pick(x: int32) -> int32 {
                    #if LOCAL_ON && LINUX && !WINDOWS
                        let v: int32 = x;
                        return v;
                    #elif LOCAL_OFF || MACOS
                        let v: int32 = 2;
                        return v;
                    #else
                        let v: int32 = 3;
                        return v;
                    #endif
                }
            }
            """;

        var comp = MahoCompiler.CompileSource(source, "CondDemo.mh", options: new CompilationOptions { ModuleName = "CondDemo" });
        Assert.DoesNotContain(comp.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        var result = Lowerer.Lower(comp, EishoEmitOptions.AotJit, emitIlText: true);
        Assert.NotNull(result.IlText);

        // Local #define/#undef folded; target symbols remain deferred.
        Assert.DoesNotContain("LOCAL_ON", result.IlText);
        Assert.DoesNotContain("LOCAL_OFF", result.IlText);
        Assert.Contains("target.defined \"LINUX\"", result.IlText);
        Assert.Contains("target.defined \"WINDOWS\"", result.IlText);
        Assert.Contains("target.defined \"MACOS\"", result.IlText);
    }

    [Fact]
    public void SemanticTokens_ClassifyDefineUndefIfElifElseEndIf_AndBranchBodies()
    {
        string source = """
            #define FOO
            #undef BAR
            """ + "\n" + CompilerTestBed.FullPrelude + """

            namespace CondHighlight {
                public func Choose(x: int32) -> int32 {
                    #if FOO && !BAR
                        let v: int32 = x;
                        return v;
                    #elif BAZ
                        return 2;
                    #else
                        return 3;
                    #endif
                }
            }
            """;

        var comp = MahoCompiler.CompileSource(source, "CondHighlight.mh", options: new CompilationOptions { ModuleName = "CondHighlight" });
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0]);
        Assert.NotNull(model);
        var tokens = model!.GetSemanticTokens();
        var lines = source.Replace("\r\n", "\n").Split('\n');

        string TextOf(Maho.Tooling.SemanticTokenInfo t) =>
            lines[t.Line - 1].Substring(t.Column - 1, t.Length);

        bool HasMod(Maho.Tooling.SemanticTokenInfo t, string mod) =>
            t.Modifiers is not null && t.Modifiers.Contains(mod);

        Assert.Contains(tokens, t => TextOf(t) == "define" && t.TokenType == "keyword");
        Assert.Contains(tokens, t => TextOf(t) == "undef" && t.TokenType == "keyword");
        Assert.Contains(tokens, t => TextOf(t) == "FOO" && t.TokenType == "variable" && HasMod(t, "readonly") && HasMod(t, "declaration"));
        Assert.Contains(tokens, t => TextOf(t) == "BAR" && t.TokenType == "variable" && HasMod(t, "readonly"));
        Assert.Contains(tokens, t => TextOf(t) == "if" && t.TokenType == "keyword");
        Assert.Contains(tokens, t => TextOf(t) == "elif" && t.TokenType == "keyword");
        Assert.Contains(tokens, t => TextOf(t) == "else" && t.TokenType == "keyword");
        Assert.Contains(tokens, t => TextOf(t) == "endif" && t.TokenType == "keyword");
        Assert.Contains(tokens, t => TextOf(t) == "BAZ" && t.TokenType == "variable" && HasMod(t, "readonly"));
        Assert.Contains(tokens, t => TextOf(t) == "&&" && t.TokenType == "operator");
        Assert.Contains(tokens, t => TextOf(t) == "!" && t.TokenType == "operator");
        Assert.Contains(tokens, t => TextOf(t) == "v" && t.TokenType == "variable" && HasMod(t, "declaration"));
        Assert.Contains(tokens, t => TextOf(t) == "return" && t.TokenType == "keyword");
    }
}
