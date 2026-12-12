using System.Linq;

namespace Maho.Tests;

public sealed class UnsafeOnlyTests
{
    private static string BuildDerefPrelude()
    {
        const string ptrMarker = "[IntrinsicType(\"Pointer\")]";
        int idx = CompilerTestBed.FullPrelude.IndexOf(ptrMarker, System.StringComparison.Ordinal);
        string prefix = CompilerTestBed.FullPrelude[..idx];
        string suffix = CompilerTestBed.FullPrelude[idx..]
            .Replace("func Deref.Deref(this&) -> T&;", "unsafeonly func Deref.Deref(this&) -> T&;")
            .Replace("func Arrow.Arrow(this&) -> T&;", "unsafeonly func Arrow.Arrow(this&) -> T&;")
            .Replace("func Deref.Deref(this&) -> T mut&;", "unsafeonly func Deref.Deref(this&) -> T mut&;")
            .Replace("func Arrow.Arrow(this&) -> T mut&;", "unsafeonly func Arrow.Arrow(this&) -> T mut&;")
            .Replace(
                "return (*GlobalAllocator.instance).Allocate(size, alignment);",
                "unsafe { return (*GlobalAllocator.instance).Allocate(size, alignment); }")
            .Replace(
                "(*GlobalAllocator.instance).Deallocate(ptr, size, alignment);",
                "unsafe { (*GlobalAllocator.instance).Deallocate(ptr, size, alignment); }");

        return prefix + suffix + """

            public struct Item
            {
                public int32 Value;
            }

            public struct SafeBox<T> : Deref<T&> where T : Layout
            {
                T& inner;

                func Deref.Deref(this&) -> T&
                {
                    return this->inner;
                }
            }

                public unsealed interface IReader
            {
                func ReadVal(this&) -> int32;
            }

            public struct RawReader : IReader
            {
                unsafeonly func IReader.ReadVal(this&) -> int32
                {
                    return 1;
                }
            }

            public struct RawBox<T> : Deref<T&> where T : Layout
            {
                T& inner;

                unsafeonly func Deref.Deref(this&) -> T&
                {
                    return this->inner;
                }
            }
            """;
    }

    private static readonly string DerefPrelude = BuildDerefPrelude();

    [Fact]
    public void HoldingMovingAndReturningRawPointers_InSafeFunction_Succeeds()
    {
        var compilation = Compilation.FromSource($$"""
            {{DerefPrelude}}

            public func PassThrough(int32* p) -> int32*
            {
                int32* local = p;
                return local;
            }

            public func TakeFuncPtr(int32* p) -> Function<int32*, int32*>
            {
                return PassThrough;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void DereferenceRawPointer_OutsideUnsafe_ReportsMH2040()
    {
        var compilation = Compilation.FromSource($$"""
            {{DerefPrelude}}

            public func BadDeref(int32* p) -> int32
            {
                return *p;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2040");
    }

    [Fact]
    public void ArrowAccessOnRawPointer_OutsideUnsafe_ReportsMH2040()
    {
        var compilation = Compilation.FromSource($$"""
            {{DerefPrelude}}

            public func BadArrow(Item* p) -> int32
            {
                return p->Value;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2040");
    }

    [Fact]
    public void DereferenceAndArrow_InsideUnsafeBlockStatementAndExpression_Succeeds()
    {
        var compilation = Compilation.FromSource($$"""
            {{DerefPrelude}}

            public func SafeWrapper(Item* p) -> int32
            {
                var x = unsafe { p->Value };
                unsafe
                {
                    var y = (*p).Value;
                    return x;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void UnsafeOnlyUserFunction_RequiresUnsafeContext_AndBodyIsAutomaticallyUnsafe()
    {
        var ok = Compilation.FromSource($$"""
            {{DerefPrelude}}

            public unsafeonly func ReadRaw(int32* p) -> int32
            {
                return *p;
            }

            public unsafe unsafeonly func RedundantUnsafeIsAllowed(int32* p) -> int32
            {
                return *p;
            }

            public func SafeCaller(int32* p) -> int32
            {
                unsafe
                {
                    int32 a = ReadRaw(p);
                    int32 b = RedundantUnsafeIsAllowed(p);
                    return a;
                }
            }
            """);

        Assert.False(ok.HasErrors, string.Join("\n", ok.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var bad = Compilation.FromSource($$"""
            {{DerefPrelude}}

            public unsafeonly func ReadRaw(int32* p) -> int32
            {
                return *p;
            }

            public func SafeCaller(int32* p) -> int32
            {
                return ReadRaw(p);
            }
            """);

        Assert.True(bad.HasErrors);
        Assert.Contains(bad.Diagnostics, d => d.Code == "MH2040");
    }

    [Fact]
    public void InterfaceImpl_CanSpecifyUnsafeOnly_WithoutForcingSafeImpls()
    {
        var ok = Compilation.FromSource($$"""
            {{DerefPrelude}}

            public func ReadSafeBox(SafeBox<int32>& b) -> int32
            {
                return **b;
            }

            public func ReadRawBoxUnsafe(RawBox<int32>& b) -> int32
            {
                unsafe
                {
                    return **b;
                }
            }
            """);

        Assert.False(ok.HasErrors, string.Join("\n", ok.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var bad = Compilation.FromSource($$"""
            {{DerefPrelude}}

            public func ReadRawBoxSafe(RawBox<int32>& b) -> int32
            {
                return **b;
            }
            """);

        Assert.True(bad.HasErrors);
        Assert.Contains(bad.Diagnostics, d => d.Code == "MH2040");
    }

    [Fact]
    public void GenericAndDynConformance_WithUnsafeOnlyImpl_RequiresUnsafeContext()
    {
        var compilation = Compilation.FromSource($$"""
            {{DerefPrelude}}

            public func GenericDeref<P>(P& p) -> int32 where P : Deref<int32&>
            {
                return **p;
            }

            public func TakeIface(IReader& reader) -> int32
            {
                return reader->ReadVal();
            }

            public func BadIface(RawReader& rr) -> int32
            {
                return TakeIface(rr);
            }

            public func BadGeneric(RawBox<int32>& r) -> int32
            {
                return GenericDeref::<RawBox<int32>>(r);
            }

            public func GoodUnsafe(RawReader& rr, RawBox<int32>& r) -> int32
            {
                unsafe
                {
                    int32 a = TakeIface(rr);
                    return GenericDeref::<RawBox<int32>>(r);
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        int mh2040Count = compilation.Diagnostics.Count(d => d.Code == "MH2040");
        Assert.True(mh2040Count == 2, $"Expected 2 MH2040 diagnostics, got {mh2040Count}:\n" + string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code} (L{d.Span.StartLocation.Line}): {d.Message}")));
    }

    [Fact]
    public void LambdaInsideUnsafeBlock_DoesNotInheritUnsafeContext()
    {
        var bad = Compilation.FromSource($$"""
            {{DerefPrelude}}

            public func BadLambda(int32* p) -> int32
            {
                unsafe
                {
                    var fn = () => { int32 v = *p; return v; };
                    return fn();
                }
            }
            """);

        Assert.True(bad.HasErrors);
        Assert.Contains(bad.Diagnostics, d => d.Code == "MH2040");

        var ok = Compilation.FromSource($$"""
            {{DerefPrelude}}

            public func GoodLambda(int32* p) -> int32
            {
                var fn = () => unsafe { int32 v = *p; return v; };
                return fn();
            }
            """);

        Assert.False(ok.HasErrors, string.Join("\n", ok.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }
}
