namespace Maho.Syntax;

/// <summary> Token kind of a Token which represents what kind of Token it is and how statemachine handles it. </summary>
public enum TokenKind
{
    // Default token kind
    NullToken, // ''
    // Final token kind
    EndToken, // ''

    // Trivia token kinds
    Whitespace, // ' '
    Tabspace, //    '\t'
    Newline, // '\n'

    // Any valid identifier word token kind
    Identifier, // 'ValidIdentifier'
    Lifetime, // ''a'

    // Literal token kinds
    Integer, // '42'
    Float, // '42.01'
    Char, // ''a''
    String, // '"Any string of words."'
    SuffixedInteger, // '42i32'
    SuffixedFloat, // '42.01f32'
    SuffixedChar, // ''a'u8'
    SuffixedString, // '"Any string of words."s'

    // "Something went wrong" token kinds
    BadToken, // '{The given token}'
    MissingToken, // '{The expected token}'

    // Single operators
    ExclamationMark, // '!'
    DoubleQuote, // '"'
    Octothorpe, // '#'
    Percentage, // '%'
    Ampersand, // '&'
    SingleQuote, // '''
    LeftParen, // '('
    RightParen, // ')'
    Asterisk, // '*'
    Plus, // '+'
    Comma, // ','
    Minus, // '-'
    Dot, // '.'
    ForwardSlash, // '/'
    Colon, // ':'
    Semicolon, // ';'
    LessThanSign, // '<'
    Equals, // '='
    GreaterThanSign, // '>'
    QuestionMark, // '?'
    AtSymbol, // '@'
    LeftBracket, // '['
    BackwardSlash, // '\'
    RightBracket, // ']'
    Caret, // '^'
    Backtick, // '`'
    LeftBrace, // '{'
    VerticalBar, // '|'
    RightBrace, // '}'
    Tilde, // '~'
    Dollar, // '$'

    // Combined operators
    ColonColon, // '::'
    DotDot, // '..'
    DotDotEquals, // '..='
    DotDotDot, // '...'
    EqualsEquals, // '=='
    ExclamationEquals, // '!='
    EqualsGreaterThan, // '=>'
    LessThanLessThanSigns, // '<<'
    GreaterThanGreaterThanSigns, // '>>'
    LessThanLessThanLessThanSigns, // '<<<' Lmao.
    LessThanEquals, // '<='
    GreaterThanEquals, // '>='
    AmpersandAmpersand, // '&&'
    VerticalBarVerticalBar, // '||'
    SingleLineComment, // //
    MultiLineComment, // /* */

    // Combined operators for special functions and expression support
    PlusPlus,           // '++'
    MinusMinus,         // '--'
    PlusEquals,                    // '+='
    MinusEquals,                   // '-='
    AsteriskEquals,                // '*='
    ForwardSlashEquals,            // '/='
    PercentageEquals,              // '%='
    AmpersandEquals,               // '&='
    VerticalBarEquals,             // '|='
    CaretEquals,                   // '^='
    LessThanLessThanEquals,        // '<<='
    GreaterThanGreaterThanEquals,  // '>>='
    MinusGreaterThan               // '->'
}