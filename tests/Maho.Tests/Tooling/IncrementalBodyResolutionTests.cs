using System;
using System.IO;
using System.Linq;
using Maho.Resolution.Incremental;

namespace Maho.Tests;

public sealed class IncrementalBodyResolutionTests
{
    private const string Prelude = """
        namespace Std {
            [IntrinsicType("Struct")] public unsealed struct Struct;
            [IntrinsicType("Int32")] public struct Int32;
            [IntrinsicType("Bool")] public struct Bool;
            [IntrinsicType("Str")] public struct Str;
            [IntrinsicType("Reference")] public struct Reference<T>;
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
}

