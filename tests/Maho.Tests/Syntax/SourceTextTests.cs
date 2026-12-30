using System.Text;
using Maho.Diagnostics;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Tests;

public sealed class SourceTextTests
{
    [Fact]
    public void InMemoryText_ParsesLinesAndLineIndexes()
    {
        SourceText text = new("alpha\r\nbeta\n");

        Assert.Equal(3, text.Lines.Length);
        Assert.Equal("alpha", text.Lines[0].ToString());
        Assert.Equal("beta", text.Lines[1].ToString());
        Assert.Equal(string.Empty, text.Lines[2].ToString());
        Assert.Equal(0, text.GetLineIndex(0));
        Assert.Equal(1, text.GetLineIndex(text.Lines[1].Start));
        Assert.Equal(2, text.GetLineIndex(text.Length));
    }

    [Fact]
    public void FileBackedText_LoadsUtf8BytesAndSpansWithoutChangingLineMath()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), $"maho-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            string filePath = Path.Combine(tempDirectory, "sample.mh");
            File.WriteAllText(filePath, "one\ntwo", new UTF8Encoding(false));

            SourceText text = new(new SourceFile(filePath));

            Assert.Equal(2, text.Lines.Length);
            Assert.Equal((byte)'o', text[0]);
            Assert.Equal("one", text.Lines[0].ToString());
            Assert.Equal("wo", text.ToString(new TextSpan(5, 2)));
            Assert.True(text.AsSpan(new TextSpan(4, 3)).SequenceEqual("two"u8));
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void FileBackedText_StripsLeadingUtf8Bom()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), $"maho-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            string filePath = Path.Combine(tempDirectory, "bom.mh");
            byte[] withBom = [0xEF, 0xBB, 0xBF, (byte)'l', (byte)'e', (byte)'t', (byte)' ', (byte)'x'];
            File.WriteAllBytes(filePath, withBom);

            SourceText text = new(new SourceFile(filePath));

            Assert.True(text.HadUtf8Bom);
            Assert.Equal(5, text.Length);
            Assert.Equal((byte)'l', text[0]);
            Assert.Equal("let x", text.ToString());
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void Lexer_InvalidUtf8Bytes_EmitsDiagnosticAndRecovers()
    {
        byte[] invalid = [(byte)'l', (byte)'e', (byte)'t', (byte)' ', 0xFF, 0xFE, (byte)' ', (byte)'x', (byte)';'];
        var source = new SourceText(invalid, "bad_utf8.mh");
        var diags = new DiagnosticsManager(source);
        var tokens = new Lexer(source, diags).Lex();

        Assert.True(diags.Count > 0);
        Assert.Contains(tokens.AsSpan().ToArray(), t => t.Kind == TokenKind.BadToken);
        Assert.Contains(tokens.AsSpan().ToArray(), t => t.Kind == TokenKind.Identifier && t.Matches("x"u8));
    }

    [Fact]
    public void Lexer_NonBmpRuneCharLiteral_IsSingleScalarAndByteColumnConverts()
    {
        // "let c = '😀';" -> '😀' is 4 UTF-8 bytes and 2 UTF-16 code units.
        var source = new SourceText("let c = '😀';", "emoji.mh");
        var diags = new DiagnosticsManager(source);
        var tokens = new Lexer(source, diags).Lex();

        Assert.Equal(0, diags.Count);
        var charTok = tokens.AsSpan().ToArray().Single(t => t.Kind == TokenKind.Char);
        Assert.Equal(6, charTok.Span.Length); // quote (1) + emoji (4) + quote (1)
        Assert.Equal(15, source.Length); // "let c = '😀';" -> 15 UTF-8 bytes
    }
}
