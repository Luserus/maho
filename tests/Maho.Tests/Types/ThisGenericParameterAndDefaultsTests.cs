using Maho.Resolution;

namespace Maho.Tests;

public sealed class ThisGenericParameterAndDefaultsTests
{
    [Fact]
    public void ThisGeneric_InvalidPlacementOnStructAndFunction_ReportsMH0584()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct BadStruct<T : this>
            {
                public v: int32;
            }

            public func BadFn<T : this>() -> ()
            {
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Equal(2, compilation.Diagnostics.Count(d => d.Code == "MH0584"));
    }

    [Fact]
    public void ThisGeneric_ExactTypeEnforcement_AcceptsSelf_RejectsBaseOrUnrelated_MH0585()
    {
        var valid = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface Clonable<T : this>
            {
                func Clone(this&) -> T;
            }

            public struct Base : Clonable<Base>
            {
                public id: int32;
                public func Clone(this&) -> Base { return new Base { id = this->id }; }
            }
            """);

        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var wrongDerivedBaseArg = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface Clonable<T : this>
            {
                func Clone(this&) -> T;
            }

            public struct Base : Clonable<Base>
            {
                public id: int32;
                public func Clone(this&) -> Base { return new Base { id = this->id }; }
            }

            public struct Derived : Base, Clonable<Base>
            {
                public func Clone(this&) -> Base { return new Base { id = 1 }; }
            }
            """);

        Assert.Contains(wrongDerivedBaseArg.Diagnostics, d => d.Code == "MH0585");

        var unrelated = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface Clonable<T : this>
            {
                func Clone(this&) -> T;
            }

            public struct Cat { public age: int32; }
            public struct Dog : Clonable<Cat>
            {
                public func Clone(this&) -> Cat { return new Cat { age = 3 }; }
            }
            """);

        Assert.Contains(unrelated.Diagnostics, d => d.Code == "MH0585");
    }

    [Fact]
    public void ThisGeneric_DefaultSelf_AllowsShorthand_WhileWithoutDefaultRequiresExplicit_MH0586()
    {
        var shorthand = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface Eq<T : this = this>
            {
                func Same(this&, other: T&) -> bool;
            }

            public struct Point : Eq
            {
                public x: int32;
                public func Same(this&, other: Point&) -> bool { return true; }
            }

            public func Check<U>(a: U, b: U&) -> bool where U : Eq
            {
                return (a as Eq).Same(b);
            }

            public func Run() -> bool
            {
                let p: Point = new Point { x = 5 };
                return Check::<Point>(p, &p);
            }
            """);

        Assert.False(shorthand.HasErrors, string.Join("\n", shorthand.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var missingExplicit = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface Eq<T : this>
            {
                func Same(this&, other: T&) -> bool;
            }

            public struct Point : Eq
            {
                public x: int32;
                public func Same(this&, other: Point&) -> bool { return true; }
            }
            """);

        Assert.Contains(missingExplicit.Diagnostics, d => d.Code == "MH0586");
    }

    [Fact]
    public void ThisGeneric_InterfaceExistentialWithConcreteArg_Succeeds_WhileInterfaceMethodThisParam_ReportsMH0587()
    {
        var okDyn = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface Eq<T : this = this>
            {
                func Same(this&, other: T&) -> bool;
            }

            public struct Point : Eq
            {
                public x: int32;
                public func Same(this&, other: Point&) -> bool { return true; }
            }

            public func CompareWithDyn(item: Eq<Point>&, other: Point&) -> bool
            {
                return item->Same(other);
            }
            """);

        Assert.False(okDyn.HasErrors, string.Join("\n", okDyn.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var badDynMethod = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface Comparable
            {
                func Cmp<T : this>(this&, other: T&) -> bool;
            }

            public struct Point : Comparable
            {
                public x: int32;
                public func Cmp<T : this>(this&, other: T&) -> bool { return true; }
            }

            public func BadCall(item: Comparable&, other: Point&) -> bool
            {
                return item->Cmp::<Point>(&other);
            }
            """);

        Assert.Contains(badDynMethod.Diagnostics, d => d.Code == "MH0587");
    }

    [Fact]
    public void ThisGeneric_MethodLevelMismatch_ReportsMH0585()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Item
            {
                public v: int32;
                public func Check<T : this>(this&, other: T&) -> bool { return true; }
            }

            public func Run() -> bool
            {
                let it: Item = new Item { v = 1 };
                let num: int32 = 2;
                return it.Check::<int32>(&num);
            }
            """);

        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0585");
    }

    [Fact]
    public void DefaultInterfaceMethod_InheritedWhenOmitted_AndOverridable_InConformanceMap()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface Logger
            {
                func Tag(this&) -> int32
                {
                    return 7;
                }
            }

            public struct DefaultUser : Logger
            {
                public id: int32;
            }

            public struct CustomUser : Logger
            {
                public id: int32;
                func Logger.Tag(this&) -> int32
                {
                    return 99;
                }
            }

            public func CallConstrained<T>(item: T&) -> int32 where T : Logger
            {
                return (item as Logger)->Tag();
            }

            public func Run() -> int32
            {
                let d: DefaultUser = new DefaultUser { id = 1 };
                let c: CustomUser = new CustomUser { id = 2 };
                (d as Logger).Tag();
                CallConstrained::<CustomUser>(&c);
                return (c as Logger).Tag();
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var directCallHidden = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface Logger
            {
                func Tag(this&) -> int32
                {
                    return 7;
                }
            }

            public struct DefaultUser : Logger
            {
                public id: int32;
            }

            public struct CustomUser : Logger
            {
                public id: int32;
                func Logger.Tag(this&) -> int32
                {
                    return 99;
                }
            }

            public func Run() -> int32
            {
                let d: DefaultUser = new DefaultUser { id = 1 };
                let c: CustomUser = new CustomUser { id = 2 };
                d.Tag();
                return c.Tag();
            }
            """);

        Assert.Equal(2, directCallHidden.Diagnostics.Count(d => d.Code == "MH2014"));

        var loggerIface = Assert.Single(compilation.Context.TypeSymbols, t => t.Name.Text == "Logger");
        var defaultUser = Assert.Single(compilation.Context.TypeSymbols, t => t.Name.Text == "DefaultUser");
        var customUser = Assert.Single(compilation.Context.TypeSymbols, t => t.Name.Text == "CustomUser");
        var ifaceMethod = Assert.Single(compilation.Context.MethodSymbols, m => m.Parent == ResolutionContext.GetHandle(loggerIface));
        var customMethod = Assert.Single(compilation.Context.MethodSymbols, m => m.Parent == ResolutionContext.GetHandle(customUser));

        var defaultConf = Assert.Single(compilation.Context.Conformances, c => c.OwnerHandle == ResolutionContext.GetHandle(defaultUser) && c.InterfaceHandle == ResolutionContext.GetHandle(loggerIface));
        var customConf = Assert.Single(compilation.Context.Conformances, c => c.OwnerHandle == ResolutionContext.GetHandle(customUser) && c.InterfaceHandle == ResolutionContext.GetHandle(loggerIface));

        Assert.Equal(ResolutionContext.GetHandle(ifaceMethod), defaultConf.MethodMap[ResolutionContext.GetHandle(ifaceMethod)]);
        Assert.Equal(ResolutionContext.GetHandle(customMethod), customConf.MethodMap[ResolutionContext.GetHandle(ifaceMethod)]);
    }

    [Fact]
    public void IntrinsicType_MissingDeclaredInterfaceMethod_ReportsMH0550()
    {
        var compilation = Compilation.FromSource("""
            intrinsic attribute IntrinsicType(name: Str&);
            [IntrinsicType("Layout")] public interface Layout;
            [IntrinsicType("Sized")] public interface Sized : Layout;
            [IntrinsicType("UInt8")] public struct uint8;
            [IntrinsicType("NUInt")] public struct nuint;
            [IntrinsicType("Int32")] public struct int32;
            [IntrinsicType("Slice")] public struct Slice<T, D : int = 1>;

            public interface NeedsTag
            {
                func Tag(this&) -> int32;
            }

            [IntrinsicType("Str")]
            public struct Str : NeedsTag
            {
                public data: uint8[];
            }
            """);

        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0550");
    }
}
