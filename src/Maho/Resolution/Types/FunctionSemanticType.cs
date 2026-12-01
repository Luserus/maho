using System;
using System.Collections.Generic;
using System.Linq;

namespace Maho.Resolution;

/// <summary>
/// Represents a first-class function pointer (<c>func(P1, P2, ...) -&gt; ReturnType</c>)
/// or bound instance method delegate (<c>Delegate&lt;ReturnType, TReceiver, P1, ...&gt;</c>).
/// </summary>
internal sealed class FunctionSemanticType : SemanticType
{
    public override SemanticTypeKind Kind => SemanticTypeKind.Function;
    public TypeRef ReturnType { get; }
    public IReadOnlyList<TypeRef> ParameterTypes { get; }
    public bool IsDelegate { get; }

    public override bool IsResolved => ReturnType.IsResolved && ParameterTypes.All(p => p.IsResolved);
    public override bool IsError => ReturnType.IsError || ParameterTypes.Any(p => p.IsError);

    public FunctionSemanticType(TypeRef returnType, IReadOnlyList<TypeRef> parameterTypes, bool isDelegate = false)
    {
        ReturnType = returnType;
        ParameterTypes = parameterTypes;
        IsDelegate = isDelegate;
    }

    public override bool Equals(SemanticType? other)
    {
        if (other is not FunctionSemanticType fn || IsDelegate != fn.IsDelegate)
            return false;

        if (!ReturnType.Equals(fn.ReturnType) || ParameterTypes.Count != fn.ParameterTypes.Count)
            return false;

        for (int i = 0; i < ParameterTypes.Count; i++)
        {
            if (!ParameterTypes[i].Equals(fn.ParameterTypes[i]))
                return false;
        }

        return true;
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Kind);
        hash.Add(IsDelegate);
        hash.Add(ReturnType);
        foreach (var p in ParameterTypes)
            hash.Add(p);
        return hash.ToHashCode();
    }

    public override string ToString() => IsDelegate
        ? FormatDelegate(ReturnType.ToString(), ParameterTypes.Select(p => p.ToString()))
        : $"func({string.Join(", ", ParameterTypes)}) -> {ReturnType}";

    public override string ToDisplayString(ResolutionContext? context = null) => IsDelegate
        ? FormatDelegate(ReturnType.ToDisplayString(context), ParameterTypes.Select(p => p.ToDisplayString(context)))
        : $"func({string.Join(", ", ParameterTypes.Select(p => p.ToDisplayString(context)))}) -> {ReturnType.ToDisplayString(context)}";

    private static string FormatDelegate(string returnStr, IEnumerable<string> paramStrs)
    {
        var args = string.Join(", ", paramStrs);
        return args.Length > 0 ? $"Delegate<{returnStr}, {args}>" : $"Delegate<{returnStr}>";
    }
}
