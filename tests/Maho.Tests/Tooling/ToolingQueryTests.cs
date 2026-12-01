using System;
using System.IO;
using System.Linq;
using Maho.Tooling;
using Xunit;

namespace Maho.Tests;

public class ToolingQueryTests : IDisposable
{
    private readonly string testDir;
    private readonly string preludePath;

    public ToolingQueryTests()
    {
        testDir = Path.Combine(Path.GetTempPath(), "MahoToolingTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDir);
        preludePath = Path.Combine(testDir, "Prelude.mh");
        File.WriteAllText(preludePath, CompilerTestBed.FullPrelude);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(testDir))
                Directory.Delete(testDir, recursive: true);
        }
        catch { }

        GC.SuppressFinalize(this);
    }

    private (Compilation Compilation, SemanticModel Model, string FilePath) Compile(string code)
    {
        string srcPath = Path.Combine(testDir, "source.mh");
        File.WriteAllText(srcPath, code);

        var comp = MahoCompiler.AnalyzeFiles([preludePath, srcPath]);
        if (comp.HasErrors)
            Assert.Fail(string.Join("; ", comp.Diagnostics.Select(d => $"{d.Code} at {d.SourcePath}:{d.Span.StartLocation.Line}: {d.Message}")));
        var model = comp.GetSemanticModel(srcPath);
        return (comp, model!, srcPath);
    }

    [Fact]
    public void FindDefinition_ResolvesFunctionDeclaration()
    {
        string code = """
            func Add(int32 a, int32 b) -> int32
            {
                return a;
            }

            func Main() -> int32
            {
                return Add(1, 2);
            }
            """;

        var (comp, model, srcPath) = Compile(code);
        Assert.False(comp.HasErrors);
        Assert.NotNull(model);

        // Line 8, Col 13 is "Add(1, 2)" call
        var def = model.FindDefinition(8, 13);
        Assert.NotNull(def);
        Assert.Equal("Add", def.SymbolName);
        Assert.Equal("Function", def.SymbolKind);
        Assert.Equal(1, def.Span.StartLocation.Line);
    }

    [Fact]
    public void FindDefinition_ResolvesStructDeclaration()
    {
        string code = """
            public struct Point
            {
                public int32 X;
                public int32 Y;
            }

            func MakePoint(Point p) -> Point
            {
                return p;
            }
            """;

        var (comp, model, srcPath) = Compile(code);
        Assert.False(comp.HasErrors);
        Assert.NotNull(model);

        // Line 7, Col 28 is return type "Point"
        var def = model.FindDefinition(7, 28);
        Assert.NotNull(def);
        Assert.Equal("Point", def.SymbolName);
        Assert.Equal("Type", def.SymbolKind);
        Assert.Equal(1, def.Span.StartLocation.Line);
    }

    [Fact]
    public void FindReferences_LocatesAllCallsAcrossCompilation()
    {
        string code = """
            func Multiply(int32 x, int32 y) -> int32
            {
                return x;
            }

            func Caller1() -> int32
            {
                return Multiply(2, 3);
            }

            func Caller2() -> int32
            {
                return Multiply(4, 5);
            }
            """;

        var (comp, model, srcPath) = Compile(code);
        Assert.False(comp.HasErrors);
        Assert.NotNull(model);

        // Position on 'Multiply' definition (Line 1, Col 7)
        var refs = model.FindReferences(1, 7, includeDeclaration: true);
        Assert.True(refs.Count >= 3); // Declaration + 2 callers
        Assert.Contains(refs, r => r.IsDeclaration);
        Assert.Contains(refs, r => !r.IsDeclaration && r.Span.StartLocation.Line == 8);
        Assert.Contains(refs, r => !r.IsDeclaration && r.Span.StartLocation.Line == 13);
    }

    [Fact]
    public void GetHover_ReturnsFormattedSignatureAndType()
    {
        string code = """
            /// Calculates the square of a number.
            func Square(int32 n) -> int32
            {
                return n;
            }

            func Main() -> int32
            {
                return Square(5);
            }
            """;

        var (comp, model, _) = Compile(code);
        Assert.False(comp.HasErrors);
        Assert.NotNull(model);

        // Hover over 'Square' at call site (Line 9, Col 13)
        var hover = model.GetHover(9, 13);
        Assert.NotNull(hover);
        Assert.Contains("Square", hover.DisplayString);
        Assert.Contains("int32", hover.DisplayString);
    }

    [Fact]
    public void GetDocumentSymbols_GeneratesHierarchy()
    {
        string code = """
            public struct Vector2
            {
                public int32 X;
                public int32 Y;
                func Length() -> int32 { return 0; }
            }

            func GlobalHelper() { }
            """;

        var (comp, model, srcPath) = Compile(code);
        Assert.False(comp.HasErrors);
        Assert.NotNull(model);

        var symbols = model.GetDocumentSymbols();
        Assert.NotEmpty(symbols);

        var structSym = Assert.Single(symbols, s => s.Name == "Vector2");
        Assert.Equal("struct", structSym.Kind);
        Assert.NotNull(structSym.Children);
        Assert.Contains(structSym.Children, c => c.Name == "X" && c.Kind == "field");
        Assert.Contains(structSym.Children, c => c.Name == "Y" && c.Kind == "field");
        Assert.Contains(structSym.Children, c => c.Name == "Length" && c.Kind == "method");

        Assert.Contains(symbols, s => s.Name == "GlobalHelper" && s.Kind == "function");
    }

    [Fact]
    public void GetCompletions_ReturnsKeywordsAndScopeSymbols()
    {
        string code = """
            func Helper() -> int32 { return 42; }

            func Main()
            {
                
            }
            """;

        var (comp, model, srcPath) = Compile(code);
        Assert.NotNull(model);

        // Inside Main body
        var completions = model.GetCompletions(5, 5);
        Assert.NotEmpty(completions);
        Assert.Contains(completions, c => c.Label == "Helper" && c.Kind == "function");
        Assert.Contains(completions, c => c.Label == "return" && c.Kind == "keyword");
        Assert.Contains(completions, c => c.Label == "let" && c.Kind == "keyword");
    }

    [Fact]
    public void GetSignatureHelp_ReturnsActiveParameterIndex()
    {
        string code = """
            func Process(int32 first, int32 second, int32 third) -> int32
            {
                return first;
            }

            func Main() -> int32
            {
                return Process(10, 20, 30);
            }
            """;

        var (comp, model, _) = Compile(code);
        Assert.False(comp.HasErrors);
        Assert.NotNull(model);

        // Position on second argument (after first comma, around col 25)
        var sigHelp = model.GetSignatureHelp(8, 25);
        Assert.NotNull(sigHelp);
        Assert.NotEmpty(sigHelp.Signatures);
        Assert.Contains("Process", sigHelp.Signatures[0].Label);
        Assert.True(sigHelp.ActiveParameter >= 1);
    }

    [Fact]
    public void GetSemanticTokens_ClassifiesNodes()
    {
        string code = """
            func Add(int32 a, int32 b) -> int32
            {
                return a;
            }
            """;

        var (comp, model, srcPath) = Compile(code);
        Assert.False(comp.HasErrors);
        Assert.NotNull(model);

        var tokens = model.GetSemanticTokens();
        Assert.NotEmpty(tokens);
        Assert.Contains(tokens, t => t.TokenType == "function" || t.TokenType == "type" || t.TokenType == "variable" || t.TokenType == "parameter");
    }

    [Fact]
    public void GetSemanticTokens_SplitsLiteralStringsAndEscapeSequencesWithoutOverlap()
    {
        string code = """
            [IntrinsicType("Char")] public struct char;

            func Main() -> ()
            {
                var s = "hi\n\u{1F600}!";
                var c = '\t';
            }
            """;

        var (comp, model, _) = Compile(code);
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.NotNull(model);

        var tokens = model.GetSemanticTokens();
        var escapeTokens = tokens.Where(t => t.TokenType == "escapeSequence").ToList();
        Assert.Equal(3, escapeTokens.Count); // \n, \u{1F600}, \t
        Assert.Contains(escapeTokens, t => t.Length == 2); // \n or \t
        Assert.Contains(escapeTokens, t => t.Length == 9); // \u{1F600}

        // Verify literal line segments do not overlap any token on the same line
        foreach (int line in tokens.Select(t => t.Line).Distinct())
        {
            var onLine = tokens.Where(t => t.Line == line).OrderBy(t => t.Column).ToList();
            for (int i = 1; i < onLine.Count; i++)
            {
                Assert.True(onLine[i - 1].Column + onLine[i - 1].Length <= onLine[i].Column,
                    $"Overlapping tokens on line {line}: {onLine[i - 1]} and {onLine[i]}");
            }
        }
    }

    [Fact]
    public void GetHover_VariableFunctionAndClosure_UsesMahoSyntaxAndHidesInternalClosureName()
    {
        var comp = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func DoubleIt(int32 n) -> int32 { return n; }

            public func Main() -> int32
            {
                int32 positiveCount = 1;
                mut int32 mutCount = 2;
                int32 cap = 3;
                var closureFn = (int32 x) => x;
                var captureFn = (int32 x) =>
                {
                    int32 y = cap;
                    return y;
                };
                return captureFn(closureFn(DoubleIt(positiveCount)));
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;
        var text = comp.SyntaxTrees[0].SourceText.ToString();

        (int line, int col) PosOf(string needle, int offsetInNeedle = 0)
        {
            int idx = text.IndexOf(needle, StringComparison.Ordinal);
            Assert.True(idx >= 0, $"Missing '{needle}'");
            int target = idx + offsetInNeedle;
            int line = 1;
            int lastNl = -1;
            for (int i = 0; i < target; i++)
            {
                if (text[i] == '\n') { line++; lastNl = i; }
            }
            return (line, target - lastNl);
        }

        var (immutLine, immutCol) = PosOf("positiveCount = 1");
        var immutHover = model.GetHover(immutLine, immutCol);
        Assert.NotNull(immutHover);
        Assert.Equal("(local) int32 positiveCount", immutHover!.DisplayString);

        var (mutLine, mutCol) = PosOf("mutCount = 2");
        var mutHover = model.GetHover(mutLine, mutCol);
        Assert.NotNull(mutHover);
        Assert.Equal("(local) mut int32 mutCount", mutHover!.DisplayString);

        var (paramLine, paramCol) = PosOf("return n;");
        var paramHover = model.GetHover(paramLine, paramCol + "return ".Length);
        Assert.NotNull(paramHover);
        Assert.Equal("(parameter) int32 n", paramHover!.DisplayString);

        var (fnLine, fnCol) = PosOf("DoubleIt(positiveCount");
        var fnHover = model.GetHover(fnLine, fnCol);
        Assert.NotNull(fnHover);
        Assert.Equal("func DoubleIt(int32 n) -> int32", fnHover!.DisplayString);
        Assert.Equal("Function<int32, int32>", fnHover.QualifiedType);

        var (closureLine, closureCol) = PosOf("closureFn(");
        var closureHover = model.GetHover(closureLine, closureCol);
        Assert.NotNull(closureHover);
        Assert.Equal("(local) func(int32) -> int32 closureFn", closureHover!.DisplayString);
        Assert.Equal("Function<int32, int32>", closureHover.QualifiedType);

        var (capLine, capCol) = PosOf("captureFn(");
        var capHover = model.GetHover(capLine, capCol);
        Assert.NotNull(capHover);
        Assert.DoesNotContain("__Closure_", capHover!.DisplayString);
        Assert.Contains("(local) closure(int32) -> int32", capHover.DisplayString);
    }

    [Fact]
    public void ArrowOperator_SupportsDefinitionHoverAndReferences_ToArrowImplementation()
    {
        var comp = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Point
            {
                public int32 x;
                public func GetX(this&) -> int32 { return this->x; }
            }

            public func UseBox(Box<Point> b) -> int32
            {
                return b->GetX();
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;
        var text = comp.SyntaxTrees[0].SourceText.ToString();

        (int line, int col) PosOf(string needle, int offsetInNeedle = 0)
        {
            int idx = text.IndexOf(needle, StringComparison.Ordinal);
            Assert.True(idx >= 0, $"Missing '{needle}'");
            int target = idx + offsetInNeedle;
            int line = 1;
            int lastNl = -1;
            for (int i = 0; i < target; i++)
            {
                if (text[i] == '\n') { line++; lastNl = i; }
            }
            return (line, target - lastNl);
        }

        // Cursor on '->' inside b->GetX() (both '-' and '>')
        var (arrowLine, dashCol) = PosOf("b->GetX()", offsetInNeedle: 1);
        var defDash = model.FindDefinition(arrowLine, dashCol);
        Assert.NotNull(defDash);
        Assert.Equal("Arrow", defDash!.SymbolName);

        var defGt = model.FindDefinition(arrowLine, dashCol + 1);
        Assert.NotNull(defGt);
        Assert.Equal("Arrow", defGt!.SymbolName);

        // Cursor on 'G' of GetX still resolves GetX, not Arrow
        var defMember = model.FindDefinition(arrowLine, dashCol + 2);
        Assert.NotNull(defMember);
        Assert.Equal("GetX", defMember!.SymbolName);

        var hoverArrow = model.GetHover(arrowLine, dashCol);
        Assert.NotNull(hoverArrow);
        Assert.Contains("Arrow", hoverArrow!.DisplayString);
        Assert.Contains("Delegate<", hoverArrow.QualifiedType);

        var hoverMember = model.GetHover(arrowLine, dashCol + 2);
        Assert.NotNull(hoverMember);
        Assert.Equal("func GetX(this&) -> int32", hoverMember!.DisplayString);
        Assert.Equal("Delegate<int32, Point&>", hoverMember.QualifiedType);

        var refs = model.FindReferences(arrowLine, dashCol);
        Assert.Contains(refs, r => !r.IsDeclaration && r.Span.StartLocation.Line == arrowLine);
    }

    [Fact]
    public void MatchOnOptionalReference_BindsPatternVariantAndPayload_AndDoesNotFallBackToEnclosingFunction()
    {
        var comp = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            [IntrinsicType("Optional")]
            public enum Optional<T>
            {
                Some(T value),
                None;
            }

            public struct ListNode<T> where T : Sized
            {
                public T value;
            }

            public struct ListIter<T> where T : Sized
            {
                public Box<ListNode<T>>?& current;

                public func Next(this mut&) -> T
                {
                    return match (this->current)
                    {
                        Some(node) => node->value,
                        None => node->value
                    };
                }
            }
            """);

        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;
        var text = comp.SyntaxTrees[0].SourceText.ToString();

        (int line, int col) PosOf(string needle, int offsetInNeedle = 0)
        {
            int idx = text.IndexOf(needle, StringComparison.Ordinal);
            Assert.True(idx >= 0, $"Missing '{needle}'");
            int target = idx + offsetInNeedle;
            int line = 1;
            int lastNl = -1;
            for (int i = 0; i < target; i++)
            {
                if (text[i] == '\n') { line++; lastNl = i; }
            }
            return (line, target - lastNl);
        }

        var (someLine, someCol) = PosOf("Some(node)");
        var someDef = model.FindDefinition(someLine, someCol);
        Assert.NotNull(someDef);
        Assert.Equal("Some", someDef!.SymbolName);
        var someHover = model.GetHover(someLine, someCol);
        Assert.Equal("(variant) Some", someHover?.DisplayString);

        var (noneLine, noneCol) = PosOf("None =>");
        var noneDef = model.FindDefinition(noneLine, noneCol);
        Assert.NotNull(noneDef);
        Assert.Equal("None", noneDef!.SymbolName);

        var (patNodeLine, patNodeCol) = PosOf("Some(node)", "Some(".Length);
        var patNodeHover = model.GetHover(patNodeLine, patNodeCol);
        Assert.NotNull(patNodeHover);
        Assert.Equal("(local) Box<ListNode<T>> node", patNodeHover!.DisplayString);

        var (useNodeLine, useNodeCol) = PosOf("Some(node) => node->value", "Some(node) => ".Length);
        var useNodeHover = model.GetHover(useNodeLine, useNodeCol);
        Assert.NotNull(useNodeHover);
        Assert.Equal("(local) Box<ListNode<T>> node", useNodeHover!.DisplayString);

        var useNodeDef = model.FindDefinition(useNodeLine, useNodeCol);
        Assert.NotNull(useNodeDef);
        Assert.Equal(patNodeLine, useNodeDef!.SelectionSpan.StartLocation.Line);

        var (valLine, valCol) = PosOf("Some(node) => node->value", "Some(node) => node->".Length);
        var valHover = model.GetHover(valLine, valCol);
        Assert.NotNull(valHover);
        Assert.Equal("(field) T value", valHover!.DisplayString);

        // In the broken None arm, hovering unresolved 'node' must not fall back to Next's definition
        var (badNodeLine, badNodeCol) = PosOf("None => node->value", "None => ".Length);
        Assert.Null(model.FindDefinition(badNodeLine, badNodeCol));

        // Both Some and None receive enumMember semantic tokens cleanly, while pattern node and field member receive variable/property tokens
        var tokens = model.GetSemanticTokens();
        Assert.Contains(tokens, t => t.Line == someLine && t.Column == someCol && t.TokenType == "enumMember");
        Assert.Contains(tokens, t => t.Line == noneLine && t.Column == noneCol && t.TokenType == "enumMember");
        Assert.Contains(tokens, t => t.Line == patNodeLine && t.Column == patNodeCol && t.TokenType == "variable");
        Assert.Contains(tokens, t => t.Line == useNodeLine && t.Column == useNodeCol && t.TokenType == "variable");
        Assert.Contains(tokens, t => t.Line == valLine && t.Column == valCol && t.TokenType == "property");
    }
}
