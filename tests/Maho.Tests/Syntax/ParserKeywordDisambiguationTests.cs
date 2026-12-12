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
                let f = (this) => 1;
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
                value: Int32;

                func Good(this&, @this: Int32) -> Int32
                {
                    let local: Int32 = @this;
                    let selfRef = this;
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
            func Compute(this: Int32) -> Int32
            {
                let local: Int32 = this;
                return local;
            }
            """);

        Assert.Empty(diagnostics.Diagnostics);
    }

    [Theory]
    [InlineData("""
        func F(x: struct) { }
        """)]
    [InlineData("""
        func F(x: enum) { }
        """)]
    [InlineData("""
        func F(x: for) { }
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
                literal km(v: Int32) => v;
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
                public value: intrinsic;
            }

            func Main()
            {
                let literal = "hello";
                let public: Int32 = 1;
                let intrinsic: Int32 = 2;
                let x: @struct = 3;
            }
            """);

        Assert.Empty(diagnostics.Diagnostics);
    }
}
