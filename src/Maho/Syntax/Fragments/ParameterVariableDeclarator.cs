using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary> Parameter declarator containing modifiers, type, and identifier. </summary>
internal sealed class ParameterVariableDeclarator : CompositeSyntaxNode
{
    /// <summary> Parameter modifiers. </summary>
    public IReadOnlyList<Token> Modifiers { get; }
    /// <summary> Parameter identifier. </summary>
    public NamedSyntax Identifier { get; }
    /// <summary> Optional colon separating parameter name and type. </summary>
    public Token? ColonToken { get; }
    /// <summary> Declared parameter type. </summary>
    public TypeSyntax Type { get; }
    /// <summary> Explicit receiver passing mode, or <see cref="ReceiverKind.None"/> if normal parameter. </summary>
    public ReceiverKind ReceiverKind { get; }
    /// <summary> Optional explicit lifetime annotation on the receiver (<c>this&amp;'a</c> or <c>&amp;'a this</c>). </summary>
    public Token? ReceiverLifetime { get; }

    /// <summary> Indicates whether this parameter is an explicit instance receiver (<c>this</c>). </summary>
    public bool IsReceiver => ReceiverKind != ReceiverKind.None;

    /// <summary> Creates one parameter variable declarator node. </summary>
    public ParameterVariableDeclarator(IReadOnlyList<Token> modifiers, TypeSyntax type, NamedSyntax identifier, ReceiverKind receiverKind = ReceiverKind.None, Token? receiverLifetime = null, Token? colonToken = null)
    {
        Modifiers = modifiers;
        Identifier = identifier;
        ColonToken = colonToken;
        Type = type;
        ReceiverKind = receiverKind;
        ReceiverLifetime = receiverLifetime;
    }
}