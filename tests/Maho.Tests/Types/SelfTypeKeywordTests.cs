using Maho.Resolution;

namespace Maho.Tests;

public sealed class SelfTypeKeywordTests
{
    [Fact]
    public void SelfType_InStructGenericExtensionAndUnion_ResolvesToEnclosingType()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Point
            {
                public x: int32;
                public y: int32;

                public func Origin() -> self
                {
                    return new self { x = 0, y = 0 };
                }

                public func CopyPoint(this&) -> self
                {
                    return new self { x = this->x, y = this->y };
                }

                public func Reset(this&) -> self
                {
                    return self.Origin();
                }
            }

            public struct Pair<A, B>
            {
                public first: A;
                public second: B;

                public func Create(a: A, b: B) -> self
                {
                    return new self { first = a, second = b };
                }
            }

            public extension<T> Pair<T, T> where T : Copy
            {
                public func SameValue(v: T) -> self
                {
                    return new self { first = v, second = v };
                }
            }

            public union NumberOrFlag
            {
                num: int32,
                flag: bool;

                public func FromNum(v: int32) -> self
                {
                    return self.num = v;
                }
            }

            public func Run() -> int32
            {
                let p: Point = Point.Origin().CopyPoint().Reset();
                let q: Pair<int32, int32> = Pair<int32, int32>.Create(1, 2);
                let s: Pair<int32, int32> = Pair<int32, int32>.SameValue(5);
                let u: NumberOrFlag = NumberOrFlag.FromNum(9);
                return p.x;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(static d => $"{d.Code} L{d.Span.StartLocation.Line}: {d.Message}")));
    }

    [Fact]
    public void SelfType_InInterfaceMethodsConstraintsAndInheritance_SubstitutesImplementingType()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface Eq
            {
                func Equals(this&, other: self&) -> bool;
            }

            public interface Ordered : Eq
            {
                func Compare(this&, other: self&) -> int32;
            }

            public interface Clonable
            {
                func Clone(this&) -> self;
            }

            public struct Score : Ordered, Clonable
            {
                public value: int32;

                public func Equals(this&, other: self&) -> bool
                {
                    return true;
                }

                public func Compare(this&, other: self&) -> int32
                {
                    return this->value;
                }

                public func Clone(this&) -> self
                {
                    return new self { value = this->value };
                }
            }

            public func Duplicate<T>(x: T&) -> T where T : Clonable
            {
                return x->Clone();
            }

            public func AreSame<T>(a: T&, b: T&) -> bool where T : Ordered
            {
                return a->Equals(b);
            }

            public func Run() -> bool
            {
                let s1: Score = new Score { value = 10 };
                let s2: Score = Duplicate::<Score>(&s1);
                let viaConf: Score = (s1 as Clonable).Clone();
                return AreSame::<Score>(&viaConf, &s2);
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(static d => $"{d.Code} L{d.Span.StartLocation.Line}: {d.Message}")));
    }

    [Fact]
    public void SelfType_MismatchOnImplementation_DynDispatch_AndTopLevel_ReportErrors()
    {
        var mismatch = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface Clonable
            {
                func Clone(this&) -> self;
            }

            public struct Other { public v: int32; }

            public struct Bad : Clonable
            {
                public v: int32;
                public func Clone(this&) -> Other { return new Other { v = 1 }; }
            }
            """);

        Assert.True(mismatch.HasErrors);
        Assert.Contains(mismatch.Diagnostics, static d => d.Message.Contains("Clone"));

        var dynErr = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface Clonable
            {
                func Clone(this&) -> self;
            }

            public struct Good : Clonable
            {
                public v: int32;
                public func Clone(this&) -> self { return new self { v = this->v }; }
            }

            public func BadDyn(c: Clonable&) -> ()
            {
                let _x = c->Clone();
            }
            """);

        Assert.Contains(dynErr.Diagnostics, static d => d.Code == "MH0587");

        var topLevelErr = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func Outside() -> self
            {
                return 0;
            }
            """);

        Assert.Contains(topLevelErr.Diagnostics, static d => d.Code == "MH0613");
    }

    [Fact]
    public void SelfType_InBaseClauseAndInheritedInterface_RebindsToSubclassType()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface Factory
            {
                func MakeDefault() -> self;
            }

            public interface Eq<T = self>
            {
                func Same(this&, other: T&) -> bool;
            }

            public unsealed struct Base : Factory, Eq
            {
                public id: int32;

                public func MakeDefault() -> self
                {
                    return new Base { id = 0 };
                }

                public func Same(this&, other: Base&) -> bool
                {
                    return true;
                }
            }

            public struct EmptyDerived : Base;

            public struct CustomDerived : Base
            {
                public extra: int32;

                func Factory.MakeDefault() -> self
                {
                    return new CustomDerived { id = 1, extra = 2 };
                }
            }

            public func CreateNew<T>() -> T where T : Factory
            {
                return T.MakeDefault();
            }

            public func CheckSame<T>(a: T&, b: T&) -> bool where T : Eq
            {
                return a->Same(b);
            }

            public func Run() -> bool
            {
                let e: EmptyDerived = CreateNew::<EmptyDerived>();
                let c: CustomDerived = CreateNew::<CustomDerived>();
                return CheckSame::<CustomDerived>(&c, &c);
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(static d => $"{d.Code} L{d.Span.StartLocation.Line}: {d.Message}")));
    }
}
