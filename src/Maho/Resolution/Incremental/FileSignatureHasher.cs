using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution.Incremental;

/// <summary>Stable structural key identifying a top-level function or member method across reparses.</summary>
internal readonly record struct CallableBodyKey(
    string FilePath,
    string ContainerPath,
    string Name,
    int GenericArity,
    int ParamCount,
    int Ordinal);

/// <summary>Collected signature fingerprint and per-callable body hashes for one <see cref="SyntaxTree"/>.</summary>
internal sealed record FileFingerprint(
    string FilePath,
    string SignatureHash,
    IReadOnlyDictionary<CallableBodyKey, (FunctionDeclaration Declaration, string BodyHash, TextSpan BodySpan)> Callables,
    bool HasUnsafeTopLevelChange);

/// <summary>
/// Computes conservative declaration-signature hashes and per-callable body hashes for
/// signature-based incremental body re-resolution.
/// <para>
/// The signature hash covers the entire file source text with eligible non-<c>const</c>,
/// non-accessor <see cref="FunctionBlockBody"/> spans masked out. Any edit outside those
/// bodies changes the signature hash and safely falls back to full resolution.
/// </para>
/// </summary>
internal static class FileSignatureHasher
{
    private sealed record BodyCandidate(CallableBodyKey Key, FunctionDeclaration Decl, TextSpan BodySpan, bool Eligible);

    /// <summary>Computes the signature fingerprint and eligible callable body hashes for <paramref name="tree"/>.</summary>
    public static FileFingerprint Compute(SyntaxTree tree)
    {
        var candidates = new List<BodyCandidate>();
        var ordinals = new Dictionary<(string Container, string Name, int GenArity, int ParamCount), int>(
            new OrdinalKeyComparer());

        CollectTopLevels(tree.FilePath, "", tree.Root.Members, candidates, ordinals);

        var source = tree.SourceText;
        var maskSpans = new List<TextSpan>(candidates.Count);
        var callables = new Dictionary<CallableBodyKey, (FunctionDeclaration, string, TextSpan)>(candidates.Count);

        foreach (var c in candidates)
        {
            if (!c.Eligible)
                continue;

            if (c.BodySpan.Start >= 0 && c.BodySpan.End <= source.Length && c.BodySpan.Length >= 2)
            {
                maskSpans.Add(c.BodySpan);
                string bodyHash = HashSlice(source, c.BodySpan.Start, c.BodySpan.Length);
                callables[c.Key] = (c.Decl, bodyHash, c.BodySpan);
            }
        }

        maskSpans.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        string signatureHash = HashMaskedSource(source, maskSpans);

        return new FileFingerprint(tree.FilePath, signatureHash, callables, HasUnsafeTopLevelChange: false);
    }

    /// <summary>Checks whether a function block body contains local declarations that alter symbol discovery or types.</summary>
    public static bool ContainsDisqualifyingLocalDeclaration(FunctionBlockBody body) =>
        ContainsDisqualifyingInLocals(body.Locals);

    private static bool ContainsDisqualifyingInLocals(IReadOnlyList<Local> locals)
    {
        foreach (var local in locals)
        {
            if (local is LocalTypeDeclaration or LocalFunctionDeclaration or LocalAliasDeclaration or LocalMacroDeclaration or LocalLiteralMacroDeclaration or LocalConstantDeclaration)
                return true;

            if (local is LocalExpressionStatement es && ContainsDisqualifyingInExpr(es.Expression))
                return true;
            if (local is LocalVariableDeclarationStatement vs && vs.Declaration.Declarator.Initializer?.Initializer is { } init && ContainsDisqualifyingInExpr(init))
                return true;
            if (local is LocalReturnStatement rs && rs.Statement.Expression is { } re && ContainsDisqualifyingInExpr(re))
                return true;
        }
        return false;
    }

    private static bool ContainsDisqualifyingInExpr(Expression? expr)
    {
        if (expr is null)
            return false;

        return expr switch
        {
            BlockExpression b => ContainsDisqualifyingInLocals(b.Locals) || ContainsDisqualifyingInExpr(b.FinalExpression),
            ConstExpression c => ContainsDisqualifyingInExpr(c.Body),
            IfExpression i => ContainsDisqualifyingInExpr(i.Condition) || ContainsDisqualifyingInExpr(i.ThenExpression) || (i.ElseExpression is { } e && ContainsDisqualifyingInExpr(e.Expression)),
            WhileExpression w => ContainsDisqualifyingInExpr(w.Condition) || ContainsDisqualifyingInExpr(w.Body),
            ForExpression f => ContainsDisqualifyingInExpr(f.Collection) || ContainsDisqualifyingInExpr(f.Body),
            TryExpression t => ContainsDisqualifyingInExpr(t.TryBlock) || HasDisqualifyingCatch(t) || (t.FinallyClause is { } fin && ContainsDisqualifyingInExpr(fin.Block)),
            LambdaExpression => true, // Skip lambdas for simplicity & full soundness in incremental fast path.
            _ => false
        };
    }

    private static bool HasDisqualifyingCatch(TryExpression t)
    {
        foreach (var c in t.CatchClauses)
        {
            if (ContainsDisqualifyingInExpr(c.Block))
                return true;
        }
        return false;
    }

    private static void CollectTopLevels(
        string filePath,
        string containerPath,
        IReadOnlyList<TopLevel> members,
        List<BodyCandidate> candidates,
        Dictionary<(string, string, int, int), int> ordinals)
    {
        foreach (var member in members)
        {
            switch (member)
            {
                case NamespaceDeclaration ns when ns.Body is NamespaceBlockBody nsBody:
                {
                    string childPath = string.IsNullOrEmpty(containerPath)
                        ? ns.Name.ToString() ?? ""
                        : $"{containerPath}.{ns.Name}";
                    CollectTopLevels(filePath, childPath, nsBody.Members, candidates, ordinals);
                    break;
                }
                case NamespaceDeclaration ns when ns.Body is NamespaceEmptyBody:
                {
                    containerPath = string.IsNullOrEmpty(containerPath)
                        ? ns.Name.ToString() ?? ""
                        : $"{containerPath}.{ns.Name}";
                    break;
                }
                case TopLevelFunctionDeclaration fn:
                    AddCallable(filePath, containerPath, fn.Function, candidates, ordinals);
                    break;
                case TopLevelTypeDeclaration td when td.Type.Body is TypeBlockBody body:
                {
                    string typePath = string.IsNullOrEmpty(containerPath)
                        ? td.Type.Name.ToString() ?? ""
                        : $"{containerPath}.{td.Type.Name}";
                    CollectMembers(filePath, typePath, body.Members, candidates, ordinals);
                    break;
                }
            }
        }
    }

    private static void CollectMembers(
        string filePath,
        string containerPath,
        IReadOnlyList<Member> members,
        List<BodyCandidate> candidates,
        Dictionary<(string, string, int, int), int> ordinals)
    {
        foreach (var member in members)
        {
            switch (member)
            {
                case MemberFunctionDeclaration fn:
                    AddCallable(filePath, containerPath, fn.Function, candidates, ordinals);
                    break;
                case MemberTypeDeclaration td when td.Type.Body is TypeBlockBody body:
                {
                    string nestedPath = $"{containerPath}.{td.Type.Name}";
                    CollectMembers(filePath, nestedPath, body.Members, candidates, ordinals);
                    break;
                }
            }
        }
    }

    private static void AddCallable(
        string filePath,
        string containerPath,
        FunctionDeclaration decl,
        List<BodyCandidate> candidates,
        Dictionary<(string, string, int, int), int> ordinals)
    {
        if (decl.Body is not FunctionBlockBody blockBody)
            return;

        if (blockBody.GetSpan() is not { } bodySpan || bodySpan.Length < 2)
            return;

        string name = decl.Signature.Identifier.ToString() ?? "";
        int genArity = decl.Signature.Identifier is GenericName gn ? gn.GenericParameters.Count : 0;
        int paramCount = decl.Signature.Parameters.Count;

        var ordKey = (containerPath, name, genArity, paramCount);
        int ord = ordinals.TryGetValue(ordKey, out int existing) ? existing + 1 : 0;
        ordinals[ordKey] = ord;

        bool isConst = false;
        foreach (var mod in decl.Signature.Modifiers)
        {
            if (mod.MatchingKind is MatchingKeywordKind.Const or MatchingKeywordKind.ConstOnly)
            {
                isConst = true;
                break;
            }
        }

        bool hasInferredReturn = decl.Signature.ReturnType is null;
        bool eligible = !isConst && !hasInferredReturn && !ContainsDisqualifyingLocalDeclaration(blockBody);
        var key = new CallableBodyKey(filePath, containerPath, name, genArity, paramCount, ord);
        candidates.Add(new BodyCandidate(key, decl, bodySpan, eligible));
    }

    private static string HashSlice(SourceText source, int start, int length)
    {
        string slice = source.ToString().Substring(start, length);
        byte[] bytes = Encoding.UTF8.GetBytes(slice);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static string HashMaskedSource(SourceText source, List<TextSpan> maskSpans)
    {
        string text = source.ToString();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int cursor = 0;

        foreach (var span in maskSpans)
        {
            if (span.Start < cursor)
                continue;

            if (span.Start > cursor)
                hash.AppendData(Encoding.UTF8.GetBytes(text.Substring(cursor, span.Start - cursor)));

            hash.AppendData("<BODY>"u8);
            cursor = span.End;
        }

        if (cursor < text.Length)
            hash.AppendData(Encoding.UTF8.GetBytes(text.Substring(cursor)));

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private sealed class OrdinalKeyComparer : IEqualityComparer<(string, string, int, int)>
    {
        public bool Equals((string, string, int, int) x, (string, string, int, int) y) =>
            string.Equals(x.Item1, y.Item1, StringComparison.Ordinal) &&
            string.Equals(x.Item2, y.Item2, StringComparison.Ordinal) &&
            x.Item3 == y.Item3 &&
            x.Item4 == y.Item4;

        public int GetHashCode((string, string, int, int) obj) =>
            HashCode.Combine(obj.Item1, obj.Item2, obj.Item3, obj.Item4);
    }
}
