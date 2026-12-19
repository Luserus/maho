namespace Maho.Tests;

public sealed class ReadonlyFieldsAndLifetimeInferenceTests
{
    private const string Prelude = CompilerTestBed.FullPrelude;

    [Fact]
    public void InstanceFieldMut_Rejected_WhileStaticMutAllowed()
    {
        var badInstanceMut = Compilation.FromSource(Prelude + """
            public struct Counter
            {
                public mut count: int32;
            }
            """);

        Assert.Contains(badInstanceMut.Diagnostics, d => d.Code == "MH0128" && d.Message.Contains("mut"));

        var okStaticMut = Compilation.FromSource(Prelude + """
            public struct Counter
            {
                public static mut total: int32 = 0;
                public value: int32;

                public func Inc(this mut&) -> ()
                {
                    this->value = 1;
                    Counter.total = 1;
                }
            }
            """);

        Assert.False(okStaticMut.HasErrors, string.Join("\n", okStaticMut.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Readonly_RejectedOutsideInstanceFields_AndConflictsWithMutOrConst()
    {
        var badStaticReadonly = Compilation.FromSource(Prelude + """
            public struct Config
            {
                public static readonly max: int32 = 10;
            }
            """);
        Assert.Contains(badStaticReadonly.Diagnostics, d => d.Code == "MH0128" && d.Message.Contains("readonly"));

        var badGlobalReadonly = Compilation.FromSource(Prelude + """
            public static readonly let limit: int32 = 5;
            """);
        Assert.Contains(badGlobalReadonly.Diagnostics, d => d.Code == "MH0128" && d.Message.Contains("readonly"));

        var badLocalReadonly = Compilation.FromSource(Prelude + """
            public func Run() -> ()
            {
                readonly let x: int32 = 1;
            }
            """);
        Assert.Contains(badLocalReadonly.Diagnostics, d => d.Code == "MH0128" && d.Message.Contains("readonly"));

        var badConflictMut = Compilation.FromSource(Prelude + """
            public struct Bad
            {
                public readonly mut x: int32;
            }
            """);
        Assert.True(badConflictMut.HasErrors);

        var badConflictConst = Compilation.FromSource(Prelude + """
            public struct Bad
            {
                public const readonly x: int32 = 1;
            }
            """);
        Assert.True(badConflictConst.HasErrors);
    }

    [Fact]
    public void ReadonlyInstanceField_AllowsInitAndWholeOverwrite_ForbidsPostInitMutationAndInteriorMutation()
    {
        var okInitAndOverwrite = Compilation.FromSource(Prelude + """
            public struct Inner
            {
                public val: int32;
                public func Bump(this mut&) -> () { this->val = 1; }
            }

            public struct Record : Constructor<int32>
            {
                public readonly id: int32;
                public readonly inner: Inner;
                public mutable: int32;

                func Constructor.Init(this mut&, id: int32) -> ()
                {
                    this->id = id;
                    this->inner = new Inner { val = id };
                    this->mutable = 0;
                }

                public func SetMutable(this mut&, v: int32) -> ()
                {
                    this->mutable = v;
                }
            }

            public func Run() -> ()
            {
                let mut r: Record = new Record(1);
                r.mutable = 2;
                r = new Record { id = 3, inner = new Inner { val = 4 }, mutable = 5 };
            }
            """);
        Assert.False(okInitAndOverwrite.HasErrors, string.Join("\n", okInitAndOverwrite.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var badMutations = Compilation.FromSource(Prelude + """
            public struct Inner
            {
                public val: int32;
                public func Bump(this mut&) -> () { this->val = 1; }
            }

            public struct Record
            {
                public readonly id: int32;
                public readonly inner: Inner;

                public func TryMutateSelf(this mut&) -> ()
                {
                    this->id = 10;
                    this->inner.val = 20;
                    this->inner.Bump();
                }
            }

            public func Run() -> ()
            {
                let mut r: Record = new Record { id = 1, inner = new Inner { val = 2 } };
                r.id = 9;
                r.inner.val = 8;
                r.inner.Bump();
                let badBorrow: int32 mut& = &mut r.id;
            }
            """);
        Assert.True(badMutations.HasErrors);
        Assert.Equal(7, badMutations.Diagnostics.Count(d => d.Code == "MH2038"));
    }

    [Fact]
    public void ReadonlyAndLet_AllowMutIndirectionTarget_WhileForbiddingRebinding()
    {
        var okMutIndirection = Compilation.FromSource(Prelude + """
            public struct BoxedTarget { public val: int32; }

            public struct Holder<'a>
            {
                public readonly target: BoxedTarget mut&'a;
            }

            public func Run<'a>(t: BoxedTarget mut&'a) -> ()
            {
                let r: BoxedTarget mut&'a = t;
                r->val = 10;

                let mut h: Holder<'a> = new Holder<'a> { target = t };
                h.target->val = 20;
            }
            """);
        Assert.False(okMutIndirection.HasErrors, string.Join("\n", okMutIndirection.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var badRebind = Compilation.FromSource(Prelude + """
            public struct BoxedTarget { public val: int32; }

            public struct Holder<'a>
            {
                public readonly target: BoxedTarget mut&'a;
            }

            public func Run<'a>(a: BoxedTarget mut&'a, b: BoxedTarget mut&'a) -> ()
            {
                let r: BoxedTarget mut&'a = a;
                r = b;

                let mut h: Holder<'a> = new Holder<'a> { target = a };
                h.target = b;
            }
            """);
        Assert.True(badRebind.Diagnostics.Count(d => d.Code is "MH2020" or "MH2021" or "MH2024" or "MH2025" or "MH0513" or "MH0514" || d.Message.Contains("immutable", StringComparison.OrdinalIgnoreCase) || d.Message.Contains("readonly", StringComparison.OrdinalIgnoreCase)) >= 2,
            string.Join("\n", badRebind.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void MethodAndFreeFunction_LifetimeInference_BindsWithoutSelfMapping_AndRejectsMismatch()
    {
        var okInferred = Compilation.FromSource(Prelude + """
            public trait Codec
            {
                func Borrow<'a>(this&'a) -> int32&'a;
            }

            public func ForwardFromReceiver<'a>(codec: Codec&'a) -> int32&'a
            {
                let borrowed = codec->Borrow();
                return borrowed;
            }

            public func Pick<'a>(x: int32&'a, y: int32&'a) -> int32&'a => x;

            public func ForwardPick<'a>(a: int32&'a, b: int32&'a) -> int32&'a
            {
                return Pick(a, b);
            }
            """);
        Assert.False(okInferred.HasErrors, string.Join("\n", okInferred.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var badMismatch = Compilation.FromSource(Prelude + """
            public trait Codec
            {
                func Borrow<'a>(this&'a) -> int32&'a;
            }

            public func EscapeShorter<'a>(codec: Codec&'a) -> int32&'static
            {
                return codec->Borrow();
            }
            """);
        Assert.Contains(badMismatch.Diagnostics, d => d.Code == "MH1009");
    }
}
