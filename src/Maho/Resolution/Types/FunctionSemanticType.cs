using System;
using System.Collections.Generic;
using System.Linq;

namespace Maho.Resolution;

/// <summary>
/// Represents a first-class function pointer (<c>func(P1, P2, ...) -&gt; ReturnType</c>)
/// or unbound instance method reference (<c>Method&lt;ReturnType, TReceiver, P1, ...&gt;</c>).
/// </summary>
internal sealed class FunctionSemanticType : SemanticType
{
    public override SemanticTypeKind Kind => SemanticTypeKind.Function;
    public TypeRef ReturnType { get; }
    public IReadOnlyList<TypeRef> ParameterTypes { get; }
    public bool IsMethod { get; }

    public override bool IsResolved => ReturnType.IsResolved && ParameterTypes.All(p => p.IsResolved);
    public override bool IsError => ReturnType.IsError || ParameterTypes.Any(p => p.IsError);

    /// <summary>Initializes a function pointer or method semantic type.</summary>
    /// <param name="returnType">The function or method return type.</param>
    /// <param name="parameterTypes">The ordered parameter types (including receiver type for methods).</param>
    /// <param name="isMethod">Whether this type represents an instance method callable rather than a bare function pointer.</param>
    public FunctionSemanticType(TypeRef returnType, IReadOnlyList<TypeRef> parameterTypes, bool isMethod = false)
    {
        ReturnType = returnType;
        ParameterTypes = parameterTypes;
        IsMethod = isMethod;
    }

    /// <inheritdoc/>
    public override bool Equals(SemanticType? other)
    {
        if (other is not FunctionSemanticType fn || IsMethod != fn.IsMethod)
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

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Kind);
        hash.Add(IsMethod);
        hash.Add(ReturnType);
        foreach (var p in ParameterTypes)
            hash.Add(p);
        return hash.ToHashCode();
    }

    /// <inheritdoc/>
    public override string ToString() => IsMethod
        ? FormatMethod(ReturnType.ToString(), ParameterTypes.Select(p => p.ToString()))
        : $"func({string.Join(", ", ParameterTypes)}) -> {ReturnType}";

    /// <inheritdoc/>
    public override string ToDisplayString(ResolutionContext? context = null) => IsMethod
        ? FormatMethod(ReturnType.ToDisplayString(context), ParameterTypes.Select(p => p.ToDisplayString(context)))
        : $"func({string.Join(", ", ParameterTypes.Select(p => p.ToDisplayString(context)))}) -> {ReturnType.ToDisplayString(context)}";

    /// <summary>Formats a method type signature as <c>Method&lt;ReturnType, ...&gt;</c>.</summary>
    private static string FormatMethod(string returnStr, IEnumerable<string> paramStrs)
    {
        var args = string.Join(", ", paramStrs);
        return args.Length > 0 ? $"Method<{returnStr}, {args}>" : $"Method<{returnStr}>";
    }
}
