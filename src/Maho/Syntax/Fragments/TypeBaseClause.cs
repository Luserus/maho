namespace Maho.Syntax;

internal sealed class TypeBaseClause : CompositeSyntaxNode
{
    public Token Colon { get; }
    public SeparatedSyntaxList<BaseTypeItemSyntax> BaseTypes { get; }

    /// <summary> Initializes a new type base clause node. </summary>
    public TypeBaseClause(Token colon, SeparatedSyntaxList<BaseTypeItemSyntax> baseTypes)
    {
        Colon = colon;
        BaseTypes = baseTypes;
    }
}