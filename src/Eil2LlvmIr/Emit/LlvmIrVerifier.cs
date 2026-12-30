using System;
using System.Collections.Generic;
using Eil2LlvmIr.Diagnostics;

namespace Eil2LlvmIr.Emit;

/// <summary>
/// Lightweight structural verifier for emitted textual LLVM IR (<c>--verify-ir</c>).
/// Checks balanced braces, non-empty basic blocks, and valid block terminators.
/// </summary>
public static class LlvmIrVerifier
{
    /// <summary>Validates structural invariants of emitted textual LLVM IR and returns any <c>EI1009</c> diagnostics.</summary>
    public static List<Eil2LlvmIrDiagnostic> Verify(string llvmIr, string context)
    {
        var diags = new List<Eil2LlvmIrDiagnostic>();
        int braceDepth = 0;
        bool inFunction = false;
        bool inSwitch = false;
        string? curBlock = null;
        string? lastInst = null;
        int lineNo = 0;

        foreach (string rawLine in llvmIr.Split('\n'))
        {
            lineNo++;
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith(';'))
                continue;

            int commentIdx = FindCommentStart(line);
            if (commentIdx >= 0)
                line = line[..commentIdx].Trim();
            if (line.Length == 0)
                continue;

            if (line.StartsWith("define ", StringComparison.Ordinal))
            {
                inFunction = true;
                curBlock = "entry_implicit";
                lastInst = null;
            }

            if (inFunction)
            {
                if (line.EndsWith(':') && !line.StartsWith("attributes ", StringComparison.Ordinal) && !line.Contains(' '))
                {
                    if (curBlock is not null && curBlock != "entry_implicit")
                    {
                        CheckTerminator(curBlock, lastInst, lineNo, context, diags);
                    }
                    curBlock = line[..^1];
                    lastInst = null;
                }
                else if (line == "}")
                {
                    if (curBlock is not null)
                        CheckTerminator(curBlock, lastInst, lineNo, context, diags);
                    inFunction = false;
                    curBlock = null;
                    lastInst = null;
                }
                else if (!line.StartsWith("define ", StringComparison.Ordinal))
                {
                    if (line.StartsWith("switch ", StringComparison.Ordinal) && line.EndsWith('['))
                    {
                        inSwitch = true;
                        lastInst = line;
                    }
                    else if (inSwitch && line == "]")
                    {
                        inSwitch = false;
                        lastInst = "switch";
                    }
                    else if (!inSwitch)
                    {
                        lastInst = line;
                    }
                }
            }

            bool inString = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"')
                {
                    inString = !inString;
                    continue;
                }
                if (inString)
                    continue;
                if (c == '{') braceDepth++;
                else if (c == '}') braceDepth--;
                if (braceDepth < 0)
                {
                    diags.Add(new Eil2LlvmIrDiagnostic(
                        DiagnosticCodes.IrVerificationFailed,
                        DiagnosticSeverity.Error,
                        $"Unmatched '}}' at line {lineNo}.",
                        context));
                    return diags;
                }
            }
        }

        if (braceDepth != 0)
        {
            diags.Add(new Eil2LlvmIrDiagnostic(
                DiagnosticCodes.IrVerificationFailed,
                DiagnosticSeverity.Error,
                $"Unbalanced braces at EOF (depth={braceDepth}).",
                context));
        }

        return diags;
    }

    private static int FindCommentStart(string line)
    {
        bool inString = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"')
                inString = !inString;
            else if (c == ';' && !inString)
                return i;
        }
        return -1;
    }

    private static void CheckTerminator(
        string blockName,
        string? lastInst,
        int lineNo,
        string context,
        List<Eil2LlvmIrDiagnostic> diags)
    {
        if (lastInst is null)
        {
            diags.Add(new Eil2LlvmIrDiagnostic(
                DiagnosticCodes.IrVerificationFailed,
                DiagnosticSeverity.Error,
                $"Basic block '{blockName}' is empty before line {lineNo}.",
                context));
            return;
        }

        bool isTerm = lastInst.StartsWith("ret ", StringComparison.Ordinal)
                   || lastInst == "ret"
                   || lastInst.StartsWith("br ", StringComparison.Ordinal)
                   || lastInst == "switch"
                   || lastInst.StartsWith("switch ", StringComparison.Ordinal)
                   || lastInst == "unreachable"
                   || lastInst.StartsWith("invoke ", StringComparison.Ordinal)
                   || lastInst.StartsWith("resume ", StringComparison.Ordinal)
                   || lastInst.StartsWith("indirectbr ", StringComparison.Ordinal);
        if (!isTerm)
        {
            diags.Add(new Eil2LlvmIrDiagnostic(
                DiagnosticCodes.IrVerificationFailed,
                DiagnosticSeverity.Error,
                $"Basic block '{blockName}' does not end with a terminator (last: '{lastInst}') before line {lineNo}.",
                context));
        }
    }
}

