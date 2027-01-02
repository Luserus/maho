// Zero-reflection child traversal table for all SyntaxNode subclasses.
using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary>Value-type visitor invoked for each non-null child <see cref="SyntaxNode"/> without reflection.</summary>
internal interface ISyntaxChildVisitor
{
    /// <summary>Processes a single named child syntax node.</summary>
    void Visit(string propertyName, SyntaxNode child);
}

/// <summary>Generated zero-reflection child traversal table for all <see cref="SyntaxNode"/> subclasses.</summary>
internal static partial class SyntaxSpan
{
    private static void VisitList<TVisitor, TItem>(string name, IReadOnlyList<TItem>? list, ref TVisitor visitor)
        where TVisitor : struct, ISyntaxChildVisitor
        where TItem : SyntaxNode?
    {
        if (list is null) return;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] is SyntaxNode item)
                visitor.Visit(name, item);
        }
    }

    private static void VisitSeparated<TVisitor, TItem>(string name, SeparatedSyntaxList<TItem> list, ref TVisitor visitor)
        where TVisitor : struct, ISyntaxChildVisitor
        where TItem : SyntaxNode
    {
        var items = list.NodesAndSeparators;
        for (int i = 0; i < items.Count; i++)
            visitor.Visit(name, items[i]);
    }

    private static void VisitSeparated<TVisitor, TItem>(string name, SeparatedSyntaxList<TItem>? list, ref TVisitor visitor)
        where TVisitor : struct, ISyntaxChildVisitor
        where TItem : SyntaxNode
    {
        if (list is { } concrete)
            VisitSeparated(name, concrete, ref visitor);
    }

    internal static void VisitChildren<TVisitor>(SyntaxNode node, ref TVisitor visitor)
        where TVisitor : struct, ISyntaxChildVisitor
    {
        switch (node)
        {
            case AliasDeclaration n:
                VisitList("Attributes", n.Attributes, ref visitor);
                VisitList("Modifiers", n.Modifiers, ref visitor);
                visitor.Visit("Keyword", n.Keyword);
                visitor.Visit("Name", n.Name);
                if (n.Bounds is not null) visitor.Visit("Bounds", n.Bounds);
                VisitList("Constraints", n.Constraints, ref visitor);
                if (n.EqualsToken is not null) visitor.Visit("EqualsToken", n.EqualsToken);
                if (n.Target is not null) visitor.Visit("Target", n.Target);
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case ArrayCreationExpression n:
                visitor.Visit("Keyword", n.Keyword);
                if (n.AllocationOpenParen is not null) visitor.Visit("AllocationOpenParen", n.AllocationOpenParen);
                VisitSeparated("AllocationArguments", n.AllocationArguments, ref visitor);
                if (n.AllocationCloseParen is not null) visitor.Visit("AllocationCloseParen", n.AllocationCloseParen);
                visitor.Visit("Type", n.Type);
                visitor.Visit("LeftBracket", n.LeftBracket);
                VisitSeparated("Sizes", n.Sizes, ref visitor);
                visitor.Visit("RightBracket", n.RightBracket);
                if (n.Initializer is not null) visitor.Visit("Initializer", n.Initializer);
                if (n.WithClause is not null) visitor.Visit("WithClause", n.WithClause);
                break;
            case ArrayTypeModifier n:
                visitor.Visit("LeftBracket", n.LeftBracket);
                VisitSeparated("Sizes", n.Sizes, ref visitor);
                visitor.Visit("RightBracket", n.RightBracket);
                break;
            case AsExpression n:
                visitor.Visit("Expression", n.Expression);
                visitor.Visit("AsKeyword", n.AsKeyword);
                visitor.Visit("Type", n.Type);
                break;
            case IsExpression n:
                visitor.Visit("Expression", n.Expression);
                visitor.Visit("IsKeyword", n.IsKeyword);
                visitor.Visit("Type", n.Type);
                if (n.PatternBinding is not null) visitor.Visit("PatternBinding", n.PatternBinding);
                break;
            case AssignmentClause n:
                visitor.Visit("AssignmentOperator", n.AssignmentOperator);
                visitor.Visit("Initializer", n.Initializer);
                break;
            case AssignmentExpression n:
                visitor.Visit("LhsExpression", n.LhsExpression);
                visitor.Visit("EqualsOperator", n.EqualsOperator);
                visitor.Visit("RhsExpression", n.RhsExpression);
                break;
            case AttributeApplication n:
                if (n.DollarToken is not null) visitor.Visit("DollarToken", n.DollarToken);
                visitor.Visit("Name", n.Name);
                if (n.OpenParen is not null) visitor.Visit("OpenParen", n.OpenParen);
                VisitSeparated("Arguments", n.Arguments, ref visitor);
                if (n.CloseParen is not null) visitor.Visit("CloseParen", n.CloseParen);
                break;
            case AttributeListSyntax n:
                visitor.Visit("OpenBracket", n.OpenBracket);
                if (n.TargetToken is not null) visitor.Visit("TargetToken", n.TargetToken);
                if (n.ColonToken is not null) visitor.Visit("ColonToken", n.ColonToken);
                VisitSeparated("Attributes", n.Attributes, ref visitor);
                visitor.Visit("CloseBracket", n.CloseBracket);
                break;
            case AttributeParameters n:
                visitor.Visit("OpenParen", n.OpenParen);
                VisitSeparated("Parameters", n.Parameters, ref visitor);
                visitor.Visit("CloseParen", n.CloseParen);
                break;
            case AttributeSignature n:
                VisitList("Attributes", n.Attributes, ref visitor);
                VisitList("Modifiers", n.Modifiers, ref visitor);
                visitor.Visit("Keyword", n.Keyword);
                visitor.Visit("Name", n.Name);
                if (n.Parameters is not null) visitor.Visit("Parameters", n.Parameters);
                break;
            case BaseInitializer n:
                visitor.Visit("BaseType", n.BaseType);
                visitor.Visit("OpenParen", n.OpenParen);
                VisitSeparated("Arguments", n.Arguments, ref visitor);
                visitor.Visit("CloseParen", n.CloseParen);
                break;
            case BaseInitializerClause n:
                visitor.Visit("Colon", n.Colon);
                VisitSeparated("Initializers", n.Initializers, ref visitor);
                break;
            case BaseTypeItemSyntax n:
                if (n.VisibilityModifier is not null) visitor.Visit("VisibilityModifier", n.VisibilityModifier);
                if (n.UnsafeModifier is not null) visitor.Visit("UnsafeModifier", n.UnsafeModifier);
                if (n.PolarityToken is not null) visitor.Visit("PolarityToken", n.PolarityToken);
                visitor.Visit("Type", n.Type);
                break;
            case BinaryExpression n:
                visitor.Visit("LeftExpression", n.LeftExpression);
                visitor.Visit("OperatorToken", n.OperatorToken);
                visitor.Visit("RightExpression", n.RightExpression);
                break;
            case BlockExpression n:
                VisitList("Attributes", n.Attributes, ref visitor);
                VisitList("Modifiers", n.Modifiers, ref visitor);
                visitor.Visit("OpenBrace", n.OpenBrace);
                VisitList("Locals", n.Locals, ref visitor);
                if (n.FinalExpression is not null) visitor.Visit("FinalExpression", n.FinalExpression);
                visitor.Visit("CloseBrace", n.CloseBrace);
                break;
            case CallExpression n:
                visitor.Visit("Callee", n.Callee);
                visitor.Visit("OpenParen", n.OpenParen);
                VisitSeparated("Arguments", n.Arguments, ref visitor);
                visitor.Visit("CloseParen", n.CloseParen);
                break;
            case CatchClause n:
                visitor.Visit("CatchKeyword", n.CatchKeyword);
                if (n.OpenParen is not null) visitor.Visit("OpenParen", n.OpenParen);
                if (n.VariableIdentifier is not null) visitor.Visit("VariableIdentifier", n.VariableIdentifier);
                if (n.ColonToken is not null) visitor.Visit("ColonToken", n.ColonToken);
                if (n.Type is not null) visitor.Visit("Type", n.Type);
                if (n.CloseParen is not null) visitor.Visit("CloseParen", n.CloseParen);
                visitor.Visit("Block", n.Block);
                break;
            case CollectionConstructorModifier n:
                visitor.Visit("WithKeyword", n.WithKeyword);
                visitor.Visit("OpenParen", n.OpenParen);
                VisitSeparated("Arguments", n.Arguments, ref visitor);
                visitor.Visit("CloseParen", n.CloseParen);
                break;
            case CollectionExpression n:
                visitor.Visit("LeftBracket", n.LeftBracket);
                VisitSeparated("Expressions", n.Expressions, ref visitor);
                visitor.Visit("RightBracket", n.RightBracket);
                VisitList("Modifiers", n.Modifiers, ref visitor);
                break;
            case CompilationUnit n:
                VisitList("Directives", n.Directives, ref visitor);
                VisitList("Pragmas", n.Pragmas, ref visitor);
                VisitList("Usings", n.Usings, ref visitor);
                VisitList("ExternUsings", n.ExternUsings, ref visitor);
                VisitList("ModuleAttributes", n.ModuleAttributes, ref visitor);
                VisitList("Members", n.Members, ref visitor);
                visitor.Visit("EndToken", n.EndToken);
                break;
            case ConformanceQualifiedType n:
                visitor.Visit("TargetType", n.TargetType);
                visitor.Visit("AsKeyword", n.AsKeyword);
                visitor.Visit("TraitType", n.TraitType);
                break;
            case ConstExpression n:
                visitor.Visit("ConstKeyword", n.ConstKeyword);
                visitor.Visit("Body", n.Body);
                break;
            case ConstGenericArgument n:
                visitor.Visit("Expression", n.Expression);
                break;
            case ConstLiteralType n:
                visitor.Visit("ConstKeyword", n.ConstKeyword);
                visitor.Visit("LiteralKeyword", n.LiteralKeyword);
                break;
            case ConstantDeclaration n:
                VisitList("Attributes", n.Attributes, ref visitor);
                VisitList("Modifiers", n.Modifiers, ref visitor);
                visitor.Visit("ConstKeyword", n.ConstKeyword);
                visitor.Visit("Identifier", n.Identifier);
                if (n.ColonToken is not null) visitor.Visit("ColonToken", n.ColonToken);
                if (n.Type is not null) visitor.Visit("Type", n.Type);
                if (n.EqualsToken is not null) visitor.Visit("EqualsToken", n.EqualsToken);
                if (n.Value is not null) visitor.Visit("Value", n.Value);
                break;
            case ConstructorCallExpression n:
                if (n.NewAwaitKeyword is not null) visitor.Visit("NewAwaitKeyword", n.NewAwaitKeyword);
                visitor.Visit("Keyword", n.Keyword);
                if (n.AllocationOpenParen is not null) visitor.Visit("AllocationOpenParen", n.AllocationOpenParen);
                VisitSeparated("AllocationArguments", n.AllocationArguments, ref visitor);
                if (n.AllocationCloseParen is not null) visitor.Visit("AllocationCloseParen", n.AllocationCloseParen);
                if (n.CtorAwaitKeyword is not null) visitor.Visit("CtorAwaitKeyword", n.CtorAwaitKeyword);
                visitor.Visit("Type", n.Type);
                if (!n.IsUninit)
                {
                    visitor.Visit("OpenParen", n.OpenParen);
                    VisitSeparated("Arguments", n.Arguments, ref visitor);
                    visitor.Visit("CloseParen", n.CloseParen);
                }
                if (n.WithClause is not null) visitor.Visit("WithClause", n.WithClause);
                break;
            case DefaultExpression n:
                visitor.Visit("DefaultKeyword", n.DefaultKeyword);
                if (n.OpenParen is not null) visitor.Visit("OpenParen", n.OpenParen);
                if (n.ExplicitType is not null) visitor.Visit("ExplicitType", n.ExplicitType);
                if (n.CloseParen is not null) visitor.Visit("CloseParen", n.CloseParen);
                break;
            case DynTypeModifier n:
                visitor.Visit("DynKeyword", n.DynKeyword);
                break;
            case SomeTypeModifier n:
                visitor.Visit("SomeKeyword", n.SomeKeyword);
                break;
            case ElseExpression n:
                visitor.Visit("Keyword", n.Keyword);
                visitor.Visit("Expression", n.Expression);
                break;
            case EnumStructVariant n:
                VisitList("Attributes", n.Attributes, ref visitor);
                visitor.Visit("Name", n.Name);
                if (n.EqualsToken is not null) visitor.Visit("EqualsToken", n.EqualsToken);
                if (n.ExplicitValue is not null) visitor.Visit("ExplicitValue", n.ExplicitValue);
                visitor.Visit("OpenBrace", n.OpenBrace);
                VisitList("Fields", n.Fields, ref visitor);
                visitor.Visit("CloseBrace", n.CloseBrace);
                break;
            case EnumTupleVariant n:
                VisitList("Attributes", n.Attributes, ref visitor);
                visitor.Visit("Name", n.Name);
                if (n.EqualsToken is not null) visitor.Visit("EqualsToken", n.EqualsToken);
                if (n.ExplicitValue is not null) visitor.Visit("ExplicitValue", n.ExplicitValue);
                visitor.Visit("OpenParen", n.OpenParen);
                VisitSeparated("Parameters", n.Parameters, ref visitor);
                visitor.Visit("CloseParen", n.CloseParen);
                break;
            case EnumUnitVariant n:
                VisitList("Attributes", n.Attributes, ref visitor);
                visitor.Visit("Name", n.Name);
                if (n.EqualsToken is not null) visitor.Visit("EqualsToken", n.EqualsToken);
                if (n.ExplicitValue is not null) visitor.Visit("ExplicitValue", n.ExplicitValue);
                break;
            case EnumVariantPattern n:
                if (n.TypeQualifier is not null) visitor.Visit("TypeQualifier", n.TypeQualifier);
                visitor.Visit("Name", n.Name);
                if (n.OpenParen is not null) visitor.Visit("OpenParen", n.OpenParen);
                VisitSeparated("SubPatterns", n.SubPatterns, ref visitor);
                if (n.CloseParen is not null) visitor.Visit("CloseParen", n.CloseParen);
                if (n.OpenBrace is not null) visitor.Visit("OpenBrace", n.OpenBrace);
                VisitList("FieldPatterns", n.FieldPatterns, ref visitor);
                if (n.CloseBrace is not null) visitor.Visit("CloseBrace", n.CloseBrace);
                break;
            case ExpansionOrigin n:
                visitor.Visit("MacroName", n.MacroName);
                break;
            case ExtensionDeclaration n:
                VisitList("Attributes", n.Attributes, ref visitor);
                VisitList("Modifiers", n.Modifiers, ref visitor);
                visitor.Visit("Keyword", n.Keyword);
                if (n.LessThanToken is not null) visitor.Visit("LessThanToken", n.LessThanToken);
                VisitSeparated("GenericParameters", n.GenericParameters, ref visitor);
                if (n.GreaterThanToken is not null) visitor.Visit("GreaterThanToken", n.GreaterThanToken);
                visitor.Visit("TargetType", n.TargetType);
                if (n.Base is not null) visitor.Visit("Base", n.Base);
                VisitList("Constraints", n.Constraints, ref visitor);
                visitor.Visit("Body", n.Body);
                break;
            case ExternUsingDirective n:
                visitor.Visit("ExternKeyword", n.ExternKeyword);
                visitor.Visit("AliasKeyword", n.AliasKeyword);
                visitor.Visit("AliasName", n.AliasName);
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case FieldPatternSyntax n:
                visitor.Visit("FieldName", n.FieldName);
                if (n.ColonToken is not null) visitor.Visit("ColonToken", n.ColonToken);
                visitor.Visit("Pattern", n.Pattern);
                break;
            case FinallyClause n:
                visitor.Visit("FinallyKeyword", n.FinallyKeyword);
                visitor.Visit("Block", n.Block);
                break;
            case ForExpression n:
                if (n.ConstKeyword is not null) visitor.Visit("ConstKeyword", n.ConstKeyword);
                visitor.Visit("Keyword", n.Keyword);
                if (n.AwaitKeyword is not null) visitor.Visit("AwaitKeyword", n.AwaitKeyword);
                visitor.Visit("OpenParen", n.OpenParen);
                if (n.Declaration is not null) visitor.Visit("Declaration", n.Declaration);
                if (n.VariableExpression is not null) visitor.Visit("VariableExpression", n.VariableExpression);
                visitor.Visit("InKeyword", n.InKeyword);
                visitor.Visit("Collection", n.Collection);
                visitor.Visit("CloseParen", n.CloseParen);
                visitor.Visit("Body", n.Body);
                break;
            case FunctionBlockBody n:
                visitor.Visit("OpenBrace", n.OpenBrace);
                VisitList("Locals", n.Locals, ref visitor);
                visitor.Visit("CloseBrace", n.CloseBrace);
                break;
            case FunctionDeclaration n:
                VisitList("Attributes", n.Attributes, ref visitor);
                visitor.Visit("Signature", n.Signature);
                visitor.Visit("Body", n.Body);
                break;
            case FunctionEmptyBody n:
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case FromEndExpression n:
                visitor.Visit("CaretToken", n.CaretToken);
                visitor.Visit("Operand", n.Operand);
                break;
            case FunctionLambdaBody n:
                visitor.Visit("LambdaArrow", n.LambdaArrow);
                visitor.Visit("Statement", n.Statement);
                break;
            case FunctionSignature n:
                VisitList("PreModifiers", n.PreModifiers, ref visitor);
                if (n.FuncKeyword is not null) visitor.Visit("FuncKeyword", n.FuncKeyword);
                visitor.Visit("Identifier", n.Identifier);
                visitor.Visit("OpenParen", n.OpenParen);
                VisitSeparated("Parameters", n.Parameters, ref visitor);
                visitor.Visit("CloseParen", n.CloseParen);
                VisitList("PostModifiers", n.PostModifiers, ref visitor);
                if (n.ArrowToken is not null) visitor.Visit("ArrowToken", n.ArrowToken);
                visitor.Visit("ReturnType", n.ReturnType);
                VisitList("Constraints", n.Constraints, ref visitor);
                if (n.BaseClause is not null) visitor.Visit("BaseClause", n.BaseClause);
                VisitList("Modifiers", n.Modifiers, ref visitor);
                break;
            case FunctionTypeSyntax n:
                visitor.Visit("FuncKeyword", n.FuncKeyword);
                visitor.Visit("OpenParen", n.OpenParen);
                VisitSeparated("ParameterTypes", n.ParameterTypes, ref visitor);
                visitor.Visit("CloseParen", n.CloseParen);
                if (n.ArrowToken is not null) visitor.Visit("ArrowToken", n.ArrowToken);
                visitor.Visit("ReturnType", n.ReturnType);
                break;
            case GenericIndexExpression n:
                visitor.Visit("Expression", n.Expression);
                if (n.ColonColonToken is not null) visitor.Visit("ColonColonToken", n.ColonColonToken);
                visitor.Visit("LessThanToken", n.LessThanToken);
                VisitSeparated("Arguments", n.Arguments, ref visitor);
                visitor.Visit("GreaterThanToken", n.GreaterThanToken);
                break;
            case GenericName n:
                visitor.Visit("Name", n.Name);
                visitor.Visit("LessThanToken", n.LessThanToken);
                VisitSeparated("GenericParameters", n.GenericParameters, ref visitor);
                visitor.Visit("GreaterThanToken", n.GreaterThanToken);
                break;
            case GenericNameExpression n:
                visitor.Visit("Identifier", n.Identifier);
                if (n.ColonColonToken is not null) visitor.Visit("ColonColonToken", n.ColonColonToken);
                visitor.Visit("LessThanToken", n.LessThanToken);
                VisitSeparated("GenericArguments", n.GenericArguments, ref visitor);
                visitor.Visit("GreaterThanToken", n.GreaterThanToken);
                break;
            case GenericParameterSyntax n:
                visitor.Visit("Identifier", n.Identifier);
                VisitList("Ellipsis", n.Ellipsis, ref visitor);
                if (n.Colon is not null) visitor.Visit("Colon", n.Colon);
                if (n.ValueKindToken is not null) visitor.Visit("ValueKindToken", n.ValueKindToken);
                if (n.ConstantType is not null) visitor.Visit("ConstantType", n.ConstantType);
                if (n.EqualsToken is not null) visitor.Visit("EqualsToken", n.EqualsToken);
                if (n.DefaultType is not null) visitor.Visit("DefaultType", n.DefaultType);
                VisitList("OutlivesLifetimes", n.OutlivesLifetimes, ref visitor);
                break;
            case GenericType n:
                visitor.Visit("Name", n.Name);
                visitor.Visit("LessThanToken", n.LessThanToken);
                VisitSeparated("GenericArguments", n.GenericArguments, ref visitor);
                visitor.Visit("GreaterThanToken", n.GreaterThanToken);
                break;
            case GroupedType n:
                visitor.Visit("OpenParen", n.OpenParen);
                visitor.Visit("InnerType", n.InnerType);
                visitor.Visit("CloseParen", n.CloseParen);
                break;
            case IdentifierNameExpression n:
                visitor.Visit("Identifier", n.Identifier);
                break;
            case IfExpression n:
                if (n.ConstKeyword is not null) visitor.Visit("ConstKeyword", n.ConstKeyword);
                visitor.Visit("Keyword", n.Keyword);
                visitor.Visit("OpenParen", n.OpenParen);
                if (n.Declaration is not null) visitor.Visit("Declaration", n.Declaration);
                if (n.Semicolon is not null) visitor.Visit("Semicolon", n.Semicolon);
                visitor.Visit("Condition", n.Condition);
                visitor.Visit("CloseParen", n.CloseParen);
                visitor.Visit("ThenExpression", n.ThenExpression);
                if (n.ElseExpression is not null) visitor.Visit("ElseExpression", n.ElseExpression);
                break;
            case IndexExpression n:
                visitor.Visit("Expression", n.Expression);
                visitor.Visit("OpenBracketToken", n.OpenBracketToken);
                VisitSeparated("Arguments", n.Arguments, ref visitor);
                visitor.Visit("CloseBracketToken", n.CloseBracketToken);
                visitor.Visit("Index", n.Index);
                break;
            case LambdaExpression n:
                VisitList("Parameters", n.Parameters, ref visitor);
                if (n.ArrowToken is not null) visitor.Visit("ArrowToken", n.ArrowToken);
                if (n.ReturnType is not null) visitor.Visit("ReturnType", n.ReturnType);
                visitor.Visit("EqualsGreaterThanToken", n.EqualsGreaterThanToken);
                visitor.Visit("Body", n.Body);
                break;
            case LambdaParameterSyntax n:
                visitor.Visit("Identifier", n.Identifier);
                if (n.ColonToken is not null) visitor.Visit("ColonToken", n.ColonToken);
                if (n.Type is not null) visitor.Visit("Type", n.Type);
                break;
            case LifetimeConstraint n:
                visitor.Visit("Lifetime", n.Lifetime);
                break;
            case LifetimeTypeSyntax n:
                visitor.Visit("Lifetime", n.Lifetime);
                break;
            case LiteralExpression n:
                visitor.Visit("Literal", n.Literal);
                break;
            case LiteralGenericArgument n:
                visitor.Visit("Expression", n.Expression);
                visitor.Visit("Literal", n.Literal);
                break;
            case LiteralMacroDeclaration n:
                VisitList("Attributes", n.Attributes, ref visitor);
                VisitList("Modifiers", n.Modifiers, ref visitor);
                visitor.Visit("LiteralKeyword", n.LiteralKeyword);
                visitor.Visit("OpenParen", n.OpenParen);
                visitor.Visit("KindToken", n.KindToken);
                visitor.Visit("ParameterIdentifier", n.ParameterIdentifier);
                visitor.Visit("CloseParen", n.CloseParen);
                visitor.Visit("Body", n.Body);
                if (n.Semicolon is not null) visitor.Visit("Semicolon", n.Semicolon);
                break;
            case LiteralPattern n:
                visitor.Visit("Literal", n.Literal);
                break;
            case LocalAliasDeclaration n:
                visitor.Visit("Alias", n.Alias);
                break;
            case LocalAttributeDeclaration n:
                visitor.Visit("Attribute", n.Attribute);
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case LocalConstantDeclaration n:
                visitor.Visit("Declaration", n.Declaration);
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case LocalEmptyStatement n:
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case LocalExpressionStatement n:
                visitor.Visit("Expression", n.Expression);
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case LocalExternUsingDirective n:
                visitor.Visit("Directive", n.Directive);
                break;
            case LocalFunctionDeclaration n:
                visitor.Visit("Function", n.Function);
                break;
            case LocalGotoStatement n:
                visitor.Visit("Keyword", n.Keyword);
                visitor.Visit("Identifier", n.Identifier);
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case LocalLabelStatement n:
                visitor.Visit("Identifier", n.Identifier);
                visitor.Visit("Colon", n.Colon);
                break;
            case LocalLiteralMacroDeclaration n:
                visitor.Visit("LiteralMacro", n.LiteralMacro);
                break;
            case LocalMacroDeclaration n:
                visitor.Visit("Macro", n.Macro);
                break;
            case LocalMacroInvocationDeclaration n:
                visitor.Visit("Invocation", n.Invocation);
                if (n.Semicolon is not null) visitor.Visit("Semicolon", n.Semicolon);
                break;
            case LocalProcMacroDeclaration n:
                visitor.Visit("ProcMacro", n.ProcMacro);
                break;
            case LocalReturnStatement n:
                visitor.Visit("Statement", n.Statement);
                break;
            case LocalThrowStatement n:
                visitor.Visit("Statement", n.Statement);
                break;
            case LocalConditionalDirectiveStatement n:
                foreach (var br in n.Branches)
                {
                    visitor.Visit("HashToken", br.HashToken);
                    visitor.Visit("Keyword", br.Keyword);
                    if (br.Condition is not null) visitor.Visit("Condition", br.Condition);
                    VisitList("Statements", br.Statements, ref visitor);
                }
                visitor.Visit("EndHashToken", n.EndHashToken);
                visitor.Visit("EndIfKeyword", n.EndIfKeyword);
                break;
            case LocalTypeDeclaration n:
                visitor.Visit("Type", n.Type);
                break;
            case LocalUsingDirective n:
                visitor.Visit("Directive", n.Directive);
                break;
            case LocalVariableDeclarationStatement n:
                visitor.Visit("Declaration", n.Declaration);
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case LocalYieldStatement n:
                visitor.Visit("Keyword", n.Keyword);
                if (n.Expression is not null) visitor.Visit("Expression", n.Expression);
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case MacroArgumentSyntax n:
                if (n.ParsedExpression is not null) visitor.Visit("ParsedExpression", n.ParsedExpression);
                break;
            case MacroArmSyntax n:
                if (n.Pattern is not null) visitor.Visit("Pattern", n.Pattern);
                if (n.ArrowToken is not null) visitor.Visit("ArrowToken", n.ArrowToken);
                visitor.Visit("Template", n.Template);
                if (n.Semicolon is not null) visitor.Visit("Semicolon", n.Semicolon);
                break;
            case MacroDeclaration n:
                VisitList("Attributes", n.Attributes, ref visitor);
                VisitList("Modifiers", n.Modifiers, ref visitor);
                visitor.Visit("MacroKeyword", n.MacroKeyword);
                visitor.Visit("DollarToken", n.DollarToken);
                visitor.Visit("Name", n.Name);
                VisitList("Arms", n.Arms, ref visitor);
                break;
            case MacroInvocationExpression n:
                visitor.Visit("DollarToken", n.DollarToken);
                visitor.Visit("Name", n.Name);
                if (n.OpenDelimiter is not null) visitor.Visit("OpenDelimiter", n.OpenDelimiter);
                if (n.LeftParen is not null) visitor.Visit("LeftParen", n.LeftParen);
                VisitList("Arguments", n.Arguments, ref visitor);
                if (n.CloseDelimiter is not null) visitor.Visit("CloseDelimiter", n.CloseDelimiter);
                if (n.RightParen is not null) visitor.Visit("RightParen", n.RightParen);
                break;
            case MacroPatternBindNode n:
                visitor.Visit("Parameter", n.Parameter);
                break;
            case MacroPatternGroupNode n:
                visitor.Visit("OpenDelimiter", n.OpenDelimiter);
                VisitList("Inner", n.Inner, ref visitor);
                visitor.Visit("CloseDelimiter", n.CloseDelimiter);
                break;
            case MacroPatternParameter n:
                if (n.DollarToken is not null) visitor.Visit("DollarToken", n.DollarToken);
                visitor.Visit("Name", n.Name);
                if (n.ColonToken is not null) visitor.Visit("ColonToken", n.ColonToken);
                if (n.LiteralExpression is not null) visitor.Visit("LiteralExpression", n.LiteralExpression);
                break;
            case MacroPatternRepeatNode n:
                visitor.Visit("DollarToken", n.DollarToken);
                visitor.Visit("OpenParen", n.OpenParen);
                VisitList("Inner", n.Inner, ref visitor);
                visitor.Visit("CloseParen", n.CloseParen);
                if (n.SeparatorToken is not null) visitor.Visit("SeparatorToken", n.SeparatorToken);
                visitor.Visit("QuantifierToken", n.QuantifierToken);
                break;
            case MacroPatternSyntax n:
                if (n.LeftParen is not null) visitor.Visit("LeftParen", n.LeftParen);
                VisitList("Parameters", n.Parameters, ref visitor);
                VisitList("Nodes", n.Nodes, ref visitor);
                if (n.RightParen is not null) visitor.Visit("RightParen", n.RightParen);
                break;
            case MacroPatternTokenNode n:
                visitor.Visit("Token", n.Token);
                break;
            case ManagedReferenceTypeModifier n:
                visitor.Visit("RefToken", n.RefToken);
                if (n.MutToken is not null) visitor.Visit("MutToken", n.MutToken);
                if (n.OutToken is not null) visitor.Visit("OutToken", n.OutToken);
                break;
            case MatchArm n:
                visitor.Visit("Pattern", n.Pattern);
                if (n.IfKeyword is not null) visitor.Visit("IfKeyword", n.IfKeyword);
                if (n.GuardExpression is not null) visitor.Visit("GuardExpression", n.GuardExpression);
                visitor.Visit("ArrowToken", n.ArrowToken);
                visitor.Visit("Expression", n.Expression);
                if (n.CommaToken is not null) visitor.Visit("CommaToken", n.CommaToken);
                break;
            case MatchExpression n:
                visitor.Visit("MatchKeyword", n.MatchKeyword);
                visitor.Visit("OpenParen", n.OpenParen);
                visitor.Visit("Expression", n.Expression);
                visitor.Visit("CloseParen", n.CloseParen);
                visitor.Visit("OpenBrace", n.OpenBrace);
                VisitList("Arms", n.Arms, ref visitor);
                visitor.Visit("CloseBrace", n.CloseBrace);
                break;
            case MemberAccessExpression n:
                visitor.Visit("Expression", n.Expression);
                visitor.Visit("Dot", n.Dot);
                visitor.Visit("Identifier", n.Identifier);
                if (n.ColonColonToken is not null) visitor.Visit("ColonColonToken", n.ColonColonToken);
                if (n.LessThanToken is not null) visitor.Visit("LessThanToken", n.LessThanToken);
                VisitSeparated("GenericArguments", n.GenericArguments, ref visitor);
                if (n.GreaterThanToken is not null) visitor.Visit("GreaterThanToken", n.GreaterThanToken);
                break;
            case MemberAliasDeclaration n:
                visitor.Visit("Alias", n.Alias);
                break;
            case MemberAttributeDeclaration n:
                visitor.Visit("Attribute", n.Attribute);
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case MemberBlockDeclaration n:
                if (n.AttachedKeyword is not null) visitor.Visit("AttachedKeyword", n.AttachedKeyword);
                visitor.Visit("OpenBrace", n.OpenBrace);
                VisitList("Members", n.Members, ref visitor);
                visitor.Visit("CloseBrace", n.CloseBrace);
                VisitList("Attributes", n.Attributes, ref visitor);
                VisitList("Modifiers", n.Modifiers, ref visitor);
                break;
            case MemberConstantDeclaration n:
                visitor.Visit("Declaration", n.Declaration);
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case MemberExternUsingDirective n:
                visitor.Visit("Directive", n.Directive);
                break;
            case MemberFieldDeclaration n:
                visitor.Visit("Declaration", n.Declaration);
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case MemberFunctionDeclaration n:
                visitor.Visit("Function", n.Function);
                break;
            case MemberLiteralMacroDeclaration n:
                visitor.Visit("LiteralMacro", n.LiteralMacro);
                break;
            case MemberMacroDeclaration n:
                visitor.Visit("Macro", n.Macro);
                break;
            case MemberMacroInvocationDeclaration n:
                visitor.Visit("Invocation", n.Invocation);
                if (n.Semicolon is not null) visitor.Visit("Semicolon", n.Semicolon);
                break;
            case MemberProcMacroDeclaration n:
                visitor.Visit("ProcMacro", n.ProcMacro);
                break;
            case MemberPropertyDeclaration n:
                VisitList("Attributes", n.Attributes, ref visitor);
                VisitList("Modifiers", n.Modifiers, ref visitor);
                visitor.Visit("Identifier", n.Identifier);
                if (n.ColonToken is not null) visitor.Visit("ColonToken", n.ColonToken);
                visitor.Visit("Type", n.Type);
                visitor.Visit("Body", n.Body);
                break;
            case MemberTypeDeclaration n:
                visitor.Visit("Type", n.Type);
                break;
            case MemberUsingDirective n:
                visitor.Visit("Directive", n.Directive);
                break;
            case ModifiedType n:
                visitor.Visit("Type", n.Type);
                visitor.Visit("Modifier", n.Modifier);
                break;
            case MultiTermExpression n:
                VisitSeparated("Terms", n.Terms, ref visitor);
                break;
            case NamedArgumentExpression n:
                visitor.Visit("Name", n.Name);
                visitor.Visit("Colon", n.Colon);
                visitor.Visit("Value", n.Value);
                break;
            case NamedExpressionGenericArgument n:
                visitor.Visit("Expression", n.Expression);
                break;
            case NameofExpression n:
                visitor.Visit("Keyword", n.Keyword);
                visitor.Visit("OpenParen", n.OpenParen);
                visitor.Visit("Argument", n.Argument);
                visitor.Visit("CloseParen", n.CloseParen);
                break;
            case NamespaceBlockBody n:
                visitor.Visit("OpenBrace", n.OpenBrace);
                VisitList("Directives", n.Directives, ref visitor);
                VisitList("Usings", n.Usings, ref visitor);
                VisitList("ExternUsings", n.ExternUsings, ref visitor);
                VisitList("Members", n.Members, ref visitor);
                visitor.Visit("CloseBrace", n.CloseBrace);
                break;
            case NamespaceDeclaration n:
                visitor.Visit("Keyword", n.Keyword);
                visitor.Visit("Name", n.Name);
                visitor.Visit("Body", n.Body);
                break;
            case NamespaceEmptyBody n:
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case ObjectInitializerExpression n:
                visitor.Visit("Keyword", n.Keyword);
                if (n.AllocationOpenParen is not null) visitor.Visit("AllocationOpenParen", n.AllocationOpenParen);
                VisitSeparated("AllocationArguments", n.AllocationArguments, ref visitor);
                if (n.AllocationCloseParen is not null) visitor.Visit("AllocationCloseParen", n.AllocationCloseParen);
                visitor.Visit("Type", n.Type);
                visitor.Visit("Initializer", n.Initializer);
                break;
            case ObjectWithClause n:
                visitor.Visit("WithKeyword", n.WithKeyword);
                visitor.Visit("Initializer", n.Initializer);
                break;
            case OptionalTypeModifier n:
                visitor.Visit("QuestionMark", n.QuestionMark);
                break;
            case PackIndexExpression n:
                visitor.Visit("Expression", n.Expression);
                VisitList("Ellipsis", n.Ellipsis, ref visitor);
                visitor.Visit("OpenBracketToken", n.OpenBracketToken);
                visitor.Visit("IndexExpression", n.IndexExpression);
                visitor.Visit("CloseBracketToken", n.CloseBracketToken);
                break;
            case PackIndexTypeSyntax n:
                visitor.Visit("PackType", n.PackType);
                visitor.Visit("OpenBracketToken", n.OpenBracketToken);
                visitor.Visit("IndexExpression", n.IndexExpression);
                visitor.Visit("CloseBracketToken", n.CloseBracketToken);
                break;
            case Parameter n:
                VisitList("Attributes", n.Attributes, ref visitor);
                visitor.Visit("Declarator", n.Declarator);
                if (n.Initializer is not null) visitor.Visit("Initializer", n.Initializer);
                break;
            case ParameterVariableDeclarator n:
                VisitList("Modifiers", n.Modifiers, ref visitor);
                visitor.Visit("Identifier", n.Identifier);
                if (n.ColonToken is not null) visitor.Visit("ColonToken", n.ColonToken);
                visitor.Visit("Type", n.Type);
                if (n.ReceiverLifetime is not null) visitor.Visit("ReceiverLifetime", n.ReceiverLifetime);
                break;
            case ParenthesizedExpression n:
                visitor.Visit("LeftParen", n.LeftParen);
                visitor.Visit("Expression", n.Expression);
                visitor.Visit("RightParen", n.RightParen);
                break;
            case PointerTypeModifier n:
                visitor.Visit("Asterisk", n.Asterisk);
                if (n.MutToken is not null) visitor.Visit("MutToken", n.MutToken);
                break;
            case BinaryConditionalCondition n:
                visitor.Visit("Left", n.Left);
                visitor.Visit("OperatorToken", n.OperatorToken);
                visitor.Visit("Right", n.Right);
                break;
            case LiteralConditionalCondition n:
                visitor.Visit("Literal", n.Literal);
                break;
            case NotConditionalCondition n:
                visitor.Visit("OperatorToken", n.OperatorToken);
                visitor.Visit("Operand", n.Operand);
                break;
            case ParenConditionalCondition n:
                visitor.Visit("LeftParen", n.LeftParen);
                visitor.Visit("Inner", n.Inner);
                visitor.Visit("RightParen", n.RightParen);
                break;
            case SymbolConditionalCondition n:
                visitor.Visit("Name", n.Name);
                break;
            case DefineDirective n:
                visitor.Visit("HashToken", n.HashToken);
                visitor.Visit("Keyword", n.Keyword);
                visitor.Visit("Name", n.Name);
                break;
            case RangeExpression n:
                if (n.Start is not null) visitor.Visit("Start", n.Start);
                visitor.Visit("DotDotToken", n.DotDotToken);
                if (n.End is not null) visitor.Visit("End", n.End);
                if (n.StepDotDotToken is not null) visitor.Visit("StepDotDotToken", n.StepDotDotToken);
                if (n.Step is not null) visitor.Visit("Step", n.Step);
                if (n.CheckedEndToken is not null) visitor.Visit("CheckedEndToken", n.CheckedEndToken);
                break;
            case PragmaDirective n:
                visitor.Visit("HashToken", n.HashToken);
                visitor.Visit("PragmaKeyword", n.PragmaKeyword);
                visitor.Visit("Name", n.Name);
                break;
            case PrefixModifiedType n:
                visitor.Visit("Modifier", n.Modifier);
                visitor.Visit("Type", n.Type);
                break;
            case ProcMacroDeclaration n:
                VisitList("Attributes", n.Attributes, ref visitor);
                VisitList("Modifiers", n.Modifiers, ref visitor);
                visitor.Visit("ProcMacroKeyword", n.ProcMacroKeyword);
                if (n.KindKeyword is not null) visitor.Visit("KindKeyword", n.KindKeyword);
                if (n.DollarToken is not null) visitor.Visit("DollarToken", n.DollarToken);
                visitor.Visit("Name", n.Name);
                if (n.LessThanToken is not null) visitor.Visit("LessThanToken", n.LessThanToken);
                VisitSeparated("GenericParameters", n.GenericParameters, ref visitor);
                if (n.GreaterThanToken is not null) visitor.Visit("GreaterThanToken", n.GreaterThanToken);
                visitor.Visit("OpenParen", n.OpenParen);
                VisitSeparated("Parameters", n.Parameters, ref visitor);
                visitor.Visit("CloseParen", n.CloseParen);
                if (n.ArrowToken is not null) visitor.Visit("ArrowToken", n.ArrowToken);
                visitor.Visit("ReturnType", n.ReturnType);
                visitor.Visit("Body", n.Body);
                break;
            case PropertyAccessorDeclaration n:
                VisitList("Attributes", n.Attributes, ref visitor);
                VisitList("Modifiers", n.Modifiers, ref visitor);
                visitor.Visit("Keyword", n.Keyword);
                if (n.OpenParen is not null) visitor.Visit("OpenParen", n.OpenParen);
                if (n.Receiver is not null) visitor.Visit("Receiver", n.Receiver);
                if (n.CloseParen is not null) visitor.Visit("CloseParen", n.CloseParen);
                visitor.Visit("Body", n.Body);
                break;
            case PropertyAccessorList n:
                visitor.Visit("OpenBrace", n.OpenBrace);
                VisitList("Accessors", n.Accessors, ref visitor);
                visitor.Visit("CloseBrace", n.CloseBrace);
                break;
            case QualifiedName n:
                VisitSeparated("Parts", n.Parts, ref visitor);
                break;
            case QualifiedType n:
                visitor.Visit("Left", n.Left);
                visitor.Visit("Dot", n.Dot);
                visitor.Visit("Right", n.Right);
                break;
            case ReferenceTypeModifier n:
                if (n.MutToken is not null) visitor.Visit("MutToken", n.MutToken);
                if (n.OutToken is not null) visitor.Visit("OutToken", n.OutToken);
                visitor.Visit("Ampersand", n.Ampersand);
                if (n.Lifetime is not null) visitor.Visit("Lifetime", n.Lifetime);
                break;
            case ReturnStatement n:
                visitor.Visit("Keyword", n.Keyword);
                if (n.Expression is not null) visitor.Visit("Expression", n.Expression);
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case SafeAliasTypeModifier n:
                visitor.Visit("AmpersandToken", n.AmpersandToken);
                if (n.MutToken is not null) visitor.Visit("MutToken", n.MutToken);
                if (n.OutToken is not null) visitor.Visit("OutToken", n.OutToken);
                if (n.Lifetime is not null) visitor.Visit("Lifetime", n.Lifetime);
                break;
            case ScopeQualifiedName n:
                visitor.Visit("Qualifier", n.Qualifier);
                visitor.Visit("ColonColonToken", n.ColonColonToken);
                visitor.Visit("MemberName", n.MemberName);
                break;
            case ScopeQualifiedType n:
                visitor.Visit("Qualifier", n.Qualifier);
                visitor.Visit("ColonColonToken", n.ColonColonToken);
                visitor.Visit("MemberType", n.MemberType);
                break;
            case ScopeResolutionExpression n:
                visitor.Visit("Qualifier", n.Qualifier);
                visitor.Visit("ColonColonToken", n.ColonColonToken);
                visitor.Visit("Member", n.Member);
                break;
            case SelfExpression n:
                visitor.Visit("Keyword", n.Keyword);
                break;
            case SelfType n:
                visitor.Visit("Keyword", n.Keyword);
                break;
            case SimpleName n:
                visitor.Visit("Name", n.Name);
                break;
            case SimpleType n:
                visitor.Visit("Name", n.Name);
                break;
            case SliceTypeModifier n:
                visitor.Visit("LeftBracket", n.LeftBracket);
                visitor.Visit("RightBracket", n.RightBracket);
                break;
            case ThrowStatement n:
                visitor.Visit("Keyword", n.Keyword);
                if (n.Expression is not null) visitor.Visit("Expression", n.Expression);
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case TopLevelAliasDeclaration n:
                visitor.Visit("Alias", n.Alias);
                break;
            case TopLevelAttributeDeclaration n:
                visitor.Visit("Attribute", n.Attribute);
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case TopLevelBlockDeclaration n:
                if (n.AttachedKeyword is not null) visitor.Visit("AttachedKeyword", n.AttachedKeyword);
                visitor.Visit("OpenBrace", n.OpenBrace);
                VisitList("Members", n.Members, ref visitor);
                visitor.Visit("CloseBrace", n.CloseBrace);
                VisitList("Attributes", n.Attributes, ref visitor);
                VisitList("Modifiers", n.Modifiers, ref visitor);
                break;
            case TopLevelConstantDeclaration n:
                visitor.Visit("Declaration", n.Declaration);
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case TopLevelEmptyStatement n:
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case TopLevelExpressionStatement n:
                visitor.Visit("Expression", n.Expression);
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case TopLevelExtensionDeclaration n:
                visitor.Visit("Extension", n.Extension);
                break;
            case TopLevelExternUsingDirective n:
                visitor.Visit("Directive", n.Directive);
                break;
            case TopLevelFunctionDeclaration n:
                visitor.Visit("Function", n.Function);
                break;
            case TopLevelGotoStatement n:
                visitor.Visit("Keyword", n.Keyword);
                visitor.Visit("Identifier", n.Identifier);
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case TopLevelLabelStatement n:
                visitor.Visit("Identifier", n.Identifier);
                visitor.Visit("Colon", n.Colon);
                break;
            case TopLevelLiteralMacroDeclaration n:
                visitor.Visit("LiteralMacro", n.LiteralMacro);
                break;
            case TopLevelMacroDeclaration n:
                visitor.Visit("Macro", n.Macro);
                break;
            case TopLevelMacroInvocationDeclaration n:
                visitor.Visit("Invocation", n.Invocation);
                if (n.Semicolon is not null) visitor.Visit("Semicolon", n.Semicolon);
                break;
            case TopLevelProcMacroDeclaration n:
                visitor.Visit("ProcMacro", n.ProcMacro);
                break;
            case TopLevelReturnStatement n:
                visitor.Visit("Statement", n.Statement);
                break;
            case TopLevelPropertyDeclaration n:
                visitor.Visit("Property", n.Property);
                break;
            case TopLevelThrowStatement n:
                visitor.Visit("Statement", n.Statement);
                break;
            case TopLevelTypeDeclaration n:
                visitor.Visit("Type", n.Type);
                break;
            case TopLevelUsingDirective n:
                visitor.Visit("Directive", n.Directive);
                break;
            case TopLevelVariableDeclaration n:
                visitor.Visit("Declaration", n.Declaration);
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case TryExpression n:
                visitor.Visit("TryKeyword", n.TryKeyword);
                visitor.Visit("TryBlock", n.TryBlock);
                VisitList("CatchClauses", n.CatchClauses, ref visitor);
                if (n.FinallyClause is not null) visitor.Visit("FinallyClause", n.FinallyClause);
                break;
            case TupleExpression n:
                visitor.Visit("OpenParen", n.OpenParen);
                VisitSeparated("Arguments", n.Arguments, ref visitor);
                visitor.Visit("CloseParen", n.CloseParen);
                break;
            case TupleName n:
                visitor.Visit("OpenParen", n.OpenParen);
                VisitSeparated("Elements", n.Elements, ref visitor);
                VisitList("MutKeywords", n.MutKeywords, ref visitor);
                visitor.Visit("CloseParen", n.CloseParen);
                break;
            case TupleType n:
                visitor.Visit("OpenParen", n.OpenParen);
                VisitSeparated("Elements", n.Elements, ref visitor);
                visitor.Visit("CloseParen", n.CloseParen);
                break;
            case TupleTypeElement n:
                if (n.Name is not null) visitor.Visit("Name", n.Name);
                if (n.ColonToken is not null) visitor.Visit("ColonToken", n.ColonToken);
                visitor.Visit("Type", n.Type);
                break;
            case TypeAsExpression n:
                visitor.Visit("LessThan", n.LessThan);
                visitor.Visit("TargetType", n.TargetType);
                visitor.Visit("AsKeyword", n.AsKeyword);
                visitor.Visit("TraitType", n.TraitType);
                visitor.Visit("GreaterThan", n.GreaterThan);
                break;
            case TraitCombinationType n:
                visitor.Visit("OpenParen", n.OpenParen);
                visitor.Visit("PrimaryType", n.PrimaryType);
                for (int i = 0; i < n.AdditionalBounds.Count; i++)
                {
                    var ab = n.AdditionalBounds[i];
                    visitor.Visit($"Plus_{i}", ab.PlusToken);
                    if (ab.PolarityToken is not null) visitor.Visit($"Polarity_{i}", ab.PolarityToken);
                    visitor.Visit($"Bound_{i}", ab.Type);
                }
                visitor.Visit("CloseParen", n.CloseParen);
                break;
            case TypeBaseClause n:
                visitor.Visit("Colon", n.Colon);
                VisitSeparated("BaseTypes", n.BaseTypes, ref visitor);
                break;
            case TypeBlockBody n:
                visitor.Visit("OpenBrace", n.OpenBrace);
                VisitList("Members", n.Members, ref visitor);
                visitor.Visit("CloseBrace", n.CloseBrace);
                break;
            case TypeConstraintClause n:
                visitor.Visit("Keyword", n.Keyword);
                if (n.GenericParameter is not null) visitor.Visit("GenericParameter", n.GenericParameter);
                if (n.Colon is not null) visitor.Visit("Colon", n.Colon);
                VisitSeparated("Constraints", n.Constraints, ref visitor);
                break;
            case TypeDeclaration n:
                VisitList("Attributes", n.Attributes, ref visitor);
                VisitList("Modifiers", n.Modifiers, ref visitor);
                visitor.Visit("Keyword", n.Keyword);
                visitor.Visit("Name", n.Name);
                if (n.DiscriminantType is not null) visitor.Visit("DiscriminantType", n.DiscriminantType);
                if (n.Base is not null) visitor.Visit("Base", n.Base);
                VisitList("Constraints", n.Constraints, ref visitor);
                visitor.Visit("Body", n.Body);
                break;
            case TypeEmptyBody n:
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case TypeEnumBody n:
                visitor.Visit("OpenBrace", n.OpenBrace);
                VisitList("Variants", n.Variants, ref visitor);
                VisitList("Members", n.Members, ref visitor);
                visitor.Visit("CloseBrace", n.CloseBrace);
                break;
            case TypeExpression n:
                visitor.Visit("LessThan", n.LessThan);
                visitor.Visit("Type", n.Type);
                visitor.Visit("GreaterThan", n.GreaterThan);
                break;
            case TypeInitializer n:
                visitor.Visit("LeftBrace", n.LeftBrace);
                VisitSeparated("Expressions", n.Expressions, ref visitor);
                visitor.Visit("RightBrace", n.RightBrace);
                break;
            case TypePattern n:
                if (n.MutKeyword is not null) visitor.Visit("MutKeyword", n.MutKeyword);
                if (n.Variable is not null) visitor.Visit("Variable", n.Variable);
                if (n.ColonToken is not null) visitor.Visit("ColonToken", n.ColonToken);
                visitor.Visit("Type", n.Type);
                break;
            case TypeTypeConstraint n:
                if (n.PolarityToken is not null) visitor.Visit("PolarityToken", n.PolarityToken);
                visitor.Visit("Type", n.Type);
                break;
            case TypeEqualityConstraint n:
                visitor.Visit("LeftType", n.LeftType);
                visitor.Visit("IsKeyword", n.IsKeyword);
                visitor.Visit("RightType", n.RightType);
                break;
            case AssociatedTypeBindingSyntax n:
                visitor.Visit("Name", n.Name);
                visitor.Visit("EqualsToken", n.EqualsToken);
                visitor.Visit("Type", n.Type);
                break;
            case ForallLifetimeTypeSyntax n:
                visitor.Visit("ForKeyword", n.ForKeyword);
                visitor.Visit("LessThan", n.LessThan);
                VisitSeparated("Lifetimes", n.Lifetimes, ref visitor);
                visitor.Visit("GreaterThan", n.GreaterThan);
                visitor.Visit("InnerType", n.InnerType);
                break;
            case ValueConstraint n:
                visitor.Visit("Expression", n.Expression);
                break;
            case TypeUnionBody n:
                visitor.Visit("OpenBrace", n.OpenBrace);
                VisitList("Variants", n.Variants, ref visitor);
                VisitList("Members", n.Members, ref visitor);
                visitor.Visit("CloseBrace", n.CloseBrace);
                break;
            case UnaryExpression n:
                visitor.Visit("OperatorToken", n.OperatorToken);
                if (n.MutToken is not null) visitor.Visit("MutToken", n.MutToken);
                visitor.Visit("Operand", n.Operand);
                break;
            case UnionType n:
                visitor.Visit("OpenParen", n.OpenParen);
                VisitSeparated("Variants", n.Variants, ref visitor);
                visitor.Visit("CloseParen", n.CloseParen);
                break;
            case UnionVariantDeclaration n:
                VisitList("Attributes", n.Attributes, ref visitor);
                VisitList("Modifiers", n.Modifiers, ref visitor);
                visitor.Visit("Name", n.Name);
                visitor.Visit("ColonToken", n.ColonToken);
                visitor.Visit("Type", n.Type);
                visitor.Visit("TerminatorToken", n.TerminatorToken);
                break;
            case UnsafeAliasTypeModifier n:
                visitor.Visit("AsteriskToken", n.AsteriskToken);
                if (n.SecondAsteriskToken is not null) visitor.Visit("SecondAsteriskToken", n.SecondAsteriskToken);
                if (n.MutToken is not null) visitor.Visit("MutToken", n.MutToken);
                break;
            case UntaggedTypeModifier n:
                visitor.Visit("UntaggedKeyword", n.UntaggedKeyword);
                break;
            case UsingDirective n:
                if (n.GlobalKeyword is not null) visitor.Visit("GlobalKeyword", n.GlobalKeyword);
                visitor.Visit("Keyword", n.Keyword);
                if (n.ExtensionKeyword is not null) visitor.Visit("ExtensionKeyword", n.ExtensionKeyword);
                visitor.Visit("Namespace", n.Namespace);
                if (n.ForKeyword is not null) visitor.Visit("ForKeyword", n.ForKeyword);
                if (n.TargetType is not null) visitor.Visit("TargetType", n.TargetType);
                visitor.Visit("Semicolon", n.Semicolon);
                break;
            case AwaitExpression n:
                visitor.Visit("AwaitKeyword", n.AwaitKeyword);
                visitor.Visit("Operand", n.Operand);
                break;
            case ExtensionQualifiedExpression n:
                visitor.Visit("Target", n.Target);
                visitor.Visit("Dot", n.Dot);
                visitor.Visit("LessThan", n.LessThan);
                visitor.Visit("ExtensionKeyword", n.ExtensionKeyword);
                VisitList("Namespaces", n.Namespaces, ref visitor);
                visitor.Visit("GreaterThan", n.GreaterThan);
                break;
            case VariableDeclaration n:
                VisitList("Attributes", n.Attributes, ref visitor);
                VisitList("Modifiers", n.Modifiers, ref visitor);
                if (n.LetKeyword is not null) visitor.Visit("LetKeyword", n.LetKeyword);
                visitor.Visit("Declarator", n.Declarator);
                if (n.ColonToken is not null) visitor.Visit("ColonToken", n.ColonToken);
                if (n.Type is not null) visitor.Visit("Type", n.Type);
                break;
            case VariableDeclarator n:
                visitor.Visit("Identifier", n.Identifier);
                VisitList("Ellipsis", n.Ellipsis, ref visitor);
                if (n.Initializer is not null) visitor.Visit("Initializer", n.Initializer);
                break;
            case VariablePattern n:
                if (n.MutKeyword is not null) visitor.Visit("MutKeyword", n.MutKeyword);
                visitor.Visit("Name", n.Name);
                break;
            case VariadicTypeModifier n:
                VisitList("Ellipsis", n.Ellipsis, ref visitor);
                break;
            case VariantCreationExpression n:
                visitor.Visit("Target", n.Target);
                visitor.Visit("Initializer", n.Initializer);
                break;
            case WhileExpression n:
                visitor.Visit("Keyword", n.Keyword);
                visitor.Visit("OpenParen", n.OpenParen);
                if (n.Declaration is not null) visitor.Visit("Declaration", n.Declaration);
                if (n.Semicolon is not null) visitor.Visit("Semicolon", n.Semicolon);
                visitor.Visit("Condition", n.Condition);
                visitor.Visit("CloseParen", n.CloseParen);
                visitor.Visit("Body", n.Body);
                break;
            case WildcardPattern n:
                visitor.Visit("Underscore", n.Underscore);
                break;
            case OrPattern n:
                visitor.Visit("Left", n.Left);
                visitor.Visit("OrKeyword", n.OrKeyword);
                visitor.Visit("Right", n.Right);
                break;
            case AndPattern n:
                visitor.Visit("Left", n.Left);
                visitor.Visit("AndKeyword", n.AndKeyword);
                visitor.Visit("Right", n.Right);
                break;
            case NotPattern n:
                visitor.Visit("NotKeyword", n.NotKeyword);
                visitor.Visit("Inner", n.Inner);
                break;
            case RangePattern n:
                visitor.Visit("Start", n.Start);
                visitor.Visit("RangeToken", n.RangeToken);
                visitor.Visit("End", n.End);
                break;
            case SlicePattern n:
                visitor.Visit("OpenBracket", n.OpenBracket);
                VisitSeparated("Elements", n.Elements, ref visitor);
                visitor.Visit("CloseBracket", n.CloseBracket);
                break;
            case TuplePattern n:
                visitor.Visit("OpenParen", n.OpenParen);
                VisitSeparated("Elements", n.Elements, ref visitor);
                visitor.Visit("CloseParen", n.CloseParen);
                break;
            case RestPattern n:
                if (n.Binding is not null) visitor.Visit("Binding", n.Binding);
                visitor.Visit("EllipsisToken", n.EllipsisToken);
                break;
        }
    }
}
