using System;
using System.IO;
using System.Linq;
using Maho.Diagnostics;
using Maho.Resolution;

namespace Maho.Tests;

public sealed class NamespaceHierarchyAndUsingTests
{
    private const string Prelude = ConstantFoldingTests.ConstantFoldingPrelude;

    [Fact]
    public void NestedNamespace_AccessesParentAndGrandparentSymbols_AndShadowsOuterNames()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            namespace A
            {
                public struct RootType { public v: int32; }
                public struct Shadowed { public a: int32; }
                public func RootFunc() -> int32 { return 1i32; }
            }

            namespace A.B
            {
                public struct MidType { public v: int32; }
                public struct Shadowed { public b: int32; }
                public func MidFunc() -> int32 { return 2i32; }
            }

            namespace A.B.C
            {
                public func UseAncestors(r: RootType, m: MidType, s: Shadowed) -> int32
                {
                    return r.v + m.v + s.b + RootFunc() + MidFunc();
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void FileScopedNestedNamespace_AccessesParentAndGrandparentSymbols()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "maho_ns_hier_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string defsPath = Path.Combine(tempDir, "defs.mh");
            string consumerPath = Path.Combine(tempDir, "consumer.mh");
            File.WriteAllText(defsPath, $$"""
                {{Prelude}}

                namespace A
                {
                    public struct Alpha { public x: int32; }
                }

                namespace A.B
                {
                    public struct Beta { public y: int32; }
                }
                """);
            File.WriteAllText(consumerPath, """
                namespace A.B.C;

                public func Sum(a: Alpha, b: Beta) -> int32
                {
                    return a.x + b.y;
                }
                """);

            var compilation = Compilation.FromFiles([defsPath, consumerPath]);
            Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void UnnecessaryUsingDirective_EmitsMH4004_ForUnusedDuplicateAndEnclosed()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "maho_unused_using_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string defsPath = Path.Combine(tempDir, "defs.mh");
            string userPath = Path.Combine(tempDir, "user.mh");
            File.WriteAllText(defsPath, $$"""
                {{Prelude}}

                namespace A
                {
                    public struct Alpha { public x: int32; }
                }

                namespace A.B
                {
                    public struct Beta { public y: int32; }
                }

                namespace UsedNs
                {
                    public func Helper() -> int32 { return 7i32; }
                }

                namespace UnusedNs
                {
                    public func NeverCalled() -> int32 { return 9i32; }
                }
                """);
            File.WriteAllText(userPath, """
                using A;
                using A.B;
                using UsedNs;
                using UsedNs;
                using UnusedNs;

                namespace A.B.C;

                public func Run(a: Alpha, b: Beta) -> int32
                {
                    return a.x + b.y + Helper();
                }
                """);

            var compilation = Compilation.FromFiles([defsPath, userPath]);
            Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

            var mh4004 = compilation.Diagnostics
                .Where(static d => d.Code == "MH4004")
                .ToList();

            Assert.All(mh4004, static d => Assert.Equal(DiagnosticSeverity.Hint, d.Severity));
            Assert.Contains(mh4004, static d => d.Message.Contains("'A'"));
            Assert.Contains(mh4004, static d => d.Message.Contains("'A.B'"));
            Assert.Contains(mh4004, static d => d.Message.Contains("'UnusedNs'"));
            // Exactly one of the two 'using UsedNs;' directives is duplicate and flagged.
            Assert.Single(mh4004, static d => d.Message.Contains("'UsedNs'"));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
