using System;
using System.Collections.Generic;
using System.Linq;

namespace Maho.Resolution;

/// <summary>Represents a bound associated type on a trait object (e.g. <c>Iterator&lt;Item = int32&gt;</c>).</summary>
internal readonly record struct AssociatedTypeBinding(string Name, TypeRef Type);

/// <summary>Represents a dynamic existential type reference (<c>Trait</c>, <c>Iterator&lt;Item = int32&gt;</c>, or <c>(Display + Send + !Managed)</c>).</summary>
internal sealed class DynSemanticType : SemanticType
{
    public override SemanticTypeKind Kind => SemanticTypeKind.Dyn;
    public TypeRef TargetType { get; }
    public IReadOnlyList<TypeRef> ComposedTypes { get; }
    public IReadOnlyList<TypeRef> NegativeBounds { get; }
    public IReadOnlyList<AssociatedTypeBinding> AssociatedBindings { get; }

    /// <summary>
    /// True when written with an explicit <c>dyn</c> modifier (e.g. <c>dyn &amp;Bar</c> or <c>dyn Bar&amp;</c>),
    /// as opposed to an implicitly promoted bare trait reference (<c>&amp;Bar</c>).
    /// </summary>
    public bool IsExplicitDyn { get; }

    public override bool IsResolved =>
        TargetType.IsResolved &&
        ComposedTypes.All(t => t.IsResolved) &&
        NegativeBounds.All(t => t.IsResolved) &&
        AssociatedBindings.All(b => b.Type.IsResolved);

    public override bool IsError =>
        TargetType.IsError ||
        ComposedTypes.Any(t => t.IsError) ||
        NegativeBounds.Any(t => t.IsError) ||
        AssociatedBindings.Any(b => b.Type.IsError);

    /// <summary>Initializes a dynamic existential semantic type.</summary>
    /// <param name="targetType">The primary trait or target type.</param>
    /// <param name="composedTypes">Optional additional positive trait bounds for <c>(A + B)</c>.</param>
    /// <param name="isExplicitDyn">Whether the type was written with an explicit <c>dyn</c> modifier.</param>
    /// <param name="negativeBounds">Optional negated trait bounds for <c>(A + !Managed)</c>.</param>
    /// <param name="associatedBindings">Optional associated-type bindings for <c>Trait&lt;Item = T&gt;</c>.</param>
    public DynSemanticType(
        TypeRef targetType,
        IReadOnlyList<TypeRef>? composedTypes = null,
        bool isExplicitDyn = false,
        IReadOnlyList<TypeRef>? negativeBounds = null,
        IReadOnlyList<AssociatedTypeBinding>? associatedBindings = null)
    {
        TargetType = targetType;
        ComposedTypes = composedTypes ?? Array.Empty<TypeRef>();
        NegativeBounds = negativeBounds ?? Array.Empty<TypeRef>();
        AssociatedBindings = associatedBindings ?? Array.Empty<AssociatedTypeBinding>();
        IsExplicitDyn = isExplicitDyn;
    }

    /// <summary>Determines whether another <see cref="SemanticType"/> has the same target, positive bounds, negative bounds, and associated bindings.</summary>
    public override bool Equals(SemanticType? other)
    {
        if (other is not DynSemanticType dyn)
            return false;

        if (!TargetType.Equals(dyn.TargetType))
            return false;

        if (ComposedTypes.Count != dyn.ComposedTypes.Count ||
            NegativeBounds.Count != dyn.NegativeBounds.Count ||
            AssociatedBindings.Count != dyn.AssociatedBindings.Count)
            return false;

        for (int i = 0; i < ComposedTypes.Count; i++)
        {
            if (!ComposedTypes[i].Equals(dyn.ComposedTypes[i]))
                return false;
        }

        for (int i = 0; i < NegativeBounds.Count; i++)
        {
            if (!NegativeBounds[i].Equals(dyn.NegativeBounds[i]))
                return false;
        }

        for (int i = 0; i < AssociatedBindings.Count; i++)
        {
            if (!string.Equals(AssociatedBindings[i].Name, dyn.AssociatedBindings[i].Name, StringComparison.Ordinal) ||
                !AssociatedBindings[i].Type.Equals(dyn.AssociatedBindings[i].Type))
                return false;
        }

        return true;
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Kind);
        hash.Add(TargetType);
        foreach (var c in ComposedTypes)
            hash.Add(c);
        foreach (var n in NegativeBounds)
            hash.Add(n);
        foreach (var b in AssociatedBindings)
        {
            hash.Add(b.Name, StringComparer.Ordinal);
            hash.Add(b.Type);
        }
        return hash.ToHashCode();
    }

    /// <inheritdoc/>
    public override string ToString() => Format(context: null, useDisplay: false);

    /// <inheritdoc/>
    public override string ToDisplayString(ResolutionContext? context = null) => Format(context, useDisplay: true);

    private string Format(ResolutionContext? context, bool useDisplay)
    {
        string FormatRef(TypeRef r) => useDisplay ? r.ToDisplayString(context) : r.ToString();
        string primary = FormatRef(TargetType);
        if (AssociatedBindings.Count > 0)
        {
            var bindings = string.Join(", ", AssociatedBindings.Select(b => $"{b.Name} = {FormatRef(b.Type)}"));
            primary = $"{primary}<{bindings}>";
        }
        if (ComposedTypes.Count == 0 && NegativeBounds.Count == 0)
            return AssociatedBindings.Count > 0 ? primary : $"dyn {primary}";
        var parts = new List<string>(1 + ComposedTypes.Count + NegativeBounds.Count) { primary };
        foreach (var c in ComposedTypes) parts.Add(FormatRef(c));
        foreach (var n in NegativeBounds) parts.Add($"!{FormatRef(n)}");
        return $"({string.Join(" + ", parts)})";
    }
}
