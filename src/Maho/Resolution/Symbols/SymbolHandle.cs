global using SymbolHandle = Maho.Resolution.SymbolHandle;

using System;

namespace Maho.Resolution;

/// <summary>
/// A uniquely identifying handle for a symbol across compilation projects and modules.
/// </summary>
internal readonly record struct SymbolHandle(SymbolKind Kind, SymbolID ID, int ProjectId = 0) : IEquatable<SymbolHandle>
{
    /// <summary> Implicitly converts a <c>(Kind, ID)</c> tuple into a <see cref="SymbolHandle"/> with default <c>ProjectId</c> 0. </summary>
    public static implicit operator SymbolHandle((SymbolKind Kind, SymbolID ID) tuple) => new(tuple.Kind, tuple.ID);
    /// <summary> Implicitly converts a <see cref="SymbolHandle"/> to a <c>(Kind, ID)</c> tuple, dropping <see cref="ProjectId"/>. </summary>
    public static implicit operator (SymbolKind Kind, SymbolID ID)(SymbolHandle handle) => (handle.Kind, handle.ID);

    /// <summary> Deconstructs this handle into its symbol kind and identifier. </summary>
    public void Deconstruct(out SymbolKind kind, out SymbolID id) => (kind, id) = (Kind, ID);
    /// <summary> Deconstructs this handle into its symbol kind, identifier, and project identifier. </summary>
    public void Deconstruct(out SymbolKind kind, out SymbolID id, out int projectId) => (kind, id, projectId) = (Kind, ID, ProjectId);

    /// <summary>
    /// Determines whether this handle equals <paramref name="other"/>, treating a <see cref="ProjectId"/> of <c>0</c>
    /// on either handle as matching any project.
    /// </summary>
    public bool Equals(SymbolHandle other)
    {
        if (Kind != other.Kind || ID != other.ID)
            return false;
        if (ProjectId == 0 || other.ProjectId == 0)
            return true;
        return ProjectId == other.ProjectId;
    }

    /// <summary> Computes a hash code from <see cref="Kind"/> and <see cref="ID"/> (excluding <see cref="ProjectId"/> so wildcard handles hash consistently). </summary>
    public override int GetHashCode() => HashCode.Combine(Kind, ID);

    /// <summary> Returns a readable representation of this handle, omitting <see cref="ProjectId"/> when it is <c>0</c>. </summary>
    public override string ToString() => ProjectId == 0 ? $"({Kind}, {ID})" : $"({Kind}, {ID}, Project {ProjectId})";
}

