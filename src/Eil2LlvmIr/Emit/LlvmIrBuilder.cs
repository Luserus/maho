using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Eil2LlvmIr.Emit;

/// <summary>Deterministic textual LLVM IR builder with safe identifier quoting and IEEE-754 hex float formatting.</summary>
public sealed class LlvmIrBuilder
{
    private readonly StringBuilder sb = new(4096);
    private int indent;

    /// <summary>Current character length of the generated LLVM IR text.</summary>
    public int Length => sb.Length;

    /// <summary>Appends a single-line LLVM IR comment (<c>; ...</c>).</summary>
    public void Comment(string text)
    {
        WriteIndent();
        sb.Append("; ").AppendLine(text);
    }

    /// <summary>Appends a blank line.</summary>
    public void BlankLine() => sb.AppendLine();

    /// <summary>Appends an indented LLVM IR line.</summary>
    public void Line(string text)
    {
        WriteIndent();
        sb.AppendLine(text);
    }

    /// <summary>Appends a basic block label line (<c>name:</c>).</summary>
    public void Label(string name)
    {
        sb.Append(name).AppendLine(":");
    }

    /// <summary>Increases the current indentation level by one step.</summary>
    public void Indent() => indent++;
    /// <summary>Decreases the current indentation level by one step (clamped at zero).</summary>
    public void Dedent() { if (indent > 0) indent--; }

    /// <summary>Appends raw text without indentation or trailing newline.</summary>
    public void Raw(string text) => sb.Append(text);

    /// <summary>Inserts raw text at the specified character index (used to hoist temporary allocas into <c>entry</c>).</summary>
    public void InsertAt(int index, string text) => sb.Insert(index, text);

    /// <summary>Returns the complete emitted LLVM IR text.</summary>
    public override string ToString() => sb.ToString();

    private void WriteIndent()
    {
        for (int i = 0; i < indent; i++)
            sb.Append("  ");
    }

    /// <summary>Formats an LLVM global identifier (<c>@name</c>), quoting if it contains special characters.</summary>
    public static string Global(string name) => "@" + QuoteIfNeeded(name);
    /// <summary>Formats an LLVM local identifier (<c>%name</c>), quoting if it contains special characters.</summary>
    public static string Local(string name) => "%" + QuoteIfNeeded(name);

    /// <summary>Quotes and escapes <paramref name="name"/> when it is not a bare LLVM identifier.</summary>
    public static string QuoteIfNeeded(string name)
    {
        if (string.IsNullOrEmpty(name))
            return "\"\"";

        bool needsQuote = false;
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            bool ok = (c >= 'a' && c <= 'z')
                   || (c >= 'A' && c <= 'Z')
                   || (c >= '0' && c <= '9')
                   || c is '_' or '.' or '$';
            if (!ok || (i == 0 && c >= '0' && c <= '9'))
            {
                needsQuote = true;
                break;
            }
        }

        if (!needsQuote)
            return name;

        var escaped = new StringBuilder(name.Length + 4);
        escaped.Append('"');
        foreach (char c in name)
        {
            if (c == '\\') escaped.Append("\\5C");
            else if (c == '"') escaped.Append("\\22");
            else if (c < 0x20 || c > 0x7E)
                escaped.Append('\\').Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
            else
                escaped.Append(c);
        }
        escaped.Append('"');
        return escaped.ToString();
    }

    /// <summary>Sanitizes a display name into a clean, deterministic LLVM-safe ASCII identifier fragment.</summary>
    public static string SanitizeId(string name)
    {
        var outSb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c is '_' or '.')
                outSb.Append(c);
            else if (c is ':' or '<' or '>' or ',' or ' ' or '(' or ')' or '[' or ']' or '&' or '*' or '-')
                outSb.Append('_');
            else
                outSb.Append('_').Append(((int)c).ToString("x", CultureInfo.InvariantCulture));
        }
        return outSb.Length == 0 ? "anon" : outSb.ToString();
    }

    /// <summary>Formats raw UTF-8 bytes as an LLVM <c>c"..."</c> constant literal (with optional trailing NUL).</summary>
    public static string FormatCStringLiteral(ReadOnlySpan<byte> utf8, bool appendNull = true)
    {
        var outSb = new StringBuilder(utf8.Length * 2 + 8);
        outSb.Append("c\"");
        for (int i = 0; i < utf8.Length; i++)
        {
            byte b = utf8[i];
            if (b >= 0x20 && b <= 0x7E && b != '"' && b != '\\')
                outSb.Append((char)b);
            else
                outSb.Append('\\').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        if (appendNull)
            outSb.Append("\\00");
        outSb.Append('"');
        return outSb.ToString();
    }

    /// <summary>Formats an IEEE-754 float constant using LLVM's exact hexadecimal bit representation.</summary>
    public static string FormatFloatConst(double value, int widthBytes)
    {
        if (widthBytes == 4)
        {
            float f = (float)value;
            double widened = f;
            ulong bits = BitConverter.DoubleToUInt64Bits(widened);
            return "0x" + bits.ToString("X16", CultureInfo.InvariantCulture);
        }
        if (widthBytes == 2)
        {
            Half h = (Half)value;
            ushort hbits = BitConverter.HalfToUInt16Bits(h);
            return "0xH" + hbits.ToString("X4", CultureInfo.InvariantCulture);
        }
        ulong dbits = BitConverter.DoubleToUInt64Bits(value);
        return "0x" + dbits.ToString("X16", CultureInfo.InvariantCulture);
    }

    /// <summary>Creates a deterministic sorted list helper.</summary>
    public static List<T> Sorted<T>(IEnumerable<T> items, Comparison<T> comparison)
    {
        var list = new List<T>(items);
        list.Sort(comparison);
        return list;
    }
}

