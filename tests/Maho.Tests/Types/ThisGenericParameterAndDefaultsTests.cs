using Maho.Resolution;

namespace Maho.Tests;

public sealed class ThisGenericParameterAndDefaultsTests
{
    [Fact]
    public void RemovedThisGenericSyntax_ReportsParseError()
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
    }

    [Fact]
    public void SelfReturnOnInterface_DerivedZeroFieldReusesBase_WhileUnrelatedReturnErrors()
    {
        var valid = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface Clonable
            {
                func Clone(this&) -> self;
            }

            public unsealed struct Base : Clonable
            {
                public id: int32;
                public func Clone(this&) -> self { return new Base { id = this->id }; }
            }

            public struct Derived : Base;
            """);

        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var unrelated = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface Clonable
            {
                func Clone(this&) -> self;
            }

            public struct Cat { public age: int32; }
            public struct Dog : Clonable
            {
                public func Clone(this&) -> Cat { return new Cat { age = 3 }; }
            }
            """);

        Assert.True(unrelated.HasErrors);
    }

    [Fact]
    public void SelfDefaultTypeArg_AllowsShorthand_WhileWithoutDefaultRequiresExplicit_MH0545()
    {
        var shorthand = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface Eq<T = self>
            {
                func Same(this&, other: T&) -> bool;
            }

            public struct Point : Eq
            {
                public x: int32;
                public func Same(this&, other: self&) -> bool { return true; }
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
            public interface Eq<T>
            {
                func Same(this&, other: T&) -> bool;
            }

            public struct Point : Eq
            {
                public x: int32;
                public func Same(this&, other: Point&) -> bool { return true; }
            }
            """);

        Assert.Contains(missingExplicit.Diagnostics, d => d.Code is "MH0500" or "MH0545");
    }

    [Fact]
    public void SelfDefaultInterfaceExistentialWithConcreteArg_Succeeds_WhileInterfaceMethodSelfParam_ReportsMH0587()
    {
        var okDyn = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface Eq<T = self>
            {
                func Same(this&, other: T&) -> bool;
            }

            public struct Point : Eq
            {
                public x: int32;
                public func Same(this&, other: self&) -> bool { return true; }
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
                func Cmp(this&, other: self&) -> bool;
            }

            public struct Point : Comparable
            {
                public x: int32;
                public func Cmp(this&, other: self&) -> bool { return true; }
            }

            public func BadCall(item: Comparable&, other: Point&) -> bool
            {
                return item->Cmp(&other);
            }
            """);

        Assert.Contains(badDynMethod.Diagnostics, d => d.Code == "MH0587");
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

    [Fact]
    public void ExpressionLevelGenericDefaultArguments_ArePaddedOnTypeAndFunctionCalls()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct DefaultTag;

            public interface ITagged
            {
                func TagValue() -> int32;
            }

            public extension DefaultTag : ITagged
            {
                func ITagged.TagValue() -> int32 { return 77; }
            }

            public struct Pair<T, A = DefaultTag> where A : ITagged
            {
                public item: T;

                public func Tag() -> int32
                {
                    return A.TagValue();
                }

                public func Make(v: T) -> Pair<T, A>
                {
                    return new Pair<T, A> { item = v };
                }
            }

            public func ReadTag<T, A = DefaultTag>(v: T) -> int32 where A : ITagged
            {
                return A.TagValue();
            }

            public func Run() -> int32
            {
                let p: Pair<int32> = Pair::<int32>.Make(10);
                let r1: int32 = Pair::<int32>.Tag();
                let r2: int32 = ReadTag::<int32>(5);
                return r2;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }
}
