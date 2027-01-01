using System;
using System.IO;
using System.Linq;
using Maho.Resolution;
using Maho.Syntax;
using Maho.Tooling;
using Xunit;

namespace Maho.Tests;

public class ToolingQueryTests : IDisposable
{
    private static readonly string Prelude = CompilerTestBed.FullPrelude;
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
            Assert.Fail(string.Join("; ", comp.Diagnostics.Select(static d => $"{d.Code} at {d.SourcePath}:{d.Span.StartLocation.Line}: {d.Message}")));
        var model = comp.GetSemanticModel(srcPath);
        return (comp, model!, srcPath);
    }

    [Fact]
    public void FindDefinition_ResolvesFunctionDeclaration()
    {
        string code = """
            func Add(a: int32, b: int32) -> int32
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
                public X: int32;
                public Y: int32;
            }

            func MakePoint(p: Point) -> Point
            {
                return p;
            }
            """;

        var (comp, model, srcPath) = Compile(code);
        Assert.False(comp.HasErrors);
        Assert.NotNull(model);

        // Line 7, Col 29 is return type "Point"
        var def = model.FindDefinition(7, 29);
        Assert.NotNull(def);
        Assert.Equal("Point", def.SymbolName);
        Assert.Equal("Type", def.SymbolKind);
        Assert.Equal(1, def.Span.StartLocation.Line);
    }

    [Fact]
    public void FindReferences_LocatesAllCallsAcrossCompilation()
    {
        string code = """
            func Multiply(x: int32, y: int32) -> int32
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
        Assert.Contains(refs, static r => r.IsDeclaration);
        Assert.Contains(refs, static r => !r.IsDeclaration && r.Span.StartLocation.Line == 8);
        Assert.Contains(refs, static r => !r.IsDeclaration && r.Span.StartLocation.Line == 13);
    }

    [Fact]
    public void GetHover_ReturnsFormattedSignatureAndType()
    {
        string code = """
            /// Calculates the square of a number.
            func Square(n: int32) -> int32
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
                public X: int32;
                public Y: int32;
                func Length() -> int32 { return 0; }
            }

            func GlobalHelper() { }
            """;

        var (comp, model, srcPath) = Compile(code);
        Assert.False(comp.HasErrors);
        Assert.NotNull(model);

        var symbols = model.GetDocumentSymbols();
        Assert.NotEmpty(symbols);

        var structSym = Assert.Single(symbols, static s => s.Name == "Vector2");
        Assert.Equal("struct", structSym.Kind);
        Assert.NotNull(structSym.Children);
        Assert.Contains(structSym.Children, static c => c.Name == "X" && c.Kind == "field");
        Assert.Contains(structSym.Children, static c => c.Name == "Y" && c.Kind == "field");
        Assert.Contains(structSym.Children, static c => c.Name == "Length" && c.Kind == "method");

        Assert.Contains(symbols, static s => s.Name == "GlobalHelper" && s.Kind == "function");
    }

    [Fact]
    public void GetDocumentSymbols_IncompleteDeclarations_NeverEmitBlankNames()
    {
        string code = """
            public struct ValidStruct
            {
                public OK: int32;
                func 
            }
            func 
            struct 
            """;

        string srcPath = Path.Combine(testDir, "source.mh");
        File.WriteAllText(srcPath, code);
        var comp = MahoCompiler.AnalyzeFiles([preludePath, srcPath]);
        var model = comp.GetSemanticModel(srcPath);
        Assert.NotNull(model);

        void AssertValidSymbols(IEnumerable<DocumentSymbolInfo> syms)
        {
            foreach (var sym in syms)
            {
                Assert.False(string.IsNullOrWhiteSpace(sym.Name));
                Assert.True(sym.SelectionSpan.Start >= sym.Span.Start);
                Assert.True(sym.SelectionSpan.End <= sym.Span.End);
                if (sym.Children is not null)
                    AssertValidSymbols(sym.Children);
            }
        }

        var symbols = model!.GetDocumentSymbols();
        AssertValidSymbols(symbols);
        var validStruct = Assert.Single(symbols, static s => s.Name == "ValidStruct");
        Assert.Contains(validStruct.Children!, static c => c.Name == "OK");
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
        Assert.Contains(completions, static c => c.Label == "Helper" && c.Kind == "function");
        Assert.Contains(completions, static c => c.Label == "return" && c.Kind == "keyword");
        Assert.Contains(completions, static c => c.Label == "let" && c.Kind == "keyword");
    }

    [Fact]
    public void GetSignatureHelp_ReturnsActiveParameterIndex()
    {
        string code = """
            func Process(first: int32, second: int32, third: int32) -> int32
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
            func Add(a: int32, b: int32) -> int32
            {
                return a;
            }
            """;

        var (comp, model, srcPath) = Compile(code);
        Assert.False(comp.HasErrors);
        Assert.NotNull(model);

        var tokens = model.GetSemanticTokens();
        Assert.NotEmpty(tokens);
        Assert.Contains(tokens, static t => t.TokenType == "function" || t.TokenType == "type" || t.TokenType == "variable" || t.TokenType == "parameter");
    }

    [Fact]
    public void GetSemanticTokens_SplitsLiteralStringsAndEscapeSequencesWithoutOverlap()
    {
        string code = """
            [IntrinsicType("Char")] public struct char;

            func Main() -> ()
            {
                let s = "hi\n\u{1F600}!";
                let c = '\t';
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
        var comp = Compilation.FromSource(Prelude + """
            public func DoubleIt(n: int32) -> int32 { return n; }

            public func Main() -> int32
            {
                let positiveCount: int32 = 1;
                let mut mutCount: int32 = 2;
                let cap: int32 = 3;
                let closureFn = (x: int32) => x;
                let captureFn = (x: int32) =>
                {
                    let y: int32 = cap;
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

        var (immutLine, immutCol) = PosOf("positiveCount: int32 = 1");
        var immutHover = model.GetHover(immutLine, immutCol);
        Assert.NotNull(immutHover);
        Assert.Equal("(local) positiveCount: int32", immutHover!.DisplayString);

        var (mutLine, mutCol) = PosOf("mutCount: int32 = 2");
        var mutHover = model.GetHover(mutLine, mutCol);
        Assert.NotNull(mutHover);
        Assert.Equal("(local) mut mutCount: int32", mutHover!.DisplayString);

        var (paramLine, paramCol) = PosOf("return n;");
        var paramHover = model.GetHover(paramLine, paramCol + "return ".Length);
        Assert.NotNull(paramHover);
        Assert.Equal("(parameter) n: int32", paramHover!.DisplayString);

        var (fnLine, fnCol) = PosOf("DoubleIt(positiveCount");
        var fnHover = model.GetHover(fnLine, fnCol);
        Assert.NotNull(fnHover);
        Assert.Equal("func DoubleIt(n: int32) -> int32", fnHover!.DisplayString);
        Assert.Equal("Function<int32, int32>", fnHover.QualifiedType);

        var (closureLine, closureCol) = PosOf("closureFn(");
        var closureHover = model.GetHover(closureLine, closureCol);
        Assert.NotNull(closureHover);
        Assert.Equal("(local) closureFn: func(int32) -> int32", closureHover!.DisplayString);
        Assert.Equal("Function<int32, int32>", closureHover.QualifiedType);

        var (capLine, capCol) = PosOf("captureFn(");
        var capHover = model.GetHover(capLine, capCol);
        Assert.NotNull(capHover);
        Assert.DoesNotContain("__Closure_", capHover!.DisplayString);
        Assert.Contains("(local) captureFn: closure(int32) -> int32", capHover.DisplayString);
    }

    [Fact]
    public void ArrowOperator_SupportsDefinitionHoverAndReferences_ToArrowImplementation()
    {
        var comp = Compilation.FromSource(Prelude + """
            public struct Point
            {
                public x: int32;
                public func GetX(this&) -> int32 { return this->x; }
            }

            public func UseBox(b: Box<Point>) -> int32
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
        Assert.Contains("Box.Arrow", hoverArrow!.DisplayString);
        Assert.Contains("Method<", hoverArrow.QualifiedType);

        var hoverMember = model.GetHover(arrowLine, dashCol + 2);
        Assert.NotNull(hoverMember);
        Assert.Equal("func Point.GetX(this&) -> int32", hoverMember!.DisplayString);
        Assert.Equal("Method<int32, Reference<Point>>", hoverMember.QualifiedType);

        var refs = model.FindReferences(arrowLine, dashCol);
        Assert.Contains(refs, r => !r.IsDeclaration && r.Span.StartLocation.Line == arrowLine);
    }

    [Fact]
    public void MatchOnOptionalReference_BindsPatternVariantAndPayload_AndDoesNotFallBackToEnclosingFunction()
    {
        var comp = Compilation.FromSource(Prelude + """
            [IntrinsicType("Optional")]
            public enum Optional<T>
            {
                Some(value: T),
                None;
            }

            public struct ListNode<T> where T : Sized
            {
                public value: T;
            }

            public struct ListIter<T> where T : Sized
            {
                public current: Box<ListNode<T>>?&;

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
        Assert.Equal("(variant) Optional.Some", someHover?.DisplayString);

        var (noneLine, noneCol) = PosOf("None =>");
        var noneDef = model.FindDefinition(noneLine, noneCol);
        Assert.NotNull(noneDef);
        Assert.Equal("None", noneDef!.SymbolName);

        var (patNodeLine, patNodeCol) = PosOf("Some(node)", "Some(".Length);
        var patNodeHover = model.GetHover(patNodeLine, patNodeCol);
        Assert.NotNull(patNodeHover);
        Assert.Equal("(local) node: Box<ListNode<T>>", patNodeHover!.DisplayString);

        var (useNodeLine, useNodeCol) = PosOf("Some(node) => node->value", "Some(node) => ".Length);
        var useNodeHover = model.GetHover(useNodeLine, useNodeCol);
        Assert.NotNull(useNodeHover);
        Assert.Equal("(local) node: Box<ListNode<T>>", useNodeHover!.DisplayString);

        var useNodeDef = model.FindDefinition(useNodeLine, useNodeCol);
        Assert.NotNull(useNodeDef);
        Assert.Equal(patNodeLine, useNodeDef!.SelectionSpan.StartLocation.Line);

        var (valLine, valCol) = PosOf("Some(node) => node->value", "Some(node) => node->".Length);
        var valHover = model.GetHover(valLine, valCol);
        Assert.NotNull(valHover);
        Assert.Equal("(field) ListNode.value: T", valHover!.DisplayString);

        // In the broken None arm, undeclared 'node' must report MH2017 without cascading MH2014 and without falling back to Next
        var badNodeDiag = Assert.Single(comp.Diagnostics, d => d.Code == "MH2017");
        Assert.Contains("node", badNodeDiag.Message);
        Assert.DoesNotContain(comp.Diagnostics, d => d.Code == "MH2014");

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

    [Fact]
    public void GetHover_ShowsModuleRootNamespaceAndStandardLibraryTypes_NoShorthandSymbols()
    {
        string source = $$"""
            namespace Std
            {
            {{CompilerTestBed.FullPrelude}}
                [IntrinsicType("Optional")] public enum Optional<T> where T : Sized { Some(value: T), None; }
            }

            using Std;

            namespace Math
            {
                public func Process(maybe: int32?, items: int32[]&) -> int32?
                {
                    let i: int32 = 0;
                    let optCopy: int32? = maybe;
                    let slCopy: int32[]& = items;
                    let arrCopy: int32[3] = [1, 2, 3];
                    return optCopy;
                }
            }
            """;

        var comp = Compilation.FromSource(source, options: new CompilationOptions { ModuleName = "MyMod" });
        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;
        var text = comp.SyntaxTrees[0].SourceText.ToString();

        (int line, int col) PosOf(string needle, int offset = 0)
        {
            int idx = text.IndexOf(needle, StringComparison.Ordinal);
            Assert.True(idx >= 0, $"Missing '{needle}'");
            int target = idx + offset;
            int line = 1;
            int lastNl = -1;
            for (int i = 0; i < target; i++)
            {
                if (text[i] == '\n') { line++; lastNl = i; }
            }
            return (line, target - lastNl);
        }

        var (iLine, iCol) = PosOf("i: int32 = 0");
        var iHover = model.GetHover(iLine, iCol);
        Assert.NotNull(iHover);
        Assert.Equal("(local) i: Std.int32", iHover!.DisplayString);

        var (optLine, optCol) = PosOf("optCopy: int32? = maybe");
        var optHover = model.GetHover(optLine, optCol);
        Assert.NotNull(optHover);
        Assert.Equal("(local) optCopy: Std.Optional<Std.int32>", optHover!.DisplayString);

        var (slLine, slCol) = PosOf("slCopy: int32[]& = items");
        var slHover = model.GetHover(slLine, slCol);
        Assert.NotNull(slHover);
        Assert.Equal("(local) slCopy: Std.Reference<Std.Slice<Std.int32>>", slHover!.DisplayString);

        var (arrLine, arrCol) = PosOf("arrCopy: int32[3] = [1");
        var arrHover = model.GetHover(arrLine, arrCol);
        Assert.NotNull(arrHover);
        Assert.Equal("(local) arrCopy: Std.Array<Std.int32, 3>", arrHover!.DisplayString);

        var (fnLine, fnCol) = PosOf("Process(");
        var fnHover = model.GetHover(fnLine, fnCol);
        Assert.NotNull(fnHover);
        Assert.Equal(
            "func Math.Process(maybe: Std.Optional<Std.int32>, items: Std.Reference<Std.Slice<Std.int32>>) -> Std.Optional<Std.int32>",
            fnHover!.DisplayString);
        Assert.Equal(
            "Std.Function<Std.Optional<Std.int32>, Std.Optional<Std.int32>, Std.Reference<Std.Slice<Std.int32>>>",
            fnHover.QualifiedType);
    }

    [Fact]
    public void GetSemanticTokens_SeparatesControlFlowAndContextualKeywordsFromDeclAndLiteralKeywords()
    {
        string source = Prelude + """
            public struct Item where int32 : Sized
            {
                public val: int32;
                public func Check(this&, flag: Bool) -> int32
                {
                    let xs: int32[] = [];
                    for x in xs { }
                    while (false) { break; }
                    if (true) { return this.val; } else { return 0; }
                }
            }

            public extension Item
            {
                public func Extra() -> int32 { return 1; }
            }
            """;

        var comp = Compilation.FromSource(source, "kw_test.mh");
        var tree = comp.SyntaxTrees[0];
        var model = comp.GetSemanticModel(tree)!;
        var tokens = model.GetSemanticTokens();

        string Slice(Maho.Tooling.SemanticTokenInfo t) =>
            tree.SourceText.ToString(new Maho.Text.TextSpan(
                tree.SourceText.Lines[t.Line - 1].Start + t.Column - 1,
                t.Length));

        // Declaration keywords & this/true/false are 'keyword' WITHOUT 'control' modifier (blue)
        Assert.Contains(tokens, t => t.TokenType == "keyword" && Slice(t) == "struct" && !(t.Modifiers?.Contains("control") ?? false));
        Assert.Contains(tokens, t => t.TokenType == "keyword" && Slice(t) == "func" && !(t.Modifiers?.Contains("control") ?? false));
        Assert.Contains(tokens, t => t.TokenType == "keyword" && Slice(t) == "extension" && !(t.Modifiers?.Contains("control") ?? false));
        Assert.Contains(tokens, t => t.TokenType == "keyword" && Slice(t) == "this" && !(t.Modifiers?.Contains("control") ?? false));
        Assert.Contains(tokens, t => t.TokenType == "keyword" && Slice(t) == "true" && !(t.Modifiers?.Contains("control") ?? false));
        Assert.Contains(tokens, t => t.TokenType == "keyword" && Slice(t) == "false" && !(t.Modifiers?.Contains("control") ?? false));

        // Control-flow & contextual keywords are 'keyword' WITH 'control' modifier (purple)
        foreach (string kw in new[] { "where", "for", "in", "while", "break", "if", "else", "return" })
        {
            Assert.Contains(tokens, t =>
                t.TokenType == "keyword" &&
                Slice(t) == kw &&
                (t.Modifiers?.Contains("control") ?? false));
        }

        // Compile-time literal parameter kinds inside `literal` functions are blue 'keyword' WITHOUT 'control',
        // while the same identifier outside `literal` parameters (e.g. `struct char`) remains a type token.
        string litSource = Prelude + """
            public struct char : Sized;
            public struct LitKindDemo
            {
                public literal km<v: int> => default;
                public literal txt<v: str> => default;
                public literal ch<v: char> => default;
            }
            public func TakeCharStruct(c: char) -> () { }
            """;
        var litComp = Compilation.FromSource(litSource, "lit_kw_test.mh");
        var litTree = litComp.SyntaxTrees[0];
        var litModel = litComp.GetSemanticModel(litTree)!;
        var litTokens = litModel.GetSemanticTokens();

        string SliceLit(Maho.Tooling.SemanticTokenInfo t) =>
            litTree.SourceText.ToString(new Maho.Text.TextSpan(
                litTree.SourceText.Lines[t.Line - 1].Start + t.Column - 1,
                t.Length));

        Assert.Contains(litTokens, t => t.TokenType == "keyword" && SliceLit(t) == "int" && !(t.Modifiers?.Contains("control") ?? false));
        Assert.Contains(litTokens, t => t.TokenType == "keyword" && SliceLit(t) == "str" && !(t.Modifiers?.Contains("control") ?? false));
        Assert.Contains(litTokens, t => t.TokenType == "keyword" && SliceLit(t) == "char" && !(t.Modifiers?.Contains("control") ?? false));
        Assert.Contains(litTokens, t => t.TokenType == "struct" && SliceLit(t) == "char");
    }

    private static (int Line, int Col) PosAfter(string text, string snippet)
    {
        int idx = text.IndexOf(snippet, StringComparison.Ordinal);
        Assert.True(idx >= 0, $"Snippet not found: {snippet}");
        int target = idx + snippet.Length;
        int ln = 1, col = 1;
        for (int i = 0; i < target; i++)
        {
            if (text[i] == '\n') { ln++; col = 1; }
            else { col++; }
        }
        return (ln, col);
    }

    [Fact]
    public void GetCompletions_MemberAccess_ExcludesPrivateAndExplicitTraitMembers()
    {
        string code = Prelude + """
            public trait Adder
            {
                func Add(this&, other: int32) -> int32;
            }

            public struct Secret : Adder
            {
                private hidden: int32;
                public visible: int32;

                public static func Make() -> Secret
                {
                    return new Secret { hidden = 1, visible = 2 };
                }

                public func Show(this&) -> int32
                {
                    return this->hidden;
                }

                private func Hide(this&) -> int32
                {
                    return this->hidden;
                }

                func Adder.Add(this&, other: int32) -> int32
                {
                    return this->visible + other;
                }
            }

            public extension Secret
            {
                public func Extra(this&) -> int32
                {
                    return this->visible;
                }
            }

            public func Outside(sVal: Secret, sRef: Secret&, b: Box<Secret>) -> int32
            {
                let a = sVal.;
                let rDot = sRef.;
                let rArrow = sRef->;
                let i = <Secret as Adder>.;
                let p = b->;
                return 0;
            }
            """;

        var comp = Compilation.FromSource(code, "member_comp.mh");
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;

        var (sLine, sCol) = PosAfter(code, "let a = sVal.");
        var sItems = model.GetCompletions(sLine, sCol);
        Assert.Contains(sItems, static c => c.Label == "visible" && c.Kind == "field");
        Assert.Contains(sItems, static c => c.Label == "Show" && c.Kind == "method");
        Assert.Contains(sItems, static c => c.Label == "Extra" && c.Kind == "method");
        Assert.DoesNotContain(sItems, static c => c.Label == "hidden");
        Assert.DoesNotContain(sItems, static c => c.Label == "Hide");
        Assert.DoesNotContain(sItems, static c => c.Label == "Make");
        Assert.DoesNotContain(sItems, static c => c.Label == "Add");

        var (refDotLine, refDotCol) = PosAfter(code, "let rDot = sRef.");
        var refDotItems = model.GetCompletions(refDotLine, refDotCol);
        Assert.Contains(refDotItems, static c => c.Label == "raw" && c.Kind == "field");
        Assert.Contains(refDotItems, static c => c.Label == "metadata" && c.Kind == "field");
        Assert.DoesNotContain(refDotItems, static c => c.Label == "Add");

        var (refArrLine, refArrCol) = PosAfter(code, "let rArrow = sRef->");
        var refArrItems = model.GetCompletions(refArrLine, refArrCol);
        Assert.Contains(refArrItems, static c => c.Label == "visible" && c.Kind == "field");
        Assert.Contains(refArrItems, static c => c.Label == "Show" && c.Kind == "method");
        Assert.DoesNotContain(refArrItems, static c => c.Label == "hidden");
        Assert.DoesNotContain(refArrItems, static c => c.Label == "Add");

        var (selfLine, selfCol) = PosAfter(code, "return this->hidden");
        var selfItems = model.GetCompletions(selfLine, selfCol - "hidden".Length);
        Assert.Contains(selfItems, static c => c.Label == "hidden" && c.Kind == "field");
        Assert.Contains(selfItems, static c => c.Label == "Hide" && c.Kind == "method");

        var (ifaceLine, ifaceCol) = PosAfter(code, "<Secret as Adder>.");
        var ifaceItems = model.GetCompletions(ifaceLine, ifaceCol);
        Assert.Contains(ifaceItems, static c => c.Label == "Add" && c.Kind == "method");

        var (arrowLine, arrowCol) = PosAfter(code, "let p = b->");
        var arrowItems = model.GetCompletions(arrowLine, arrowCol);
        Assert.Contains(arrowItems, static c => c.Label == "visible" && c.Kind == "field");
        Assert.Contains(arrowItems, static c => c.Label == "Show" && c.Kind == "method");
        Assert.DoesNotContain(arrowItems, static c => c.Label == "hidden");
        Assert.DoesNotContain(arrowItems, static c => c.Label == "Add");
        Assert.DoesNotContain(arrowItems, static c => c.Label == "Drop");
    }

    [Fact]
    public void GetCompletions_StaticTypeAndTypePosition_RespectsVisibility()
    {
        string code = Prelude + """
            public enum Color
            {
                Red,
                Green(int32)
            }

            public struct Counter
            {
                private static secretCount: int32 = 0;
                public val: int32;

                public static func Zero() -> Counter
                {
                    return new Counter { val = 0 };
                }
            }

            public func RetType() -> 
            {
                let c = Counter.;
                let e = Color.;
                return 0;
            }
            """;

        var comp = Compilation.FromSource(code, "static_comp.mh");
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;

        var (cLine, cCol) = PosAfter(code, "let c = Counter.");
        var counterItems = model.GetCompletions(cLine, cCol);
        Assert.Contains(counterItems, static c => c.Label == "Zero" && c.Kind == "method");
        Assert.DoesNotContain(counterItems, static c => c.Label == "secretCount");
        Assert.DoesNotContain(counterItems, static c => c.Label == "val");

        var (eLine, eCol) = PosAfter(code, "let e = Color.");
        var colorItems = model.GetCompletions(eLine, eCol);
        Assert.Contains(colorItems, static c => c.Label == "Red" && c.Kind == "enumMember");
        Assert.Contains(colorItems, static c => c.Label == "Green" && c.Kind == "enumMember");

        var (retLine, retCol) = PosAfter(code, "func RetType() -> ");
        var retItems = model.GetCompletions(retLine, retCol);
        Assert.Contains(retItems, static c => c.Label == "Counter" && c.Kind == "struct");
        Assert.Contains(retItems, static c => c.Label == "Color" && c.Kind == "enum");
        Assert.DoesNotContain(retItems, static c => c.Label == "Zero");
    }

    [Fact]
    public void GetCompletions_CrossModuleVisibility_HidesInternalAndPrivateMembers()
    {
        var modA = Compilation.FromSource(Prelude + """
            public trait NumberAdd
            {
                func Add(this&, rhs: int32) -> int32;
            }

            internal struct HiddenInternal
            {
                public v: int32;
            }

            public struct PublicWidget : NumberAdd
            {
                public ok: int32;
                internal modOnly: int32;
                private secret: int32;

                public func PublicOp(this&) -> int32 { return this->ok; }
                internal func InternalOp(this&) -> int32 { return this->modOnly; }
                private func PrivateOp(this&) -> int32 { return this->secret; }
                func NumberAdd.Add(this&, rhs: int32) -> int32 { return this->ok; }
            }

            public extension int32 : NumberAdd
            {
                func NumberAdd.Add(this&, rhs: int32) -> int32 { return rhs; }
            }
            """,
            "ModA.mh",
            new CompilationOptions { ModuleName = "ModA" });

        Assert.False(modA.HasErrors);

        string modBSource = """
            public func UseModA(w: PublicWidget, n: int32) -> int32
            {
                let a: int32 = w.;
                let b: int32 = n.;
                return 0;
            }

            public func RetWidget() -> 
            {
                return 0;
            }
            """;

        var modB = Compilation.FromSource(
            modBSource,
            "ModB.mh",
            new CompilationOptions { ModuleName = "ModB" },
            referencedCompilations: [modA]);

        var modelB = modB.GetSemanticModel(modB.SyntaxTrees[0])!;

        var (wLine, wCol) = PosAfter(modBSource, "let a: int32 = w.");
        var wItems = modelB.GetCompletions(wLine, wCol);
        Assert.Contains(wItems, static c => c.Label == "ok" && c.Kind == "field");
        Assert.Contains(wItems, static c => c.Label == "PublicOp" && c.Kind == "method");
        Assert.DoesNotContain(wItems, static c => c.Label == "modOnly");
        Assert.DoesNotContain(wItems, static c => c.Label == "secret");
        Assert.DoesNotContain(wItems, static c => c.Label == "InternalOp");
        Assert.DoesNotContain(wItems, static c => c.Label == "PrivateOp");
        Assert.DoesNotContain(wItems, static c => c.Label == "Add");

        var (nLine, nCol) = PosAfter(modBSource, "let b: int32 = n.");
        var nItems = modelB.GetCompletions(nLine, nCol);
        Assert.DoesNotContain(nItems, static c => c.Label == "Add");

        var (tLine, tCol) = PosAfter(modBSource, "func RetWidget() -> ");
        var tItems = modelB.GetCompletions(tLine, tCol);
        Assert.Contains(tItems, static c => c.Label == "PublicWidget");
        Assert.DoesNotContain(tItems, static c => c.Label == "HiddenInternal");
    }

    [Fact]
    public void GetCompletions_SuggestsLocalVariables_BeforeIdentifierStatementsAndInTopLevel()
    {
        string code = Prelude + """
            public struct Acc { public func Step(this) -> () {} }

            public func Compute(paramVal: int32) -> int32
            {
                let localOne: int32 = 10;
                let helper: Acc = new Acc {};
                lo
                helper.Step();
                let mut localTwo: int32 = 20;
                loc
                let inInit: int32 = localOne;
                return localOne;
            }
            """;

        var comp = Compilation.FromSource(code, "local_comp.mh");
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;

        var (l1, c1) = PosAfter(code, "    lo");
        var items1 = model.GetCompletions(l1, c1);
        Assert.Contains(items1, static c => c.Label == "localOne" && c.Kind == "variable");
        Assert.Contains(items1, static c => c.Label == "helper" && c.Kind == "variable");
        Assert.Contains(items1, static c => c.Label == "paramVal" && c.Kind == "variable");
        Assert.DoesNotContain(items1, static c => c.Label == "localTwo");

        var (l2, c2) = PosAfter(code, "    loc");
        var items2 = model.GetCompletions(l2, c2);
        Assert.Contains(items2, static c => c.Label == "localOne" && c.Kind == "variable");
        Assert.Contains(items2, static c => c.Label == "localTwo" && c.Kind == "variable");

        // Top-level statements file (#pragma toplevel enable)
        string topCode = "#pragma toplevel enable;\n" + Prelude + """
            let topAlpha: int32 = 5;
            top
            """;
        var topComp = Compilation.FromSource(topCode, "toplevel_comp.mh");
        var topModel = topComp.GetSemanticModel(topComp.SyntaxTrees[0])!;
        var (tl, tc) = PosAfter(topCode, "\ntop");
        var topItems = topModel.GetCompletions(tl, tc);
        Assert.Contains(topItems, static c => c.Label == "topAlpha" && c.Kind == "variable");
    }

    [Fact]
    public void EmbeddedReturnInIfElse_AndReturnKeywordHoverBehavior()
    {
        string code = Prelude + """
            public func EmbeddedIfReturn(cond: bool, x: int32) -> int32
            {
                if (cond)
                    return x;

                if (!cond)
                {
                    return 0;
                }
                else
                    return 1;

                return x;
            }

            public func UnitReturn(cond: bool) -> ()
            {
                if (cond)
                    return;
                return;
            }
            """;

        var comp = Compilation.FromSource(code, "embedded_ret.mh");
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(static d => $"{d.Code} L{d.Span.StartLocation.Line}: {d.Message}")));

        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;

        static (int Line, int Col) PosOnReturn(string text, string contextSnippet)
        {
            int ctxIdx = text.IndexOf(contextSnippet, StringComparison.Ordinal);
            Assert.True(ctxIdx >= 0, $"Snippet not found: {contextSnippet}");
            int rel = contextSnippet.IndexOf("return", StringComparison.Ordinal);
            Assert.True(rel >= 0);
            int target = ctxIdx + rel + 1; // inside 'return' keyword
            int ln = 1, col = 1;
            for (int i = 0; i < target; i++)
            {
                if (text[i] == '\n') { ln++; col = 1; }
                else { col++; }
            }
            return (ln, col);
        }

        // Hovering over `return` keyword when returning a value should return null (embedded, block, and direct)
        foreach (string snippet in new[] { "        return x;", "        return 0;", "        return 1;", "    return x;" })
        {
            var (rLine, rCol) = PosOnReturn(code, snippet);
            Assert.Null(model.GetHover(rLine, rCol));
        }

        // Hovering over `return` in bare `return;` should show `Tuple<>` (canonical empty tuple type)
        foreach (string snippet in new[] { "        return;", "    return;" })
        {
            var (uLine, uCol) = PosOnReturn(code, snippet);
            var uHover = model.GetHover(uLine, uCol);
            Assert.NotNull(uHover);
            Assert.Equal("Tuple<>", uHover!.DisplayString);
        }
    }

    [Fact]
    public void MultiHopMemberCompletionAndTypeTokens_WorkBeforeTypeIdentifierDeclarations()
    {
        string commonHeader = Prelude + """
            public struct Bag<T>
            {
                public item: T;
                public size: int32;
                public func Count(this&) -> int32 { return this->size; }
            }

            public struct PairBox<K, V>
            {
                public entries: Bag<K>;
            }
            """;

        // 1. Multiline `map.entries.\n let cnt: int32 = 0;` AND single-line `map.entries. let cnt: int32 = 0;`
        foreach (string incompleteLine in new[]
        {
            "    map.entries.\n    let cnt: int32 = 0;",
            "    map.entries. let cnt: int32 = 0;"
        })
        {
            string src = commonHeader + $$"""
                public func Test(paramBox: PairBox<int32, int32>) -> int32
                {
                    let mut map: PairBox<int32, int32> = paramBox;
                {{incompleteLine}}
                    return cnt;
                }
                """;

            var comp = Compilation.FromSource(src, "multihop_comp.mh");
            var tree = comp.SyntaxTrees[0];
            var model = comp.GetSemanticModel(tree)!;

            var (cLine, cCol) = PosAfter(src, "map.entries.");
            var items = model.GetCompletions(cLine, cCol);
            Assert.Contains(items, c => c.Label == "item" && c.Kind == "field");
            Assert.Contains(items, c => c.Label == "size" && c.Kind == "field");
            Assert.Contains(items, c => c.Label == "Count" && c.Kind == "method");

            // Generic arg `int32` in `let mut map: PairBox<int32, int32>` must remain `struct` (not `variable`)
            var tokens = model.GetSemanticTokens();
            string Slice(Maho.Tooling.SemanticTokenInfo t) =>
                tree.SourceText.ToString(new Maho.Text.TextSpan(
                    tree.SourceText.Lines[t.Line - 1].Start + t.Column - 1,
                    t.Length));
            var declLine = PosAfter(src, "let mut map: PairBox<").Line;
            Assert.Contains(tokens, t => t.Line == declLine && Slice(t) == "int32" && t.TokenType == "struct");
            Assert.DoesNotContain(tokens, t => t.Line == declLine && Slice(t) == "int32" && t.TokenType == "variable");
        }

        // 2. Speculative `map.entries\n let cnt: int32 = 0;` preserves definition & hover on `map` and `entries`
        string hoverSrc = commonHeader + """
            public func TestHover(paramBox: PairBox<int32, int32>) -> int32
            {
                let mut map: PairBox<int32, int32> = paramBox;
                map.entries
                let cnt: int32 = 0;
                return cnt;
            }
            """;
        var hoverComp = Compilation.FromSource(hoverSrc, "multihop_hover.mh");
        var hoverModel = hoverComp.GetSemanticModel(hoverComp.SyntaxTrees[0])!;

        var (mapPosLine, mapPosCol) = PosAfter(hoverSrc, "    ma");
        var mapDef = hoverModel.FindDefinition(mapPosLine, mapPosCol);
        Assert.NotNull(mapDef);
        Assert.Equal("map", mapDef!.SymbolName);

        var mapHover = hoverModel.GetHover(mapPosLine, mapPosCol);
        Assert.NotNull(mapHover);
        Assert.Contains("map", mapHover!.DisplayString);

        var (entLine, entCol) = PosAfter(hoverSrc, "map.entr");
        var entHover = hoverModel.GetHover(entLine, entCol);
        Assert.NotNull(entHover);
        Assert.Contains("entries", entHover!.DisplayString);
    }

    [Fact]
    public void GetHover_GenericDeclarationsAndTypeParams_IncludeWhereClauses()
    {
        string code = Prelude + """
            public trait Printable
            {
                func Format(this&) -> int32;
            }

            public struct Table<K, V = int32> where K : Sized where V : Sized, Copy
            {
                public key: K;
                public val: V;

                public func Merge<U>(this&, item: U) -> int32 where U : Printable
                {
                    return 0;
                }
            }

            public extension<K, V> Table<K, V> where K : Printable where V : Sized, Copy
            {
                public func Tag(this&) -> int32 { return 1; }
            }

            alias IntTable<K> where K : Sized = Table<K, int32>;

            public func Compare<T>(value: T) -> int32 where T : Printable
            {
                return (value as Printable).Format();
            }
            """;

        var comp = Compilation.FromSource(code, "generic_hover.mh");
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(static d => $"{d.Code} L{d.Span.StartLocation.Line}: {d.Message}")));
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;

        var (stL, stC) = PosAfter(code, "struct Tab");
        var stHover = model.GetHover(stL, stC);
        Assert.NotNull(stHover);
        Assert.Equal("struct Table<K, V = int32> where K : Sized where V : Sized, Copy", stHover!.DisplayString);

        var (mL, mC) = PosAfter(code, "func Mer");
        var mHover = model.GetHover(mL, mC);
        Assert.NotNull(mHover);
        Assert.Equal("func Table.Merge<U>(this&, item: U) -> int32 where U : Printable", mHover!.DisplayString);

        var (extL, extC) = PosAfter(code, "extension<K, V> Table<K, V>");
        var extHover = model.GetHover(extL, extC - "<K, V> Table<K, V>".Length - 1);
        Assert.NotNull(extHover);
        Assert.Equal("extension<K, V> Table<K, V> where K : Printable where V : Sized, Copy", extHover!.DisplayString);

        var (alL, alC) = PosAfter(code, "alias IntTab");
        var alHover = model.GetHover(alL, alC);
        Assert.NotNull(alHover);
        Assert.Equal("alias IntTable<K> where K : Sized = Table<K, int32>", alHover!.DisplayString);

        var (fnL, fnC) = PosAfter(code, "func Comp");
        var fnHover = model.GetHover(fnL, fnC);
        Assert.NotNull(fnHover);
        Assert.Equal("func Compare<T>(value: T) -> int32 where T : Printable", fnHover!.DisplayString);

        var (tpL, tpC) = PosAfter(code, "Compare<");
        var tpHover = model.GetHover(tpL, tpC);
        Assert.NotNull(tpHover);
        Assert.Equal("(type parameter) T where T : Printable, Sized, !Managed, Struct", tpHover!.DisplayString);
    }

    [Fact]
    public void GetCompletions_LiteralMemberAccess_SupportsDefaultAndContextualTypes()
    {
        string code = Prelude + """
            public extension int32
            {
                public func Abs(this&) -> int32 { return 0; }
            }
            public extension int64
            {
                public func ToWide(this&) -> int64 { return this; }
            }
            [IntrinsicType("Float64")]
            public struct float64 : Sized
            {
                public func Floor(this&) -> float64 { return this; }
            }
            public extension Str
            {
                public func ByteLen(this&) -> int32 { return 0; }
            }
            [IntrinsicType("Char")]
            public struct char : Sized
            {
                public func IsDigit(this&) -> int32 { return 1; }
            }

            public func Probe()
            {
                let x = 12.;
                let y: int64 = 12.;
                let f = 1.5.;
                let s = "hi".;
                let c = 'a'.;
            }
            """;

        var comp = Compilation.FromSource(code);
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;

        var (lInt, cInt) = PosAfter(code, "12.");
        Assert.Contains(model.GetCompletions(lInt, cInt), static i => i.Label == "Abs" && i.Kind == "method");

        var (lWide, cWide) = PosAfter(code, "y: int64 = 12.");
        var wideItems = model.GetCompletions(lWide, cWide);
        Assert.Contains(wideItems, static i => i.Label == "ToWide" && i.Kind == "method");
        Assert.DoesNotContain(wideItems, static i => i.Label == "Abs");

        var (lFloat, cFloat) = PosAfter(code, "1.5.");
        Assert.Contains(model.GetCompletions(lFloat, cFloat), static i => i.Label == "Floor" && i.Kind == "method");

        var (lStr, cStr) = PosAfter(code, "\"hi\".");
        Assert.Contains(model.GetCompletions(lStr, cStr), static i => i.Label == "ByteLen" && i.Kind == "method");

        var (lChar, cChar) = PosAfter(code, "'a'.");
        Assert.Contains(model.GetCompletions(lChar, cChar), static i => i.Label == "IsDigit" && i.Kind == "method");
    }

    [Fact]
    public void ScopedModuleResolution_OmitsSameModuleHover_KeepsReferencedModulePrefix_AndReportsUnresolvedModuleErrors()
    {
        string depCode = """
            namespace ExtNs
            {
                public struct ExtType
                {
                    public func Ping() -> int32 { return 1; }
                }
            }
            """;
        var depComp = Compilation.FromSource(Prelude + depCode, "dep.mh",
            new CompilationOptions { ModuleName = "ExtMod", RootDirectory = "/tmp" });
        Assert.False(depComp.HasErrors);

        string appCode = """
            extern alias ExtMod;

            namespace Demo
            {
                public struct LocalBox {}
                public enum LocalColor { Red, Blue }
                public trait LocalTrait { func Ping(this&) -> int32; }
                public func Helper() -> int32 { return 42; }
            }

            public func Main() -> int32
            {
                let closureFn = (x: int32) => x;
                let a = global::Demo.Helper();
                let b = global::ExtNs.ExtType.Ping();
                let d = ExtMod::ExtNs.ExtType.Ping();
                return a;
            }
            """;

        var appComp = Compilation.FromSource(
            appCode,
            "app.mh",
            new CompilationOptions
            {
                ModuleName = "AppMod",
                RootDirectory = "/tmp",
                ReferencedAliases = ["global,ExtMod"]
            },
            referencedCompilations: [depComp]);
        Assert.False(appComp.HasErrors, string.Join("; ", appComp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var model = appComp.GetSemanticModel(appComp.SyntaxTrees[0])!;

        // 1. global:: qualifier (covering current + unaliased/global referenced compilations) and same-module namespace hover
        var (gLine, gCol) = PosAfter(appCode, "let a = glob");
        var gHover = model.GetHover(gLine, gCol);
        Assert.Equal("global", gHover?.DisplayString);

        var (nsLine, nsCol) = PosAfter(appCode, "global::De");
        var nsHover = model.GetHover(nsLine, nsCol);
        Assert.Equal("namespace Demo", nsHover?.DisplayString);

        // 2. Extern alias hover shows target internal ModuleName; referenced module shows ExtMod:: prefix while same-module symbol omits AppMod::
        var (extLine, extCol) = PosAfter(appCode, "let d = ExtM");
        Assert.Equal("extern ExtMod -> module ExtMod", model.GetHover(extLine, extCol)?.DisplayString);

        var (extTypeLine, extTypeCol) = PosAfter(appCode, "ExtMod::ExtNs.ExtTy");
        Assert.Equal("struct ExtMod::ExtNs.ExtType", model.GetHover(extTypeLine, extTypeCol)?.DisplayString);

        var (helperLine, helperCol) = PosAfter(appCode, "global::Demo.Help");
        Assert.Equal("func Demo.Helper() -> ExtMod::int32", model.GetHover(helperLine, helperCol)?.DisplayString);

        // 3. Completion suggests 'global' and active extern aliases (not raw internal ModuleName), keeps distinct type kinds, and hides __Closure_
        var (compLine, compCol) = PosAfter(appCode, "let a = ");
        var items = model.GetCompletions(compLine, compCol);
        Assert.Contains(items, static i => i.Label == "global");
        Assert.DoesNotContain(items, static i => i.Label == "AppMod" && i.Kind == "module");
        Assert.Contains(items, static i => i.Label == "ExtMod" && i.Kind == "module");
        Assert.DoesNotContain(items, static i => i.Label.StartsWith("__Closure_", StringComparison.Ordinal));
        Assert.Contains(items, static i => i.Label == "LocalBox" && i.Kind == "struct");
        Assert.Contains(items, static i => i.Label == "LocalColor" && i.Kind == "enum");
        Assert.Contains(items, static i => i.Label == "LocalTrait" && i.Kind == "trait");

        // 4. global:: completion suggests root namespaces from both current and global-referenced modules
        var (gCompLine, gCompCol) = PosAfter(appCode, "let a = global::");
        var gItems = model.GetCompletions(gCompLine, gCompCol);
        Assert.Contains(gItems, static i => i.Label == "Demo" && i.Kind == "namespace");
        Assert.Contains(gItems, static i => i.Label == "ExtNs" && i.Kind == "namespace");

        // 5. Unresolved module qualifier or unresolved member must report compiler errors instead of silently compiling
        string badCode = appCode.Replace("let b = global::ExtNs.ExtType.Ping();", "let b = AppMod::Demo.Helper();");
        var badComp = Compilation.FromSource(
            badCode,
            "bad.mh",
            new CompilationOptions
            {
                ModuleName = "AppMod",
                RootDirectory = "/tmp",
                ReferencedAliases = ["global,ExtMod"]
            },
            referencedCompilations: [depComp]);
        Assert.True(badComp.HasErrors);

        string badMemberCode = appCode.Replace("let d = ExtMod::ExtNs.ExtType.Ping();", "let d = global::MissingFn();");
        var badMemberComp = Compilation.FromSource(
            badMemberCode,
            "bad_member.mh",
            new CompilationOptions
            {
                ModuleName = "AppMod",
                RootDirectory = "/tmp"
            },
            referencedCompilations: [depComp]);
        Assert.True(badMemberComp.HasErrors);
    }

    [Fact]
    public void ArrayAndMatchLiteralCollapsing_CollapsesVarArrayAndNestedMatchArmLiterals()
    {
        string code = Prelude + """
            public enum Cat { A, B }

            public func Compute(c: Cat) -> int32
            {
                let arr = [1, 2, 3];
                let typedArr: int32[3] = arr;
                let code: int32 = match (c)
                {
                    A => 1,
                    B => 2
                };
                let first: int32 = arr[0];
                return first;
            }
            """;

        var comp = Compilation.FromSource(code);
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;

        var (arrLine, arrCol) = PosAfter(code, "let arr = [1");
        Assert.Equal("(local) arr: Array<int32, 3>", model.GetHover(arrLine, arrCol - " = [1".Length)?.DisplayString);

        var (litLine, litCol) = PosAfter(code, "A => 1");
        Assert.Equal("int32", model.GetHover(litLine, litCol)?.DisplayString);

        string badLen = Prelude + """
            public func Bad()
            {
                let arr = [1, 2, 3];
                let mismatch: int32[2] = arr;
            }
            """;
        var badComp = Compilation.FromSource(badLen);
        Assert.Contains(badComp.Diagnostics, static d => d.Code == "MH2003");
    }

    [Fact]
    public void GetHover_SyntaxTypes_ShowResolvedTypesInsteadOfEnclosingDeclarations()
    {
        string code = Prelude + """
            public alias EmptyAlias = ();

            public struct TypeHoverHost
            {
                public emptyField: ();
                public refField: int32&;

                public EmptyProp: () {
                    get { return (); }
                }

                public func MethodRet(this&, unitArg: ()) -> ()
                {
                    return;
                }
            }

            public func FreeRet(
                immRef: int32&,
                mutRef: int32 mut&,
                rawPtr: int32*,
                optVal: int32?,
                sliceVal: int32[],
                pairVal: (int32, bool),
                fnVal: func(int32) -> ()) -> ()
            {
                let localUnit: () = ();
                let inferred = 42;
                let localRef: int32& = immRef;
                return;
            }
            """;

        var comp = Compilation.FromSource(code, "syntax_type_hover.mh");
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;

        static (int Line, int Col) PosIn(string text, string snippet, int charOffsetInSnippet)
        {
            int idx = text.IndexOf(snippet, StringComparison.Ordinal);
            Assert.True(idx >= 0, $"Snippet not found: {snippet}");
            int target = idx + charOffsetInSnippet;
            int ln = 1, col = 1;
            for (int i = 0; i < target; i++)
            {
                if (text[i] == '\n') { ln++; col = 1; }
                else { col++; }
            }
            return (ln, col);
        }

        // Empty tuple () in every declaration context must hover as Tuple<> (not enclosing symbol)
        foreach (var (snippet, relOffset) in new[]
        {
            ("EmptyAlias = ()", "EmptyAlias = ".Length),
            ("public emptyField: ()", "public emptyField: ".Length),
            ("public EmptyProp: ()", "public EmptyProp: ".Length),
            ("MethodRet(this&, unitArg: ())", "MethodRet(this&, unitArg: ".Length),
            ("MethodRet(this&, unitArg: ()) -> ()", "MethodRet(this&, unitArg: ()) -> ".Length),
            ("-> ()\n{", "-> ".Length),
            ("localUnit: () = ()", "localUnit: ".Length),
        })
        {
            var (l, c) = PosIn(code, snippet, relOffset);
            Assert.Equal("Tuple<>", model.GetHover(l, c)?.DisplayString);
        }

        // Compound type syntax modifiers must hover as their resolved type instead of enclosing parameter/local
        var (rL, rC) = PosIn(code, "immRef: int32&", "immRef: int32".Length);
        Assert.Equal("Reference<int32>", model.GetHover(rL, rC)?.DisplayString);

        var (mrL, mrC) = PosIn(code, "mutRef: int32 mut&", "mutRef: int32 mut".Length);
        Assert.Equal("MutReference<int32>", model.GetHover(mrL, mrC)?.DisplayString);

        var (pL, pC) = PosIn(code, "rawPtr: int32*", "rawPtr: int32".Length);
        Assert.Equal("Pointer<int32>", model.GetHover(pL, pC)?.DisplayString);

        var (oL, oC) = PosIn(code, "optVal: int32?", "optVal: int32".Length);
        Assert.Equal("Optional<int32>", model.GetHover(oL, oC)?.DisplayString);

        var (sL, sC) = PosIn(code, "sliceVal: int32[]", "sliceVal: int32".Length);
        Assert.Equal("Slice<int32>", model.GetHover(sL, sC)?.DisplayString);

        var (tL, tC) = PosIn(code, "pairVal: (int32, bool)", "pairVal: ".Length);
        Assert.Equal("Tuple<int32, bool>", model.GetHover(tL, tC)?.DisplayString);
        var (tCloseL, tCloseC) = PosIn(code, "pairVal: (int32, bool)", "pairVal: (int32, bool".Length);
        Assert.Equal("Tuple<int32, bool>", model.GetHover(tCloseL, tCloseC)?.DisplayString);

        var (fL, fC) = PosIn(code, "fnVal: func(int32) -> ()", "fnVal: ".Length + 1);
        Assert.Equal("func(int32) -> Tuple<>", model.GetHover(fL, fC)?.DisplayString);

        var (lrL, lrC) = PosIn(code, "localRef: int32&", "localRef: int32".Length);
        Assert.Equal("Reference<int32>", model.GetHover(lrL, lrC)?.DisplayString);

        // Regular declaration names, receiver 'this', and 'let' still hover with their declarations
        var (fnNameL, fnNameC) = PosIn(code, "public func MethodRet(", "public func ".Length);
        Assert.Contains("func TypeHoverHost.MethodRet(", model.GetHover(fnNameL, fnNameC)?.DisplayString);

        var (thisL, thisC) = PosIn(code, "MethodRet(this&", "MethodRet(".Length);
        Assert.Equal("(parameter) this: Reference<TypeHoverHost>", model.GetHover(thisL, thisC)?.DisplayString);

        var (varL, varC) = PosIn(code, "inferred = 42", 1);
        Assert.Equal("(local) inferred: int32", model.GetHover(varL, varC)?.DisplayString);
    }

    [Fact]
    public void LiteralFunction_UsesGenericCompileTimeParameter_AndHoverSeparatesValueFromSuffix()
    {
        string stdSrc = CompilerTestBed.FullPrelude;
        var stdComp = Compilation.FromSource(stdSrc, "Std.mh", new CompilationOptions { ModuleName = "Std" });
        Assert.False(stdComp.HasErrors, string.Join("\n", stdComp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        string appSrc = """
            using Std;

            public struct Distance
            {
                public meters: int32;

                public func FromKm(km: int32) -> Distance
                {
                    return new Distance { meters = km };
                }

                public literal km<v: int> => Distance.FromKm(v);
            }

            public func TakeText(s: Str&) -> () { }

            public func Run() -> ()
            {
                let a: int32 = 42;
                let d: Distance = 10km;
                TakeText("hello");
            }
            """;

        var appComp = Compilation.FromSource(appSrc, "App.mh", new CompilationOptions { ModuleName = "App" }, referencedCompilations: [stdComp]);
        Assert.False(appComp.HasErrors, string.Join("\n", appComp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        // 1. Semantically, literal functions have 0 runtime parameters and a compile-time generic parameter.
        var kmMethod = Assert.Single(appComp.Context.FunctionSymbols, static m => m.Name.Text == "km");
        Assert.Empty(kmMethod.Parameters);
        var kmGpHandle = Assert.Single(kmMethod.GenericParameters);
        var kmGp = appComp.Context.GetGenericParameterSymbol(kmGpHandle);
        Assert.NotNull(kmGp);
        Assert.Equal("v", kmGp!.Name.Text);
        Assert.Equal(GenericParameterKind.Integer, kmGp.ParameterKind);
        var kmFnType = Assert.IsType<FunctionSemanticType>(kmMethod.Type.SpecialType);
        Assert.Empty(kmFnType.ParameterTypes);

        var strLitMethod = Assert.Single(stdComp.Context.FunctionSymbols, static m => m.Flags.HasFlag(FunctionFlags.Literal) && m.Name.Text == "s");
        Assert.Empty(strLitMethod.Parameters);
        var strGp = stdComp.Context.GetGenericParameterSymbol(Assert.Single(strLitMethod.GenericParameters));
        Assert.Equal(GenericParameterKind.Str, strGp!.ParameterKind);
        var strFnType = Assert.IsType<FunctionSemanticType>(strLitMethod.Type.SpecialType);
        Assert.Empty(strFnType.ParameterTypes);

        var model = appComp.GetSemanticModel(appComp.SyntaxTrees[0])!;

        // 2. Unsuffixed literals hover with their collapsed type, NOT the literal conversion function.
        var (intL, intC) = PosAfter(appSrc, "a: int32 = ");
        var intHover = model.GetHover(intL, intC);
        Assert.NotNull(intHover);
        Assert.Equal("Std::int32", intHover!.DisplayString);
        Assert.DoesNotContain("literal", intHover.DisplayString);

        var (strL, strC) = PosAfter(appSrc, "TakeText(\"he");
        var strHover = model.GetHover(strL, strC);
        Assert.NotNull(strHover);
        Assert.Equal("Std::Reference<Std::Str>", strHover!.DisplayString);
        Assert.DoesNotContain("literal", strHover.DisplayString);

        // 3. On suffixed literal `10km`, hovering `10` shows collapsed type `Distance`,
        //    while hovering `km` shows the literal function with generic `<v : int>` and 0 parameters.
        var (numPartL, numPartC) = PosAfter(appSrc, "d: Distance = 1");
        var numPartHover = model.GetHover(numPartL, numPartC);
        Assert.NotNull(numPartHover);
        Assert.Equal("Distance", numPartHover!.DisplayString);

        var (sfxL, sfxC) = PosAfter(appSrc, "d: Distance = 10");
        var sfxHover = model.GetHover(sfxL, sfxC);
        Assert.NotNull(sfxHover);
        Assert.Equal("literal Distance.km<v : int>() -> Distance", sfxHover!.DisplayString);
        Assert.Equal("Std::Function<Distance>", sfxHover.QualifiedType);
    }

    [Fact]
    public void GetCodeLenses_ComputesAccurateReferenceCountsAndUsageLocationsExcludingDeclarations()
    {
        string defsSrc = """
            public struct Widget
            {
                public Value: int32;

                public func Ping(this&) -> int32
                {
                    return this->Value;
                }
            }

            public func Unused() -> ()
            {
            }
            """;

        string useSrc = """
            public func Run(w: Widget mut&) -> int32
            {
                let localCopy: Widget = new Widget { Value = 1 };
                return localCopy.Ping();
            }
            """;

        string defsPath = Path.Combine(testDir, "Defs.mh");
        string usePath = Path.Combine(testDir, "Use.mh");
        File.WriteAllText(defsPath, defsSrc);
        File.WriteAllText(usePath, useSrc);

        var comp = MahoCompiler.AnalyzeFiles([preludePath, defsPath, usePath], testDir);
        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var lenses = comp.GetCodeLenses(defsPath);
        Assert.Equal(3, lenses.Count); // Widget, Ping, Unused (field Value excluded)

        // Line 1: struct Widget (referenced 2 times in Use.mh: param type 'Widget' and 'new Widget' / local 'Widget' type)
        var widgetLens = Assert.Single(lenses, l => l.Span.StartLocation.Line == 1);
        Assert.True(widgetLens.Locations.Count >= 2);
        Assert.Equal($"{widgetLens.Locations.Count} references", widgetLens.Title);
        Assert.All(widgetLens.Locations, loc =>
        {
            Assert.False(loc.IsDeclaration);
            Assert.Equal(usePath, loc.FilePath);
        });

        // Line 5: func Ping (called once in Use.mh)
        var pingLens = Assert.Single(lenses, l => l.Span.StartLocation.Line == 5);
        Assert.Equal("1 reference", pingLens.Title);
        Assert.Single(pingLens.Locations);
        Assert.Equal(usePath, pingLens.Locations[0].FilePath);

        // Line 11: func Unused (0 references)
        var unusedLens = Assert.Single(lenses, l => l.Span.StartLocation.Line == 11);
        Assert.Equal("0 references", unusedLens.Title);
        Assert.Empty(unusedLens.Locations);
    }

    [Fact]
    public void GetCodeLenses_And_FindReferences_IncludeOperatorsSyntaxTypesAndImplicitCasts()
    {
        string appSrc = """
            public trait MyAdd<TRight, TRet>
            {
                [OperatorFunction("Addition")]
                func Add(this, rhs: TRight) -> TRet;
            }

            public trait MyAddAssign<TRight>
            {
                [OperatorFunction("AdditionAssignment")]
                func AddAssign(this mut&, rhs: TRight) -> ();
            }

            public trait MyImplicit<TFrom, TTo>
            {
                [OperatorFunction("ImplicitCast")]
                func Cast(value: TFrom) -> TTo;
            }

            public trait HasDefault
            {
                func DefaultPing(this&) -> int32
                {
                    return 7;
                }
            }

            public trait DefaultNeg<TVal>
            {
                [OperatorFunction("UnaryNegation")]
                func Negate(this) -> TVal
                {
                    return default;
                }
            }

            public struct BoxedInt : MyAdd<BoxedInt, BoxedInt>, MyAddAssign<BoxedInt>, MyImplicit<int32, BoxedInt>, HasDefault, DefaultNeg<BoxedInt>
            {
                public Value: int32;

                func MyAdd.Add(this, rhs: BoxedInt) -> BoxedInt
                {
                    return new BoxedInt { Value = this.Value };
                }

                func MyAddAssign.AddAssign(this mut&, rhs: BoxedInt) -> ()
                {
                    this->Value = rhs.Value;
                }

                func MyImplicit.Cast(value: int32) -> BoxedInt
                {
                    return new BoxedInt { Value = value };
                }

                public func Peek(this&) -> int32
                {
                    return this->Value;
                }

                public func CallSelf(this&) -> int32
                {
                    let x: int32 = this->Peek();
                    return Peek();
                }
            }

            public func AcceptRef(r: BoxedInt&) -> ()
            {
            }

            public func AcceptBoxed(b: BoxedInt) -> ()
            {
            }

            public func UseAll(n: int32) -> ()
            {
                let mut a: BoxedInt = n;
                let b: BoxedInt = n;
                let alias: &BoxedInt = a;
                AcceptRef(&a);
                AcceptBoxed(n);
                let sum: BoxedInt = a + b;
                a += b;
                let p: int32 = (a as HasDefault).DefaultPing();
                let neg: BoxedInt = -a;
                let d = a.Peek;
                let pv: int32 = d();
                let cs: int32 = a.CallSelf();
            }
            """;

        string appPath = Path.Combine(testDir, "App.mh");
        File.WriteAllText(appPath, appSrc);

        var comp = MahoCompiler.AnalyzeFiles([preludePath, appPath], testDir);
        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var preludeLenses = comp.GetCodeLenses(preludePath);
        var appLenses = comp.GetCodeLenses(appPath);

        static int LineOf(string src, string marker)
        {
            int idx = src.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(idx >= 0, $"Marker not found: {marker}");
            return src[..idx].Count(c => c == '\n') + 1;
        }

        // 1. Operator usage ('+') increments BoxedInt.MyAdd.Add, and ('+=') increments BoxedInt.MyAddAssign.AddAssign,
        //    NOT explicitly-implemented trait MyAdd.Add
        var implAddLens = Assert.Single(appLenses, l => l.Span.StartLocation.Line == LineOf(appSrc, "func MyAdd.Add"));
        Assert.Equal("1 reference", implAddLens.Title);
        Assert.Contains(implAddLens.Locations, l => l.FilePath == appPath && l.Span.StartLocation.Line == LineOf(appSrc, "a + b;"));

        var implAddAssignLens = Assert.Single(appLenses, l => l.Span.StartLocation.Line == LineOf(appSrc, "func MyAddAssign.AddAssign"));
        Assert.Equal("1 reference", implAddAssignLens.Title);
        Assert.Contains(implAddAssignLens.Locations, l => l.FilePath == appPath && l.Span.StartLocation.Line == LineOf(appSrc, "a += b;"));

        var ifaceAddLens = Assert.Single(appLenses, l => l.Span.StartLocation.Line == LineOf(appSrc, "func Add(this"));
        Assert.Equal("0 references", ifaceAddLens.Title);

        // 1b. Default trait implementations ARE counted on the trait method when not overridden on BoxedInt
        var defaultPingLens = Assert.Single(appLenses, l => l.Span.StartLocation.Line == LineOf(appSrc, "func DefaultPing(this&)"));
        Assert.Equal("1 reference", defaultPingLens.Title);
        Assert.Contains(defaultPingLens.Locations, l => l.FilePath == appPath && l.Span.StartLocation.Line == LineOf(appSrc, "(a as HasDefault).DefaultPing()"));

        var defaultNegLens = Assert.Single(appLenses, l => l.Span.StartLocation.Line == LineOf(appSrc, "func Negate(this)"));
        Assert.Equal("1 reference", defaultNegLens.Title);
        Assert.Contains(defaultNegLens.Locations, l => l.FilePath == appPath && l.Span.StartLocation.Line == LineOf(appSrc, "-a;"));

        // 2. Implicit cast usage increments BoxedInt.MyImplicit.Cast, NOT explicitly-implemented trait MyImplicit.Cast
        var implCastLens = Assert.Single(appLenses, l => l.Span.StartLocation.Line == LineOf(appSrc, "func MyImplicit.Cast"));
        Assert.Equal("3 references", implCastLens.Title);
        Assert.Contains(implCastLens.Locations, l => l.FilePath == appPath && l.Span.StartLocation.Line == LineOf(appSrc, "let mut a: BoxedInt = n;"));
        Assert.Contains(implCastLens.Locations, l => l.FilePath == appPath && l.Span.StartLocation.Line == LineOf(appSrc, "let b: BoxedInt = n;"));
        Assert.Contains(implCastLens.Locations, l => l.FilePath == appPath && l.Span.StartLocation.Line == LineOf(appSrc, "AcceptBoxed(n);"));

        var ifaceCastLens = Assert.Single(appLenses, l => l.Span.StartLocation.Line == LineOf(appSrc, "func Cast("));
        Assert.Equal("0 references", ifaceCastLens.Title);

        // FindReferences on variable 'n' still works cleanly and was not overwritten by implicit casts
        var (nDeclLine, nDeclCol) = PosAfter(appSrc, "public func UseAll(");
        var nRefs = comp.FindReferences(appPath, nDeclLine, nDeclCol, includeDeclaration: false);
        Assert.Equal(3, nRefs.Count);

        // 3. Syntax types (r: BoxedInt& on AcceptRef, alias: &BoxedInt, this& on Peek) increment Reference<T>
        int refDeclLine = CompilerTestBed.FullPrelude
            .Split('\n')
            .Select((text, idx) => (text, idx: idx + 1))
            .First(x => x.text.Contains("public struct Reference<T>", StringComparison.Ordinal))
            .idx;
        var referenceStructLens = Assert.Single(preludeLenses, l => l.Span.StartLocation.Line == refDeclLine);
        Assert.Contains(referenceStructLens.Locations, l => l.FilePath == appPath && l.Span.StartLocation.Line == LineOf(appSrc, "AcceptRef(r: BoxedInt&"));
        Assert.Contains(referenceStructLens.Locations, l => l.FilePath == appPath && l.Span.StartLocation.Line == LineOf(appSrc, "alias: &BoxedInt"));
        Assert.Contains(referenceStructLens.Locations, l => l.FilePath == appPath && l.Span.StartLocation.Line == LineOf(appSrc, "func Peek(this&)"));

        // 4. Free function calls increment Function.Callable.Invoke, while this->Method(), Method(),
        //    trait default bound calls, and methods increment Method.Callable.Invoke
        int fnInvokeLine = LineOf(CompilerTestBed.FullPrelude, "[IntrinsicFunction(\"Function.Invoke(TParams...)\")]") + 1;
        int delInvokeLine = LineOf(CompilerTestBed.FullPrelude, "[IntrinsicFunction(\"Method.Invoke(TParams...)\")]") + 1;

        var fnInvokeLens = Assert.Single(preludeLenses, l => l.Span.StartLocation.Line == fnInvokeLine);
        Assert.Contains(fnInvokeLens.Locations, l => l.FilePath == appPath && l.Span.StartLocation.Line == LineOf(appSrc, "AcceptRef(&a)"));
        Assert.Contains(fnInvokeLens.Locations, l => l.FilePath == appPath && l.Span.StartLocation.Line == LineOf(appSrc, "AcceptBoxed(n)"));
        Assert.DoesNotContain(fnInvokeLens.Locations, l => l.FilePath == appPath && l.Span.StartLocation.Line == LineOf(appSrc, "this->Peek()"));
        Assert.DoesNotContain(fnInvokeLens.Locations, l => l.FilePath == appPath && l.Span.StartLocation.Line == LineOf(appSrc, "return Peek()"));
        Assert.DoesNotContain(fnInvokeLens.Locations, l => l.FilePath == appPath && l.Span.StartLocation.Line == LineOf(appSrc, "a.CallSelf()"));

        var delInvokeLens = Assert.Single(preludeLenses, l => l.Span.StartLocation.Line == delInvokeLine);
        Assert.Contains(delInvokeLens.Locations, l => l.FilePath == appPath && l.Span.StartLocation.Line == LineOf(appSrc, "this->Peek()"));
        Assert.Contains(delInvokeLens.Locations, l => l.FilePath == appPath && l.Span.StartLocation.Line == LineOf(appSrc, "return Peek()"));
        Assert.Contains(delInvokeLens.Locations, l => l.FilePath == appPath && l.Span.StartLocation.Line == LineOf(appSrc, "(a as HasDefault).DefaultPing()"));
        Assert.Contains(delInvokeLens.Locations, l => l.FilePath == appPath && l.Span.StartLocation.Line == LineOf(appSrc, "d()"));
        Assert.Contains(delInvokeLens.Locations, l => l.FilePath == appPath && l.Span.StartLocation.Line == LineOf(appSrc, "a.CallSelf()"));
    }

    [Fact]
    public void CallParentheses_HoverDefinitionAndReferences_ResolveCallableInvoke()
    {
        string code = """
            public struct Adder : Callable<int32, int32>
            {
                public Base: int32;

                func Callable.Invoke(this&, x: int32) -> int32
                {
                    return x;
                }

                public func Bump(this&, x: int32) -> int32
                {
                    return this->InvokeOne(x) + InvokeOne(x);
                }

                public func InvokeOne(this&, x: int32) -> int32
                {
                    return x;
                }
            }

            public func FreeAdd(x: int32) -> int32
            {
                return x;
            }

            public func Run() -> int32
            {
                let add: Adder = new Adder { Base = 1 };
                let a: int32 = FreeAdd(5);
                let b: int32 = add.Bump(5);
                let c: int32 = add(5);
                return a + b + c;
            }
            """;

        // Provide FullPrelude with Addition for int32 in Run if needed, or avoid + on int32
        code = code.Replace("return this->InvokeOne(x) + InvokeOne(x);", "let first: int32 = this->InvokeOne(x);\n        return InvokeOne(first);", StringComparison.Ordinal);
        code = code.Replace("return a + b + c;", "return c;", StringComparison.Ordinal);

        string srcPath = Path.Combine(testDir, "CallParens.mh");
        File.WriteAllText(srcPath, code);

        var comp = MahoCompiler.AnalyzeFiles([preludePath, srcPath], testDir);
        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var model = comp.GetSemanticModel(srcPath)!;

        // 1. Free function call FreeAdd(5): hovering & Ctrl+Click on '(' and ')' resolve Function.Callable.Invoke
        var (freeOpenL, freeOpenC) = PosAfter(code, "a: int32 = FreeAdd");
        var (freeCloseL, freeCloseC) = PosAfter(code, "a: int32 = FreeAdd(5");
        var freeOpenHover = model.GetHover(freeOpenL, freeOpenC);
        var freeCloseHover = model.GetHover(freeCloseL, freeCloseC);
        Assert.NotNull(freeOpenHover);
        Assert.NotNull(freeCloseHover);
        Assert.Contains("Function", freeOpenHover!.DisplayString);
        Assert.Contains("Invoke", freeOpenHover.DisplayString);
        Assert.Equal(freeOpenHover.DisplayString, freeCloseHover!.DisplayString);

        var freeOpenDef = model.FindDefinition(freeOpenL, freeOpenC);
        var freeCloseDef = model.FindDefinition(freeCloseL, freeCloseC);
        Assert.NotNull(freeOpenDef);
        Assert.NotNull(freeCloseDef);
        Assert.Equal(preludePath, freeOpenDef!.FilePath);
        Assert.Equal("Function", freeOpenDef.ContainerName);
        Assert.Equal(freeOpenDef.Span, freeCloseDef!.Span);

        // Hovering argument '5' inside parens still resolves the literal, NOT Callable.Invoke
        var (argL, argC) = PosAfter(code, "a: int32 = FreeAdd(");
        var argHover = model.GetHover(argL, argC);
        Assert.NotNull(argHover);
        Assert.Equal("int32", argHover!.DisplayString);

        // 2. Method calls this->InvokeOne(x), InvokeOne(first), add.Bump(5): '(' and ')' resolve Method.Callable.Invoke
        foreach (string marker in new[] { "this->InvokeOne", "return InvokeOne", "add.Bump" })
        {
            var (mOpenL, mOpenC) = PosAfter(code, marker);
            var mHover = model.GetHover(mOpenL, mOpenC);
            Assert.NotNull(mHover);
            Assert.Contains("Method", mHover!.DisplayString);
            Assert.Contains("Invoke", mHover.DisplayString);

            var mDef = model.FindDefinition(mOpenL, mOpenC);
            Assert.NotNull(mDef);
            Assert.Equal("Method", mDef!.ContainerName);
        }

        // 3. Callable object call add(5): '(' and ')' resolve Adder.Callable.Invoke
        var (objOpenL, objOpenC) = PosAfter(code, "c: int32 = add");
        var (objCloseL, objCloseC) = PosAfter(code, "c: int32 = add(5");
        var objHover = model.GetHover(objOpenL, objOpenC);
        Assert.NotNull(objHover);
        Assert.Contains("Adder", objHover!.DisplayString);
        Assert.Contains("Invoke", objHover.DisplayString);

        var objDef = model.FindDefinition(objCloseL, objCloseC);
        Assert.NotNull(objDef);
        Assert.Equal(srcPath, objDef!.FilePath);
        Assert.Equal("Adder", objDef.ContainerName);
        Assert.Equal(5, objDef.SelectionSpan.StartLocation.Line);

        var objRefs = model.FindReferences(objOpenL, objOpenC, includeDeclaration: false);
        Assert.Contains(objRefs, r => r.FilePath == srcPath && r.Span.StartLocation.Line == objOpenL);
    }

    [Fact]
    public void AutoDeref_Completions_Hover_Definition_References_And_MethodChaining()
    {
        string code = """
            public struct Point
            {
                public x: int32;
                public tag: int32;

                public func Shift(this&) -> Point
                {
                    return new Point { x = this->x, tag = this->tag };
                }
            }

            public struct Wrap<T> : Arrow<T&>
            {
                public item: T&;
                public tag: int32;

                public func SelfOnly(this&) -> Wrap<T>
                {
                    return new Wrap<T> { item = this->item, tag = this->tag };
                }

                func Arrow.Arrow(this&) -> T&
                {
                    return this->item;
                }
            }

            public func Main() -> int32
            {
                let pt: Point = new Point { x = 10, tag = 1 };
                let ptRef: Point& = &pt;
                let w: Wrap<Point> = new Wrap<Point> { item = &pt, tag = 2 };
                let nested: Wrap<Wrap<Point>> = new Wrap<Wrap<Point>> { item = &w, tag = 3 };

                let rx: int32 = ptRef.x;
                let wx: int32 = w.x;
                let nx: int32 = nested.x;
                let wrapTag: int32 = w.tag;
                let innerTag: int32 = w->tag;
                let chained: int32 = w.SelfOnly().x;
                let shifted: Point = ptRef.Shift();
                return chained;
            }
            """;

        string srcPath = Path.Combine(testDir, "AutoDerefLsp.mh");
        File.WriteAllText(srcPath, code);
        var comp = MahoCompiler.AnalyzeFiles([preludePath, srcPath], testDir);
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var model = comp.GetSemanticModel(srcPath)!;

        // 1. Completions through '.' on T&, Wrap<Point>, Wrap<Wrap<Point>>, and w.SelfOnly().
        var (refLine, refCol) = PosAfter(code, "rx: int32 = ptRef.");
        var refDotCompletions = model.GetCompletions(refLine, refCol);
        Assert.Contains(refDotCompletions, c => c.Label == "x" && c.Kind == "field");
        Assert.Contains(refDotCompletions, c => c.Label == "Shift" && c.Kind == "method");

        var (wrapLine, wrapCol) = PosAfter(code, "wx: int32 = w.");
        var wrapCompletions = model.GetCompletions(wrapLine, wrapCol);
        Assert.Contains(wrapCompletions, c => c.Label == "SelfOnly" && c.Kind == "method");
        Assert.Contains(wrapCompletions, c => c.Label == "tag" && c.Kind == "field");
        Assert.Contains(wrapCompletions, c => c.Label == "x" && c.Kind == "field");
        Assert.Contains(wrapCompletions, c => c.Label == "Shift" && c.Kind == "method");

        var (nestedLine, nestedCol) = PosAfter(code, "nx: int32 = nested.");
        var nestedCompletions = model.GetCompletions(nestedLine, nestedCol);
        Assert.Contains(nestedCompletions, c => c.Label == "x" && c.Kind == "field");

        var (chainLine, chainCol) = PosAfter(code, "chained: int32 = w.SelfOnly().");
        var chainCompletions = model.GetCompletions(chainLine, chainCol);
        Assert.Contains(chainCompletions, c => c.Label == "x" && c.Kind == "field");
        Assert.Contains(chainCompletions, c => c.Label == "SelfOnly" && c.Kind == "method");

        // 2. Wrapper-first priority: w.tag vs w->tag and hovering/def on x vs '.'
        var (wTagL, wTagC) = PosAfter(code, "wrapTag: int32 = w.");
        var wTagDef = model.FindDefinition(wTagL, wTagC);
        Assert.NotNull(wTagDef);
        Assert.Equal("Wrap", wTagDef!.ContainerName);

        var (iTagL, iTagC) = PosAfter(code, "innerTag: int32 = w->");
        var iTagDef = model.FindDefinition(iTagL, iTagC);
        Assert.NotNull(iTagDef);
        Assert.Equal("Point", iTagDef!.ContainerName);

        // Hover & Go-to-Def on '.' in `w.x` resolves Wrap.operator ->, while `x` resolves Point.x
        var (dotL, dotC) = PosAfter(code, "wx: int32 = w");
        var dotHover = model.GetHover(dotL, dotC);
        Assert.NotNull(dotHover);
        Assert.Contains("Wrap", dotHover!.DisplayString);

        var dotDef = model.FindDefinition(dotL, dotC);
        Assert.NotNull(dotDef);
        Assert.Equal("Wrap", dotDef!.ContainerName);

        var (xDefL, xDefC) = PosAfter(code, "wx: int32 = w.");
        var xDef = model.FindDefinition(xDefL, xDefC);
        Assert.NotNull(xDef);
        Assert.Equal("Point", xDef!.ContainerName);

        // 3. FindReferences on Wrap Arrow.Arrow includes both auto-deref '.' sites (w.x, nested.x) and explicit '->' (w->tag)
        var (opDeclL, opDeclC) = PosAfter(code, "func Arrow.");
        var arrowRefs = model.FindReferences(opDeclL, opDeclC, includeDeclaration: false);
        Assert.Contains(arrowRefs, r => r.Span.StartLocation.Line == dotL);
        Assert.Contains(arrowRefs, r => r.Span.StartLocation.Line == iTagL);
    }

    [Fact]
    public void ProcMacro_SemanticTokens_ClassifiesDeclarationsAndInvocations()
    {
        string code = """
            intrinsic const attribute IntrinsicConstType(name: Str&);
            intrinsic attribute IntrinsicMacro(name: Str&);
            public intrinsic attribute DeriveHelper;

            [IntrinsicConstType("TokenStream")]
            public constonly struct TokenStream;

            [IntrinsicMacro("Quote")]
            public macro $Quote;
            [IntrinsicMacro("Derive")]
            public procmacro attribute $Derive(traits: TokenStream, item: TokenStream) -> TokenStream;

            public procmacro $MakeVal(input: TokenStream) -> TokenStream
            {
                return input;
            }

            public procmacro attribute $TagAttr(attrArgs: TokenStream, item: TokenStream) -> TokenStream
            {
                return item;
            }

            public procmacro derive Marker(item: TokenStream) -> TokenStream
            {
                return $Quote { public struct MarkerGenerated; };
            }

            [$Derive(Marker)]
            [$TagAttr]
            public struct Item
            {
                public id: int32;
            }

            public func Main() -> int32
            {
                return $MakeVal(42);
            }
            """;

        var (_, model, _) = Compile(code);
        var tokens = model.GetSemanticTokens();

        // Declarations: procmacro / attribute / derive are keywords, $MakeVal / $TagAttr / Marker are macro+declaration
        static bool HasToken(SemanticTokenInfo t, string text, string source, string type, string? mod = null)
        {
            var lines = source.Split('\n');
            if (t.Line < 1 || t.Line > lines.Length) return false;
            var lineText = lines[t.Line - 1];
            int start = t.Column - 1;
            if (start < 0 || start + t.Length > lineText.Length) return false;
            return lineText.Substring(start, t.Length) == text &&
                   t.TokenType == type &&
                   (mod is null || (t.Modifiers?.Contains(mod) ?? false));
        }

        Assert.Contains(tokens, t => HasToken(t, "procmacro", code, "keyword"));
        Assert.Contains(tokens, t => HasToken(t, "attribute", code, "keyword"));
        Assert.Contains(tokens, t => HasToken(t, "derive", code, "keyword"));
        Assert.Contains(tokens, t => HasToken(t, "$", code, "macro", "declaration") || HasToken(t, "$MakeVal", code, "macro", "declaration"));
        Assert.Contains(tokens, t => HasToken(t, "MakeVal", code, "macro", "declaration") || HasToken(t, "$MakeVal", code, "macro", "declaration"));
        Assert.Contains(tokens, t => HasToken(t, "Marker", code, "macro", "declaration"));

        // Invocations: [$Derive(Marker)], [$TagAttr], $MakeVal(42), while '42' inside args stays a number!
        Assert.Contains(tokens, t => HasToken(t, "$Derive", code, "macro") || HasToken(t, "Derive", code, "macro"));
        Assert.Contains(tokens, t => HasToken(t, "Marker", code, "macro") && (t.Modifiers is null || !t.Modifiers.Contains("declaration")));
        Assert.Contains(tokens, t => HasToken(t, "$TagAttr", code, "macro") || HasToken(t, "TagAttr", code, "macro"));
        Assert.Contains(tokens, t => HasToken(t, "$MakeVal", code, "macro") || HasToken(t, "MakeVal", code, "macro"));
        Assert.Contains(tokens, t => HasToken(t, "42", code, "number"));
    }

    [Fact]
    public void ProcMacro_Hover_Definition_References_CodeLens_Outline_SignatureHelp_And_Completions()
    {
        string code = """
            intrinsic const attribute IntrinsicConstType(name: Str&);
            intrinsic attribute IntrinsicMacro(name: Str&);

            [IntrinsicConstType("TokenStream")]
            public constonly struct TokenStream;

            [IntrinsicMacro("Quote")]
            public macro $Quote;
            [IntrinsicMacro("Derive")]
            public procmacro attribute $Derive(traits: TokenStream, item: TokenStream) -> TokenStream;

            /// Echoes attribute target item unchanged.
            public procmacro attribute $EchoAttr(attrArgs: TokenStream, item: TokenStream) -> TokenStream
            {
                return item;
            }

            /// Generates a companion marker struct.
            public procmacro derive AddHelper(item: TokenStream) -> TokenStream
            {
                return $Quote { public struct HelperMarker; };
            }

            /// Picks the first expression.
            public procmacro $Pair(first: TokenStream, second: TokenStream) -> TokenStream
            {
                return first;
            }

            public struct Host
            {
                public procmacro $MemberGen(item: TokenStream) -> TokenStream
                {
                    return item;
                }
            }

            [$Derive(AddHelper)]
            [$EchoAttr]
            public struct Widget
            {
                public val: int32;
            }

            public func Main() -> int32
            {
                return $Pair(7, 9);
            }
            """;

        var (_, model, srcPath) = Compile(code);

        // 1. Hover & Go-to-Def on [$Derive(AddHelper)], [$EchoAttr], and $Pair(...)
        var (drvL, drvC) = PosAfter(code, "[$Der");
        var drvHover = model.GetHover(drvL, drvC);
        Assert.NotNull(drvHover);
        Assert.Contains("procmacro attribute $Derive", drvHover!.DisplayString);
        Assert.DoesNotContain("procmacro attr ", drvHover.DisplayString);

        var (echoL, echoC) = PosAfter(code, "[$Ec");
        var echoHover = model.GetHover(echoL, echoC);
        Assert.NotNull(echoHover);
        Assert.Contains("procmacro attribute $EchoAttr", echoHover!.DisplayString);
        Assert.Contains("attribute target item unchanged", echoHover.Documentation);
        var drvDef = model.FindDefinition(drvL, drvC);
        Assert.NotNull(drvDef);
        Assert.Equal("Derive", drvDef!.SymbolName);

        var (addL, addC) = PosAfter(code, "[$Derive(Add");
        var addHover = model.GetHover(addL, addC);
        Assert.NotNull(addHover);
        Assert.Contains("procmacro derive", addHover!.DisplayString);
        Assert.Contains("AddHelper", addHover.DisplayString);
        Assert.Contains("companion marker", addHover.Documentation);
        var addDef = model.FindDefinition(addL, addC);
        Assert.NotNull(addDef);
        Assert.Equal("AddHelper", addDef!.SymbolName);
        Assert.Equal("ProcMacro", addDef.SymbolKind);

        var (pairL, pairC) = PosAfter(code, "return $Pa");
        var pairHover = model.GetHover(pairL, pairC);
        Assert.NotNull(pairHover);
        Assert.Contains("procmacro $Pair", pairHover!.DisplayString);
        Assert.Contains("first expression", pairHover.Documentation);
        var pairDef = model.FindDefinition(pairL, pairC);
        Assert.NotNull(pairDef);
        Assert.Equal("Pair", pairDef!.SymbolName);

        // 2. FindReferences from both declaration and invocation site
        var (pairDeclL, pairDeclC) = PosAfter(code, "public procmacro $");
        var pairDeclRefs = model.FindReferences(pairDeclL, pairDeclC, includeDeclaration: false);
        Assert.Contains(pairDeclRefs, r => r.Span.StartLocation.Line == pairL);

        var pairInvRefs = model.FindReferences(pairL, pairC, includeDeclaration: false);
        Assert.Contains(pairInvRefs, r => r.Span.StartLocation.Line == pairL);

        var addInvRefs = model.FindReferences(addL, addC, includeDeclaration: false);
        Assert.Contains(addInvRefs, r => r.Span.StartLocation.Line == addL);

        // 3. CodeLens counts invocation sites
        var lenses = model.GetCodeLenses();
        Assert.Contains(lenses, l => l.Span.StartLocation.Line == pairDeclL && l.Title == "1 reference");

        // 4. DocumentSymbols include top-level and member procmacros
        var docSymbols = model.GetDocumentSymbols();
        Assert.Contains(docSymbols, s => s.Name == "$Pair" && s.Kind == "macro");
        Assert.Contains(docSymbols, s => s.Name == "$EchoAttr" && s.Kind == "macro");
        Assert.Contains(docSymbols, s => s.Name == "AddHelper" && s.Kind == "macro");
        var hostOutline = Assert.Single(docSymbols, s => s.Name == "Host");
        Assert.NotNull(hostOutline.Children);
        Assert.Contains(hostOutline.Children!, c => c.Name == "$MemberGen" && c.Kind == "macro");

        // 5. SignatureHelp inside $Pair(7, 9)
        var (sigL, sigC) = PosAfter(code, "return $Pair(7, ");
        var sigHelp = model.GetSignatureHelp(sigL, sigC);
        Assert.NotNull(sigHelp);
        Assert.Contains("$Pair", sigHelp!.Signatures[0].Label);
        Assert.Equal(1, sigHelp.ActiveParameter);

        // 6. Completions for $, [$, and [$Derive( on incomplete probe buffer
        string incomplete = code + "\n" + """
            [$
            ]
            [$Derive(
            )]
            public struct Probe;
            public func ProbeFn() -> ()
            {
                $
            }
            """;
        string probePath = Path.Combine(testDir, "probe.mh");
        File.WriteAllText(probePath, incomplete);
        var probeComp = MahoCompiler.AnalyzeFiles([preludePath, probePath], testDir);
        var probeModel = probeComp.GetSemanticModel(probePath)!;

        // After '[$': only attr proc macros without double '$'
        var attrIdx = incomplete.LastIndexOf("[$", StringComparison.Ordinal);
        var (attrL, attrC) = PosAfter(incomplete[..(attrIdx + 2)], "[$");
        var attrItems = probeModel.GetCompletions(attrL, attrC);
        Assert.Contains(attrItems, i => i.Label == "EchoAttr" && i.Kind == "macro");
        Assert.DoesNotContain(attrItems, i => i.Label == "Pair" || i.Label == "$Pair");

        // After '[$Derive(': derive proc macros
        var drvIdx = incomplete.LastIndexOf("[$Derive(", StringComparison.Ordinal);
        var (drvCompL, drvCompC) = PosAfter(incomplete[..(drvIdx + "[$Derive(".Length)], "[$Derive(");
        var drvItems = probeModel.GetCompletions(drvCompL, drvCompC);
        Assert.Contains(drvItems, i => i.Label == "AddHelper" && i.Kind == "macro");
        Assert.DoesNotContain(drvItems, i => i.Label == "EchoAttr" || i.Label == "Pair");

        // After '$': function proc macros and declarative macros without double '$'
        var fnIdx = incomplete.LastIndexOf("    $", StringComparison.Ordinal);
        var (fnL, fnC) = PosAfter(incomplete[..(fnIdx + 5)], "    $");
        var fnItems = probeModel.GetCompletions(fnL, fnC);
        Assert.Contains(fnItems, i => i.Label == "Pair" && i.Kind == "macro");
        Assert.Contains(fnItems, i => i.Label == "Quote" && i.Kind == "macro");
        Assert.DoesNotContain(fnItems, i => i.Label == "EchoAttr" || i.Label == "AddHelper");
    }

    [Fact]
    public void ConstLiteralTypeKeywords_And_LifetimeTokens_HighlightConsistentlyAsKeywordsAndTypeParams()
    {
        string code = """
            public constonly struct MetaInfo
            {
                public Count: const int;
                public constonly func Tag(this&) -> const str => "ok";
                public constonly func Scale(this&) -> const float => 1.5;
            }

            public const func GetNum<N : int>() -> const int => N;

            public func Echo<'a>(text: Str&'a, n: int32) -> Str&'a where 'a : 'a
            {
                let st: Str&'static = "hello";
                return text;
            }
            """;

        var (_, model, _) = Compile(code);
        var tokens = model.GetSemanticTokens();

        static List<SemanticTokenInfo> TokensFor(IReadOnlyList<SemanticTokenInfo> all, string target, string source)
        {
            var lines = source.Split('\n');
            var matched = new List<SemanticTokenInfo>();
            foreach (var t in all)
            {
                if (t.Line < 1 || t.Line > lines.Length) continue;
                var lineText = lines[t.Line - 1];
                int s = t.Column - 1;
                if (s >= 0 && s + t.Length <= lineText.Length && lineText.Substring(s, t.Length) == target)
                    matched.Add(t);
            }
            return matched;
        }

        // All const literal type keywords (in const int / const str / const float / literal s(str v)) stay 'keyword'
        var intTokens = TokensFor(tokens, "int", code);
        var floatTokens = TokensFor(tokens, "float", code);
        var strTokens = TokensFor(tokens, "str", code);
        Assert.NotEmpty(intTokens);
        Assert.NotEmpty(floatTokens);
        Assert.NotEmpty(strTokens);
        Assert.All(intTokens, static t => Assert.Equal("keyword", t.TokenType));
        Assert.All(floatTokens, static t => Assert.Equal("keyword", t.TokenType));
        Assert.All(strTokens, static t => Assert.Equal("keyword", t.TokenType));

        // Lifetime tokens ('a / 'static) highlight as typeParameter and do not disturb subsequent tokens
        var ltTokens = TokensFor(tokens, "'a", code);
        var staticLtTokens = TokensFor(tokens, "'static", code);
        Assert.NotEmpty(ltTokens);
        Assert.NotEmpty(staticLtTokens);
        Assert.All(ltTokens, static t => Assert.Equal("typeParameter", t.TokenType));
        Assert.All(staticLtTokens, static t => Assert.Equal("typeParameter", t.TokenType));
    }

    [Fact]
    public void ColonTypeAnnotation_Completions_SuggestTypesInLetParamPropertyAndUnion()
    {
        string code = Prelude + """
            public struct CustomWidget
            {
                public Prop: 
            }

            public union CustomChoice
            {
                first: 
            }

            public func Helper(arg: 
            ) -> ()
            {
                let val: 
            }
            """;

        var comp = Compilation.FromSource(code, "colon_type_comp.mh");
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;

        foreach (string marker in new[] { "public Prop: ", "first: ", "func Helper(arg: ", "let val: " })
        {
            var (line, col) = PosAfter(code, marker);
            var items = model.GetCompletions(line, col);
            Assert.Contains(items, static c => c.Label == "CustomWidget" && c.Kind == "struct");
            Assert.Contains(items, static c => c.Label == "int32" && c.Kind == "struct");
        }
    }

    [Fact]
    public void CollectionExpression_Hover_ShowsTargetTypeAndWithTraitMethod()
    {
        string code = Prelude + """
            public trait CollectionAdd<T>
            {
                [OperatorFunction("CollectionAdd")]
                func Add(this mut&, item: T) -> ();
            }

            public trait CollectionWith<TArgs...>
            {
                [OperatorFunction("CollectionWith")]
                func With(this mut&, args: TArgs...) -> ();
            }

            public struct MyVec<T> : CollectionAdd<T>, CollectionWith<int32>
            {
                func CollectionAdd.Add(this mut&, item: T) -> () { let _ = item; }
                func CollectionWith.With(this mut&, args: int32) -> () { let _ = args; }
            }

            public func Test() -> ()
            {
                let v: MyVec<int32> = [] with(16);
                let _ = v;
            }
            """;

        var comp = Compilation.FromSource(code, "col_hover.mh");
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;

        // Hover on `[` inside `[] with(16)`
        var (bracketLine, bracketCol) = PosAfter(code, "MyVec<int32> = ");
        var bracketHover = model.GetHover(bracketLine, bracketCol + 1);
        Assert.NotNull(bracketHover);
        Assert.Contains("MyVec", bracketHover!.DisplayString);

        // Hover on `with` inside `[] with(16)`
        var (withLine, withCol) = PosAfter(code, "MyVec<int32> = [] ");
        var withHover = model.GetHover(withLine, withCol + 1);
        Assert.NotNull(withHover);
        Assert.Contains("With", withHover!.DisplayString);
    }

    [Fact]
    public void CollectionExpression_WithNamedArgument_HoverResolvesLabelAndValueSeparately()
    {
        string code = Prelude + """
            public trait CollectionAdd<T>
            {
                [OperatorFunction("CollectionAdd")]
                func Add(this mut&, item: T) -> ();
            }

            public trait CollectionWith<TArgs...>
            {
                [OperatorFunction("CollectionWith")]
                func With(this mut&, args: TArgs...) -> ();
            }

            public struct MyVec<T> : CollectionAdd<T>, CollectionWith<int32>
            {
                func CollectionAdd.Add(this mut&, item: T) -> () { let _ = item; }
                func CollectionWith.With(this mut&, capacity: int32) -> () { let _ = capacity; }
            }

            public struct Holder
            {
                public len: int32;
            }

            public func Test(holder: Holder&) -> ()
            {
                let v: MyVec<int32> = [] with(capacity: holder.len);
                let _ = v;
            }
            """;

        var comp = Compilation.FromSource(code, "col_with_named_hover.mh");
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;

        // 1. Hover on `with` keyword shows With method and spans only `with`.
        var (withLine, withCol) = PosAfter(code, "MyVec<int32> = [] ");
        var withHover = model.GetHover(withLine, withCol + 1);
        Assert.NotNull(withHover);
        Assert.Contains("With", withHover!.DisplayString);
        Assert.Equal(4, withHover.Span.Length);

        // 2. Hover on `capacity` label shows parameter `capacity` and spans only `capacity`.
        var (capLine, capCol) = PosAfter(code, "with(");
        var capHover = model.GetHover(capLine, capCol + 1);
        Assert.NotNull(capHover);
        Assert.Contains("capacity", capHover!.DisplayString);
        Assert.Equal("capacity".Length, capHover.Span.Length);

        // 3. Hover on `holder` shows parameter `holder`, NOT `With`.
        var (holderLine, holderCol) = PosAfter(code, "with(capacity: ");
        var holderHover = model.GetHover(holderLine, holderCol + 1);
        Assert.NotNull(holderHover);
        Assert.Contains("holder", holderHover!.DisplayString);
        Assert.DoesNotContain("With", holderHover.DisplayString);

        // 4. Hover on `len` shows field `len`, NOT `With`.
        var (lenLine, lenCol) = PosAfter(code, "holder.");
        var lenHover = model.GetHover(lenLine, lenCol + 1);
        Assert.NotNull(lenHover);
        Assert.Contains("len", lenHover!.DisplayString);
        Assert.DoesNotContain("With", lenHover.DisplayString);

        // 5. Hover on `(` inside `with(` does NOT show `With`.
        var (parenLine, parenCol) = PosAfter(code, "[] with");
        var parenHover = model.GetHover(parenLine, parenCol + 1);
        Assert.True(parenHover is null || !parenHover.DisplayString.Contains("With"));
    }

    [Fact]
    public void NewKeyword_Hover_ShowsBoundNewOperatorFunction()
    {
        string code = Prelude + """
            public struct Point : Constructor<int32, int32>
            {
                public x: int32;
                public y: int32;

                func Constructor.Init(this out&, x: int32, y: int32) -> ()
                {
                    this.x = x;
                    this.y = y;
                }
            }

            public func Test() -> int32
            {
                let a = new Point(1, 2);
                let b = new Point { x = 3, y = 4 };
                let _ = b;
                return a.x;
            }
            """;

        var comp = Compilation.FromSource(code, "new_hover.mh");
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;

        var (lineA, colA) = PosAfter(code, "let a = ");
        var hoverA = model.GetHover(lineA, colA + 1);
        Assert.NotNull(hoverA);
        Assert.Contains("New", hoverA!.DisplayString);
        Assert.Equal(3, hoverA.Span.Length);

        var (lineB, colB) = PosAfter(code, "let b = ");
        var hoverB = model.GetHover(lineB, colB + 1);
        Assert.NotNull(hoverB);
        Assert.Contains("New", hoverB!.DisplayString);
        Assert.Equal(3, hoverB.Span.Length);
    }

    [Fact]
    public void GetSignatureHelp_InstanceMethodAndConstructor_OmitsReceiverFromParameters()
    {
        string code = Prelude + """
            public struct Builder : Constructor<int32, int32>
            {
                public value: int32;

                func Constructor.Init(this out&, start: int32, step: int32) -> ()
                {
                    let _ = step;
                    this.value = start;
                }

                public func AddPair(this mut&, a: int32, b: int32) -> int32
                {
                    let _ = a;
                    let _ = b;
                    return this.value;
                }
            }

            public func Test() -> int32
            {
                let mut b = new Builder(1, 2);
                return b.AddPair(10, 20);
            }
            """;

        var comp = Compilation.FromSource(code, "sig_recv.mh");
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;

        // Inside `b.AddPair(10, 20)` on first arg `10`
        var (m1Line, m1Col) = PosAfter(code, "b.AddPair(");
        var m1Sig = model.GetSignatureHelp(m1Line, m1Col + 1);
        Assert.NotNull(m1Sig);
        Assert.Contains("this:", m1Sig!.Signatures[0].Label);
        Assert.Equal(2, m1Sig.Signatures[0].Parameters.Count);
        Assert.StartsWith("a:", m1Sig.Signatures[0].Parameters[0].Label);
        Assert.StartsWith("b:", m1Sig.Signatures[0].Parameters[1].Label);
        Assert.Equal(0, m1Sig.ActiveParameter);

        // Inside `b.AddPair(10, 20)` on second arg `20`
        var (m2Line, m2Col) = PosAfter(code, "b.AddPair(10, ");
        var m2Sig = model.GetSignatureHelp(m2Line, m2Col + 1);
        Assert.NotNull(m2Sig);
        Assert.Equal(1, m2Sig!.ActiveParameter);

        // Inside `new Builder(1, 2)` on first arg `1`
        var (cLine, cCol) = PosAfter(code, "new Builder(");
        var cSig = model.GetSignatureHelp(cLine, cCol + 1);
        Assert.NotNull(cSig);
        Assert.Equal(2, cSig!.Signatures[0].Parameters.Count);
        Assert.StartsWith("start:", cSig.Signatures[0].Parameters[0].Label);
        Assert.Equal(0, cSig.ActiveParameter);
    }

    [Fact]
    public void GetCompletions_ExpressionContext_OrdersLocalsMethodsFunctionsNestedThenGlobalTypes()
    {
        string code = Prelude + """
            public func GlobalFn() -> () { }

            public struct GlobalType
            {
                public struct NestedType { }

                public func InstanceMethod(this&) -> ()
                {
                    let localVar: int32 = 1;
                    let _ = localVar;
                }
            }
            """;

        var comp = Compilation.FromSource(code, "comp_order.mh");
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;

        var (line, col) = PosAfter(code, "let _ = ");
        var items = model.GetCompletions(line, col + 1);
        int Idx(string label) => items.ToList().FindIndex(i => i.Label == label);

        int localIdx = Idx("localVar");
        int methodIdx = Idx("InstanceMethod");
        int globalFnIdx = Idx("GlobalFn");
        int nestedTypeIdx = Idx("NestedType");
        int globalTypeIdx = Idx("GlobalType");

        Assert.True(localIdx >= 0 && methodIdx >= 0 && globalFnIdx >= 0 && nestedTypeIdx >= 0 && globalTypeIdx >= 0,
            $"Missing items: local={localIdx}, method={methodIdx}, fn={globalFnIdx}, nested={nestedTypeIdx}, global={globalTypeIdx}");
        Assert.True(localIdx < methodIdx, $"Expected localVar ({localIdx}) before InstanceMethod ({methodIdx})");
        Assert.True(methodIdx < globalFnIdx, $"Expected InstanceMethod ({methodIdx}) before GlobalFn ({globalFnIdx})");
        Assert.True(globalFnIdx < nestedTypeIdx, $"Expected GlobalFn ({globalFnIdx}) before NestedType ({nestedTypeIdx})");
        Assert.True(nestedTypeIdx < globalTypeIdx, $"Expected NestedType ({nestedTypeIdx}) before GlobalType ({globalTypeIdx})");
    }

    [Fact]
    public void GetCompletions_AfterIncrementalBodyEdit_RetainsParametersAndLocals()
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"maho_inc_comp_{System.Guid.NewGuid():N}.mh");
        try
        {
            string v1 = Prelude + """
                public func TestInc(num: int32, flag: bool) -> int32
                {
                    let val: int32 = num;
                    if (flag)
                        return val;
                    return 0;
                }
                """;
            string v2 = v1.Replace("if (flag)", "if (n)");
            File.WriteAllText(path, v1);

            var comp1 = Compilation.FromReferences([path], []);
            Assert.False(comp1.HasErrors, string.Join("; ", comp1.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

            var overrides = new Dictionary<string, string>(StringComparer.Ordinal) { [path] = v2 };
            var comp2 = Compilation.FromReferences([path], [], cachedCompilation: comp1, sourceOverrides: overrides);
            var model2 = comp2.GetSemanticModel(comp2.SyntaxTrees[0])!;

            var (line, col) = PosAfter(v2, "if (");
            var items = model2.GetCompletions(line, col + 1);
            Assert.Contains(items, static i => i.Label == "num" && i.Kind == "variable");
            Assert.Contains(items, static i => i.Label == "val" && i.Kind == "variable");
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void GenericInstanceAndFunction_Hover_SubstitutesConcreteTypes()
    {
        string code = Prelude + """
            public struct Wrapper<T>
            {
                public value: T;

                public func Get(this&) -> T => this.value;
            }

            public func Identity<U>(item: U) -> U => item;

            public func Test(b: Wrapper<int32>) -> int32
            {
                let x = b.Get();
                return Identity(x);
            }
            """;

        var comp = Compilation.FromSource(code, "gen_hover.mh");
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;

        // Hover on `Get` in `b.Get()` -> substitutes T with int32
        var (getLine, getCol) = PosAfter(code, "b.");
        var getHover = model.GetHover(getLine, getCol + 1);
        Assert.NotNull(getHover);
        Assert.Contains("-> int32", getHover!.DisplayString);
        Assert.DoesNotContain("-> T", getHover.DisplayString);

        // Hover on `Identity` in `Identity(x)` -> substitutes U with int32
        var (idLine, idCol) = PosAfter(code, "return Id");
        var idHover = model.GetHover(idLine, idCol);
        Assert.NotNull(idHover);
        Assert.Contains("<int32>", idHover!.DisplayString);
        Assert.Contains("item: int32", idHover.DisplayString);
        Assert.Contains("-> int32", idHover.DisplayString);
        Assert.DoesNotContain("<U>", idHover.DisplayString);
    }

    [Fact]
    public void ExtensionIndexerRangeAndFunctionInvoke_Hover_SubstitutesConcreteTypes()
    {
        string code = Prelude + """
            public struct RangeFull;
            public struct MyRange<T> { public start: T; public end: T; }
            public struct MyRangeIter<T> { public cur: T; }
            public struct MyText;

            public extension<R> MyText : IndexerGetter<R, int32>
            {
                func IndexerGetter.Get(this&, index: R) -> int32 => 0;
            }

            public extension<T> MyRange<T>
            {
                public func Iterate(this&) -> MyRangeIter<T> => new MyRangeIter<T> { cur = this.start };
            }

            public func CallSites(t: MyText, r: MyRange<int32>, f: Function<int32, int32, bool>) -> int32
            {
                let _a = t[new RangeFull {}];
                let _it = r.Iterate();
                return f(1, true);
            }
            """;

        var comp = Compilation.FromSource(code, "ext_fn_hover.mh");
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;

        // 1. Extension-generic indexer `t[...]` substitutes R -> RangeFull
        var (idxLine, idxCol) = PosAfter(code, "let _a = t");
        var idxHover = model.GetHover(idxLine, idxCol);
        Assert.NotNull(idxHover);
        Assert.Contains("RangeFull", idxHover!.DisplayString);
        Assert.DoesNotContain("index: R)", idxHover.DisplayString);
        Assert.Contains("RangeFull", idxHover.QualifiedType ?? "");

        // 2. Extension-generic range method `r.Iterate()` substitutes T -> int32
        var (itLine, itCol) = PosAfter(code, "let _it = r.");
        var itHover = model.GetHover(itLine, itCol);
        Assert.NotNull(itHover);
        Assert.Contains("MyRangeIter<int32>", itHover!.DisplayString);
        Assert.DoesNotContain("<T>", itHover.DisplayString);

        // 3. `Function.Invoke` on `(` of `f(1, true)` substitutes TReturn & flattened TParams...
        var (fnLine, fnCol) = PosAfter(code, "return f");
        var fnHover = model.GetHover(fnLine, fnCol);
        Assert.NotNull(fnHover);
        Assert.Contains("int32", fnHover!.DisplayString);
        Assert.Contains("bool", fnHover.DisplayString);
        Assert.Contains("-> int32", fnHover.DisplayString);
        Assert.DoesNotContain("TReturn", fnHover.DisplayString);
        Assert.DoesNotContain("TParams", fnHover.DisplayString);
        Assert.DoesNotContain("(", fnHover.QualifiedType ?? "");
    }

    [Fact]
    public void PropertyBackingField_AndContextualFieldValue_HoverAndResolve()
    {
        string code = Prelude + """
            public struct Counter
            {
                public Auto: int32 { get; set; }

                public Clamped: int32
                {
                    get => field;
                    set
                    {
                        let r: int32 mut& = &mut field;
                        *r = value;
                    }
                }

                public EscapedLocal: int32
                {
                    get
                    {
                        let @field = 7;
                        return @field;
                    }
                }
            }
            """;

        var comp = Compilation.FromSource(code, "prop_field_value.mh");
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var ctx = comp.Context!;

        var autoProp = ctx.PropertySymbols.First(static p => p.Name.Text == "Auto");
        Assert.True(autoProp.HasBacking);
        Assert.NotNull(autoProp.BackingField);
        Assert.Equal("<field:Auto>", ctx.GetFieldSymbol(autoProp.BackingField!.Value)!.Name.Text);

        var clampedProp = ctx.PropertySymbols.First(static p => p.Name.Text == "Clamped");
        Assert.True(clampedProp.HasBacking);
        Assert.NotNull(clampedProp.BackingField);
        Assert.Equal("<field:Clamped>", ctx.GetFieldSymbol(clampedProp.BackingField!.Value)!.Name.Text);
        Assert.NotNull(clampedProp.SetterValueParameter);

        var escapedProp = ctx.PropertySymbols.First(static p => p.Name.Text == "EscapedLocal");
        Assert.False(escapedProp.HasBacking);
        Assert.Null(escapedProp.BackingField);

        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;

        // Hover on `field` inside `get => field;` -> `(field)`
        var (getFieldL, getFieldC) = PosAfter(code, "get => fi");
        var getFieldHover = model.GetHover(getFieldL, getFieldC);
        Assert.NotNull(getFieldHover);
        Assert.StartsWith("(field) ", getFieldHover!.DisplayString);
        Assert.Contains("int32", getFieldHover.DisplayString);

        // Hover on `field` inside `&mut field;` -> `(field)`
        var (mutFieldL, mutFieldC) = PosAfter(code, "&mut fi");
        var mutFieldHover = model.GetHover(mutFieldL, mutFieldC);
        Assert.NotNull(mutFieldHover);
        Assert.StartsWith("(field) ", mutFieldHover!.DisplayString);

        // Hover on `value` inside `*r = value;` -> `(parameter)`
        var (valL, valC) = PosAfter(code, "*r = va");
        var valHover = model.GetHover(valL, valC);
        Assert.NotNull(valHover);
        Assert.StartsWith("(parameter) value: int32", valHover!.DisplayString);

        // Hover on escaped `@field` inside `return @field;` -> `(local)`
        var (shL, shC) = PosAfter(code, "return @fi");
        var shHover = model.GetHover(shL, shC);
        Assert.NotNull(shHover);
        Assert.StartsWith("(local) field: int32", shHover!.DisplayString);

        // Unescaped shadowing `let field = 7;` inside a property accessor is rejected with MH2021
        var shadowBad = Compilation.FromSource(Prelude + """
            public struct BadShadow
            {
                public X: int32
                {
                    get
                    {
                        let field = 7;
                        return field;
                    }
                }
            }
            """, "bad_shadow_field.mh");
        Assert.Contains(shadowBad.Diagnostics, static d => d.Code == "MH2021");

        // Trait property using contextual `field` reports MH2020
        var bad = Compilation.FromSource(Prelude + """
            public trait Bad
            {
                X: int32 { get => field; }
            }
            """, "bad_prop_field.mh");
        Assert.Contains(bad.Diagnostics, static d => d.Code == "MH2020");
    }
}
