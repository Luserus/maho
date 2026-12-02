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
    public void GetDocumentSymbols_IncompleteDeclarations_NeverEmitBlankNames()
    {
        string code = """
            public struct ValidStruct
            {
                public int32 OK;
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
        var validStruct = Assert.Single(symbols, s => s.Name == "ValidStruct");
        Assert.Contains(validStruct.Children!, c => c.Name == "OK");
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
        Assert.Equal("(local) Source::int32 positiveCount", immutHover!.DisplayString);

        var (mutLine, mutCol) = PosOf("mutCount = 2");
        var mutHover = model.GetHover(mutLine, mutCol);
        Assert.NotNull(mutHover);
        Assert.Equal("(local) mut Source::int32 mutCount", mutHover!.DisplayString);

        var (paramLine, paramCol) = PosOf("return n;");
        var paramHover = model.GetHover(paramLine, paramCol + "return ".Length);
        Assert.NotNull(paramHover);
        Assert.Equal("(parameter) Source::int32 n", paramHover!.DisplayString);

        var (fnLine, fnCol) = PosOf("DoubleIt(positiveCount");
        var fnHover = model.GetHover(fnLine, fnCol);
        Assert.NotNull(fnHover);
        Assert.Equal("func Source::DoubleIt(Source::int32 n) -> Source::int32", fnHover!.DisplayString);
        Assert.Equal("Source::Function<Source::int32, Source::int32>", fnHover.QualifiedType);

        var (closureLine, closureCol) = PosOf("closureFn(");
        var closureHover = model.GetHover(closureLine, closureCol);
        Assert.NotNull(closureHover);
        Assert.Equal("(local) func(Source::int32) -> Source::int32 closureFn", closureHover!.DisplayString);
        Assert.Equal("Source::Function<Source::int32, Source::int32>", closureHover.QualifiedType);

        var (capLine, capCol) = PosOf("captureFn(");
        var capHover = model.GetHover(capLine, capCol);
        Assert.NotNull(capHover);
        Assert.DoesNotContain("__Closure_", capHover!.DisplayString);
        Assert.Contains("(local) closure(Source::int32) -> Source::int32", capHover.DisplayString);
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
        Assert.Contains("Source::Box.Arrow", hoverArrow!.DisplayString);
        Assert.Contains("Source::Delegate<", hoverArrow.QualifiedType);

        var hoverMember = model.GetHover(arrowLine, dashCol + 2);
        Assert.NotNull(hoverMember);
        Assert.Equal("func Source::Point.GetX(this&) -> Source::int32", hoverMember!.DisplayString);
        Assert.Equal("Source::Delegate<Source::int32, Source::Reference<Source::Point>>", hoverMember.QualifiedType);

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
        Assert.Equal("(variant) Source::Optional.Some", someHover?.DisplayString);

        var (noneLine, noneCol) = PosOf("None =>");
        var noneDef = model.FindDefinition(noneLine, noneCol);
        Assert.NotNull(noneDef);
        Assert.Equal("None", noneDef!.SymbolName);

        var (patNodeLine, patNodeCol) = PosOf("Some(node)", "Some(".Length);
        var patNodeHover = model.GetHover(patNodeLine, patNodeCol);
        Assert.NotNull(patNodeHover);
        Assert.Equal("(local) Source::Box<Source::ListNode<T>> node", patNodeHover!.DisplayString);

        var (useNodeLine, useNodeCol) = PosOf("Some(node) => node->value", "Some(node) => ".Length);
        var useNodeHover = model.GetHover(useNodeLine, useNodeCol);
        Assert.NotNull(useNodeHover);
        Assert.Equal("(local) Source::Box<Source::ListNode<T>> node", useNodeHover!.DisplayString);

        var useNodeDef = model.FindDefinition(useNodeLine, useNodeCol);
        Assert.NotNull(useNodeDef);
        Assert.Equal(patNodeLine, useNodeDef!.SelectionSpan.StartLocation.Line);

        var (valLine, valCol) = PosOf("Some(node) => node->value", "Some(node) => node->".Length);
        var valHover = model.GetHover(valLine, valCol);
        Assert.NotNull(valHover);
        Assert.Equal("(field) T Source::ListNode.value", valHover!.DisplayString);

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
                [IntrinsicType("Optional")] public enum Optional<T> where T : Sized { Some(T value), None; }
            }

            using Std;

            namespace Math
            {
                public func Process(int32? maybe, int32[]& items) -> int32?
                {
                    int32 i = 0;
                    int32? optCopy = maybe;
                    int32[]& slCopy = items;
                    int32[3] arrCopy = [1, 2, 3];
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

        var (iLine, iCol) = PosOf("i = 0");
        var iHover = model.GetHover(iLine, iCol);
        Assert.NotNull(iHover);
        Assert.Equal("(local) MyMod::Std.int32 i", iHover!.DisplayString);

        var (optLine, optCol) = PosOf("optCopy = maybe");
        var optHover = model.GetHover(optLine, optCol);
        Assert.NotNull(optHover);
        Assert.Equal("(local) MyMod::Std.Optional<MyMod::Std.int32> optCopy", optHover!.DisplayString);

        var (slLine, slCol) = PosOf("slCopy = items");
        var slHover = model.GetHover(slLine, slCol);
        Assert.NotNull(slHover);
        Assert.Equal("(local) MyMod::Std.Reference<MyMod::Std.Slice<MyMod::Std.int32>> slCopy", slHover!.DisplayString);

        var (arrLine, arrCol) = PosOf("arrCopy = [1");
        var arrHover = model.GetHover(arrLine, arrCol);
        Assert.NotNull(arrHover);
        Assert.Equal("(local) MyMod::Std.Array<MyMod::Std.int32, 3> arrCopy", arrHover!.DisplayString);

        var (fnLine, fnCol) = PosOf("Process(");
        var fnHover = model.GetHover(fnLine, fnCol);
        Assert.NotNull(fnHover);
        Assert.Equal(
            "func MyMod::Math.Process(MyMod::Std.Optional<MyMod::Std.int32> maybe, MyMod::Std.Reference<MyMod::Std.Slice<MyMod::Std.int32>> items) -> MyMod::Std.Optional<MyMod::Std.int32>",
            fnHover!.DisplayString);
        Assert.Equal(
            "MyMod::Std.Function<MyMod::Std.Optional<MyMod::Std.int32>, MyMod::Std.Optional<MyMod::Std.int32>, MyMod::Std.Reference<MyMod::Std.Slice<MyMod::Std.int32>>>",
            fnHover.QualifiedType);
    }

    [Fact]
    public void GetSemanticTokens_SeparatesControlFlowAndContextualKeywordsFromDeclAndLiteralKeywords()
    {
        string source = CompilerTestBed.FullPrelude + """
            public struct Item where int32 : Sized
            {
                public int32 val;
                public func Check(this&, Bool flag) -> int32
                {
                    int32[] xs = [];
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
    public void GetCompletions_MemberAccess_ExcludesPrivateAndExplicitInterfaceMembers()
    {
        string code = CompilerTestBed.FullPrelude + """
            public interface Adder
            {
                func Add(this&, int32 other) -> int32;
            }

            public struct Secret : Adder
            {
                private int32 hidden;
                public int32 visible;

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

                func Adder.Add(this&, int32 other) -> int32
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

            public func Outside(Secret sVal, Secret& sRef, Box<Secret> b) -> int32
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
        Assert.Contains(sItems, c => c.Label == "visible" && c.Kind == "field");
        Assert.Contains(sItems, c => c.Label == "Show" && c.Kind == "method");
        Assert.Contains(sItems, c => c.Label == "Extra" && c.Kind == "method");
        Assert.DoesNotContain(sItems, c => c.Label == "hidden");
        Assert.DoesNotContain(sItems, c => c.Label == "Hide");
        Assert.DoesNotContain(sItems, c => c.Label == "Make");
        Assert.DoesNotContain(sItems, c => c.Label == "Add");

        var (refDotLine, refDotCol) = PosAfter(code, "let rDot = sRef.");
        var refDotItems = model.GetCompletions(refDotLine, refDotCol);
        Assert.Contains(refDotItems, c => c.Label == "raw" && c.Kind == "field");
        Assert.Contains(refDotItems, c => c.Label == "metadata" && c.Kind == "field");
        Assert.DoesNotContain(refDotItems, c => c.Label == "Add");

        var (refArrLine, refArrCol) = PosAfter(code, "let rArrow = sRef->");
        var refArrItems = model.GetCompletions(refArrLine, refArrCol);
        Assert.Contains(refArrItems, c => c.Label == "visible" && c.Kind == "field");
        Assert.Contains(refArrItems, c => c.Label == "Show" && c.Kind == "method");
        Assert.DoesNotContain(refArrItems, c => c.Label == "hidden");
        Assert.DoesNotContain(refArrItems, c => c.Label == "Add");

        var (selfLine, selfCol) = PosAfter(code, "return this->hidden");
        var selfItems = model.GetCompletions(selfLine, selfCol - "hidden".Length);
        Assert.Contains(selfItems, c => c.Label == "hidden" && c.Kind == "field");
        Assert.Contains(selfItems, c => c.Label == "Hide" && c.Kind == "method");

        var (ifaceLine, ifaceCol) = PosAfter(code, "<Secret as Adder>.");
        var ifaceItems = model.GetCompletions(ifaceLine, ifaceCol);
        Assert.Contains(ifaceItems, c => c.Label == "Add" && c.Kind == "method");

        var (arrowLine, arrowCol) = PosAfter(code, "let p = b->");
        var arrowItems = model.GetCompletions(arrowLine, arrowCol);
        Assert.Contains(arrowItems, c => c.Label == "visible" && c.Kind == "field");
        Assert.Contains(arrowItems, c => c.Label == "Show" && c.Kind == "method");
        Assert.DoesNotContain(arrowItems, c => c.Label == "hidden");
        Assert.DoesNotContain(arrowItems, c => c.Label == "Add");
        Assert.DoesNotContain(arrowItems, c => c.Label == "Drop");
    }

    [Fact]
    public void GetCompletions_StaticTypeAndTypePosition_RespectsVisibility()
    {
        string code = CompilerTestBed.FullPrelude + """
            public enum Color
            {
                Red,
                Green(int32)
            }

            public struct Counter
            {
                private static int32 secretCount = 0;
                public int32 val;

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
        Assert.Contains(counterItems, c => c.Label == "Zero" && c.Kind == "method");
        Assert.DoesNotContain(counterItems, c => c.Label == "secretCount");
        Assert.DoesNotContain(counterItems, c => c.Label == "val");

        var (eLine, eCol) = PosAfter(code, "let e = Color.");
        var colorItems = model.GetCompletions(eLine, eCol);
        Assert.Contains(colorItems, c => c.Label == "Red" && c.Kind == "enumMember");
        Assert.Contains(colorItems, c => c.Label == "Green" && c.Kind == "enumMember");

        var (retLine, retCol) = PosAfter(code, "func RetType() -> ");
        var retItems = model.GetCompletions(retLine, retCol);
        Assert.Contains(retItems, c => c.Label == "Counter" && c.Kind == "struct");
        Assert.Contains(retItems, c => c.Label == "Color" && c.Kind == "enum");
        Assert.DoesNotContain(retItems, c => c.Label == "Zero");
    }

    [Fact]
    public void GetCompletions_CrossModuleVisibility_HidesInternalAndPrivateMembers()
    {
        var modA = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface NumberAdd
            {
                func Add(this&, int32 rhs) -> int32;
            }

            internal struct HiddenInternal
            {
                public int32 v;
            }

            public struct PublicWidget : NumberAdd
            {
                public int32 ok;
                internal int32 modOnly;
                private int32 secret;

                public func PublicOp(this&) -> int32 { return this->ok; }
                internal func InternalOp(this&) -> int32 { return this->modOnly; }
                private func PrivateOp(this&) -> int32 { return this->secret; }
                func NumberAdd.Add(this&, int32 rhs) -> int32 { return this->ok; }
            }

            public extension int32 : NumberAdd
            {
                func NumberAdd.Add(this&, int32 rhs) -> int32 { return rhs; }
            }
            """,
            "ModA.mh",
            new CompilationOptions { ModuleName = "ModA" });

        Assert.False(modA.HasErrors);

        string modBSource = """
            public func UseModA(PublicWidget w, int32 n) -> int32
            {
                int32 a = w.;
                int32 b = n.;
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

        var (wLine, wCol) = PosAfter(modBSource, "int32 a = w.");
        var wItems = modelB.GetCompletions(wLine, wCol);
        Assert.Contains(wItems, c => c.Label == "ok" && c.Kind == "field");
        Assert.Contains(wItems, c => c.Label == "PublicOp" && c.Kind == "method");
        Assert.DoesNotContain(wItems, c => c.Label == "modOnly");
        Assert.DoesNotContain(wItems, c => c.Label == "secret");
        Assert.DoesNotContain(wItems, c => c.Label == "InternalOp");
        Assert.DoesNotContain(wItems, c => c.Label == "PrivateOp");
        Assert.DoesNotContain(wItems, c => c.Label == "Add");

        var (nLine, nCol) = PosAfter(modBSource, "int32 b = n.");
        var nItems = modelB.GetCompletions(nLine, nCol);
        Assert.DoesNotContain(nItems, c => c.Label == "Add");

        var (tLine, tCol) = PosAfter(modBSource, "func RetWidget() -> ");
        var tItems = modelB.GetCompletions(tLine, tCol);
        Assert.Contains(tItems, c => c.Label == "PublicWidget");
        Assert.DoesNotContain(tItems, c => c.Label == "HiddenInternal");
    }

    [Fact]
    public void GetCompletions_SuggestsLocalVariables_BeforeIdentifierStatementsAndInTopLevel()
    {
        string code = CompilerTestBed.FullPrelude + """
            public struct Acc { public func Step(this) -> () {} }

            public func Compute(int32 paramVal) -> int32
            {
                int32 localOne = 10;
                Acc helper = new Acc {};
                lo
                helper.Step();
                mut int32 localTwo = 20;
                loc
                localTwo = 30;
                int32 inInit = localOne;
                return localOne;
            }
            """;

        var comp = Compilation.FromSource(code, "local_comp.mh");
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;

        var (l1, c1) = PosAfter(code, "    lo");
        var items1 = model.GetCompletions(l1, c1);
        Assert.Contains(items1, c => c.Label == "localOne" && c.Kind == "variable");
        Assert.Contains(items1, c => c.Label == "helper" && c.Kind == "variable");
        Assert.Contains(items1, c => c.Label == "paramVal" && c.Kind == "variable");
        Assert.DoesNotContain(items1, c => c.Label == "localTwo");

        var (l2, c2) = PosAfter(code, "    loc");
        var items2 = model.GetCompletions(l2, c2);
        Assert.Contains(items2, c => c.Label == "localOne" && c.Kind == "variable");
        Assert.Contains(items2, c => c.Label == "localTwo" && c.Kind == "variable");

        // Top-level statements file (#pragma toplevel enable)
        string topCode = "#pragma toplevel enable;\n" + CompilerTestBed.FullPrelude + """
            int32 topAlpha = 5;
            top
            """;
        var topComp = Compilation.FromSource(topCode, "toplevel_comp.mh");
        var topModel = topComp.GetSemanticModel(topComp.SyntaxTrees[0])!;
        var (tl, tc) = PosAfter(topCode, "\ntop");
        var topItems = topModel.GetCompletions(tl, tc);
        Assert.Contains(topItems, c => c.Label == "topAlpha" && c.Kind == "variable");
    }

    [Fact]
    public void EmbeddedReturnInIfElse_AndReturnKeywordHoverBehavior()
    {
        string code = CompilerTestBed.FullPrelude + """
            public func EmbeddedIfReturn(bool cond, int32 x) -> int32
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

            public func UnitReturn(bool cond) -> ()
            {
                if (cond)
                    return;
                return;
            }
            """;

        var comp = Compilation.FromSource(code, "embedded_ret.mh");
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(d => $"{d.Code} L{d.Span.StartLocation.Line}: {d.Message}")));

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

        // Hovering over `return` in bare `return;` should still show `()` (both embedded and direct)
        foreach (string snippet in new[] { "        return;", "    return;" })
        {
            var (uLine, uCol) = PosOnReturn(code, snippet);
            var uHover = model.GetHover(uLine, uCol);
            Assert.NotNull(uHover);
            Assert.Equal("()", uHover!.DisplayString);
        }
    }

    [Fact]
    public void MultiHopMemberCompletionAndTypeTokens_WorkBeforeTypeIdentifierDeclarations()
    {
        string commonHeader = CompilerTestBed.FullPrelude + """
            public struct Bag<T>
            {
                public T item;
                public int32 size;
                public func Count(this&) -> int32 { return this->size; }
            }

            public struct PairBox<K, V>
            {
                public Bag<K> entries;
            }
            """;

        // 1. Multiline `map.entries.\n int32 cnt = 0;` AND single-line `map.entries. int32 cnt = 0;`
        foreach (string incompleteLine in new[]
        {
            "    map.entries.\n    int32 cnt = 0;",
            "    map.entries. int32 cnt = 0;"
        })
        {
            string src = commonHeader + $$"""
                public func Test(PairBox<int32, int32> paramBox) -> int32
                {
                    mut PairBox<int32, int32> map = paramBox;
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

            // Generic arg `int32` in `mut PairBox<int32, int32> map` must remain `struct` (not `variable`)
            var tokens = model.GetSemanticTokens();
            string Slice(Maho.Tooling.SemanticTokenInfo t) =>
                tree.SourceText.ToString(new Maho.Text.TextSpan(
                    tree.SourceText.Lines[t.Line - 1].Start + t.Column - 1,
                    t.Length));
            var declLine = PosAfter(src, "mut PairBox<").Line;
            Assert.Contains(tokens, t => t.Line == declLine && Slice(t) == "int32" && t.TokenType == "struct");
            Assert.DoesNotContain(tokens, t => t.Line == declLine && Slice(t) == "int32" && t.TokenType == "variable");
        }

        // 2. Speculative `map.entries\n int32 cnt = 0;` preserves definition & hover on `map` and `entries`
        string hoverSrc = commonHeader + """
            public func TestHover(PairBox<int32, int32> paramBox) -> int32
            {
                mut PairBox<int32, int32> map = paramBox;
                map.entries
                int32 cnt = 0;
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
        string code = CompilerTestBed.FullPrelude + """
            public interface Printable
            {
                func Format(this&) -> int32;
            }

            public struct Table<K, V = int32> where K : Sized where V : Sized, Copy<V>
            {
                public K key;
                public V val;

                public func Merge<U>(this&, U item) -> int32 where U : Printable
                {
                    return 0;
                }
            }

            public extension<K, V> Table<K, V> where K : Printable where V : Sized, Copy<V>
            {
                public func Tag(this&) -> int32 { return 1; }
            }

            using IntTable<K> where K : Sized = Table<K, int32>;

            public func Compare<T>(T value) -> int32 where T : Printable
            {
                return value.Format();
            }
            """;

        var comp = Compilation.FromSource(code, "generic_hover.mh");
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(d => $"{d.Code} L{d.Span.StartLocation.Line}: {d.Message}")));
        var model = comp.GetSemanticModel(comp.SyntaxTrees[0])!;

        var (stL, stC) = PosAfter(code, "struct Tab");
        var stHover = model.GetHover(stL, stC);
        Assert.NotNull(stHover);
        Assert.Equal("struct Generic_hover::Table<K, V = Generic_hover::int32> where K : Generic_hover::Sized where V : Generic_hover::Sized, Generic_hover::Copy<V>", stHover!.DisplayString);

        var (mL, mC) = PosAfter(code, "func Mer");
        var mHover = model.GetHover(mL, mC);
        Assert.NotNull(mHover);
        Assert.Equal("func Generic_hover::Table.Merge<U>(this&, U item) -> Generic_hover::int32 where U : Generic_hover::Printable", mHover!.DisplayString);

        var (extL, extC) = PosAfter(code, "extension<K, V> Table<K, V>");
        var extHover = model.GetHover(extL, extC - "<K, V> Table<K, V>".Length - 1);
        Assert.NotNull(extHover);
        Assert.Equal("extension<K, V> Generic_hover::Table<K, V> where K : Generic_hover::Printable where V : Generic_hover::Sized, Generic_hover::Copy<V>", extHover!.DisplayString);

        var (alL, alC) = PosAfter(code, "using IntTab");
        var alHover = model.GetHover(alL, alC);
        Assert.NotNull(alHover);
        Assert.Equal("alias Generic_hover::IntTable<K> where K : Generic_hover::Sized = Generic_hover::Table<K, Generic_hover::int32>", alHover!.DisplayString);

        var (fnL, fnC) = PosAfter(code, "func Comp");
        var fnHover = model.GetHover(fnL, fnC);
        Assert.NotNull(fnHover);
        Assert.Equal("func Generic_hover::Compare<T>(T value) -> Generic_hover::int32 where T : Generic_hover::Printable", fnHover!.DisplayString);

        var (tpL, tpC) = PosAfter(code, "Compare<");
        var tpHover = model.GetHover(tpL, tpC);
        Assert.NotNull(tpHover);
        Assert.Equal("(type parameter) T where T : Generic_hover::Printable", tpHover!.DisplayString);
    }
}
