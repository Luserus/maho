using Maho.Diagnostics;
using Maho.Resolution;
using Maho.Tooling;
using Miryo.Build;

namespace Maho.Tests;

public sealed class ManagedAndClassHierarchyTests
{
    private static (int Line, int Column) FindPosition(string text, string marker, int offsetWithinMarker = 0)
    {
        int idx = text.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(idx >= 0, $"Marker '{marker}' not found.");
        int target = idx + offsetWithinMarker;
        int line = 1;
        int col = 1;
        for (int i = 0; i < target; i++)
        {
            if (text[i] == '\n')
            {
                line++;
                col = 1;
            }
            else
            {
                col++;
            }
        }
        return (line, col);
    }

    [Fact]
    public void AllowManaged_DefaultTrue_TracksUsesManagedRuntime_AndOptOutBoundary()
    {
        Assert.True(CompilationOptions.Default.AllowManaged);

        var unmanagedOnly = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Point
            {
                public x: int32;
            }

            public func Run() -> int32
            {
                let p = new Point { x = 7 };
                return p.x;
            }
            """);

        Assert.DoesNotContain(unmanagedOnly.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.False(unmanagedOnly.UsesManagedRuntime);

        var managedUsed = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public class Widget
            {
                public x: int32;
            }

            public func Make() -> int32
            {
                let w = new Widget { x = 9 };
                let o: Object = 42;
                return w.x;
            }
            """);

        Assert.DoesNotContain(managedUsed.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.True(managedUsed.UsesManagedRuntime);
    }

    [Fact]
    public void AllowManaged_False_AllowsDeclarationsAndClassMethods_RejectsUnmanagedUsage_MH2047()
    {
        var opts = CompilationOptions.Default with { AllowManaged = false };

        var allowedInsideClass = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public class Helper
            {
                public v: int32;
            }

            public class Owner
            {
                public static Value: int32 = 10;

                public func Build(this, other: Helper) -> Helper
                {
                    let h = new Helper { v = 5 };
                    return other;
                }
            }

            public func SafeUnmanaged() -> int32
            {
                let mut x = 1;
                let r = ref x;
                return Owner.Value;
            }
            """, options: opts);

        Assert.DoesNotContain(allowedInsideClass.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        var disallowedOutside = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public class Boxed
            {
                public v: int32;
            }

            public func UseManaged(b: Boxed, r: ref int32) -> ()
            {
                let localBox = new Boxed { v = 1 };
                let o: Object = 123;
            }
            """, options: opts);

        Assert.Contains(disallowedOutside.Diagnostics, d => d.Code == "MH2047");
    }

    [Fact]
    public void PragmaManaged_OverridesOptions_AndConflictingFilesEmitMH0166()
    {
        var disableViaPragma = Compilation.FromSource("#pragma managed disable\n" + CompilerTestBed.FullPrelude + """
            public class Node { public id: int32; }
            public func Make() -> () { let n = new Node { id = 1 }; }
            """, options: CompilationOptions.Default with { AllowManaged = true });

        Assert.False(disableViaPragma.Options.AllowManaged);
        Assert.Contains(disableViaPragma.Diagnostics, d => d.Code == "MH2047");

        var enableViaPragma = Compilation.FromSource("#pragma managed enable\n" + CompilerTestBed.FullPrelude + """
            public class Node { public id: int32; }
            public func Make() -> Node { return new Node { id = 1 }; }
            """, options: CompilationOptions.Default with { AllowManaged = false });

        Assert.True(enableViaPragma.Options.AllowManaged);
        Assert.DoesNotContain(enableViaPragma.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        string tempDir = Path.Combine(Path.GetTempPath(), "MahoManagedPragma_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string f1 = Path.Combine(tempDir, "a.mh");
            string f2 = Path.Combine(tempDir, "b.mh");
            File.WriteAllText(f1, "#pragma managed enable\nnamespace A;\npublic func F() -> () {}\n");
            File.WriteAllText(f2, "#pragma managed disable\nnamespace B;\npublic func G() -> () {}\n");

            var multi = Compilation.FromFiles([f1, f2], tempDir);
            Assert.Contains(multi.Diagnostics, d => d.Code == "MH0166");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void MiryoProjectFileAndCliFlag_ForwardAllowManaged()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "MahoMiryoManaged_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string mhFile = Path.Combine(tempDir, "Program.mh");
            string projFile = Path.Combine(tempDir, "App.mrpr");
            File.WriteAllText(mhFile, CompilerTestBed.FullPrelude + "\npublic class A {}\npublic func Main() -> () { let a = new A(); }\n");
            File.WriteAllText(projFile, """
                Name: "App";
                OutputType: bin;
                AllowManaged: false;
                EntryFile: "Program.mh";
                Sources: { SourceFiles: [ "Program.mh" ] }
                """);

            var loaded = MiryoBuildSystem.LoadProject(projFile);
            Assert.False(loaded.AllowManaged);

            string diagFile = Path.Combine(tempDir, "diag.json");
            int cliExit = CommandLine.Run(["--allow-managed=false", "--check", "--color=never", "--diagnostics=json", "-o", diagFile, mhFile]);
            Assert.NotEqual(0, cliExit);
            Assert.Contains("MH2047", File.ReadAllText(diagFile));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void OptionalObjectAndRefType_MinimalUnmanagedPreludePasses_ClassWithoutRootsEmitsMH0619()
    {
        string minimalPrelude = CompilerTestBed.FullPrelude
            .Replace("[IntrinsicType(\"Managed\")]\npublic trait Managed : Layout;", "")
            .Replace("[IntrinsicType(\"Unmanaged\")]\npublic trait Unmanaged : Layout;", "")
            .Replace("[IntrinsicType(\"Object\")]\npublic unsealed class Object;", "")
            .Replace("[IntrinsicType(\"Class\")]\npublic unsealed class Class : Object;", "")
            .Replace("public extension<T> T : ManagedNew<>, ManagedConstructor<> where T : Class\n{\n    [IntrinsicFunction(\"Class.New()\")]\n    func ManagedNew.New() -> T;\n\n    [IntrinsicFunction(\"Class.DefaultInit()\")]\n    func ManagedConstructor.Init(ref mut this) -> ();\n}", "")
            .Replace("public extension<T> T : ManagedNew<>, ManagedConstructor<> where T : Struct, Managed, Sized\n{\n    [IntrinsicFunction(\"Class.New()\")]\n    func ManagedNew.New() -> T;\n\n    [IntrinsicFunction(\"Class.DefaultInit()\")]\n    func ManagedConstructor.Init(ref mut this) -> ();\n}", "")
            .Replace("public managed struct ManagedReference<T> : ManagedArrow<ref T>, ManagedDeref<ref T> where T : Object", "public managed struct ManagedReference<T> where T : ?Sized, ?Managed")
            .Replace("public managed struct MutManagedReference<T> : ManagedArrow<ref mut T>, ManagedDeref<ref mut T> where T : Object", "public managed struct MutManagedReference<T> where T : ?Sized, ?Managed")
            .Replace("[IntrinsicFunction(\"ManagedReference.Deref()\")]\n    func ManagedDeref.Deref(ref this) -> ref T;", "")
            .Replace("[IntrinsicFunction(\"ManagedReference.Arrow()\")]\n    func ManagedArrow.Arrow(ref this) -> ref T;", "")
            .Replace("[IntrinsicFunction(\"MutableManagedReference.Deref()\")]\n    func ManagedDeref.Deref(ref this) -> ref mut T;", "")
            .Replace("[IntrinsicFunction(\"MutableManagedReference.Arrow()\")]\n    func ManagedArrow.Arrow(ref this) -> ref mut T;", "")
            .Replace("public struct Struct : Object, AddressOf<self&>, AddressOfMut<self mut&>", "public struct Struct")
            .Replace("public struct Struct : Object;", "public struct Struct;")
            .Replace("where T : Struct, !Managed, Sized", "where T : Struct, ?Managed, Sized")
            .Replace("where T : ?Sized, !Managed", "where T : ?Sized")
            .Replace("where T : Struct, Unmanaged", "where T : Struct")
            .Replace("where TReturn : ?Managed", "where TReturn : Sized")
            .Replace("where T : ?Managed", "where T : ?Sized")
            .Replace("where T : Object", "where T : ?Sized")
            .Replace(", ?Managed", "");

        var okUnmanaged = Compilation.FromSource(minimalPrelude + """
            public struct Plain { public x: int32; }
            public func Ok() -> int32 { let p = new Plain { x = 1 }; return p.x; }
            """);
        Assert.DoesNotContain(okUnmanaged.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        var missingRoots = Compilation.FromSource(minimalPrelude + """
            public class NeedsRoots { public x: int32; }
            """);
        Assert.Contains(missingRoots.Diagnostics, d => d.Code == "MH0619");
    }

    [Fact]
    public void CrossKindInheritance_CategoryBounds_And_ManagedIsolationMatrix()
    {
        // MH0620: struct cannot inherit class (except Struct : Object), class cannot inherit struct
        var badCrossKind = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public unsealed struct SBase { public a: int32; }
            public unsealed class CBase { public a: int32; }
            public struct BadStruct : CBase { public b: int32; }
            public class BadClass : SBase { public b: int32; }
            """);
        Assert.Contains(badCrossKind.Diagnostics, d => d.Code == "MH0620" && d.Message.Contains("BadStruct"));
        Assert.Contains(badCrossKind.Diagnostics, d => d.Code == "MH0620" && d.Message.Contains("BadClass"));

        // MH0621: generic category bounds (default T requires Unmanaged+Struct, T: Managed rejects Struct, T: Class rejects managed struct)
        var badGenericBounds = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public managed struct MVal { public a: int32; }
            public class CVal { public a: int32; }
            public func NeedDefault<T>(x: T) -> () {}
            public func NeedManaged<T>(x: T) -> () where T : Managed {}
            public func NeedRef<T>(x: T) -> () where T : Class {}

            public func Test() -> ()
            {
                let c = new CVal { a = 1 };
                NeedDefault::<CVal>(c);
                NeedManaged::<int32>(1);
                let m = new MVal { a = 2 };
                NeedRef::<MVal>(m);
            }
            """);
        Assert.Equal(3, badGenericBounds.Diagnostics.Count(d => d.Code == "MH0621"));

        // MH0622 (untagged managed union), MH0623 (unmanaged holding managed), MH0624 (trait segregation),
        // MH0625 (ManagedReference in field), MH0626 (unsized field in managed), MH3003 (managed class warning),
        // and payload-less managed enum allowed.
        var isolation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public managed enum FlagEnum { On, Off }
            public managed class RedundantManagedClass { public a: int32; }
            public class CItem { public a: int32; }
            public trait IUnmanaged { func Foo(this&) -> (); }
            public managed trait IManaged { func Bar(this) -> (); }

            public untagged managed union BadUntaggedManaged { a: int32, b: CItem; }
            public struct UnmanagedHoldingClass { public c: CItem; }
            public class BadDynAndUnmanagedIface : IUnmanaged
            {
                public f: int32;
                public g: ref int32;
                public tail: int32[];
                func IUnmanaged.Foo(this&) -> () {}
            }
            public func BadDyn() -> ()
            {
                let x: dyn IManaged = new BadDynAndUnmanagedIface { f = 1 };
            }
            """);

        Assert.Contains(isolation.Diagnostics, d => d.Code == "MH3003");
        Assert.Contains(isolation.Diagnostics, d => d.Code == "MH0622");
        Assert.Contains(isolation.Diagnostics, d => d.Code == "MH0623");
        Assert.Contains(isolation.Diagnostics, d => d.Code == "MH0624");
        Assert.Contains(isolation.Diagnostics, d => d.Code == "MH0625");
        Assert.Contains(isolation.Diagnostics, d => d.Code == "MH0626");
        Assert.Contains(isolation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("dyn"));
    }

    [Fact]
    public void ClassMultipleInheritance_VirtualOverride_FinalizerSplit_And_ManagedOperators()
    {
        var comp = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public managed trait ManagedAddition<TRhs, TOut> where TRhs : Object where TOut : Object
            {
                [OperatorFunction("ManagedAddition")]
                func Add(this, rhs: TRhs) -> TOut;
            }

            public unsealed class LeftBase
            {
                public virtual func Greet(this) -> int32 { return 1; }
            }

            public unsealed class RightBase
            {
                public x: int32;
            }

            public class Derived : LeftBase, RightBase, Finalizer, ManagedAddition<Derived, Derived>
            {
                public override func Greet(this) -> int32 { return 2; }
                func Finalizer.Finalize(ref mut this) -> () {}
                func ManagedAddition.Add(this, rhs: Derived) -> Derived { return rhs; }
            }

            public managed struct OwnedManaged : Finalizer
            {
                public id: int32;
                func Finalizer.Finalize(ref mut this) -> () {}
            }

            public unsafe func AcceptObjPtr(p: Object*, c: Derived*) -> () {}

            public func UseAll(d1: Derived, d2: Derived) -> int32
            {
                let m1 = new OwnedManaged { id = 10 };
                let m2 = m1;
                let n = m1.id;
                let a = d1 + d2;
                return a.Greet();
            }
            """);

        // Finalizer on Derived (class) is GC-only so d1 can be used twice (Copy handle),
        // while OwnedManaged (managed struct) implements Finalizer so Move applies and reusing m1 after move errors!
        Assert.DoesNotContain(comp.Diagnostics, d => d.Message.Contains("Derived") && d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(comp.Diagnostics, d => d.Code == "MH0620" || d.Code == "MH0624" || d.Code == "MH0621");
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH1001"); // Use-after-move of OwnedManaged (m1)
    }

    [Fact]
    public void ManagedKeyword_And_ClassTokens_ProduceAccurateSemanticTokensAndHover()
    {
        string source = CompilerTestBed.FullPrelude + """

            public managed struct BoxedPair
            {
                public first: int32;
            }

            public class Worker
            {
                public func Work(this, r: ref int32) -> () {}
            }
            """;

        var comp = Compilation.FromSource(source);
        Assert.DoesNotContain(comp.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        var tree = comp.SyntaxTrees[0];
        var model = comp.GetSemanticModel(tree)!;
        var tokens = model.GetSemanticTokens();

        var (mLine, mCol) = FindPosition(source, "managed struct BoxedPair");
        Assert.Contains(tokens, t => t.Line == mLine && t.Column == mCol && t.Length == "managed".Length && t.TokenType == "modifier");

        var (wLine, wCol) = FindPosition(source, "class Worker\n", "class ".Length);
        Assert.Contains(tokens, t => t.Line == wLine && t.Column == wCol && t.Length == "Worker".Length && t.TokenType == "class");

        var hoverWorker = comp.GetHover(tree.FilePath, wLine, wCol);
        Assert.NotNull(hoverWorker);
        Assert.Contains("class Worker", hoverWorker!.DisplayString);

        var (bpLine, bpCol) = FindPosition(source, "BoxedPair");
        var hoverBp = comp.GetHover(tree.FilePath, bpLine, bpCol);
        Assert.NotNull(hoverBp);
        Assert.Contains("managed struct BoxedPair", hoverBp!.DisplayString);
    }

    [Fact]
    public void SamplesStdCore_CompilesCleanlyWithManagedIntrinsics()
    {
        var comp = CompilerTestBed.CachedStdCoreComp;
        Assert.DoesNotContain(comp.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void ManagedRefReceivers_ManagedNew_ManagedConstructor_And_ManagedStaticConstructor_WorkEndToEnd()
    {
        var comp = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Pool { public seed: int32; }

            public managed struct Counter
            {
                public value: int32;

                public func Read(ref this) -> int32 { return this.value; }
                public func Bump(ref mut this, delta: int32) -> () { this.value = delta; }
            }

            public class Widget : ManagedNew<Pool>, ManagedConstructor<int32>, ManagedStaticConstructor
            {
                public counter: Counter;

                func ManagedStaticConstructor.StaticInit() -> () { }

                func ManagedNew.New(pool: Pool) -> Widget
                {
                    return new Widget(pool.seed);
                }

                func ManagedConstructor.Init(ref mut this, initial: int32) -> ()
                {
                    this.counter = new Counter { value = initial };
                }

                public func Advance(ref mut this, amount: int32) -> int32
                {
                    this.counter.Bump(amount);
                    return this.counter.Read();
                }
            }

            public unsealed class UnsealedBase : ManagedConstructor<int32>
            {
                public id: int32;
                func ManagedConstructor.Init(ref mut this, id: int32) -> () { this.id = id; }
            }

            public class DerivedNoCtor : UnsealedBase;

            public func Exercise(pool: Pool) -> int32
            {
                let mut w: Widget = new(pool) Widget(10);
                let res = w.Advance(5);
                let baseObj = new UnsealedBase(7);
                let derived = new DerivedNoCtor();
                let _ = baseObj.id;
                let _ = derived.id;
                return res;
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Single(comp.Context.StaticConstructors);

        var widgetSym = Assert.Single(comp.Context.TypeSymbols, t => t.Name.Text == "Widget");
        var ctorSym = comp.Context.FunctionSymbols.First(m => m.Parent == ResolutionContext.FindHandleInScope(widgetSym) && ResolutionContext.IsConstructorMethod(comp.Context, m));
        Assert.Equal("Init", ctorSym.Name.Text);
        Assert.Equal(ReceiverKind.MutManagedReference, comp.Context.GetParameterSymbol(ctorSym.Parameters[0])!.ReceiverKind);

        var derivedSym = Assert.Single(comp.Context.TypeSymbols, t => t.Name.Text == "DerivedNoCtor");
        Assert.DoesNotContain(comp.Context.Conformances, c => c.OwnerHandle == ResolutionContext.FindHandleInScope(derivedSym) && c.TraitHandle == comp.Context.DiscoveredOperators.GetOperators(OperatorKind.ManagedConstructor).First().TraitHandle);

        // Immutable 'ref this' rejects field mutation and calling 'ref mut this' without mut place
        var mutErr = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public managed struct Boxed
            {
                public x: int32;
                public func BadMut(ref this) -> () { this.x = 1; }
                public func Mutate(ref mut this) -> () { this.x = 2; }
            }

            public func Caller(b: Boxed) -> ()
            {
                b.Mutate();
            }
            """);
        Assert.Contains(mutErr.Diagnostics, d => d.Code == "MH2038" && d.Message.Contains("immutable"));
        Assert.Contains(mutErr.Diagnostics, d => d.Code == "MH2038" && d.Message.Contains("ref mut this"));

        // Invalid managed operator placements / signatures report MH0560
        var invalidOps = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public trait BadManagedInUnmanaged
            {
                [OperatorFunction("ManagedConstructor")]
                func Init(ref mut this) -> ();
            }

            public managed trait BadFinalizerReceiver
            {
                [OperatorFunction("Finalizer")]
                func Finalize(this mut&) -> ();
            }
            """);
        Assert.Contains(invalidOps.Diagnostics, d => d.Code == "MH0560" && d.Message.Contains("managed trait"));
        Assert.Contains(invalidOps.Diagnostics, d => d.Code == "MH0560" && d.Message.Contains("ref mut this"));
    }

    [Fact]
    public void ManagedBoundaries_ForbidTraitRefs_EnforceStaticAndDisallowHeapAddressOf_WhileAllowingUnsafeClassPtr()
    {
        // Unmanaged trait ref coercion from class/managed errors MH0624, while unsafe Pointer cast MyClass* -> Layout* succeeds
        var traitCoercion = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public class Node { public v: int32; }
            public managed struct MVal { public v: int32; }

            public unsafe func AcceptLayoutPtr(p: Layout*) -> () {}
            public func AcceptLayoutRef(r: Layout&) -> () {}

            public unsafe func TestPtr(n: Node*, m: MVal) -> ()
            {
                AcceptLayoutPtr(n as Layout*);
            }

            public func BadRef(n: Node, m: MVal) -> ()
            {
                let badDyn: dyn Layout = n;
                let badAs = m as Layout;
                AcceptLayoutRef(&m);
            }
            """);
        Assert.Contains(traitCoercion.Diagnostics, d => d.Code == "MH0624");
        Assert.DoesNotContain(traitCoercion.Diagnostics, d => d.Span.Start > 0 && d.Severity == DiagnosticSeverity.Error && d.Message.Contains("AcceptLayoutPtr"));

        // Non-'static borrow in managed field rejected MH1009, while Box<int32> and Str&'static allowed
        var staticFieldCheck = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct BorrowView<'a> { public ptr: int32&'a; }
            public class BadHolder<'a>
            {
                public b: int32&'a;
                public v: BorrowView<'a>;
            }
            public class GoodHolder
            {
                public owned: Box<int32>;
                public name: Str&'static;
            }
            """);
        Assert.Contains(staticFieldCheck.Diagnostics, d => d.Code == "MH1009");
        Assert.DoesNotContain(staticFieldCheck.Diagnostics, d => d.Message.Contains("GoodHolder"));
    }

    [Fact]
    public void StructBound_WithoutUnmanaged_DoesNotGrantAddressOf_While_StructAndUnmanaged_AndDefaultT_Do()
    {
        var comp = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public managed struct MPoint { public x: int32; }
            public struct UPoint { public x: int32; }

            public func DefaultT<T>(mut v: T) -> ()
            {
                let r: T& = &v;
            }

            public func UnmanagedStructT<T>(mut v: T) -> () where T : Struct, !Managed
            {
                let r: T& = &v;
            }

            public func CategoryStructOnly<T>(mut v: T) -> () where T : Struct, ?Managed
            {
                let r = &v;
            }

            public func CategoryStructRefType<T>(r: T&) -> () where T : Struct, ?Managed {}

            public func TestCallers() -> ()
            {
                let mut u = new UPoint { x = 1 };
                let mut m = new MPoint { x = 2 };
                DefaultT::<UPoint>(u);
                UnmanagedStructT::<UPoint>(u);
                CategoryStructRefType::<MPoint>(ref m); // MPoint satisfies T : Struct, fails T& at declaration site
            }
            """);

        // CategoryStructOnly (&v) and CategoryStructRefType (T&) reject AddressOf/Reference without Unmanaged
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH2002" && d.Span.Start > 0);
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH0621");
        Assert.DoesNotContain(comp.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && (d.Message.Contains("DefaultT") || d.Message.Contains("UnmanagedStructT")));
    }
}
