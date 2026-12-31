using System;
using System.Collections.Generic;
using System.Linq;

namespace Maho.Resolution;

/// <summary>A named or unnamed structural union variant pair (<c>(a: A | b: B)</c> or <c>(A | B)</c>).</summary>
internal readonly record struct UnionVariantEntry(string? Name, TypeRef Type);

/// <summary>Represents an algebraic sum/union type (<c>(A | B | C)</c>, <c>(a: A | b: B)</c>, or <c>untagged (a: A | b: B)</c>).</summary>
internal sealed class UnionSemanticType : SemanticType
{
    public override SemanticTypeKind Kind => SemanticTypeKind.Union;
    public IReadOnlyList<TypeRef> Variants { get; }
    public IReadOnlyList<UnionVariantEntry> NamedVariants { get; }
    public bool IsUntagged { get; }

    public override bool IsResolved => Variants.Count > 0 && Variants.All(v => v.IsResolved);
    public override bool IsError => Variants.Any(v => v.IsError);

    /// <summary>Initializes an unnamed structural union semantic type after flattening, deduplicating, and sorting its variants.</summary>
    internal UnionSemanticType(IReadOnlyList<TypeRef> variants, bool isUntagged = false)
    {
        var entries = new List<UnionVariantEntry>(variants.Count);
        for (int i = 0; i < variants.Count; i++)
            entries.Add(new UnionVariantEntry(null, variants[i]));
        var normalized = NormalizeEntries(entries);
        NamedVariants = normalized;
        Variants = normalized.Select(e => e.Type).ToList();
        IsUntagged = isUntagged;
    }

    /// <summary>Initializes a named or mixed structural union semantic type, deduplicating only when both name and type match.</summary>
    internal UnionSemanticType(IReadOnlyList<UnionVariantEntry> namedVariants, bool isUntagged)
    {
        var normalized = NormalizeEntries(namedVariants);
        NamedVariants = normalized;
        Variants = normalized.Select(e => e.Type).ToList();
        IsUntagged = isUntagged;
    }

    /// <summary>
    /// Flattens unnamed nested unions, removes exact duplicates (matching both Name and Type),
    /// keeps distinct labels with the same type (e.g. <c>(a: A | b: A)</c>) distinct, and sorts canonically.
    /// </summary>
    private static List<UnionVariantEntry> NormalizeEntries(IReadOnlyList<UnionVariantEntry> inputs)
    {
        var flat = new List<UnionVariantEntry>(inputs.Count);

        void Flatten(UnionVariantEntry entry)
        {
            if (entry.Name is null && entry.Type.SpecialType is UnionSemanticType union && !union.NamedVariants.Any(nv => nv.Name is not null))
            {
                foreach (var v in union.NamedVariants)
                    Flatten(v);
            }
            else
            {
                flat.Add(entry);
            }
        }

        foreach (var input in inputs)
            Flatten(input);

        var distinct = new List<UnionVariantEntry>(flat.Count);
        foreach (var item in flat)
        {
            if (!distinct.Any(d => string.Equals(d.Name, item.Name, StringComparison.Ordinal) && d.Type.Equals(item.Type)))
                distinct.Add(item);
        }

        distinct.Sort((a, b) =>
        {
            int nc = string.Compare(a.Name ?? string.Empty, b.Name ?? string.Empty, StringComparison.Ordinal);
            if (nc != 0)
                return nc;
            return string.Compare(a.Type.ToString(), b.Type.ToString(), StringComparison.Ordinal);
        });
        return distinct;
    }

    /// <inheritdoc/>
    public override bool Equals(SemanticType? other)
    {
        if (other is not UnionSemanticType union || IsUntagged != union.IsUntagged || NamedVariants.Count != union.NamedVariants.Count)
            return false;

        for (int i = 0; i < NamedVariants.Count; i++)
        {
            if (!string.Equals(NamedVariants[i].Name, union.NamedVariants[i].Name, StringComparison.Ordinal) ||
                !NamedVariants[i].Type.Equals(union.NamedVariants[i].Type))
                return false;
        }

        return true;
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Kind);
        hash.Add(IsUntagged);
        hash.Add(NamedVariants.Count);
        foreach (var v in NamedVariants)
        {
            hash.Add(v.Name, StringComparer.Ordinal);
            hash.Add(v.Type);
        }
        return hash.ToHashCode();
    }

    /// <inheritdoc/>
    public override string ToString() => Format(null, false);

    /// <inheritdoc/>
    public override string ToDisplayString(ResolutionContext? context = null) => Format(context, true);

    private string Format(ResolutionContext? context, bool display)
    {
        string FormatEntry(UnionVariantEntry e)
        {
            string t = display ? e.Type.ToDisplayString(context) : e.Type.ToString();
            return e.Name is not null ? $"{e.Name}: {t}" : t;
        }
        string repr = NamedVariants.Count == 1
            ? $"({FormatEntry(NamedVariants[0])} |)"
            : $"({string.Join(" | ", NamedVariants.Select(FormatEntry))})";
        return IsUntagged ? $"untagged {repr}" : repr;
    }
}
