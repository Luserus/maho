using Maho.Syntax;
using Maho.Text;
using Maho.Tooling;
using Miryo.Build;

namespace Maho.Tests;

public sealed class SemanticTokensTests
{
    private static string GetIntegrationDemoProjectPath() =>
        TestWorkspaceHelper.GetFile("IntegrationDemo", "IntegrationDemo.mhpr");

    private static Compilation CompileIntegrationDemo()
    {
        var project = MiryoBuildSystem.LoadProject(GetIntegrationDemoProjectPath());
        var options = new CompilationOptions
        {
            EntryFile = project.EntryFile,
            ImplicitTopLevel = project.ImplicitTopLevel,
            RootDirectory = project.ProjectDirectory,
            ReferencedProjects = [.. project.ProjectsReferenced],
            GlobalAliases = new Dictionary<string, string>((Dictionary<string, string>)project.GlobalAliases),
            ProjectFilePath = project.ProjectFilePath
        };
        return MahoCompiler.AnalyzeFiles(project.SourceFiles, project.ProjectDirectory, options);
    }

    private static (int Line, int Column) FindPosition(string text, string marker, int offsetWithinMarker = 0)
    {
        int idx = text.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(idx >= 0, $"Marker '{marker}' not found in source text.");
        int target = idx + offsetWithinMarker;
        int line = 1;
        int col = 1;
        for (int i = 0; i < target; i++)
        {
            if (text[i] == '\n')
            {
                line++;
                col = 1;
            }
            else
            {
                col++;
            }
        }
        return (line, col);
    }

    private static void AssertNonOverlappingSingleLineTokens(SyntaxTree tree, IReadOnlyList<SemanticTokenInfo> tokens)
    {
        var text = tree.SourceText;
        for (int i = 0; i < tokens.Count; i++)
        {
            var cur = tokens[i];
            Assert.True(cur.Line >= 1, $"Invalid line in {tree.FilePath}: {cur}");
            Assert.True(cur.Column >= 1, $"Invalid column in {tree.FilePath}: {cur}");
            Assert.True(cur.Length > 0, $"Non-positive length in {tree.FilePath}: {cur}");

            var lineObj = text.Lines[cur.Line - 1];
            Assert.True(
                cur.Column - 1 + cur.Length <= lineObj.Length,
                $"Token exceeds single line bounds in {tree.FilePath}: {cur} (line length {lineObj.Length})");

            if (i > 0)
            {
                var prev = tokens[i - 1];
                bool strictlyAfter = prev.Line < cur.Line ||
                    (prev.Line == cur.Line && prev.Column + prev.Length <= cur.Column);
                Assert.True(strictlyAfter, $"Overlapping/out-of-order tokens in {tree.FilePath}: prev={prev}, cur={cur}");
            }
        }
    }

    [Fact]
    public void IntegrationDemo_AllFiles_ProduceStrictNonOverlappingSingleLineTokens()
    {
        Compilation compilation = CompileIntegrationDemo();

        foreach (SyntaxTree tree in compilation.SyntaxTrees)
        {
            SemanticModel? model = compilation.GetSemanticModel(tree);
            Assert.NotNull(model);

            var tokens = model!.GetSemanticTokens();
            Assert.NotEmpty(tokens);
            AssertNonOverlappingSingleLineTokens(tree, tokens);
        }
    }

    [Fact]
    public void Classifier_EmitsAccurateKindsModifiersMacroEscapesCommentsAndPatterns()
    {
        string userCode = """
            namespace Demo.Syntax;

            using Std;

            public attribute Tag;

            public macro $twice
            {
                ($x: expr) => $x + $x;
            }

            public enum Color
            {
                Rgb(r: int32, g: int32, b: int32),
                None
            }

            /// Documented point struct.
            [Tag]
            public struct Box<T>
            {
                public Value: T;

                public static func Make(item: T) -> Box<T>
                {
                    return new Box<T> { Value = item };
                }
            }

            /* first comment line
               second comment line */
            public func Run(c: Color) -> int32
            {
                let ans: int32 = $twice(21);
                let greeting: string = "hi\n\"maho\"";
                return match (c)
                {
                    Color.Rgb(r, g, b) => ans + r,
                    Color.None => 0
                };
            }
            """;

        string source = CompilerTestBed.FullPrelude + "\n" + userCode;
        var compilation = Compilation.FromSource(source, "sample.mh");
        var tree = compilation.GetSyntaxTree("sample.mh")!;
        var model = compilation.GetSemanticModel(tree)!;
        var tokens = model.GetSemanticTokens();

        AssertNonOverlappingSingleLineTokens(tree, tokens);

        string Slice(SemanticTokenInfo t) =>
            tree.SourceText.ToString(new TextSpan(
                tree.SourceText.Lines[t.Line - 1].Start + t.Column - 1,
                t.Length));

        // Namespace + using
        Assert.Contains(tokens, t => t.TokenType == "namespace" && Slice(t) == "Demo");
        Assert.Contains(tokens, t => t.TokenType == "namespace" && Slice(t) == "Syntax");

        // Attribute decorator
        Assert.Contains(tokens, t => t.TokenType == "decorator" && Slice(t) == "Tag");

        // Macro declaration & invocation
        Assert.Contains(tokens, t => t.TokenType == "macro" && Slice(t) == "$twice");

        // Enum & variants + pattern bindings
        Assert.Contains(tokens, t => t.TokenType == "enum" && Slice(t) == "Color" && (t.Modifiers?.Contains("declaration") ?? false));
        Assert.Contains(tokens, t => t.TokenType == "enumMember" && Slice(t) == "Rgb");
        Assert.Contains(tokens, t => t.TokenType == "enumMember" && Slice(t) == "None");

        // Generic struct, type parameter, static method
        Assert.Contains(tokens, t => t.TokenType == "struct" && Slice(t) == "Box" && (t.Modifiers?.Contains("declaration") ?? false));
        Assert.Contains(tokens, t => t.TokenType == "typeParameter" && Slice(t) == "T");
        Assert.Contains(tokens, t => t.TokenType == "method" && Slice(t) == "Make" && (t.Modifiers?.Contains("static") ?? false));

        // Escapes inside string + numbers + operators
        Assert.Contains(tokens, t => t.TokenType == "escapeSequence" && Slice(t) == "\\n");
        Assert.Contains(tokens, t => t.TokenType == "string" && Slice(t).Contains("hi"));
        Assert.Contains(tokens, t => t.TokenType == "number" && Slice(t) == "21");
        Assert.Contains(tokens, t => t.TokenType == "operator" && Slice(t) == "+");

        // Doc comment modifier & multiline comment splitting
        Assert.Contains(tokens, t =>
            t.TokenType == "comment" &&
            Slice(t).Contains("Documented point struct") &&
            (t.Modifiers?.Contains("documentation") ?? false));
        Assert.Contains(tokens, t => t.TokenType == "comment" && Slice(t).Contains("first comment line"));
        Assert.Contains(tokens, t => t.TokenType == "comment" && Slice(t).Contains("second comment line"));
    }

    [Fact]
    public void IntegrationDemo_TurbofishTypeArgument_HighlightsAndResolvesDefinition()
    {
        Compilation compilation = CompileIntegrationDemo();
        SyntaxTree mainTree = compilation.SyntaxTrees.First(t => t.FilePath.EndsWith("Main.mh", StringComparison.Ordinal));
        SemanticModel model = compilation.GetSemanticModel(mainTree)!;
        string mainText = mainTree.SourceText.ToString();

        // LinkedList::<Int32>.Empty();
        var (line, col) = FindPosition(mainText, "::<Int32>", offsetWithinMarker: 3);
        var tokens = model.GetSemanticTokens();
        Assert.Contains(tokens, t => t.Line == line && t.Column == col && t.Length == 5 && t.TokenType == "struct");

        var def = model.FindDefinition(line, col);
        Assert.NotNull(def);
        Assert.Equal("Int32", def!.SymbolName);

        // Free function call turbofish: CombinedArea::<Rect, Square>(&r, &s);
        var (rectLine, rectCol) = FindPosition(mainText, "::<Rect, Square>", offsetWithinMarker: 3);
        var (sqLine, sqCol) = FindPosition(mainText, "::<Rect, Square>", offsetWithinMarker: 9);
        Assert.Contains(tokens, t => t.Line == rectLine && t.Column == rectCol && t.Length == 4 && t.TokenType == "struct");
        Assert.Contains(tokens, t => t.Line == sqLine && t.Column == sqCol && t.Length == 6 && t.TokenType == "struct");

        var rectDef = model.FindDefinition(rectLine, rectCol);
        Assert.NotNull(rectDef);
        Assert.Equal("Rect", rectDef!.SymbolName);
    }

    [Fact]
    public void StdCore_ParameterTypeDefinition_ResolvesToTypeNotContainingFunction()
    {
        string stdCorePath = Path.Combine(
            Path.GetDirectoryName(Path.GetDirectoryName(GetIntegrationDemoProjectPath())!)!,
            "Std.Core.mh");

        var compilation = MahoCompiler.AnalyzeFiles([stdCorePath], Path.GetDirectoryName(stdCorePath));
        var tree = compilation.GetSyntaxTree(stdCorePath)!;
        var model = compilation.GetSemanticModel(tree)!;

        // public func Deallocate(this&, ptr: Struct*, size: NUInt, alignment: NUInt) -> ()
        string[] lines = tree.SourceText.ToString().Split('\n');
        int freeLine = Array.FindIndex(lines, l => l.Contains("public func Deallocate(this&, ptr: Struct*")) + 1;
        Assert.True(freeLine > 0);
        int valTypeStartCol = lines[freeLine - 1].IndexOf("Struct", StringComparison.Ordinal) + 1;
        int nuintCol = lines[freeLine - 1].IndexOf("NUInt", StringComparison.Ordinal) + 1;

        var defStart = model.FindDefinition(freeLine, valTypeStartCol);
        var defMid = model.FindDefinition(freeLine, valTypeStartCol + 2);
        var defNuint = model.FindDefinition(freeLine, nuintCol);

        Assert.NotNull(defStart);
        Assert.NotNull(defMid);
        Assert.NotNull(defNuint);
        Assert.Equal("Struct", defStart!.SymbolName);
        Assert.Equal("Struct", defMid!.SymbolName);
        Assert.Equal("NUInt", defNuint!.SymbolName);
    }

    [Fact]
    public void Classifier_BrokenSyntax_HighlightsRecoveryLinesViaTokenFallback()
    {
        string source = CompilerTestBed.FullPrelude + """
            func Broken(
            {
                match (0)
                {
                    case MissingArrow: 1;
                }
            }

            // trailing comment
            let validNum: int32 = 12345;
            """;

        var compilation = Compilation.FromSource(source, "broken.mh");
        var tree = compilation.GetSyntaxTree("broken.mh")!;
        var tokens = compilation.GetSemanticModel(tree)!.GetSemanticTokens();

        AssertNonOverlappingSingleLineTokens(tree, tokens);
        string Slice(SemanticTokenInfo t) =>
            tree.SourceText.ToString(new TextSpan(
                tree.SourceText.Lines[t.Line - 1].Start + t.Column - 1,
                t.Length));

        Assert.Contains(tokens, t => t.TokenType == "comment" && Slice(t).Contains("trailing comment"));
        Assert.Contains(tokens, t => t.TokenType == "number" && Slice(t) == "12345");
    }

    [Fact]
    public void IntegrationDemo_MacroInvocation_SupportsDefinitionHoverAndDocumentSymbols()
    {
        Compilation compilation = CompileIntegrationDemo();
        SyntaxTree mainTree = compilation.SyntaxTrees.First(t => t.FilePath.EndsWith("Main.mh", StringComparison.Ordinal));
        SemanticModel model = compilation.GetSemanticModel(mainTree)!;

        string mainText = mainTree.SourceText.ToString();
        var (line, col) = FindPosition(mainText, "$sq(");

        DefinitionLocation? def = model.FindDefinition(line, col);
        Assert.NotNull(def);
        Assert.EndsWith("Macros.mh", def!.FilePath, StringComparison.Ordinal);

        HoverInfo? hover = model.GetHover(line, col);
        Assert.NotNull(hover);
        Assert.Contains("sq", hover!.DisplayString, StringComparison.OrdinalIgnoreCase);

        var symbols = model.GetDocumentSymbols();
        Assert.NotEmpty(symbols);
    }

    [Fact]
    public void FromFiles_SourceOverrides_AppliesInMemoryEditsWithoutTouchingDiskAndResetsWhenCleared()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "maho_override_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            string preludePath = Path.Combine(tempDir, "Prelude.mh");
            string fileA = Path.Combine(tempDir, "A.mh");
            string fileB = Path.Combine(tempDir, "B.mh");
            string validA = """
                public func AddOne(x: int32) -> int32 { return x; }
                """;
            string validB = """
                public func Call() -> int32 { return AddOne(5); }
                """;
            File.WriteAllText(preludePath, CompilerTestBed.FullPrelude);
            File.WriteAllText(fileA, validA);
            File.WriteAllText(fileB, validB);

            var comp1 = MahoCompiler.AnalyzeFiles([preludePath, fileA, fileB]);
            Assert.False(comp1.HasErrors, string.Join("\n", comp1.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
            Assert.False(comp1.GetSyntaxTree(fileA)!.IsInMemoryOverride);
            Assert.False(comp1.GetSyntaxTree(fileB)!.IsInMemoryOverride);

            // Inject unsaved broken buffer in A.mh without modifying disk
            var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [fileA] = """
                    public struct __DupErr;
                    public struct __DupErr;
                    public func AddOne(x: int32) -> int32 { return x; }
                    """
            };
            var comp2 = MahoCompiler.AnalyzeFiles([preludePath, fileA, fileB], cachedCompilation: comp1, sourceOverrides: overrides);
            Assert.True(
                comp2.HasErrors,
                $"ReferenceEquals(comp1,comp2)={ReferenceEquals(comp1, comp2)}, IsInMemoryOverride={comp2.GetSyntaxTree(fileA)!.IsInMemoryOverride}, Diags={comp2.Diagnostics.Count}, FileASrc={comp2.GetSyntaxTree(fileA)!.SourceText}");
            Assert.True(comp2.GetSyntaxTree(fileA)!.IsInMemoryOverride);
            Assert.False(comp2.GetSyntaxTree(fileB)!.IsInMemoryOverride);
            Assert.Equal(validA, File.ReadAllText(fileA));

            // Clearing override must re-read clean disk A.mh rather than reusing override tree
            var comp3 = MahoCompiler.AnalyzeFiles([preludePath, fileA, fileB], cachedCompilation: comp2);
            Assert.False(comp3.HasErrors, string.Join("\n", comp3.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
            Assert.False(comp3.GetSyntaxTree(fileA)!.IsInMemoryOverride);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void EscapedAtIdentifier_MacroParams_AndLifetimes_ColorExpectedSpans()
    {
        string source = CompilerTestBed.FullPrelude + "\n" + """
            public macro $sq
            {
                ($x: expr) => $x;
            }

            public macro $wrap
            {
                ($v: expr) => $sq($v);
            }

            public struct @class
            {
                public @this: int32;
            }

            public func Keep<'a>(x: int32&'a) -> int32&'a
            {
                return x;
            }

            public func StaticStr() -> Str&'static
            {
                return "ok";
            }

            public func Run(@struct: int32) -> int32
            {
                let mut @if: @class;
                @if.@this = $wrap(@struct);
                return @if.@this;
            }
            """;

        var compilation = Compilation.FromSource(source, "escape_lifetime.mh");
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var tree = compilation.GetSyntaxTree("escape_lifetime.mh")!;
        var model = compilation.GetSemanticModel(tree)!;
        var tokens = model.GetSemanticTokens();

        AssertNonOverlappingSingleLineTokens(tree, tokens);

        string Slice(SemanticTokenInfo t) =>
            tree.SourceText.ToString(new TextSpan(
                tree.SourceText.Lines[t.Line - 1].Start + t.Column - 1,
                t.Length));

        // Escaped identifiers color BOTH '@' and the identifier as a single token
        Assert.Contains(tokens, t => t.TokenType == "struct" && Slice(t) == "@class" && (t.Modifiers?.Contains("declaration") ?? false));
        Assert.Contains(tokens, t => t.TokenType == "struct" && Slice(t) == "@class" && !(t.Modifiers?.Contains("declaration") ?? false));
        Assert.Contains(tokens, t => t.TokenType == "property" && Slice(t) == "@this");
        Assert.Contains(tokens, t => t.TokenType == "parameter" && Slice(t) == "@struct");
        Assert.Contains(tokens, t => t.TokenType == "variable" && Slice(t) == "@if");

        // Unified '$' distinguishes declared macro parameters from nested macro invocations
        Assert.Contains(tokens, t => t.TokenType == "parameter" && Slice(t) == "$v");
        Assert.Contains(tokens, t => t.TokenType == "macro" && Slice(t) == "$sq");

        // Lifetimes ('a and 'static) highlight as typeParameter (with static modifier for 'static)
        Assert.Contains(tokens, t => t.TokenType == "typeParameter" && Slice(t) == "'a");
        Assert.Contains(tokens, t => t.TokenType == "typeParameter" && Slice(t) == "'static" && (t.Modifiers?.Contains("static") ?? false));
    }

    [Fact]
    public void SomeKeyword_And_HoverTypeVerbosity_WorkAsExpected()
    {
        string source = CompilerTestBed.FullPrelude + """

            namespace Demo.Sub;
            public trait It { }
            public struct Impl : It { }
            public struct Param { }
            public func Make(p: Param) -> some It
            {
                let _keep = p;
                return new Impl { };
            }
            """;

        var compilation = MahoCompiler.CompileSource(source, "some_hover.mh", options: new CompilationOptions { ModuleName = "MyMod" });
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var tree = compilation.GetSyntaxTree("some_hover.mh")!;
        var model = compilation.GetSemanticModel(tree)!;
        var tokens = model.GetSemanticTokens();
        string Slice(SemanticTokenInfo t) =>
            tree.SourceText.ToString(new TextSpan(
                tree.SourceText.Lines[t.Line - 1].Start + t.Column - 1,
                t.Length));

        Assert.Contains(tokens, t => t.TokenType == "modifier" && Slice(t) == "some");

        // Find the 1-based line/column of `Make`
        int makeOffset = tree.SourceText.ToString().IndexOf("func Make(", System.StringComparison.Ordinal) + 5;
        int makeLine = tree.SourceText.GetLineIndex(makeOffset) + 1;
        int makeCol = makeOffset - tree.SourceText.Lines[makeLine - 1].Start + 1;

        var fullHover = model.GetHover(makeLine, makeCol, Maho.Tooling.HoverTypeVerbosity.Full, Maho.Tooling.HoverTypeVerbosity.Full);
        Assert.NotNull(fullHover);
        Assert.Contains("p: Demo.Sub.Param", fullHover!.DisplayString);
        Assert.Contains("some Demo.Sub.It", fullHover.DisplayString);

        var mixedHover = model.GetHover(makeLine, makeCol, Maho.Tooling.HoverTypeVerbosity.Short, Maho.Tooling.HoverTypeVerbosity.Qualified);
        Assert.NotNull(mixedHover);
        Assert.Contains("p: Param", mixedHover!.DisplayString);
        Assert.DoesNotContain("p: Demo.Sub.Param", mixedHover.DisplayString);
        Assert.Contains("some Demo.Sub.It", mixedHover.DisplayString);
    }
}
