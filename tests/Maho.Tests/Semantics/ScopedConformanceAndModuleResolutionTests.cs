using System.Linq;
using Maho.Resolution;
using Miryo.Build;
using Xunit;

namespace Maho.Tests.Semantics;

public sealed class ScopedConformanceAndModuleResolutionTests
{
    private const string SharedIfaceModule = CompilerTestBed.FullPrelude + """
        public unsealed trait Bar
        {
            func Baz(this&) -> int32;
        }

        public struct Foo
        {
            public v: int32;
        }

        public struct Holder<T> where T : Bar
        {
            public tag: int32;
        }
        """;

    [Fact]
    public void DefaultBaseListVisibility_IsPublic_AcrossModules()
    {
        var modA = CompilerTestBed.CompileWithPrelude("""
            public trait Greetable
            {
                func Greet(this&) -> int32;
            }

            public struct Person : Greetable
            {
                public id: int32;
                public func Greet(this&) -> int32 { return this->id; }
            }
            """,
            "ModA.mh",
            new CompilationOptions { ModuleName = "ModA" });

        Assert.False(modA.HasErrors);

        var modB = Compilation.FromSource("""
            public func ReadGreeting(g: Greetable&) -> int32
            {
                return g->Greet();
            }

            public func Run() -> int32
            {
                let p: Person = new Person { id = 42 };
                return ReadGreeting(&p);
            }
            """,
            "ModB.mh",
            new CompilationOptions { ModuleName = "ModB" },
            referencedCompilations: [CompilerTestBed.CachedFullPrelude, modA]);

        Assert.False(modB.HasErrors);
    }

    [Fact]
    public void SingleDefinitionDuplicateTrait_ReportsMH0565()
    {
        var onStruct = CompilerTestBed.CompileWithPrelude("""
            public trait Bar { func Baz(this&) -> int32; }

            public struct Foo : private Bar, public Bar
            {
                func Bar.Baz(this&) -> int32 { return 1; }
            }
            """);

        Assert.True(onStruct.HasErrors);
        Assert.Contains(onStruct.Diagnostics, d => d.Code == "MH0565");

        var onExt = Compilation.FromSource(SharedIfaceModule + """
            public extension Foo : private Bar, Bar
            {
                func Bar.Baz(this&) -> int32 { return 1; }
            }
            """);

        Assert.True(onExt.HasErrors);
        Assert.Contains(onExt.Diagnostics, d => d.Code == "MH0565");
    }

    [Fact]
    public void MultipleNonPrivateConformancesInSameModule_ReportMH0565()
    {
        var structAndExt = CompilerTestBed.CompileWithPrelude("""
            public trait Bar { func Baz(this&) -> int32; }

            public struct Foo : Bar
            {
                func Bar.Baz(this&) -> int32 { return 1; }
            }

            public extension Foo : internal Bar
            {
                func Bar.Baz(this&) -> int32 { return 2; }
            }
            """);

        Assert.True(structAndExt.HasErrors);
        Assert.Contains(structAndExt.Diagnostics, d => d.Code == "MH0565");

        var twoExts = Compilation.FromSource(SharedIfaceModule + """
            public extension Foo : Bar
            {
                func Bar.Baz(this&) -> int32 { return 1; }
            }

            public extension Foo : internal Bar
            {
                func Bar.Baz(this&) -> int32 { return 2; }
            }
            """);

        Assert.True(twoExts.HasErrors);
        Assert.Contains(twoExts.Diagnostics, d => d.Code == "MH0565");
    }

    [Fact]
    public void MultipleSeparatePrivateExtensions_CoexistWithDistinctSemanticConformances()
    {
        var compilation = Compilation.FromSource(SharedIfaceModule + """
            public func Consume(b: Bar&) -> int32 { return b->Baz(); }

            public extension Foo : private Bar
            {
                func Bar.Baz(this&) -> int32 { return 10; }
                private func RunA(this&) -> int32 { return Consume(this); }
                private func CallBazA(this&) -> int32 { return (this as Bar&)->Baz(); }
            }

            public extension Foo : private Bar
            {
                func Bar.Baz(this&) -> int32 { return 20; }
                private func RunB(this&) -> int32 { return Consume(this); }
                private func CallBazB(this&) -> int32 { return (this as Bar&)->Baz(); }
            }
            """,
            "MyMod.mh",
            new CompilationOptions { ModuleName = "MyMod" });

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var barSym = compilation.Context.TypeSymbols.Single(t => t.Name.Text == "Bar");
        var barHandle = ResolutionContext.FindHandleInScope(barSym);
        var fooConfs = compilation.Context.Conformances
            .Where(c => c.TargetType.ToDisplayString(compilation.Context) == "Foo" && c.TraitHandle == barHandle)
            .ToList();
        Assert.Equal(2, fooConfs.Count);
        Assert.NotSame(fooConfs[0], fooConfs[1]);
        Assert.NotEqual(fooConfs[0].OwnerHandle, fooConfs[1].OwnerHandle);
        Assert.All(fooConfs, c => Assert.Equal(Accessibility.Private, c.Accessibility));
        Assert.Equal(2, fooConfs.SelectMany(c => c.MethodMap.Values).Distinct().Count());
    }

    [Fact]
    public void PrivateConformance_StrictlyBodyScoped_ShadowsOuterAndRejectsOutside_MH0566()
    {
        var shadowsOuter = CompilerTestBed.CompileWithPrelude("""
            public trait Bar { func Baz(this&) -> int32; }

            public struct Foo : Bar
            {
                public v: int32;
                func Bar.Baz(this&) -> int32 { return 1; }
            }

            public func TakeBar(b: Bar&) -> int32 { return b->Baz(); }

            public extension Foo : private Bar
            {
                func Bar.Baz(this&) -> int32 { return 2; }
                public func InsideShadow(this&) -> int32
                {
                    return TakeBar(this);
                }
            }

            public func OutsidePublic() -> int32
            {
                let f: Foo = new Foo { v = 0 };
                return TakeBar(&f);
            }
            """,
            "ModShadow.mh",
            new CompilationOptions { ModuleName = "ModShadow" });

        Assert.False(shadowsOuter.HasErrors);
        var barSym = shadowsOuter.Context.TypeSymbols.Single(t => t.Name.Text == "Bar");
        var barHandle = ResolutionContext.FindHandleInScope(barSym);
        var fooConfs = shadowsOuter.Context.Conformances
            .Where(c => c.TargetType.ToDisplayString(shadowsOuter.Context) == "Foo" && c.TraitHandle == barHandle)
            .ToList();
        Assert.Equal(2, fooConfs.Count);
        var publicConf = fooConfs.Single(c => c.Accessibility == Accessibility.Public);
        var privateConf = fooConfs.Single(c => c.Accessibility == Accessibility.Private);

        var boundConfs = shadowsOuter.Context.ResolvedTree.Conformances.Values.ToList();
        Assert.Contains(privateConf, boundConfs);
        Assert.Contains(publicConf, boundConfs);

        var outsideInaccessible = Compilation.FromSource(SharedIfaceModule + """
            public func TakeBar(b: Bar&) -> int32 { return b->Baz(); }

            public extension Foo : private Bar
            {
                func Bar.Baz(this&) -> int32 { return 2; }
            }

            public func Run() -> int32
            {
                let f: Foo = new Foo { v = 0 };
                return TakeBar(&f);
            }
            """);

        Assert.True(outsideInaccessible.HasErrors);
        Assert.Contains(outsideInaccessible.Diagnostics, d => d.Code == "MH0566");
    }

    [Fact]
    public void LowerVisibilityConformanceReturn_WithoutDyn_Succeeds_WhileDynOnTrait_ReportsMH0583()
    {
        var validReturn = CompilerTestBed.CompileWithPrelude("""
            public trait Bar { func Baz(this&) -> int32; }

            public struct Foo : Bar
            {
                func Bar.Baz(this&) -> int32 { return 1; }
            }

            public extension Foo : private Bar
            {
                func Bar.Baz(this&) -> int32 { return 2; }
                public func Escape(this&) -> Bar&
                {
                    return this;
                }
            }
            """);

        Assert.False(validReturn.HasErrors, string.Join("\n", validReturn.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var badDynOnTrait = CompilerTestBed.CompileWithPrelude("""
            public trait Bar { func Baz(this&) -> int32; }

            public struct Foo : Bar
            {
                func Bar.Baz(this&) -> int32 { return 1; }
            }

            public extension Foo : private Bar
            {
                func Bar.Baz(this&) -> int32 { return 2; }

                public func EscapeDynRef(this&) -> dyn Bar&
                {
                    return this;
                }
            }
            """);

        Assert.True(badDynOnTrait.HasErrors);
        Assert.Contains(badDynOnTrait.Diagnostics, d => d.Code == "MH0583");
    }

    [Fact]
    public void CrossModuleConformances_InternalIsolated_AndPublicDisambiguatedWithModuleQualifier()
    {
        var baseTypes = Compilation.FromSource(SharedIfaceModule + """
            public func TakeBar(b: Bar&) -> int32 { return b->Baz(); }
            public func Pick<T>(item: T&) -> int32 where T : Bar { return 1; }
            """,
            "Core.mh",
            new CompilationOptions { ModuleName = "Core" });
        Assert.False(baseTypes.HasErrors);

        var modInternalA = Compilation.FromSource("""
            public extension Foo : internal Bar
            {
                func Bar.Baz(this&) -> int32 { return 100; }
            }

            public func RunA() -> int32
            {
                let f: Foo = new Foo { v = 1 };
                return TakeBar(&f);
            }
            """,
            "ModInternalA.mh",
            new CompilationOptions { ModuleName = "ModInternalA" },
            referencedCompilations: [baseTypes]);
        Assert.False(modInternalA.HasErrors);

        var modInternalB = Compilation.FromSource("""
            public extension Foo : internal Bar
            {
                func Bar.Baz(this&) -> int32 { return 200; }
            }

            public func RunB() -> int32
            {
                let f: Foo = new Foo { v = 2 };
                return TakeBar(&f);
            }
            """,
            "ModInternalB.mh",
            new CompilationOptions { ModuleName = "ModInternalB" },
            referencedCompilations: [baseTypes]);
        Assert.False(modInternalB.HasErrors);

        var modPubA = Compilation.FromSource("""
            public extension Foo : public Bar
            {
                func Bar.Baz(this&) -> int32 { return 10; }
            }
            """,
            "ModPubA.mh",
            new CompilationOptions { ModuleName = "ModPubA" },
            referencedCompilations: [baseTypes]);
        Assert.False(modPubA.HasErrors);

        var modPubB = Compilation.FromSource("""
            public extension Foo : public Bar
            {
                func Bar.Baz(this&) -> int32 { return 20; }
            }
            """,
            "ModPubB.mh",
            new CompilationOptions { ModuleName = "ModPubB" },
            referencedCompilations: [baseTypes]);
        Assert.False(modPubB.HasErrors);

        var modCAmbiguous = Compilation.FromSource("""
            public func Run() -> int32
            {
                let f: Foo = new Foo { v = 0 };
                return TakeBar(&f);
            }
            """,
            "ModC.mh",
            new CompilationOptions { ModuleName = "ModC" },
            referencedCompilations: [baseTypes, modPubA, modPubB]);

        Assert.True(modCAmbiguous.HasErrors);
        Assert.Contains(modCAmbiguous.Diagnostics, d => d.Code == "MH0567");

        var modCDisambig = Compilation.FromSource("""
            extern alias ModPubA;
            extern alias ModPubB;

            public struct PairHolders
            {
                public first: Holder<Foo as ModPubA::Bar>;
                public second: Holder<Foo as ModPubB::Bar>;
            }

            public func Run() -> int32
            {
                let f: Foo = new Foo { v = 0 };
                let a: int32 = (f as ModPubA::Bar).Baz();
                let b: int32 = TakeBar(&f as ModPubB::Bar&);
                let c: int32 = Pick::<Foo as ModPubA::Bar>(&f);
                return a;
            }
            """,
            "ModC.mh",
            new CompilationOptions
            {
                ModuleName = "ModC",
                ReferencedAliases = ["global", "global,ModPubA", "global,ModPubB"]
            },
            referencedCompilations: [baseTypes, modPubA, modPubB]);

        Assert.False(modCDisambig.HasErrors, string.Join("\n", modCDisambig.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var pairSym = modCDisambig.Context.TypeSymbols.Single(t => t.Name.Text == "PairHolders");
        var pairScope = pairSym.EnclosingScope.GetChildScope(ResolutionContext.FindHandleInScope(pairSym))!;
        var firstField = pairScope.Symbols.Values.OfType<FieldSymbol>().Single(f => f.Name.Text == "first");
        var secondField = pairScope.Symbols.Values.OfType<FieldSymbol>().Single(f => f.Name.Text == "second");
        Assert.NotEqual(firstField.Type, secondField.Type);

        var modCLocalOverride = Compilation.FromSource("""
            public extension Foo : internal Bar
            {
                func Bar.Baz(this&) -> int32 { return 30; }
            }

            public func Run() -> int32
            {
                let f: Foo = new Foo { v = 0 };
                return TakeBar(&f);
            }
            """,
            "ModCOverride.mh",
            new CompilationOptions { ModuleName = "ModCOverride" },
            referencedCompilations: [baseTypes, modPubA, modPubB]);

        Assert.False(modCLocalOverride.HasErrors);
    }

    [Fact]
    public void SymbolicModules_DuplicateNamesWithExternUsing_AndGlobalSelfLookup()
    {
        var stdMod = Compilation.FromSource(CompilerTestBed.FullPrelude,
            "Std.mh",
            new CompilationOptions { ModuleName = "Std" });

        var modDupOne = Compilation.FromSource("""
            public func OnlyOne() -> int32 { return 1; }
            public func Shared() -> int32 { return 10; }
            """,
            "DupOne.mh",
            new CompilationOptions { ModuleName = "SameMod" },
            referencedCompilations: [stdMod]);

        var modDupTwo = Compilation.FromSource("""
            public func OnlyTwo() -> int32 { return 2; }
            public func Shared() -> int32 { return 20; }
            """,
            "DupTwo.mh",
            new CompilationOptions { ModuleName = "SameMod" },
            referencedCompilations: [stdMod]);

        var noImplicitModuleQual = Compilation.FromSource("""
            public func Test() -> int32
            {
                return SameMod::Shared();
            }
            """,
            "Consumer.mh",
            new CompilationOptions { ModuleName = "Consumer" },
            referencedCompilations: [stdMod, modDupOne, modDupTwo]);

        Assert.True(noImplicitModuleQual.HasErrors);

        var aliased = Compilation.FromSource("""
            extern alias LibOne;
            extern alias LibTwo;

            public struct SameMod
            {
                public localField: int32;
            }

            public func LocalHelper() -> int32 { return 99; }

            public func Test() -> int32
            {
                let local: SameMod = new SameMod { localField = 3 };
                let LocalHelper: int32 = 1;
                let a: int32 = LibOne::OnlyOne();
                let b: int32 = LibTwo::OnlyTwo();
                let s1: int32 = LibOne::Shared();
                let s2: int32 = LibTwo::Shared();
                let g: int32 = global::LocalHelper();
                return LocalHelper;
            }
            """,
            "Consumer.mh",
            new CompilationOptions
            {
                ModuleName = "Consumer",
                ReferencedAliases = [null, "LibOne", "LibTwo"]
            },
            referencedCompilations: [stdMod, modDupOne, modDupTwo]);

        Assert.False(aliased.HasErrors, string.Join("\n", aliased.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var isolatedCheck = Compilation.FromSource("""
            public func Test() -> int32
            {
                return global::Shared();
            }
            """,
            "Isolated.mh",
            new CompilationOptions
            {
                ModuleName = "Isolated",
                ReferencedAliases = [null, "LibOne", "LibTwo"]
            },
            referencedCompilations: [stdMod, modDupOne, modDupTwo]);

        Assert.True(isolatedCheck.HasErrors);

        var badExternAlias = CompilerTestBed.CompileWithPrelude("""
            extern alias NonExistent;
            public func Test() -> () {}
            """);

        Assert.True(badExternAlias.HasErrors);
        Assert.Contains(badExternAlias.Diagnostics, d => d.Code == "MH0576");
    }

    [Fact]
    public void OptionA_AliasedProject_IsolatesCollidingNamespacesAndMacros_AndAllowsUsingAliasNs()
    {
        var stdMod = Compilation.FromSource(CompilerTestBed.FullPrelude,
            "Std.mh",
            new CompilationOptions { ModuleName = "Std" });

        var v1 = Compilation.FromSource("""
            namespace SharedNs
            {
                public struct Item { public v: int32; }
                public macro $Tag { () => 1; }
            }
            """,
            "V1.mh",
            new CompilationOptions { ModuleName = "Colliding" },
            referencedCompilations: [stdMod]);
        Assert.False(v1.HasErrors);

        var v2 = Compilation.FromSource("""
            namespace SharedNs
            {
                public struct Item { public v: int32; }
                public macro $Tag { () => 2; }
            }
            """,
            "V2.mh",
            new CompilationOptions { ModuleName = "Colliding" },
            referencedCompilations: [stdMod]);
        Assert.False(v2.HasErrors);

        var app = Compilation.FromSource("""
            extern alias V2;

            namespace ConsumerV1
            {
                using SharedNs;
                public func ReadV1() -> Item { return new Item { v = $Tag() }; }
            }

            namespace ConsumerV2
            {
                using V2::SharedNs;
                public func ReadV2() -> Item { return new Item { v = $Tag() }; }
                public func DirectV2() -> V2::SharedNs.Item { return new V2::SharedNs.Item { v = $V2::SharedNs.Tag() }; }
            }
            """,
            "App.mh",
            new CompilationOptions
            {
                ModuleName = "App",
                ReferencedAliases = [null, null, "V2"]
            },
            referencedCompilations: [stdMod, v1, v2]);

        Assert.False(app.HasErrors, string.Join("\n", app.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void MiryoProjectParser_SeparatesNameAndArtifactName()
    {
        string mrpr = """
            Name : "MySymbolicModule";
            ArtifactName : "my-custom-binary";
            """;

        MahoProjectConfiguration config = MahoProjectFileParser.Parse(mrpr);

        Assert.Equal("MySymbolicModule", config.Name);
        Assert.Equal("my-custom-binary", config.ArtifactName);

        Assert.Throws<MahoProjectParseException>(() => MahoProjectFileParser.Parse("ModuleName : \"Legacy\";"));
    }

    [Fact]
    public void ClosedModifier_NonTraitInheritanceRules_EnforcedSameModuleAndCrossModule()
    {
        var libMod = CompilerTestBed.CompileWithPrelude("""
            public struct SealedBase
            {
                public a: int32;
            }

            public closed struct ClosedBase
            {
                public b: int32;
            }

            public unsealed struct UnsealedBase
            {
                public c: int32;
            }

            public struct SameModDerivedFromClosed : ClosedBase
            {
                public d: int32;
            }
            """,
            "LibMod.mh",
            new CompilationOptions { ModuleName = "LibMod" });

        Assert.False(libMod.HasErrors, string.Join("\n", libMod.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var sameModSealedViolation = CompilerTestBed.CompileWithPrelude("""
            public struct SealedBase
            {
                public a: int32;
            }

            public struct DerivedFromSealed : SealedBase
            {
                public b: int32;
            }
            """,
            "SameModViolation.mh",
            new CompilationOptions { ModuleName = "SameModViolation" });

        Assert.True(sameModSealedViolation.HasErrors);
        Assert.Contains(sameModSealedViolation.Diagnostics, d => d.Code == "MH0597" && d.Message.Contains("sealed struct 'SealedBase'"));

        var crossModValid = Compilation.FromSource("""
            public struct ExtFromUnsealed : UnsealedBase
            {
                public x: int32;
            }
            """,
            "CrossModValid.mh",
            new CompilationOptions { ModuleName = "CrossModValid" },
            referencedCompilations: [CompilerTestBed.CachedFullPrelude, libMod]);

        Assert.False(crossModValid.HasErrors, string.Join("\n", crossModValid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var crossModViolations = Compilation.FromSource("""
            public struct ExtFromSealed : SealedBase
            {
                public x: int32;
            }

            public struct ExtFromClosed : ClosedBase
            {
                public y: int32;
            }
            """,
            "CrossModViolations.mh",
            new CompilationOptions { ModuleName = "CrossModViolations" },
            referencedCompilations: [CompilerTestBed.CachedFullPrelude, libMod]);

        Assert.True(crossModViolations.HasErrors);
        Assert.Contains(crossModViolations.Diagnostics, d => d.Code == "MH0597" && d.Message.Contains("sealed struct 'SealedBase'"));
        Assert.Contains(crossModViolations.Diagnostics, d => d.Code == "MH0597" && d.Message.Contains("closed struct 'ClosedBase' from another module"));
    }

    [Fact]
    public void ClosedModifier_TraitDefaultsRedundantClosedAndCrossModule_BehaveAsSpecified()
    {
        var libMod = CompilerTestBed.CompileWithPrelude("""
            public trait DefaultClosedIface
            {
                func Foo(this&) -> int32;
            }

            public closed trait RedundantClosedIface
            {
                func Bar(this&) -> int32;
            }

            public unsealed trait OpenIface
            {
                func Baz(this&) -> int32;
            }

            public struct SameModImpl : DefaultClosedIface, RedundantClosedIface
            {
                func DefaultClosedIface.Foo(this&) -> int32 { return 1; }
                func RedundantClosedIface.Bar(this&) -> int32 { return 2; }
            }

            public struct ExtTarget
            {
                public v: int32;
            }

            public extension ExtTarget : DefaultClosedIface, RedundantClosedIface
            {
                func DefaultClosedIface.Foo(this&) -> int32 { return 3; }
                func RedundantClosedIface.Bar(this&) -> int32 { return 4; }
            }
            """,
            "LibIfaceMod.mh",
            new CompilationOptions { ModuleName = "LibIfaceMod" });

        // Redundant 'closed' on an trait must produce zero diagnostics (neither errors nor warnings).
        Assert.False(libMod.HasErrors, string.Join("\n", libMod.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Empty(libMod.Diagnostics);

        var crossModOpenOk = Compilation.FromSource("""
            public trait SubOpen : OpenIface
            {
                func Extra(this&) -> int32;
            }

            public struct CrossImpl : OpenIface
            {
                func OpenIface.Baz(this&) -> int32 { return 10; }
            }

            public struct CrossTarget
            {
                public n: int32;
            }

            public extension CrossTarget : OpenIface
            {
                func OpenIface.Baz(this&) -> int32 { return 11; }
            }
            """,
            "CrossModOpen.mh",
            new CompilationOptions { ModuleName = "CrossModOpen" },
            referencedCompilations: [CompilerTestBed.CachedFullPrelude, libMod]);

        Assert.False(crossModOpenOk.HasErrors, string.Join("\n", crossModOpenOk.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var crossModClosedFail = Compilation.FromSource("""
            public struct BadStructImpl : DefaultClosedIface
            {
                func DefaultClosedIface.Foo(this&) -> int32 { return 1; }
            }

            public trait BadSubIface : RedundantClosedIface;

            public extension CrossExtTarget : DefaultClosedIface
            {
                func DefaultClosedIface.Foo(this&) -> int32 { return 2; }
            }

            public struct CrossExtTarget
            {
                public q: int32;
            }
            """,
            "CrossModClosedFail.mh",
            new CompilationOptions { ModuleName = "CrossModClosedFail" },
            referencedCompilations: [CompilerTestBed.CachedFullPrelude, libMod]);

        Assert.True(crossModClosedFail.HasErrors);
        Assert.Equal(3, crossModClosedFail.Diagnostics.Count(d => d.Code == "MH0597"));
    }

    [Fact]
    public void ClosedModifier_IntrinsicsExplicitDeriveRejected_ConflictMH0131_AndContextualKeyword()
    {
        var stdMod = Compilation.FromSource(CompilerTestBed.FullPrelude,
            "StdMod.mh",
            new CompilationOptions { ModuleName = "StdMod" });
        Assert.False(stdMod.HasErrors);

        var validConsumer = Compilation.FromSource("""
            public enum Color
            {
                Red,
                Green
            }

            public struct Point
            {
                public x: int32;
            }

            public func UseContextualClosed() -> int32
            {
                let closed: int32 = 42;
                return closed;
            }
            """,
            "ValidConsumer.mh",
            new CompilationOptions { ModuleName = "ValidConsumer" },
            referencedCompilations: [stdMod]);

        Assert.False(validConsumer.HasErrors, string.Join("\n", validConsumer.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var badExplicitIntrinsics = Compilation.FromSource("""
            public struct BadVal : Struct;
            public struct BadStruct : Struct;
            public struct BadEnum : Enum;
            public struct BadSized : Sized;
            """,
            "BadIntrinsics.mh",
            new CompilationOptions { ModuleName = "BadIntrinsics" },
            referencedCompilations: [stdMod]);

        Assert.True(badExplicitIntrinsics.HasErrors);
        Assert.Equal(4, badExplicitIntrinsics.Diagnostics.Count(d => d.Code == "MH0597"));

        var conflictingMods = Compilation.FromSource("""
            public closed unsealed struct BadCombo;
            """);

        Assert.True(conflictingMods.HasErrors);
        Assert.Contains(conflictingMods.Diagnostics, d => d.Code == "MH0131");
    }
}
