using System;
using System.IO;
using System.Linq;
using Maho.Resolution.Incremental;

namespace Maho.Tests;

public sealed class IncrementalBodyResolutionTests
{
    private const string Prelude = """
        namespace Std {
            intrinsic attribute IntrinsicType(name: Str&);
            intrinsic attribute IntrinsicFunction(signature: Str&);
            intrinsic attribute OperatorFunction(name: Str&);
            [IntrinsicType("Layout")] public trait Layout;
            [IntrinsicType("Sized")] public trait Sized : Layout;
            [IntrinsicType("Managed")] public trait Managed : Layout;
            [IntrinsicType("Struct")] public unsealed struct Struct;
            [IntrinsicType("Int32")] public struct Int32;
            [IntrinsicType("Bool")] public struct Bool;
            [IntrinsicType("Str")] public struct Str;
            [IntrinsicType("Reference")] public struct Reference<T>;
            public unsealed noninherit trait New<TReturn, TArgs...> { [OperatorFunction("New")] func New(args: TArgs...) -> TReturn; }
            public unsealed noninherit trait Constructor<TParams...> { [OperatorFunction("Constructor")] func Init(this mut&, params: TParams...) -> (); }
            public extension<T> T : New<T>, Constructor<> where T : Struct, !Managed, Sized
            {
                [IntrinsicFunction("Struct.New()")] func New.New() -> T;
                [IntrinsicFunction("Struct.DefaultInit()")] func Constructor.Init(this mut&) -> ();
            }
        }
        using Std;
        """;

    [Fact]
    public void FileSignatureHasher_BodyEditPreservesSignature_SignatureEditChangesIt()
    {
        var t1 = Compilation.FromSource(Prelude + """
            public func Foo(x: Int32) -> Int32 {
                return x;
            }
            """).SyntaxTrees[0];

        var t2 = Compilation.FromSource(Prelude + """
            public func Foo(x: Int32) -> Int32 {
                let y: Int32 = x;
                return y;
            }
            """).SyntaxTrees[0];

        var t3 = Compilation.FromSource(Prelude + """
            public func Foo(x: Int32, z: Int32) -> Int32 {
                return x;
            }
            """).SyntaxTrees[0];

        var fp1 = FileSignatureHasher.Compute(t1);
        var fp2 = FileSignatureHasher.Compute(t2);
        var fp3 = FileSignatureHasher.Compute(t3);

        Assert.Equal(fp1.SignatureHash, fp2.SignatureHash);
        Assert.NotEqual(fp1.Callables.Values.Single().BodyHash, fp2.Callables.Values.Single().BodyHash);
        Assert.NotEqual(fp1.SignatureHash, fp3.SignatureHash);
    }

    [Fact]
    public void IncrementalBodyEdit_MatchesFreshFullResolution_AndSkipsFullPasses()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"maho-incr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string libPath = Path.Combine(dir, "Lib.mh");
            string mainPath = Path.Combine(dir, "Main.mh");

            File.WriteAllText(libPath, Prelude + """
                public struct Helper {
                    public func Identity(x: Int32) -> Int32 {
                        return x;
                    }
                }
                """);

            const string v1 = """
                using Std;

                public func Alpha(x: Int32) -> Int32 {
                    return x;
                }

                public func Beta(a: Int32) -> Int32 {
                    let unusedInBeta: Int32 = a;
                    return a;
                }
                """;
            File.WriteAllText(mainPath, v1);

            var opts = new CompilationOptions { RootDirectory = dir, Profile = true };
            var initial = Compilation.FromFiles([libPath, mainPath], "incr-test", opts);

            // Edit only Alpha's body to introduce an unused local & dead code warning.
            const string v2 = """
                using Std;

                public func Alpha(x: Int32) -> Int32 {
                    let temp: Int32 = x;
                    return x;
                    let dead: Int32 = temp;
                }

                public func Beta(a: Int32) -> Int32 {
                    let unusedInBeta: Int32 = a;
                    return a;
                }
                """;

            var incr = Compilation.FromFiles(
                [libPath, mainPath],
                "incr-test",
                opts,
                cachedCompilation: initial,
                sourceOverrides: new System.Collections.Generic.Dictionary<string, string> { [mainPath] = v2 });

            var full = Compilation.FromFiles(
                [libPath, mainPath],
                "incr-test",
                opts,
                sourceOverrides: new System.Collections.Generic.Dictionary<string, string> { [mainPath] = v2 });

            // Confirm incremental fast path actually ran (not a full bailout).
            var stages = incr.PhaseTimers.Stages!;
            Assert.Contains(stages, s => s.Name == "Incremental.BodyPasses");
            Assert.DoesNotContain(stages, s => s.Name == "Incremental.Bailout");
            Assert.DoesNotContain(stages, s => s.Name == "DeclarationResolutionPass");

            // Diagnostics must match fresh full resolution identically (codes + severities + messages).
            var incrDiags = incr.Diagnostics.OrderBy(d => d.Code).ThenBy(d => d.Message).Select(d => (d.Code, d.Severity, d.Message)).ToArray();
            var fullDiags = full.Diagnostics.OrderBy(d => d.Code).ThenBy(d => d.Message).Select(d => (d.Code, d.Severity, d.Message)).ToArray();
            Assert.Equal(fullDiags, incrDiags);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void IncrementalEdit_SignatureChange_AndLocalFunction_BailOutSafely()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"maho-incr-bail-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string mainPath = Path.Combine(dir, "Main.mh");
            File.WriteAllText(mainPath, Prelude + """
                public func Work(x: Int32) -> Int32 {
                    return x;
                }
                """);

            var opts = new CompilationOptions { RootDirectory = dir, Profile = true };
            var initial = Compilation.FromFiles([mainPath], "bail-test", opts);

            // 1. Signature change bails out to full resolution.
            string sigChange = Prelude + """
                public func Work(x: Int32, y: Int32) -> Int32 {
                    return x;
                }
                """;
            var afterSig = Compilation.FromFiles(
                [mainPath], "bail-test", opts, cachedCompilation: initial,
                sourceOverrides: new System.Collections.Generic.Dictionary<string, string> { [mainPath] = sigChange });
            Assert.Contains(afterSig.PhaseTimers.Stages!, s => s.Name == "Incremental.Bailout");
            Assert.Contains(afterSig.PhaseTimers.Stages!, s => s.Name == "DeclarationResolutionPass");

            // 2. Adding a local function inside the body bails out to full resolution.
            string localFn = Prelude + """
                public func Work(x: Int32) -> Int32 {
                    func Inner() -> Int32 { return x; }
                    return Inner();
                }
                """;
            var afterLocalFn = Compilation.FromFiles(
                [mainPath], "bail-test", opts, cachedCompilation: initial,
                sourceOverrides: new System.Collections.Generic.Dictionary<string, string> { [mainPath] = localFn });
            Assert.Contains(afterLocalFn.PhaseTimers.Stages!, s => s.Name == "Incremental.Bailout");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void IncrementalBodyEdit_InfersAndResolvesLocalVariableTypes_WithoutUnresolvedOrError()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"maho-incr-locals-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string mainPath = Path.Combine(dir, "Main.mh");
            File.WriteAllText(mainPath, Prelude + """
                public struct Vector2
                {
                    public x: Int32;
                    public y: Int32;
                }

                public func Work(a: Int32, b: Int32) -> Int32
                {
                    let mut v = new Vector2{ x = a, y = b };
                    let next = new Vector2{ x = b, y = a };
                    v = next;
                    return v.x;
                }
                """);

            var opts = new CompilationOptions { RootDirectory = dir, Profile = true };
            var initial = Compilation.FromFiles([mainPath], "locals-test", opts);

            string edited = File.ReadAllText(mainPath).Replace("return v.x;", "return v.y;");
            var incr = Compilation.FromFiles(
                [mainPath], "locals-test", opts, cachedCompilation: initial,
                sourceOverrides: new System.Collections.Generic.Dictionary<string, string> { [mainPath] = edited });

            Assert.Contains(incr.PhaseTimers.Stages!, s => s.Name == "Incremental.BodyPasses");
            Assert.DoesNotContain(incr.PhaseTimers.Stages!, s => s.Name == "Incremental.Bailout");
            Assert.Equal(
                initial.Diagnostics.Select(d => (d.Code, d.Message)).OrderBy(x => x.Code).ToArray(),
                incr.Diagnostics.Select(d => (d.Code, d.Message)).OrderBy(x => x.Code).ToArray());

            var lines = edited.ReplaceLineEndings("\n").Split('\n');
            int vLine = Array.FindIndex(lines, l => l.Contains("let mut v = new Vector2")) + 1;
            int vCol = lines[vLine - 1].IndexOf("v =", StringComparison.Ordinal) + 1;
            int nextLine = Array.FindIndex(lines, l => l.Contains("let next = new Vector2")) + 1;
            int nextCol = lines[nextLine - 1].IndexOf("next =", StringComparison.Ordinal) + 1;

            var vHover = incr.GetHover(mainPath, vLine, vCol);
            var nextHover = incr.GetHover(mainPath, nextLine, nextCol);
            Assert.NotNull(vHover);
            Assert.NotNull(nextHover);
            Assert.Contains("Vector2", vHover!.DisplayString);
            Assert.Contains("Vector2", nextHover!.DisplayString);
            Assert.DoesNotContain("<unresolved>", vHover.DisplayString);
            Assert.DoesNotContain("<error>", vHover.DisplayString);
            Assert.DoesNotContain("<unresolved>", nextHover.DisplayString);
            Assert.DoesNotContain("<error>", nextHover.DisplayString);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

