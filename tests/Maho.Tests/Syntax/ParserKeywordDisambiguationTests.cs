using Maho.Syntax;

namespace Maho.Tests;

public sealed class ParserKeywordDisambiguationTests
{
    [Theory]
    [InlineData("""
        struct Counter
        {
            func BadParam(this&, Int32 this) { }
        }
        """)]
    [InlineData("""
        struct Counter
        {
            func BadLocal(this&)
            {
                Int32 this = 1;
            }
        }
        """)]
    [InlineData("""
        struct Counter
        {
            func BadLambda(this&)
            {
                var f = (this) => 1;
            }
        }
        """)]
    public void ReceiverFunction_DisallowsUnescapedThisAsDeclaredIdentifier(string source)
    {
        var (_, diagnostics, _, _) = CompilerTestBed.Parse(source);

        Assert.NotEmpty(diagnostics.Diagnostics);
    }

    [Fact]
    public void ReceiverFunction_AllowsEscapedBacktickThisAndImplicitThisExpression()
    {
        var (_, diagnostics, _, _) = CompilerTestBed.Parse("""
            struct Counter
            {
                Int32 value;

                func Good(this&, Int32 `this`) -> Int32
                {
                    Int32 local = `this`;
                    var selfRef = this;
                    return local + selfRef.value;
                }
            }
            """);

        Assert.Empty(diagnostics.Diagnostics);
    }

    [Fact]
    public void NonReceiverFunction_AllowsUnescapedThisAsParameterAndLocalIdentifier()
    {
        var (_, diagnostics, _, _) = CompilerTestBed.Parse("""
            func Compute(Int32 this) -> Int32
            {
                Int32 local = this;
                return local;
            }
            """);

        Assert.Empty(diagnostics.Diagnostics);
    }

    [Theory]
    [InlineData("""
        func F(struct x) { }
        """)]
    [InlineData("""
        func F(enum x) { }
        """)]
    [InlineData("""
        func F(for x) { }
        """)]
    [InlineData("""
        func F()
        {
            for x = 1;
        }
        """)]
    public void ReservedTypeAndLoopKeywords_RejectedAsUnescapedTypeOrParameterNames(string source)
    {
        var (_, diagnostics, _, _) = CompilerTestBed.Parse(source);

        Assert.NotEmpty(diagnostics.Diagnostics);
    }

    [Fact]
    public void TopLevelAndLocal_TypeDeclarations_ParseAsTypesNotVariables()
    {
        var (_, diagnostics, _, root) = CompilerTestBed.Parse("""
            struct Person;
            attribute Tag;

            func Main()
            {
                struct Local;
                attribute LocalTag;
                literal km(Int32 v) => v;
            }
            """);

        Assert.Empty(diagnostics.Diagnostics);
        Assert.IsType<TopLevelTypeDeclaration>(root.Members[0]);
        Assert.IsType<TopLevelAttributeDeclaration>(root.Members[1]);

        var fn = Assert.IsType<TopLevelFunctionDeclaration>(root.Members[2]);
        var body = Assert.IsType<FunctionBlockBody>(fn.Function.Body);
        Assert.IsType<LocalTypeDeclaration>(body.Locals[0]);
        Assert.IsType<LocalAttributeDeclaration>(body.Locals[1]);
        Assert.IsType<LocalFunctionDeclaration>(body.Locals[2]);
    }

    [Fact]
    public void UnambiguousContextualKeywords_RemainValidIdentifiersAndModifiers()
    {
        var (_, diagnostics, _, _) = CompilerTestBed.Parse("""
            struct Widget
            {
                public intrinsic value;
            }

            func Main()
            {
                var literal = "hello";
                Int32 public = 1;
                Int32 intrinsic = 2;
                `struct` x = 3;
            }
            """);

        Assert.Empty(diagnostics.Diagnostics);
    }
}
