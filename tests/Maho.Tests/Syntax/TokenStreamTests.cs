using System;
using Maho.Diagnostics;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Tests;

public sealed class TokenStreamTests
{
    [Fact]
    public void TokenStream_Slice_SharesBackingTokensWithoutCopyAndTracksEndFlag()
    {
        var (_, _, lexer) = CompilerTestBed.Lex("a + b, c");
        var full = lexer.Tokens;

        Assert.True(full.EndsWithEndToken);
        Assert.False(full.HasBadTokens);

        var content = full.WithoutTrailingEndToken();
        Assert.False(content.EndsWithEndToken);
        Assert.Equal(5, content.Count);

        var lhs = content.Slice(0, 3);
        Assert.Equal("a + b", lhs.ToSourceString());
        Assert.Same(full[0], lhs[0]);
        Assert.Same(full[2], lhs[2]);

        var subSpan = lhs.GetSpan();
        Assert.NotNull(subSpan);
        Assert.Equal("a + b", full[0].Source.ToString(subSpan!.Value));
    }

    [Fact]
    public void TokenStream_WithoutBadTokens_And_EnsureEndToken_UseFastPathWhenClean()
    {
        var (_, _, cleanLexer) = CompilerTestBed.Lex("x + 1");
        var clean = cleanLexer.Tokens;

        Assert.Same(clean.AsSpan().ToArray().Length > 0 ? clean[0] : null, clean.WithoutBadTokens()[0]);
        Assert.Equal(clean, clean.WithoutBadTokens());
        Assert.Equal(clean, clean.EnsureEndToken(new SourceText("x + 1")));

        var (_, _, dirtyLexer) = CompilerTestBed.Lex("x § + 1");
        var dirty = dirtyLexer.Tokens;
        Assert.True(dirty.HasBadTokens);

        var filtered = dirty.WithoutBadTokens();
        Assert.False(filtered.HasBadTokens);
        Assert.True(filtered.EndsWithEndToken);
        Assert.Equal(4, filtered.Count);
        Assert.DoesNotContain(filtered, t => t.Kind is TokenKind.BadToken);
    }

    [Fact]
    public void TokenStream_DelimiterMatching_FindTopLevel_And_Concat_WorkCorrectly()
    {
        var (_, _, lexer) = CompilerTestBed.Lex("foo(1, (2, 3)), bar[4]");
        var tokens = lexer.Tokens.WithoutTrailingEndToken();

        Assert.True(tokens.TryFindMatchingDelimiter(1, out int closeParen));
        Assert.Equal(TokenKind.RightParen, tokens[closeParen].Kind);
        Assert.Equal(9, closeParen);

        int topComma = tokens.FindTopLevel(TokenKind.Comma);
        Assert.Equal(10, topComma);
        Assert.Equal(-1, tokens.FindTopLevel(TokenKind.Semicolon));

        var left = tokens.Slice(0, topComma);
        var right = tokens.Slice(topComma + 1);
        var merged = left.Concat(right);
        Assert.Equal(left.Count + right.Count, merged.Count);
        Assert.Equal("bar", merged[left.Count].Value);
    }

    [Fact]
    public void TokenStreamBuilder_TransferAndNonTransfer_MaintainImmutability()
    {
        var (_, _, lexer) = CompilerTestBed.Lex("alpha beta gamma");
        var content = lexer.Tokens.WithoutTrailingEndToken();

        var builder = new TokenStreamBuilder();
        builder.Add(content[0]);
        builder.Add(content[1]);

        var snapshot = builder.ToTokenStream(transferOwnership: false);
        builder.Add(content[2]);

        Assert.Equal(2, snapshot.Count);
        Assert.Equal(3, builder.Count);

        var transferred = builder.ToTokenStream(transferOwnership: true);
        Assert.Equal(0, builder.Count);
        Assert.Equal(3, transferred.Count);
        Assert.Equal("alpha beta gamma", transferred.ToSourceString());
    }

    [Fact]
    public void TokenCursor_PeeksConsumesAndReadsBalancedGroups()
    {
        var (_, _, lexer) = CompilerTestBed.Lex("fn { a + b } end");
        var stream = lexer.Tokens.WithoutTrailingEndToken();

        var cursor = new TokenCursor(stream);
        Assert.Equal("fn", cursor.Current?.Value);
        Assert.Equal("{", cursor.Peek(1)?.Value);
        Assert.True(cursor.TryConsume(TokenKind.Identifier, out var head));
        Assert.Equal("fn", head.Value);

        Assert.True(cursor.TryReadBalancedGroup(TokenKind.LeftBrace, out var inner, out var open, out var close));
        Assert.Equal(TokenKind.LeftBrace, open.Kind);
        Assert.Equal(TokenKind.RightBrace, close.Kind);
        Assert.Equal("a + b", inner.ToSourceString());
        Assert.Equal("end", cursor.Current?.Value);
        Assert.Equal(1, cursor.Remaining);
        Assert.Equal("end", cursor.SliceRemaining().ToSourceString());
    }

    [Fact]
    public void Parser_TryParseMacroFragment_ParsesSubSliceWithoutTrailingEndToken()
    {
        var source = new SourceText("a + b + c");
        var (_, _, lexer) = CompilerTestBed.Lex("a + b + c");
        var slice = lexer.Tokens.WithoutTrailingEndToken().Slice(0, 3); // "a + b"

        var diags = new DiagnosticsManager(source);
        var parser = new Parser(source, diags);
        var (success, consumed) = parser.TryParseMacroFragment(MacroParameterKind.Expression, slice);

        Assert.True(success);
        Assert.Equal(3, consumed);
        Assert.Empty(diags.Diagnostics);

        var expr = parser.ParseExpressionSnippet(slice);
        Assert.IsType<BinaryExpression>(expr);
    }

    [Fact]
    public void ConstEvaluator_ProcMacroTokenStream_CopyOnWritePreventsAliasing()
    {
        string stdCorePath = TestWorkspaceHelper.GetFile("Std.Core.mh");
        string stdCore = System.IO.File.ReadAllText(stdCorePath);
        var compilation = Compilation.FromSource($$"""
            {{stdCore}}

            using Std;

            public procmacro $ForkStream(input: TokenStream) -> TokenStream
            {
                let mut copy: TokenStream = input;
                for ( let tree in input.Trees)
                {
                    copy.Push(tree);
                }
                let encoded: Int32 = input.Len * 10 + copy.Len;
                return $Quote { $encoded };
            }

            public const VERIFY: Int32 = $ForkStream(10);
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var verify = Assert.Single(compilation.Context!.ConstantSymbols, c => c.Name.Text == "VERIFY");
        Assert.Equal(new System.Numerics.BigInteger(12), verify.Value.AsInt);
    }

    [Fact]
    public void ConstEvaluator_ProcMacroTokenTree_IsIdentAndIsLiteralProperties()
    {
        string stdCorePath = TestWorkspaceHelper.GetFile("Std.Core.mh");
        string stdCore = System.IO.File.ReadAllText(stdCorePath);
        var compilation = Compilation.FromSource($$"""
            {{stdCore}}

            using Std;

            public procmacro $ClassifyTrees(input: TokenStream) -> TokenStream
            {
                let mut idents: Int32 = 0;
                let mut literals: Int32 = 0;
                for ( let tree in input.Trees)
                {
                    if (tree.IsIdent) { idents += 1; }
                    if (tree.IsLiteral) { literals += 1; }
                }
                let code: Int32 = (input.Len * 100) + (idents * 10) + literals;
                return $Quote { $code };
            }

            public const VERIFY: Int32 = $ClassifyTrees(foo + 42 + bar);
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var verify = Assert.Single(compilation.Context!.ConstantSymbols, c => c.Name.Text == "VERIFY");
        Assert.Equal(new System.Numerics.BigInteger(521), verify.Value.AsInt);
    }
}
