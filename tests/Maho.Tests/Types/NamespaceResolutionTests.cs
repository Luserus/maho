using Xunit;

namespace Maho.Tests.Types;

public sealed class NamespaceResolutionTests
{
    [Fact]
    public void QualifiedAndRelativeNamespaceCallsResolveAcrossExpressionsAndTypes()
    {
        string source = CompilerTestBed.FullPrelude + """

            namespace Demo.Sub {
                public struct Console {
                    public func Ping() -> int32 {
                        return 42;
                    }
                }

                public func Helper() -> int32 {
                    return 7;
                }

                public func Over(a: int32) -> int32 {
                    return a;
                }

                public func Over(a: int32, b: int32) -> int32 {
                    return b;
                }
            }

            namespace App {
                public func FullyQualified() -> int32 {
                    return Demo.Sub.Console.Ping();
                }

                public func FreeFuncAndOverload() -> int32 {
                    let x: int32 = Demo.Sub.Helper();
                    return Demo.Sub.Over(x, 9);
                }
            }

            namespace AppRel {
                using Demo;

                public func RelativeCall() -> int32 {
                    return Sub.Console.Ping();
                }

                public func RelativeType(v: Sub.Console) -> Sub.Console {
                    return v;
                }
            }
            """;

        var comp = MahoCompiler.CompileSource(source, "NsQual.mh");
        Assert.DoesNotContain(comp.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void OverlappingChildNamespacesAcrossMultipleUsingsBothResolve()
    {
        string source = CompilerTestBed.FullPrelude + """

            namespace A.Sub {
                public struct Alpha {
                    public func Get() -> int32 { return 1; }
                }
            }

            namespace B.Sub {
                public struct Beta {
                    public func Get() -> int32 { return 2; }
                }
            }

            namespace Consumer {
                using A;
                using B;

                public func UseAlpha() -> int32 {
                    return Sub.Alpha.Get();
                }

                public func UseBeta() -> int32 {
                    return Sub.Beta.Get();
                }
            }
            """;

        var comp = MahoCompiler.CompileSource(source, "NsOverlap.mh");
        Assert.DoesNotContain(comp.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void BareNamespaceIdentifierAsValueStillReportsNameNotFound()
    {
        string source = CompilerTestBed.FullPrelude + """

            namespace MyNs {
                public struct Dummy;
            }

            public func Bad() {
                let x = MyNs;
            }
            """;

        var comp = MahoCompiler.CompileSource(source, "NsBad.mh");
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH2017");
    }

    [Fact]
    public void RedundantNamespaceQualifierEmitsMH4003HintForExpressionsAndTypes()
    {
        string source = CompilerTestBed.FullPrelude + """

            namespace Std2.IO2 {
                public struct Console2 {
                    public func Ping() -> int32 { return 1; }
                }
            }

            namespace FullImport {
                using Std2;
                using Std2.IO2;

                public func F(c: Std2.IO2.Console2) -> int32 {
                    return Std2.IO2.Console2.Ping();
                }
            }

            namespace ParentImportOnly {
                using Std2;

                public func F() -> int32 {
                    let a: int32 = Std2.IO2.Console2.Ping();
                    let b: int32 = IO2.Console2.Ping();
                    return a;
                }
            }

            namespace NoImport {
                public func F() -> int32 {
                    return Std2.IO2.Console2.Ping();
                }
            }
            """;

        var comp = MahoCompiler.CompileSource(source, "NsHint.mh");
        Assert.DoesNotContain(comp.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        var hints = System.Linq.Enumerable.Where(comp.Diagnostics, d => d.Code == "MH4003").ToList();
        Assert.All(hints, h =>
        {
            Assert.Equal(DiagnosticSeverity.Hint, h.Severity);
            Assert.Equal("name can be simplified", h.Message);
        });

        // FullImport: both type and expression `Std2.IO2.` simplify to `Console2`
        Assert.Contains(hints, h => source.AsSpan(h.Span.Start, h.Span.Length).ToString() == "Std2.IO2." && h.HelpMessages.Count > 0 && h.HelpMessages[0].Message.Contains("'Console2'"));
        // ParentImportOnly: only `Std2.` simplifies to `IO2.Console2` (not `IO2.`)
        Assert.Contains(hints, h => source.AsSpan(h.Span.Start, h.Span.Length).ToString() == "Std2." && h.HelpMessages.Count > 0 && h.HelpMessages[0].Message.Contains("'IO2.Console2'"));
        Assert.DoesNotContain(hints, h => source.AsSpan(h.Span.Start, h.Span.Length).ToString() == "IO2.");
        // Exactly 3 hints total (2 in FullImport, 1 in ParentImportOnly, 0 in NoImport)
        Assert.Equal(3, hints.Count);
    }

    [Fact]
    public void HoverOverUsingRelativeNamespacePrefixShowsFullNamespace()
    {
        string source = CompilerTestBed.FullPrelude + """

            namespace Std2.IO2 {
                public struct Console2 {
                    public func Ping() -> int32 { return 1; }
                }
            }

            namespace Consumer {
                using Std2;

                public func F() -> int32 {
                    let a: int32 = Std2.IO2.Console2.Ping();
                    let b: int32 = IO2.Console2.Ping();
                    return a;
                }
            }
            """;

        var comp = MahoCompiler.CompileSource(source, "NsHover.mh");
        Assert.DoesNotContain(comp.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        int relIdx = source.IndexOf("IO2.Console2.Ping();", source.IndexOf("let b:", System.StringComparison.Ordinal), System.StringComparison.Ordinal);
        int line = 1, col = 1;
        for (int i = 0; i < relIdx + 1; i++)
        {
            if (source[i] == '\n') { line++; col = 1; }
            else col++;
        }
        var hover = comp.GetHover("NsHover.mh", line, col);
        Assert.NotNull(hover);
        Assert.Equal("namespace Std2.IO2", hover!.DisplayString);
    }
}
