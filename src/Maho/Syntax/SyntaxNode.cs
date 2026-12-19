using System.Diagnostics.CodeAnalysis;
using Maho.Text;

namespace Maho.Syntax;

/// <summary> Base class for all syntax nodes in the syntax tree. </summary>
[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
internal abstract class SyntaxNode
{
    private const byte HasCachedSpanFlag = 1;
    private const byte HasCachedSourceFlag = 2;

    private byte spanSourceCacheFlags;
    private TextSpan? cachedSpan;
    private SourceText? cachedSource;

    /// <summary> Computes (and caches) the source span covered by this node when one can be reconstructed. </summary>
    public TextSpan? GetSpan()
    {
        if ((spanSourceCacheFlags & HasCachedSpanFlag) != 0)
            return cachedSpan;

        TextSpan? computed = SyntaxSpan.GetSpan(this);
        if (ExpansionOrigin is null)
        {
            cachedSpan = computed;
            spanSourceCacheFlags |= HasCachedSpanFlag;
        }
        return computed;
    }

    /// <summary> Resolves (and caches) the backing source for this node from its first token, when available. </summary>
    public SourceText? GetSource()
    {
        if ((spanSourceCacheFlags & HasCachedSourceFlag) != 0)
            return cachedSource;

        SourceText? computed = SyntaxSpan.GetSource(this);
        if (ExpansionOrigin is null)
        {
            cachedSource = computed;
            spanSourceCacheFlags |= HasCachedSourceFlag;
        }
        return computed;
    }

    /// <summary> Gets or sets the macro expansion origin if this node was produced by macro expansion. </summary>
    public ExpansionOrigin? ExpansionOrigin { get; set; }
}