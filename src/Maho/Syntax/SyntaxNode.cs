using Maho.Text;

namespace Maho.Syntax;

/// <summary>
/// Minimal fieldless base class for all syntax nodes (including <see cref="Token"/>) so
/// <see cref="Token"/> stays within a single 64-byte cache line (48 bytes on 64-bit).
/// Non-token nodes inherit <see cref="CompositeSyntaxNode"/> for span/source caching and macro origins.
/// </summary>
internal abstract class SyntaxNode
{
    /// <summary> Computes (and caches on composite nodes) the source span covered by this node. </summary>
    public virtual TextSpan? GetSpan() => SyntaxSpan.GetSpan(this);

    /// <summary> Resolves (and caches on composite nodes) the backing source for this node. </summary>
    public virtual SourceText? GetSource() => SyntaxSpan.GetSource(this);

    /// <summary> Gets or sets the macro expansion origin if this node was produced by macro expansion. </summary>
    public virtual ExpansionOrigin? ExpansionOrigin
    {
        get => null;
        set { }
    }
}

/// <summary> Base class for non-token syntax nodes carrying cached span/source metadata and macro expansion origin. </summary>
internal abstract class CompositeSyntaxNode : SyntaxNode
{
    private const byte HasCachedSpanFlag = 1;
    private const byte HasCachedSourceFlag = 2;

    private byte spanSourceCacheFlags;
    private TextSpan? cachedSpan;
    private SourceText? cachedSource;
    private ExpansionOrigin? expansionOrigin;

    /// <inheritdoc />
    public override TextSpan? GetSpan()
    {
        if ((spanSourceCacheFlags & HasCachedSpanFlag) != 0)
            return cachedSpan;

        TextSpan? computed = SyntaxSpan.GetSpan(this);
        if (expansionOrigin is null)
        {
            cachedSpan = computed;
            spanSourceCacheFlags |= HasCachedSpanFlag;
        }
        return computed;
    }

    /// <inheritdoc />
    public override SourceText? GetSource()
    {
        if ((spanSourceCacheFlags & HasCachedSourceFlag) != 0)
            return cachedSource;

        SourceText? computed = SyntaxSpan.GetSource(this);
        if (expansionOrigin is null)
        {
            cachedSource = computed;
            spanSourceCacheFlags |= HasCachedSourceFlag;
        }
        return computed;
    }

    /// <inheritdoc />
    public override ExpansionOrigin? ExpansionOrigin
    {
        get => expansionOrigin;
        set => expansionOrigin = value;
    }
}