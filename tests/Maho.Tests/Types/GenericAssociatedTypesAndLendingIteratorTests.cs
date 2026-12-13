using Maho.Resolution;

namespace Maho.Tests;

public sealed class GenericAssociatedTypesAndLendingIteratorTests
{
    private const string Prelude = CompilerTestBed.FullPrelude + """
        public interface Implicit<TFrom, TTo>
        {
            [OperatorFunction("ImplicitCast")]
            func Implicit(from: TFrom) -> TTo;
        }

        [IntrinsicType("Optional")]
        public enum Optional<T> : Enum, Implicit<T, Optional<T>>
        {
            Some(value: T),
            None;

            [IntrinsicFunction("Optional.Implicit")]
            func Implicit.Implicit(from: T) -> Optional<T> { return Optional<T>.Some(from); }
        }
        """;

    [Fact]
    public void AssociatedType_BasicAndExplicitInterfaceImpl_NormalizesOnConcreteAndGenericCode()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public interface Iterator
            {
                alias Item : Sized;
                func Next(this mut&) -> (self.Item)?;
            }

            public struct Counter : Iterator
            {
                public current: int32;

                public alias Iterator.Item = int32;

                public func Next(this mut&) -> (self.Item)?
                {
                    let cur = this->current;
                    this->current = cur;
                    return cur;
                }
            }

            public func FirstItem<I>(iter: I mut&) -> (I.Item)? where I : Iterator
            {
                return iter->Next();
            }

            public func Run() -> ()
            {
                let mut c: Counter = new Counter { current = 42 };
                let a: int32? = c.Next();
                let b: int32? = FirstItem::<Counter>(&mut c);
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(static d => $"{d.Code} L{d.Span.StartLocation.Line}: {d.Message}")));
    }

    [Fact]
    public void LendingIterator_WithGatLifetime_AllowsSequentialNext_AndRejectsOverlappingMutableBorrow()
    {
        string sharedDecl = Prelude + """
            public interface LendingIterator
            {
                alias Item<'a> where self : 'a;
                func Next<'a>(this mut&'a) -> (self.Item<'a>)?;
            }

            public struct ByteWindow
            {
                public tag: int32;
            }

            public struct ByteScanner : LendingIterator
            {
                public window: ByteWindow;

                public alias LendingIterator.Item<'a> = ByteWindow&'a;

                public func Next<'a>(this mut&'a) -> (self.Item<'a>)?
                {
                    return Optional<ByteWindow&'a>.Some(&this->window);
                }
            }
            """;

        var sequential = Compilation.FromSource(sharedDecl + """
            public func ReadTag(w: ByteWindow&?) -> int32
            {
                return match (w)
                {
                    Some(win) => win->tag,
                    None => 0
                };
            }

            public func SequentialCalls() -> int32
            {
                let mut scanner: ByteScanner = new ByteScanner { window = new ByteWindow { tag = 7 } };
                let first: ByteWindow&? = scanner.Next();
                let x: int32 = ReadTag(first);
                let second: ByteWindow&? = scanner.Next();
                let y: int32 = ReadTag(second);
                return x;
            }
            """);

        Assert.False(sequential.HasErrors, string.Join("\n", sequential.Diagnostics.Select(static d => $"{d.Code} L{d.Span.StartLocation.Line}: {d.Message}")));

        var overlapping = Compilation.FromSource(sharedDecl + """
            public func ReadTwo(a: ByteWindow&?, b: ByteWindow&?) -> int32
            {
                return 0;
            }

            public func OverlappingCalls() -> int32
            {
                let mut scanner: ByteScanner = new ByteScanner { window = new ByteWindow { tag = 7 } };
                let first: ByteWindow&? = scanner.Next();
                let second: ByteWindow&? = scanner.Next();
                return ReadTwo(first, second);
            }
            """);

        Assert.True(overlapping.HasErrors);
        Assert.Contains(overlapping.Diagnostics, static d => d.Code is "MH1003" or "MH1004" or "MH1002");

        var genericSequential = Compilation.FromSource(sharedDecl + """
            public func DropItem<T>(x: T) -> int32
            {
                return 1;
            }

            public func GenericSequential<I>(it: I mut&) -> int32 where I : LendingIterator
            {
                let first: (I.Item<'_>)? = it.Next();
                let a: int32 = DropItem::<(I.Item<'_>)?>(first);
                let second: (I.Item<'_>)? = it.Next();
                let b: int32 = DropItem::<(I.Item<'_>)?>(second);
                return a;
            }
            """);

        Assert.False(genericSequential.HasErrors, string.Join("\n", genericSequential.Diagnostics.Select(static d => $"{d.Code} L{d.Span.StartLocation.Line}: {d.Message}")));

        var genericOverlapping = Compilation.FromSource(sharedDecl + """
            public func KeepBoth<A, B>(a: A, b: B) -> int32
            {
                return 0;
            }

            public func GenericOverlapping<I>(it: I mut&) -> int32 where I : LendingIterator
            {
                let first: (I.Item<'_>)? = it.Next();
                let second: (I.Item<'_>)? = it.Next();
                return KeepBoth::<(I.Item<'_>)?, (I.Item<'_>)?>(first, second);
            }
            """);

        Assert.True(genericOverlapping.HasErrors);
        Assert.Contains(genericOverlapping.Diagnostics, static d => d.Code is "MH1003" or "MH1004" or "MH1002");
    }

    [Fact]
    public void AssociatedType_BoundsSizednessSignatureAndAmbiguity_ReportExpectedDiagnostics()
    {
        var missingImpl = Compilation.FromSource(Prelude + """
            public interface Producer
            {
                alias Output;
                func Produce(this&) -> self.Output;
            }

            public struct Broken : Producer
            {
                public func Produce(this&) -> int32 { return 1; }
            }
            """);

        Assert.True(missingImpl.HasErrors);
        Assert.Contains(missingImpl.Diagnostics, static d => d.Message.Contains("Output"));

        var unsizedViolation = Compilation.FromSource(Prelude + """
            public interface Producer
            {
                alias Output : Sized;
            }

            public struct ByteSliceProducer : Producer
            {
                public alias Producer.Output = uint8[];
            }
            """);

        Assert.Contains(unsizedViolation.Diagnostics, static d => d.Code == "MH0615");

        var signatureMismatch = Compilation.FromSource(Prelude + """
            public interface Lending
            {
                alias Item<'a>;
            }

            public struct WrongArity : Lending
            {
                public alias Item = int32;
            }
            """);

        Assert.Contains(signatureMismatch.Diagnostics, static d => d.Code == "MH0616");

        var abstractOutsideInterface = Compilation.FromSource(Prelude + """
            public struct Container
            {
                public alias MissingTarget;
            }
            """);

        Assert.Contains(abstractOutsideInterface.Diagnostics, static d => d.Code == "MH0614");

        var ambiguousProjection = Compilation.FromSource(Prelude + """
            public interface Alpha { alias Item; }
            public interface Beta { alias Item; }

            public func Disambiguated<T>(x: (T as Alpha).Item) -> () where T : Alpha, Beta { }
            public func Ambiguous<T>(x: T.Item) -> () where T : Alpha, Beta { }
            """);

        Assert.Single(ambiguousProjection.Diagnostics, static d => d.Code == "MH0617");
    }

    [Fact]
    public void AssociatedType_DynDispatchRejection_AndLspHoverCompletions_Work()
    {
        var dynRejected = Compilation.FromSource(Prelude + """
            public interface Iterator
            {
                alias Item;
                func Next(this mut&) -> (self.Item)?;
            }

            public struct Dummy : Iterator
            {
                public alias Iterator.Item = int32;
                public func Next(this mut&) -> (self.Item)? { return 1; }
            }

            public func UseDyn(it: Iterator mut&) -> ()
            {
                let _x = it->Next();
            }
            """);

        Assert.Contains(dynRejected.Diagnostics, static d => d.Code == "MH0587");

        string lspSource = Prelude + """
            public interface LendingIterator
            {
                alias Item<'a> where self : 'a;
                func Next<'a>(this mut&'a) -> (self.Item<'a>)?;
            }

            public func Probe<I>(it: I mut&) -> (I.Item<'static>)? where I : LendingIterator
            {
                return Optional<I.Item<'static>>.None;
            }
            """;

        var lspComp = Compilation.FromSource(lspSource, "gat_lsp.mh");
        Assert.False(lspComp.HasErrors, string.Join("\n", lspComp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var model = lspComp.GetSemanticModel(lspComp.SyntaxTrees[0])!;

        int aliasLine = 0;
        int aliasCol = 0;
        var lines = lspSource.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            int idx = lines[i].IndexOf("alias Item", StringComparison.Ordinal);
            if (idx >= 0)
            {
                aliasLine = i + 1;
                aliasCol = idx + "alias It".Length;
                break;
            }
        }
        var hover = model.GetHover(aliasLine, aliasCol);
        Assert.NotNull(hover);
        Assert.Contains("alias LendingIterator.Item<'a>", hover!.DisplayString);

        int projLine = 0;
        int projCol = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            int idx = lines[i].IndexOf("I.", StringComparison.Ordinal);
            if (idx >= 0)
            {
                projLine = i + 1;
                projCol = idx + "I.".Length + 1;
                break;
            }
        }
        var completions = model.GetCompletions(projLine, projCol);
        Assert.Contains(completions, static c => c.Label == "Item" && c.Kind == "type");
    }
}
