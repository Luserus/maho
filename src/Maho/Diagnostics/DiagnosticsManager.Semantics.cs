using System.Collections.Generic;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Diagnostics;

internal sealed partial class DiagnosticsManager
{
    /// <summary> Reports a method overload that differs solely by receiver modifier. </summary>
    public void ReportMethodOverloadSolelyByReceiver(
        string methodName,
        TextSpan redeclSpan,
        TextSpan? firstDeclSpan = null,
        SourceText? redeclSource = null,
        SourceText? firstSource = null)
    {
        var builder = BuildError(
            "MH0564",
            $"method '{methodName}' cannot be overloaded solely by receiver modifier; use distinct method names or generic parameters",
            redeclSpan,
            redeclSource)
            .WithPrimaryLabel(redeclSpan, "conflicting receiver overload", redeclSource);

        if (firstDeclSpan.HasValue)
            builder = builder.WithSecondaryLabel(firstDeclSpan.Value, "previous receiver declaration here", firstSource);

        builder.Report();
    }

    /// <summary> Reports a default generic type that does not satisfy declared type constraints. </summary>
    public void ReportDefaultGenericConstraintViolation(
        TextSpan span,
        string paramName,
        string defaultTypeName,
        string constraintName,
        SourceText? source = null) =>
        BuildError("MH0125", $"default type '{defaultTypeName}' for generic parameter '{paramName}' does not satisfy constraint '{constraintName}'", span, source)
            .WithPrimaryLabel(span, $"does not satisfy '{constraintName}'", source)
            .Report();

    /// <summary> Reports an unknown intrinsic type literal applied via IntrinsicType. </summary>
    public void ReportUnknownIntrinsicType(TextSpan span, string intrinsicLiteral, SourceText? source = null) =>
        BuildError("MH0542", $"unknown intrinsic type '{intrinsicLiteral}'", span, source)
            .WithPrimaryLabel(span, $"'{intrinsicLiteral}' is not a recognized compiler intrinsic type", source)
            .Report();

    /// <summary> Reports a duplicate intrinsic type declaration. </summary>
    public void ReportDuplicateIntrinsicType(
        string intrinsicName,
        TextSpan redeclSpan,
        TextSpan? firstDeclSpan = null,
        SourceText? redeclSource = null,
        SourceText? firstSource = null)
    {
        var builder = BuildError("MH0543", $"intrinsic type '{intrinsicName}' is already declared", redeclSpan, redeclSource)
            .WithPrimaryLabel(redeclSpan, $"duplicate declaration of intrinsic '{intrinsicName}' here", redeclSource);

        if (firstDeclSpan is { } firstSpan)
            builder.WithSecondaryLabel(firstSpan, $"previous declaration of intrinsic '{intrinsicName}' here", firstSource);

        builder.WithHelp($"intrinsic types can only be declared once across the project and its referenced libraries")
            .Report();
    }

    /// <summary> Reports that an intrinsic type does not satisfy its required ABI contract. </summary>
    public void ReportIntrinsicAbiMismatch(TextSpan span, string typeName, string intrinsicName, string reason, SourceText? source = null) =>
        BuildError("MH0020", $"type '{typeName}' does not satisfy the ABI contract for intrinsic '{intrinsicName}': {reason}", span, source)
            .WithPrimaryLabel(span, reason, source)
            .Report();

    /// <summary> Reports that syntax requires an intrinsic type that was not declared or failed verification. </summary>
    public void ReportMissingIntrinsicForSyntax(TextSpan span, string syntaxDescription, string requiredIntrinsic, SourceText? source = null) =>
        BuildError("MH0021", $"{syntaxDescription} requires intrinsic type '{requiredIntrinsic}' to be declared", span, source)
            .WithPrimaryLabel(span, $"requires intrinsic '{requiredIntrinsic}'", source)
            .WithHelp($"declare a type with [IntrinsicType(\"{requiredIntrinsic}\")] or reference a library that defines it")
            .Report();

    /// <summary> Reports a non-exhaustive pattern match. </summary>
    public void ReportNonExhaustiveMatch(TextSpan span, string missingVariant, SourceText? source = null) =>
        BuildError("MH0605", $"match expression is not exhaustive; missing variant '{missingVariant}'", span, source)
            .WithPrimaryLabel(span, $"missing pattern arm for variant '{missingVariant}'", source)
            .WithHelp("add the missing variant arm or a wildcard pattern '_' to make the match exhaustive")
            .Report();

    /// <summary> Reports that a type implements both Destructor and Copy. </summary>
    public void ReportDestructorNandCopy(TextSpan span, string typeName, SourceText? source = null) =>
        BuildError("MH0561", $"type '{typeName}' cannot implement both 'Destructor' and 'Copy'; types with destructors must use move semantics", span, source)
            .WithPrimaryLabel(span, "cannot implement both 'Destructor' and 'Copy'", source)
            .Report();

    /// <summary> Reports that a type implements both Copy and Move. </summary>
    public void ReportCopyNandMove(TextSpan span, string typeName, SourceText? source = null) =>
        BuildError("MH0562", $"type '{typeName}' cannot implement both 'Copy' and 'Move'; a type must be exclusively Copy or exclusively Move", span, source)
            .WithPrimaryLabel(span, "cannot implement both 'Copy' and 'Move'", source)
            .Report();

    /// <summary> Reports incompatible branch types in conditional expression. </summary>
    public void ReportAmbiguousConditionalBranches(
        TextSpan span,
        string thenType,
        string elseType,
        string? thenLabel = null,
        string? elseLabel = null,
        SourceText? source = null)
    {
        if (IsErrorOrUnresolved(thenType, elseType))
            return;

        var thenDisplay = thenLabel ?? thenType;
        var elseDisplay = elseLabel ?? elseType;
        BuildError("MH2011", $"conditional branches evaluate to different types '{thenType}' and '{elseType}'; explicit cast to a common base type is required", span, source)
            .WithPrimaryLabel(span, $"branches evaluate to '{thenDisplay}' and '{elseDisplay}'", source)
            .WithHelp("cast branches explicitly to a common base type or trait")
            .Report();
    }

    /// <summary> Reports conflicting return types in inferred function. </summary>
    public void ReportConflictingReturnType(TextSpan span, string actualType, string previousType, SourceText? source = null)
    {
        if (IsErrorOrUnresolved(actualType, previousType))
            return;

        BuildError("MH2012", $"return statement returns type '{actualType}', which conflicts with previous return type '{previousType}'; all return branches must return the exact same type or require explicit return type declaration", span, source)
            .WithPrimaryLabel(span, $"returns '{actualType}' but previous return yielded '{previousType}'", source)
            .Report();
    }

    /// <summary> Reports ambiguous literal conversion when multiple literal overloads exist. </summary>
    public void ReportAmbiguousLiteralConversion(
        TextSpan span,
        string typeName,
        string overloads,
        string? labelTypeName = null,
        SourceText? source = null)
    {
        var labelType = labelTypeName ?? typeName;
        BuildError("MH2013", $"ambiguous literal conversion for type '{typeName}'; multiple literal overloads exist ({overloads}); explicit suffix required", span, source)
            .WithPrimaryLabel(span, $"ambiguous literal overloads: {overloads}", source)
            .WithHelp("provide an explicit literal suffix to select the intended overload")
            .Report();
    }

    /// <summary> Reports that a member was not found on a type. </summary>
    public void ReportMemberNotFound(
        TextSpan span,
        string memberName,
        string typeName,
        string? labelTypeName = null,
        SourceText? source = null)
    {
        if (IsErrorOrUnresolved(typeName))
            return;

        var labelType = labelTypeName ?? typeName;
        BuildError("MH2014", $"type '{typeName}' does not contain a definition for '{memberName}'", span, source)
            .WithPrimaryLabel(span, $"'{memberName}' not found on '{labelType}'", source)
            .Report();
    }

    /// <summary> Reports that an expression is not callable or has no matching Call operator overload. </summary>
    public void ReportTypeNotCallable(
        TextSpan span,
        string typeName,
        string? labelTypeName = null,
        SourceText? source = null)
    {
        if (IsErrorOrUnresolved(typeName))
            return;

        var labelType = labelTypeName ?? typeName;
        BuildError("MH0611", $"type '{typeName}' is not callable or has no matching overload for 'Call'", span, source)
            .WithPrimaryLabel(span, $"'{labelType}' is not callable", source)
            .WithHelp($"implement 'Callable<TReturn, ...>' to make instances of '{typeName}' invocable")
            .Report();
    }

    /// <summary> Reports an attempt to match on an untagged sum type without discriminant. </summary>
    public void ReportUntaggedMatchDisallowed(TextSpan span, string sumTypeName, SourceText? source = null) =>
        BuildError("MH0606", $"cannot match on untagged sum type '{sumTypeName}' without discriminant", span, source)
            .WithPrimaryLabel(span, $"cannot match on '{sumTypeName}' because it is untagged", source)
            .WithHelp("untagged sum types have no runtime discriminant; access them via untagged methods")
            .Report();

    /// <summary> Reports an invalid pattern that does not match any variant or constituent of the sum type. </summary>
    public void ReportInvalidPatternForSumType(TextSpan span, string patternName, string sumTypeName, SourceText? source = null) =>
        BuildError("MH0607", $"pattern '{patternName}' is not a valid variant or constituent of sum type '{sumTypeName}'", span, source)
            .WithPrimaryLabel(span, $"'{patternName}' does not belong to sum type '{sumTypeName}'", source)
            .Report();

    /// <summary> Reports a pattern whose payload kind, arity, or field names do not match the declared variant. </summary>
    public void ReportInvalidVariantPatternShape(TextSpan span, string message, SourceText? source = null) =>
        BuildError("MH0607", message, span, source)
            .WithPrimaryLabel(span, message, source)
            .Report();

    /// <summary> Reports invocation of an ordinary method on an untagged sum type receiver. </summary>
    public void ReportUntaggedMethodMismatch(TextSpan span, string methodName, string sumTypeName, SourceText? source = null) =>
        BuildError("MH0608", $"cannot invoke ordinary instance method '{methodName}' on untagged sum type '{sumTypeName}'", span, source)
            .WithPrimaryLabel(span, $"cannot invoke non-untagged method '{methodName}' on untagged receiver", source)
            .WithHelp("untagged sum type instances can only invoke methods declared with the 'untagged' modifier")
            .Report();

    /// <summary> Reports a direct invocation of a variant-level method on a sum type instance. </summary>
    public void ReportDirectVariantMethodInvocation(TextSpan span, string methodName, string sumTypeName, SourceText? source = null) =>
        BuildError("MH0609", $"'{methodName}' is a variant of sum type '{sumTypeName}'; invoke methods via pattern matching", span, source)
            .WithPrimaryLabel(span, $"cannot call variant method '{methodName}' directly on sum type '{sumTypeName}'", source)
            .WithHelp("match on the sum type instance to unwrap the variant before invoking variant methods")
            .Report();

    /// <summary> Reports usage of an untagged-defined type without the untagged modifier. </summary>
    public void ReportUntaggedDefinitionTaggedUsage(TextSpan span, string typeName, SourceText? source = null) =>
        BuildError("MH0610", $"'untagged' type '{typeName}' must be declared with 'untagged' modifier", span, source)
            .WithPrimaryLabel(span, $"'{typeName}' was defined as untagged and must be declared as 'untagged {typeName}'", source)
            .Report();

    /// <summary> Reports direct field-style access on a tagged nominal union outside pattern matching. </summary>
    public void ReportTaggedUnionDirectFieldAccess(TextSpan span, string variantName, string unionName, SourceText? source = null) =>
        BuildError("MH0611", $"cannot access union variant '.{variantName}' directly on tagged union '{unionName}'", span, source)
            .WithPrimaryLabel(span, $"'{unionName}' is a tagged union and must be inspected via 'match'", source)
            .WithHelp($"use 'match value {{ {variantName}: ... => ... }}' or declare '{unionName}' as 'untagged union'")
            .Report();

    /// <summary> Reports static union variant access without a payload assignment. </summary>
    public void ReportUnionVariantRequiresAssignment(TextSpan span, string variantName, string unionName, SourceText? source = null) =>
        BuildError("MH0612", $"union variant '{unionName}.{variantName}' must be initialized with a payload value", span, source)
            .WithPrimaryLabel(span, $"expected '= value' to construct '{unionName}.{variantName}'", source)
            .WithHelp($"use '{unionName}.{variantName} = <value>'")
            .Report();

    /// <summary> Reports an uninferrable lambda parameter type. </summary>
    public void ReportCannotInferLambdaParameterType(TextSpan span, string name, SourceText? source = null) =>
        BuildError("MH2015", $"cannot infer type for lambda parameter '{name}'; an explicit type annotation is required", span, source)
            .WithPrimaryLabel(span, $"lambda parameter '{name}' requires an explicit type", source)
            .WithHelp("specify the parameter type explicitly (e.g. (x: Int32) => ...)")
            .Report();

    /// <summary> Reports a trailing expression in a lambda block body. </summary>
    public void ReportLambdaBlockBodyTrailingExpression(TextSpan span, SourceText? source = null) =>
        BuildError("MH2016", "lambda block body must end with an explicit return statement; trailing expressions are not permitted", span, source)
            .WithPrimaryLabel(span, "trailing expression not permitted in lambda block body", source)
            .WithHelp("add an explicit 'return' statement")
            .Report();

    /// <summary> Reports that not all reachable code paths return a value in a non-Unit function. </summary>
    public void ReportMissingReturn(TextSpan span, string functionName, SourceText? source = null) =>
        BuildError("MH1010", $"not all code paths return a value in function '{functionName}'", span, source)
            .WithPrimaryLabel(span, $"missing return statement on at least one reachable code path in '{functionName}'", source)
            .WithHelp("ensure all reachable code paths end with a 'return' statement or return type 'Never'")
            .Report();

    /// <summary> Reports that all code paths in a function diverge, so it must be declared with return type 'Never'. </summary>
    public void ReportFunctionMustReturnNever(TextSpan span, string functionName, string declaredReturnType, SourceText? source = null) =>
        BuildError("MH1011", $"function '{functionName}' never returns and must be declared with return type 'Never'", span, source)
            .WithPrimaryLabel(span, $"function declared with return type '{declaredReturnType}', but never returns", source)
            .WithHelp($"all execution paths diverge; declare the return type as 'Never' (e.g. func {functionName}(...) -> Never)")
            .Report();

    /// <summary> Reports an attempt to access an instance member on a type without an instance reference. </summary>
    public void ReportCannotAccessInstanceMemberOnType(TextSpan span, string memberName, string typeName, SourceText? source = null) =>
        BuildError("MH2019", $"an object reference is required for the non-static field, method, or property '{memberName}' on type '{typeName}'", span, source)
            .WithPrimaryLabel(span, $"non-static member '{memberName}' cannot be accessed through type '{typeName}'", source)
            .WithHelp("create or provide an instance of the type to access this member")
            .Report();

    /// <summary> Reports an attempt to access a static member through an instance reference. </summary>
    public void ReportCannotAccessStaticMemberOnInstance(TextSpan span, string memberName, string typeName, SourceText? source = null) =>
        BuildError("MH2020", $"static member '{memberName}' cannot be accessed with an instance reference on type '{typeName}'", span, source)
            .WithPrimaryLabel(span, $"static member '{memberName}' cannot be accessed via instance", source)
            .WithHelp($"qualify it with the type name instead: '{typeName}.{memberName}'")
            .Report();

    /// <summary> Reports an invalid modifier for a declaration kind. </summary>
    public void ReportInvalidModifier(TextSpan span, string modifier, string itemKind, string name, SourceText? source = null) =>
        BuildError("MH0128", $"modifier '{modifier}' is not valid for {itemKind} declaration '{name}'", span, source)
            .WithPrimaryLabel(span, $"modifier '{modifier}' not allowed on {itemKind}", source)
            .Report();

    /// <summary> Reports that a global variable declaration is missing the required static modifier. </summary>
    public void ReportGlobalMissingStatic(TextSpan span, string name, SourceText? source = null) =>
        BuildError("MH0128", $"global variable '{name}' must be declared with 'static' modifier", span, source)
            .WithPrimaryLabel(span, "missing 'static' modifier", source)
            .WithHelp("add the 'static' modifier: e.g. 'static ...'")
            .Report();

    /// <summary> Reports that a modifier is out of canonical order. </summary>
    public void ReportModifierOutOfOrder(TextSpan span, string modifier, string name, string canonicalOrder, SourceText? source = null) =>
        BuildError("MH0129", $"modifier '{modifier}' is out of order on declaration '{name}'; expected order: {canonicalOrder}", span, source)
            .WithPrimaryLabel(span, $"out of order modifier '{modifier}'", source)
            .WithHelp($"reorder modifiers to follow canonical order: {canonicalOrder}")
            .Report();

    /// <summary> Reports a duplicate modifier on a declaration. </summary>
    public void ReportDuplicateModifier(TextSpan span, string modifier, string name, SourceText? source = null) =>
        BuildError("MH0130", $"duplicate modifier '{modifier}' on declaration '{name}'", span, source)
            .WithPrimaryLabel(span, $"duplicate modifier '{modifier}'", source)
            .Report();

    /// <summary> Reports conflicting modifiers on a declaration. </summary>
    public void ReportConflictingModifiers(TextSpan span, string modifier1, string modifier2, string name, SourceText? source = null) =>
        BuildError("MH0131", $"conflicting modifiers '{modifier1}' and '{modifier2}' on declaration '{name}'", span, source)
            .WithPrimaryLabel(span, $"cannot combine '{modifier1}' with '{modifier2}'", source)
            .Report();

    /// <summary> Reports an <c>extern</c> function or method that unexpectedly provides a body. </summary>
    public void ReportExternCannotHaveBody(TextSpan span, string name, SourceText? source = null) =>
        BuildError("MH0579", $"extern callable '{name}' cannot declare a body", span, source)
            .WithPrimaryLabel(span, "extern declarations must terminate with ';'", source)
            .WithHelp("remove the body and replace it with ';' or remove the 'extern' modifier")
            .Report();

    /// <summary> Reports an attempt to access a private member from outside its declaring type. </summary>
    public void ReportCannotAccessPrivateMember(TextSpan span, string memberName, string declaringTypeName, SourceText? source = null) =>
        BuildError("MH0520", $"cannot access private member '{memberName}' of type '{declaringTypeName}'", span, source)
            .WithPrimaryLabel(span, $"'{memberName}' is private to '{declaringTypeName}'", source)
            .Report();

    /// <summary> Reports an attempt to access a protected member from an unrelated type. </summary>
    public void ReportCannotAccessProtectedMember(TextSpan span, string memberName, string declaringTypeName, string currentTypeName, SourceText? source = null) =>
        BuildError("MH0521", $"cannot access protected member '{memberName}' of type '{declaringTypeName}' from type '{currentTypeName}'", span, source)
            .WithPrimaryLabel(span, $"'{memberName}' is protected in '{declaringTypeName}'", source)
            .WithHelp($"type '{currentTypeName}' must inherit from '{declaringTypeName}' to access protected member '{memberName}'")
            .Report();

    /// <summary> Reports an attempt to access an internal member from an external project. </summary>
    public void ReportCannotAccessInternalMember(TextSpan span, string memberName, string declaringTypeName, SourceText? source = null) =>
        BuildError("MH0522", $"cannot access internal member '{memberName}' of type '{declaringTypeName}' from external project", span, source)
            .WithPrimaryLabel(span, $"'{memberName}' is internal to its project", source)
            .Report();

    /// <summary> Reports an attempt to access a type that is not accessible due to its protection level. </summary>
    public void ReportCannotAccessInaccessibleType(TextSpan span, string typeName, string accessibility, SourceText? source = null) =>
        BuildError("MH0523", $"cannot access {accessibility} type '{typeName}' due to its protection level", span, source)
            .WithPrimaryLabel(span, $"type '{typeName}' is {accessibility}", source)
            .Report();

    /// <summary> Reports a compile-time numeric literal overflow warning. </summary>
    public void ReportLiteralOverflowWarning(TextSpan span, string literalValue, string targetTypeName, string min, string max, SourceText? source = null) =>
        BuildWarning("MH3001", $"literal value '{literalValue}' overflows type '{targetTypeName}' (valid range is [{min}, {max}])", span, source)
            .WithPrimaryLabel(span, $"literal overflows '{targetTypeName}' at runtime", source)
            .WithHelp($"ensure the literal value fits within the range [{min}, {max}] to avoid unexpected runtime overflow")
            .Report();

    /// <summary> Reports a declaration-time warning when an unbounded compile-time literal generic parameter is implicitly converted to a fixed-width integer type. </summary>
    public void ReportUnboundedLiteralParamWarning(TextSpan span, string paramName, string targetTypeName, string min, string max, SourceText? source = null) =>
        BuildWarning("MH3010", $"literal parameter '{paramName}' may overflow type '{targetTypeName}' (valid range is [{min}, {max}])", span, source)
            .WithPrimaryLabel(span, $"unbounded literal parameter '{paramName}' may overflow '{targetTypeName}'", source)
            .WithHelp($"constrain '{paramName}' with 'where {paramName} >= {min} && {paramName} <= {max}' or use an explicit cast '{paramName} as {targetTypeName}'")
            .Report();

    /// <summary> Reports an attempted division or remainder by zero in a constant expression or const declaration. </summary>
    public void ReportConstDivisionByZero(TextSpan span, SourceText? source = null) =>
        BuildError("MH1500", "attempted to divide by zero in a constant expression", span, source)
            .WithPrimaryLabel(span, "division by zero in constant", source)
            .WithHelp("constant expressions must evaluate to valid non-zero values at compile time")
            .Report();

    /// <summary> Reports that an expression in a const declaration cannot be evaluated at compile time. </summary>
    public void ReportInvalidConstExpression(TextSpan span, string message, SourceText? source = null) =>
        BuildError("MH1501", $"expression cannot be evaluated at compile time: {message}", span, source)
            .WithPrimaryLabel(span, "not a compile-time constant", source)
            .Report();

    /// <summary> Reports that no constructor overload matches the provided arguments for a <c>new</c> expression. </summary>
    public void ReportNoMatchingConstructor(TextSpan span, string typeName, string argTypes, string? argTypesLabel = null, SourceText? source = null) =>
        BuildError("MH2049", $"no matching constructor for '{typeName}' accepting ({argTypes})", span, source)
            .WithPrimaryLabel(span, $"no constructor matches ({argTypesLabel ?? argTypes})", source)
            .WithHelp($"implement a matching 'Constructor<...>' trait on '{typeName}' or pass arguments matching an existing constructor")
            .Report();

    /// <summary> Reports that a collection initializer's element count does not match a fixed-size array's declared length. </summary>
    public void ReportArrayLengthMismatch(TextSpan span, int expectedLength, int actualLength, string targetTypeName, SourceText? source = null) =>
        BuildError("MH2050", $"array initializer has {actualLength} element(s), but '{targetTypeName}' expects {expectedLength}", span, source)
            .WithPrimaryLabel(span, $"expected {expectedLength} element(s), found {actualLength}", source)
            .WithHelp($"provide exactly {expectedLength} element(s) or use a slice/dynamic collection")
            .Report();

    /// <summary> Reports that a compile-time generic argument violated a <c>where</c> value constraint (e.g. <c>where N >= 0</c>). </summary>
    public void ReportGenericValueConstraintViolated(
        TextSpan span,
        string targetName,
        string constraintText,
        string foundValue,
        SourceText? source = null) =>
        BuildError("MH2052", $"generic argument '{foundValue}' violates constraint '{constraintText}' on '{targetName}'", span, source)
            .WithPrimaryLabel(span, $"constraint '{constraintText}' is not satisfied by '{foundValue}'", source)
            .Report();

    /// <summary> Reports a hint when a fixed-size array initializer already fills every slot so <c>with(...)</c> has no effect. </summary>
    public void ReportRedundantArrayWith(TextSpan span, int length, string targetTypeName, SourceText? source = null) =>
        BuildHint("MH4005", $"'with(...)' has no effect because all {length} element(s) of '{targetTypeName}' are already initialized", span, source)
            .WithPrimaryLabel(span, "all slots are already initialized", source)
            .WithHelp("remove the redundant 'with(...)' clause")
            .Report();

    /// <summary> Reports that a fixed-size array length expression is not a non-negative compile-time integer constant. </summary>
    public void ReportInvalidArraySize(TextSpan span, string detail, SourceText? source = null) =>
        BuildError("MH2051", $"invalid array length: {detail}", span, source)
            .WithPrimaryLabel(span, detail, source)
            .WithHelp("array lengths must be non-negative compile-time integer constants or integer generic parameters")
            .Report();

    /// <summary> Reports an attempt to invoke a method or operator expecting &amp;this on an r-value. </summary>
    public void ReportInvalidReceiverForByRefThis(TextSpan span, string calleeDesc, string receiverKind, SourceText? source = null) =>
        BuildError("MH2027", $"receiver expression for '{calleeDesc}' must be an addressable l-value when receiver is passed by reference ('{receiverKind}')", span, source)
            .WithPrimaryLabel(span, $"cannot pass r-value or temporary to '{receiverKind}' receiver", source)
            .WithHelp("assign the expression to a local variable or use a value receiver 'this'")
            .Report();

    /// <summary> Reports a warning when division by zero is detected in a runtime expression. </summary>
    public void ReportDivisionByZeroWarning(TextSpan span, SourceText? source = null) =>
        BuildWarning("MH3002", "division by zero detected; evaluation deferred to runtime", span, source)
            .WithPrimaryLabel(span, "division by zero will cause a runtime panic", source)
            .Report();

    /// <summary> Reports a warning when 'managed' modifier is written redundantly on a 'class' declaration. </summary>
    public void ReportRedundantManagedModifier(TextSpan span, string name, SourceText? source = null) =>
        BuildWarning("MH3003", $"modifier 'managed' is redundant on class '{name}' because classes are always managed", span, source)
            .WithPrimaryLabel(span, "redundant 'managed' modifier on class", source)
            .WithHelp("remove the redundant 'managed' modifier")
            .Report();

    /// <summary> Reports inconsistent term counts across elements in a collection expression. </summary>
    public void ReportInconsistentCollectionTermCount(TextSpan span, int actual, int expected, SourceText? source = null) =>
        BuildError("MH0568", $"inconsistent term count in collection expression: element has {actual} terms, expected {expected}", span, source)
            .WithPrimaryLabel(span, $"element has {actual} terms, expected {expected}", source)
            .Report();

    /// <summary> Reports that a collection type does not support with(...) trailer initialization. </summary>
    public void ReportCollectionMissingWithContract(TextSpan span, string typeName, SourceText? source = null) =>
        BuildError("MH0569", $"collection type '{typeName}' does not support 'with' initialization; missing 'CollectionWith' contract", span, source)
            .WithPrimaryLabel(span, "missing 'CollectionWith' operator implementation", source)
            .WithHelp($"implement the 'CollectionWith<TArgs...>' operator contract on '{typeName}'")
            .Report();

    /// <summary> Reports that a target type does not implement the Collection contract for the given term count. </summary>
    public void ReportCollectionMissingContract(TextSpan span, string typeName, int termCount, SourceText? source = null) =>
        BuildError("MH0570", $"type '{typeName}' does not implement 'Collection' contract with {termCount} terms", span, source)
            .WithPrimaryLabel(span, $"does not implement Collection with {termCount} terms", source)
            .Report();

    /// <summary> Reports that an expression in a for-in loop is not iterable. </summary>
    public void ReportTypeNotIterable(TextSpan span, string typeName, SourceText? source = null)
    {
        if (IsErrorOrUnresolved(typeName))
            return;

        BuildError("MH0571", $"type '{typeName}' is not iterable; missing 'Iterable' contract", span, source)
            .WithPrimaryLabel(span, $"type '{typeName}' is not iterable", source)
            .WithHelp($"implement the 'Iterable<TItem, TIterator>' operator contract on '{typeName}'")
            .Report();
    }

    /// <summary> Reports that yield was used outside a generator function returning an Iterator or Iterable. </summary>
    public void ReportInvalidYieldUsage(TextSpan span, SourceText? source = null) =>
        BuildError("MH0572", "'yield' can only be used in a function returning an Iterator or Iterable type", span, source)
            .WithPrimaryLabel(span, "invalid 'yield' usage", source)
            .WithHelp("ensure the enclosing function returns a type implementing 'Iterator<T>' or 'Iterable<T, ...>'")
            .Report();

    /// <summary> Reports a mismatch between yielded expression type and generator iterator item type. </summary>
    public void ReportYieldTypeMismatch(TextSpan span, string yieldType, string itemType, SourceText? source = null) =>
        BuildError("MH0573", $"yield expression of type '{yieldType}' cannot be assigned to iterator item type '{itemType}'", span, source)
            .WithPrimaryLabel(span, $"expected '{itemType}', found '{yieldType}'", source)
            .Report();

    /// <summary> Reports that a thrown type does not implement the Throwable trait. </summary>
    public void ReportTypeNotThrowable(TextSpan span, string typeName, string? label = null, SourceText? source = null)
    {
        if (IsErrorOrUnresolved(typeName))
            return;

        var display = label ?? typeName;
        BuildError("MH2030", $"type '{typeName}' is not throwable; must implement 'Throwable'", span, source)
            .WithPrimaryLabel(span, $"type '{display}' cannot be thrown", source)
            .WithHelp("implement trait 'Throwable' to throw values of this type")
            .Report();
    }

    /// <summary> Reports that an expression in a throw statement is a reference or pointer rather than a value. </summary>
    public void ReportThrowMustBeValueOrMoved(TextSpan span, string typeName, SourceText? source = null) =>
        BuildError("MH2032", $"exceptions must be thrown by value or moved; cannot throw reference or pointer '{typeName}' directly", span, source)
            .WithPrimaryLabel(span, "cannot throw reference or pointer directly", source)
            .WithHelp("throw an owned value of a type implementing 'Throwable' instead")
            .Report();

    /// <summary> Reports a bare re-throw statement used outside of a catch block. </summary>
    public void ReportBareThrowOutsideCatch(TextSpan span, SourceText? source = null) =>
        BuildError("MH2031", "a re-throw statement without an expression is only valid inside a catch block", span, source)
            .WithPrimaryLabel(span, "cannot re-throw outside a catch block", source)
            .Report();

    /// <summary> Reports use of a definitely uninitialized variable or field before assignment. </summary>
    public void ReportUseOfUninitializedValue(TextSpan span, string name, SourceText? source = null) =>
        BuildError("MH1000", $"use of uninitialized variable '{name}'", span, source)
            .WithPrimaryLabel(span, $"'{name}' is used before it has been initialized", source)
            .WithHelp("initialize the variable via a constructor, direct initializer 'new T { ... }', 'default', or piecewise field assignment")
            .Report();

    /// <summary> Reports an attempt to piecewise initialize a struct containing inaccessible fields. </summary>
    public void ReportStructCannotBePiecewiseInitialized(
        TextSpan span,
        string typeName,
        string fieldName,
        SourceText? source = null) =>
        BuildError("MH0574", $"struct '{typeName}' cannot be piecewise initialized because it contains inaccessible fields; use a constructor or default expression", span, source)
            .WithPrimaryLabel(span, $"field '{fieldName}' on '{typeName}' is inaccessible from this scope", source)
            .WithHelp($"construct '{typeName}' using a constructor or assign 'default'")
            .Report();

    /// <summary> Reports that a direct struct initializer omitted one or more fields. </summary>
    public void ReportDirectInitializerMissingField(
        TextSpan span,
        string typeName,
        string fieldName,
        SourceText? source = null) =>
        BuildError("MH0578", $"direct initializer for struct '{typeName}' must initialize all fields; missing field '{fieldName}'", span, source)
            .WithPrimaryLabel(span, $"missing initializer for field '{fieldName}'", source)
            .Report();

    /// <summary> Reports that a direct struct initializer assigned the same field multiple times. </summary>
    public void ReportDuplicateInitializerField(
        TextSpan span,
        string typeName,
        string fieldName,
        SourceText? source = null) =>
        BuildError("MH0578", $"field '{fieldName}' is initialized more than once in initializer for struct '{typeName}'", span, source)
            .WithPrimaryLabel(span, $"duplicate initializer for field '{fieldName}'", source)
            .Report();

    /// <summary> Reports an ambiguous module-qualified reference across duplicate-named modules. </summary>
    public void ReportAmbiguousModuleMember(
        TextSpan span,
        string moduleName,
        string memberName,
        SourceText? source = null,
        IReadOnlyList<AmbiguityCandidate>? candidates = null)
    {
        string betweenText = FormatBetweenClause(candidates);
        string msg = betweenText.Length > 0
            ? $"ambiguous reference '{moduleName}::{memberName}' matches multiple imported modules named '{moduleName}' {betweenText}; assign an alias to the compiler reference and import it with 'extern alias <Alias>;'"
            : $"ambiguous reference '{moduleName}::{memberName}' matches multiple imported modules named '{moduleName}'; assign an alias to the compiler reference and import it with 'extern alias <Alias>;'";
        var builder = BuildError("MH0575", msg, span, source)
            .WithPrimaryLabel(span, betweenText.Length > 0 ? $"ambiguous {betweenText}" : $"multiple imported '{moduleName}' modules export '{memberName}'", source);
        AddCandidateLabels(builder, candidates);
        builder.WithHelp($"pass an alias when referencing the project and add 'extern alias <Alias>;' then use '<Alias>::{memberName}'")
            .Report();
    }

    /// <summary> Reports an <c>extern alias</c> directive referencing an undefined compiler module alias. </summary>
    public void ReportUndefinedExternModuleAlias(
        TextSpan span,
        string aliasName,
        SourceText? source = null) =>
        BuildError("MH0576", $"extern module alias '{aliasName}' is not defined by the compilation references", span, source)
            .WithPrimaryLabel(span, $"'{aliasName}' is not a known compiler module alias", source)
            .WithHelp($"pass '--reference {aliasName}=<path>' (or configure Alias: \"{aliasName}\" in project References) before using 'extern alias {aliasName};'")
            .Report();

    /// <summary> Reports an ambiguous <c>is</c> expression on a type containing multiple <c>Metadata&lt;T&gt;</c> fields. </summary>
    public void ReportAmbiguousMetadataFieldsForIs(
        TextSpan span,
        string typeName,
        SourceText? source = null) =>
        BuildError("MH0580", $"type '{typeName}' contains multiple 'Metadata<T>' fields and cannot be used directly with 'is'", span, source)
            .WithPrimaryLabel(span, $"ambiguous 'Metadata<T>' carrier '{typeName}'", source)
            .WithHelp("check a specific reference or metadata-carrying field explicitly")
            .Report();

    /// <summary> Reports a declaration-site generic variance position violation (<c>out</c> in input/invariant position or <c>in</c> in output/invariant position). </summary>
    public void ReportInvalidVariancePosition(
        TextSpan span,
        string paramName,
        string declaredVariance,
        string actualPosition,
        string memberName,
        SourceText? source = null) =>
        BuildError(
            "MH0591",
            $"invalid variance: {declaredVariance} type parameter '{paramName}' cannot appear in {actualPosition} position in '{memberName}'",
            span,
            source)
            .WithPrimaryLabel(span, $"'{paramName}' is {declaredVariance} but used in {actualPosition} position", source)
            .Report();

    /// <summary> Reports a warning when a concrete <c>is</c> expression always evaluates to the same constant boolean. </summary>
    public void ReportConstantIsExpression(
        TextSpan span,
        string exprTypeName,
        string targetTypeName,
        bool alwaysTrue,
        SourceText? source = null) =>
        BuildWarning(
            "MH3008",
            $"expression of type '{exprTypeName}' {(alwaysTrue ? "is always" : "is never")} of type '{targetTypeName}'",
            span,
            source)
            .WithPrimaryLabel(span, $"always evaluates to '{(alwaysTrue ? "true" : "false")}'", source)
            .Report();

    /// <summary> Reports a warning when the return value of a <c>[MustUse]</c> function or method is discarded. </summary>
    public void ReportMustUseIgnored(
        TextSpan span,
        string callableName,
        string? reason,
        SourceText? source = null)
    {
        string message = string.IsNullOrWhiteSpace(reason)
            ? $"ignoring return value of '{callableName}' marked [MustUse]"
            : $"ignoring return value of '{callableName}' marked [MustUse]: {reason}";
        BuildWarning("MH3009", message, span, source)
            .WithPrimaryLabel(span, "unused return value; assign to '_' to discard explicitly", source)
            .Report();
    }

    /// <summary> Reports conflicting trait conformances on the same type definition, base clause, or module. </summary>
    public void ReportConflictingTraitConformance(
        TextSpan span,
        string typeName,
        string traitName,
        string reason,
        SourceText? source = null) =>
        BuildError("MH0565", $"conflicting conformance of '{typeName}' to '{traitName}': {reason}", span, source)
            .WithPrimaryLabel(span, reason, source)
            .Report();

    /// <summary> Reports an trait conformance that exists but is inaccessible from the current scope. </summary>
    public void ReportInaccessibleTraitConformance(
        TextSpan span,
        string typeName,
        string traitName,
        string visibility,
        SourceText? source = null) =>
        BuildError("MH0566", $"conformance of '{typeName}' to '{traitName}' is {visibility} and inaccessible in this context", span, source)
            .WithPrimaryLabel(span, $"{visibility} conformance '{typeName} : {traitName}' cannot be used here", source)
            .Report();

    /// <summary> Reports an ambiguous trait conformance across multiple imported modules. </summary>
    public void ReportAmbiguousTraitConformance(
        TextSpan span,
        string typeName,
        string traitName,
        IReadOnlyList<string> candidateModules,
        SourceText? source = null) =>
        BuildError("MH0567", $"ambiguous conformance of '{typeName}' to '{traitName}'; multiple imported modules provide an implementation ({string.Join(", ", candidateModules)})", span, source)
            .WithPrimaryLabel(span, $"multiple '{traitName}' implementations available for '{typeName}'", source)
            .WithHelp($"disambiguate with '<expr> as <Module>::{traitName}' or '<{typeName} as <Module>::{traitName}>'")
            .Report();

    /// <summary> Reports that an unsized (DST) type is used in a position requiring a statically sized type. </summary>
    public void ReportUnsizedTypeNotAllowed(
        TextSpan span,
        string typeName,
        string contextDescription,
        SourceText? source = null) =>
        BuildError("MH0580", $"unsized type '{typeName}' cannot be used {contextDescription}", span, source)
            .WithPrimaryLabel(span, $"'{typeName}' is unsized and requires a statically sized type {contextDescription}", source)
            .WithHelp($"wrap it behind an indirection ('&{typeName}', '{typeName}&', '{typeName}*') or 'Box<{typeName}>'")
            .Report();

    /// <summary> Reports a generic type argument or conformance violating a <c>Sized</c> / <c>Unsized</c> / <c>Layout</c> constraint. </summary>
    public void ReportGenericConstraintNotSized(
        TextSpan span,
        string typeName,
        string paramName,
        string targetName,
        string requiredBound,
        SourceText? source = null) =>
        BuildError("MH0581", $"type '{typeName}' does not satisfy the '{requiredBound}' constraint on '{paramName}' of '{targetName}'", span, source)
            .WithPrimaryLabel(span, $"expected '{requiredBound}', got '{typeName}'", source)
            .WithHelp(requiredBound == "Sized"
                ? $"add ': Layout' or ': Unsized' to '{paramName}' if dynamically sized types should be accepted, or pass a reference/Box"
                : $"provide an unsized type for '{paramName}'")
            .Report();

    /// <summary> Reports a derived struct/class adding fields after an unsized base or inheriting multiple unsized bases. </summary>
    public void ReportDerivedTypeAddsFieldsAfterUnsizedBase(
        TextSpan span,
        string derivedName,
        string unsizedBaseName,
        string reason,
        SourceText? source = null) =>
        BuildError("MH0582", $"type '{derivedName}' cannot inherit unsized base '{unsizedBaseName}': {reason}", span, source)
            .WithPrimaryLabel(span, reason, source)
            .Report();

    /// <summary> Reports invalid <c>dyn</c> placement (e.g. wrapping <c>Unsized</c> types or inside <c>&amp;dyn</c>/<c>*dyn</c>). </summary>
    public void ReportInvalidTraitOrDynUsage(
        TextSpan span,
        string message,
        string label,
        string help,
        SourceText? source = null) =>
        BuildError("MH0583", message, span, source)
            .WithPrimaryLabel(span, label, source)
            .WithHelp(help)
            .Report();

    /// <summary> Reports calling a method whose signature uses <c>self</c> on a type-erased trait receiver. </summary>
    public void ReportDynSelfMethodCallNotAllowed(
        TextSpan span,
        string methodName,
        string ifaceName,
        SourceText? source = null) =>
        BuildError("MH0587", $"cannot call method '{methodName}' referencing 'self' on type-erased trait '{ifaceName}'", span, source)
            .WithPrimaryLabel(span, $"'self' makes '{methodName}' not dispatchable through trait '{ifaceName}'", source)
            .WithHelp($"call '{methodName}' on a statically known implementing type instead of type-erased '{ifaceName}'")
            .Report();

    /// <summary> Reports calling a method with non-lifetime generic parameters on a type-erased trait receiver. </summary>
    public void ReportTraitGenericMethodCallNotAllowed(
        TextSpan span,
        string methodName,
        string ifaceName,
        string genericParamName,
        SourceText? source = null) =>
        BuildError("MH0627", $"cannot call generic method '{methodName}' with non-lifetime generic parameter '{genericParamName}' on type-erased trait '{ifaceName}'", span, source)
            .WithPrimaryLabel(span, $"non-lifetime generic parameter '{genericParamName}' makes '{methodName}' not dispatchable through trait '{ifaceName}'", source)
            .WithHelp($"call '{methodName}' through a statically known type or a generic constraint ('where T : {ifaceName}') instead of type-erased '{ifaceName}'")
            .Report();

    /// <summary> Reports an invalid use of the <c>self</c> keyword outside a type, extension, or trait context. </summary>
    public void ReportInvalidSelfTypeUsage(
        TextSpan span,
        string contextDescription,
        SourceText? source = null) =>
        BuildError("MH0613", $"'self' cannot be used {contextDescription}", span, source)
            .WithPrimaryLabel(span, $"'self' has no enclosing type or trait {contextDescription}", source)
            .WithHelp("use 'self' only inside a struct, class, enum, union, trait, or extension declaration")
            .Report();

    /// <summary> Reports an abstract associated <c>alias</c> without <c>= Target</c> outside an trait declaration. </summary>
    public void ReportAbstractAliasOutsideTrait(
        TextSpan span,
        string aliasName,
        SourceText? source = null) =>
        BuildError("MH0614", $"alias '{aliasName}' must specify a target type '= <Type>'", span, source)
            .WithPrimaryLabel(span, "abstract 'alias' without '= <Type>' is only allowed in an trait", source)
            .WithHelp($"add '= <Type>' to alias '{aliasName}' or move it inside an 'trait' declaration")
            .Report();

    /// <summary> Reports an associated type implementation violating a bound declared on the trait's associated type. </summary>
    public void ReportAssociatedTypeBoundViolation(
        TextSpan span,
        string ownerName,
        string assocName,
        string targetType,
        string requiredBound,
        SourceText? source = null,
        TextSpan? ifaceSpan = null,
        SourceText? ifaceSource = null)
    {
        var builder = BuildError("MH0615", $"associated type '{ownerName}.{assocName}' ('{targetType}') does not satisfy bound '{requiredBound}'", span, source)
            .WithPrimaryLabel(span, $"'{targetType}' does not satisfy '{requiredBound}'", source);
        if (ifaceSpan is { } ispan && ifaceSource is not null)
            builder.WithSecondaryLabel(ispan, $"bound '{requiredBound}' declared here", ifaceSource);
        builder.Report();
    }

    /// <summary> Reports an associated type implementation whose generic signature or constraints do not match the trait declaration. </summary>
    public void ReportAssociatedTypeSignatureMismatch(
        TextSpan span,
        string ownerName,
        string ifaceName,
        string assocName,
        string detail,
        SourceText? source = null,
        TextSpan? ifaceSpan = null,
        SourceText? ifaceSource = null)
    {
        var builder = BuildError("MH0616", $"associated type '{ownerName}.{assocName}' does not match '{ifaceName}.{assocName}': {detail}", span, source)
            .WithPrimaryLabel(span, detail, source);
        if (ifaceSpan is { } ispan && ifaceSource is not null)
            builder.WithSecondaryLabel(ispan, $"'{ifaceName}.{assocName}' declared here", ifaceSource);
        builder.Report();
    }

    /// <summary> Reports an ambiguous associated type projection across multiple trait bounds. </summary>
    public void ReportAmbiguousAssociatedType(
        TextSpan span,
        string targetName,
        string assocName,
        IReadOnlyList<string> candidateTraits,
        SourceText? source = null) =>
        BuildError("MH0617", $"associated type '{assocName}' on '{targetName}' is ambiguous across multiple traits ({string.Join(", ", candidateTraits)})", span, source)
            .WithPrimaryLabel(span, $"ambiguous associated type '{assocName}'", source)
            .WithHelp($"disambiguate with '({targetName} as {(candidateTraits.Count > 0 ? candidateTraits[0] : "Trait")}).{assocName}'")
            .Report();

    /// <summary> Reports an invalid or unresolved associated type projection. </summary>
    public void ReportInvalidAssociatedTypeProjection(
        TextSpan span,
        string message,
        string label,
        SourceText? source = null,
        string? help = null)
    {
        var builder = BuildError("MH0618", message, span, source)
            .WithPrimaryLabel(span, label, source);
        if (!string.IsNullOrEmpty(help))
            builder.WithHelp(help);
        builder.Report();
    }

    /// <summary> Reports that declaring a class requires <c>Object</c> and <c>Class</c> intrinsic classes. </summary>
    public void ReportMissingManagedRootIntrinsic(TextSpan span, string className, string missingIntrinsic, SourceText? source = null) =>
        BuildError("MH0619", $"declaring class '{className}' requires intrinsic class '{missingIntrinsic}' to be declared in the compilation", span, source)
            .WithPrimaryLabel(span, $"missing required intrinsic '{missingIntrinsic}'", source)
            .WithHelp($"declare '[IntrinsicType(\"{missingIntrinsic}\")] class {missingIntrinsic}' or compile with unmanaged structs only")
            .Report();

    /// <summary> Reports invalid cross-kind inheritance between <c>class</c> and value types (<c>struct</c>/<c>enum</c>/<c>union</c>). </summary>
    public void ReportInvalidCrossKindInheritance(TextSpan span, string typeName, string typeKind, string baseName, string baseKind, SourceText? source = null) =>
        BuildError("MH0620", $"{typeKind} '{typeName}' cannot inherit from {baseKind} '{baseName}'", span, source)
            .WithPrimaryLabel(span, $"invalid {baseKind} base for {typeKind}", source)
            .WithHelp($"only intrinsic 'Struct' may derive from 'Object'; keep class inheritance within classes and value inheritance within structs")
            .Report();

    /// <summary> Reports that a generic type argument fails an implicit or explicit type-category bound (<c>Unmanaged</c>, <c>Struct</c>, <c>Managed</c>, or <c>Class</c>). </summary>
    public void ReportGenericConstraintTypeCategoryViolation(
        TextSpan span,
        string argDisplay,
        string paramName,
        string targetName,
        string requiredCategory,
        SourceText? source = null) =>
        BuildError("MH0621", $"type '{argDisplay}' cannot be used as argument for generic parameter '{paramName}' of '{targetName}' because it does not satisfy required '{requiredCategory}' constraint", span, source)
            .WithPrimaryLabel(span, $"'{argDisplay}' does not satisfy '{requiredCategory}'", source)
            .WithHelp($"add an explicit constraint such as 'where {paramName} : Object' or 'where {paramName} : Managed' if managed/reference types should be accepted")
            .Report();

    /// <summary> Reports <c>new</c> creation when allocation arguments do not match any user operator and no compiler fallback applies. </summary>
    public void ReportNoMatchingAllocationOperator(
        TextSpan span,
        string keyword,
        string typeName,
        string operatorName,
        SourceText? source = null) =>
        BuildError("MH0591", $"no matching '{operatorName}' operator found for '{keyword}' on type '{typeName}'", span, source)
            .WithPrimaryLabel(span, $"missing matching '{operatorName}' operator", source)
            .WithHelp($"implement '[OperatorFunction(\"{operatorName}\")]' with a matching signature or omit allocation arguments")
            .Report();

    /// <summary> Reports <c>new</c> object creation on a type that does not derive from <c>Struct</c> and implements no matching operator. </summary>
    public void ReportObjectCreationNotSupported(
        TextSpan span,
        string keyword,
        string typeName,
        string structTypeName,
        string operatorName,
        SourceText? source = null) =>
        BuildError("MH0589", $"type '{typeName}' does not derive from '{structTypeName}' and does not implement '{operatorName}' for '{keyword}'", span, source)
            .WithPrimaryLabel(span, $"missing '{operatorName}' operator for '{typeName}'", source)
            .WithHelp($"inherit '{structTypeName}' or implement '[OperatorFunction(\"{operatorName}\")]' on '{typeName}'")
            .Report();

    /// <summary> Reports a generic type argument that does not satisfy an explicit trait or ownership constraint. </summary>
    public void ReportGenericConstraintViolation(
        TextSpan span,
        string typeName,
        string paramName,
        string targetName,
        string requiredConstraint,
        SourceText? source = null) =>
        BuildError("MH0590", $"type '{typeName}' does not satisfy constraint '{requiredConstraint}' on generic parameter '{paramName}' of '{targetName}'", span, source)
            .WithPrimaryLabel(span, $"expected '{requiredConstraint}', got '{typeName}'", source)
            .Report();

    /// <summary> Reports a <c>where</c> clause targeting a compile-time constant or literal generic parameter instead of a type or lifetime parameter. </summary>
    public void ReportInvalidWhereConstraintTarget(
        TextSpan span,
        string paramName,
        SourceText? source = null) =>
        BuildError("MH0598", $"'where' constraint cannot target constant or literal generic parameter '{paramName}'", span, source)
            .WithPrimaryLabel(span, $"'where' constraints only apply to type or lifetime parameters", source)
            .WithHelp($"declare a typed constant parameter directly as '{paramName} : const Type'")
            .Report();

    /// <summary> Reports an <c>: any</c> generic parameter used in a value type, field, return, or pack-index position. </summary>
    public void ReportInvalidAnyGenericParameterUsage(
        TextSpan span,
        string paramName,
        string contextDescription,
        SourceText? source = null) =>
        BuildError("MH0599", $"generic key parameter '{paramName} : any' is not allowed {contextDescription}", span, source)
            .WithPrimaryLabel(span, $"'{paramName}' has kind ': any' and cannot be used {contextDescription}", source)
            .WithHelp("': any' generic parameters may only appear as generic dispatch key arguments")
            .Report();

    /// <summary> Reports an invalid variadic pack indexing type or expression (non-pack target, non-integer/non-constant index, or out-of-bounds index). </summary>
    public void ReportPackIndexError(
        TextSpan span,
        string message,
        string label,
        string? help = null,
        SourceText? source = null)
    {
        var builder = BuildError("MH0600", message, span, source)
            .WithPrimaryLabel(span, label, source);
        if (!string.IsNullOrEmpty(help))
            builder.WithHelp(help);
        builder.Report();
    }

    /// <summary> Reports a member declaration whose name collides with the 1-based unpacked fields of a variadic field pack. </summary>
    public void ReportVariadicFieldNameConflict(
        TextSpan conflictSpan,
        string conflictName,
        string packName,
        TextSpan packSpan,
        SourceText? conflictSource = null,
        SourceText? packSource = null)
    {
        BuildError("MH0601", $"member '{conflictName}' conflicts with unpacked field names of variadic pack '{packName}...'", conflictSpan, conflictSource)
            .WithPrimaryLabel(conflictSpan, $"conflicts with variadic field pack '{packName}...'", conflictSource)
            .WithSecondaryLabel(packSpan, $"variadic pack '{packName}...' expands to '{packName}1', '{packName}2', ... here", packSource)
            .WithHelp($"rename '{conflictName}' or '{packName}...' so it cannot collide with 1-based unpacked field names")
            .Report();
    }

    /// <summary> Reports an attempt to branch out of a finally block via return, break, or continue. </summary>
    public void ReportControlLeavesFinally(TextSpan span, string kind, SourceText? source = null) =>
        BuildError("MH2033", $"control cannot leave the body of a finally clause with '{kind}'", span, source)
            .WithPrimaryLabel(span, $"'{kind}' not allowed in finally clause", source)
            .WithHelp("remove the branch statement from the finally clause")
            .Report();

    /// <summary> Reports an alias type (<c>&amp;T</c> or <c>*T</c>) used outside a local variable declaration. </summary>
    public void ReportAliasNotAllowedOutsideLocal(TextSpan span, string contextDescription, SourceText? source = null) =>
        BuildError("MH0592", $"alias type '&T' / '*T' is not allowed {contextDescription}", span, source)
            .WithPrimaryLabel(span, $"alias type not allowed {contextDescription}", source)
            .WithHelp("use a reference ('T&', 'T mut&') or pointer ('T*', 'T mut*') outside local variable declarations")
            .Report();

    /// <summary> Reports an alias type used as the target of an <c>extension</c> block. </summary>
    public void ReportAliasNotAllowedAsExtensionTarget(TextSpan span, SourceText? source = null) =>
        BuildError("MH0593", "alias type cannot be an extension target", span, source)
            .WithPrimaryLabel(span, "extension target cannot be an alias type", source)
            .WithHelp("extend 'T' or its reference type 'T&' / 'T mut&' instead")
            .Report();

    /// <summary> Reports an attempt to bind an lvalue expression directly to an rvalue reference (<c>&amp;&amp;T</c> or <c>**T</c>). </summary>
    public void ReportRValueReferenceRequiresRValue(TextSpan span, string targetTypeDisplay, SourceText? source = null) =>
        BuildError("MH0595", $"cannot bind rvalue reference '{targetTypeDisplay}' to an lvalue expression", span, source)
            .WithPrimaryLabel(span, "expected an rvalue or temporary expression", source)
            .WithHelp("pass a temporary/rvalue expression, or use an lvalue alias ('&T' / '*T') instead")
            .Report();

    /// <summary>
    /// Reports a field-adding derived type attempting to inherit a <c>Self</c>-returning method
    /// from a <c>derive</c> base trait without overriding it.
    /// </summary>
    public void ReportDerivedSelfMethodNeedsOverride(
        TextSpan span,
        string derivedTypeName,
        string baseOwnerName,
        string methodName,
        string baseReturnType,
        string traitName,
        SourceText? source = null,
        TextSpan? baseMethodSpan = null,
        SourceText? baseMethodSource = null)
    {
        var builder = BuildError(
                "MH0594",
                $"type '{derivedTypeName}' adds instance fields and cannot inherit base method '{baseOwnerName}.{methodName}' returning '{baseReturnType}' for 'derive' trait '{traitName}'; override '{methodName}' explicitly",
                span,
                source)
            .WithPrimaryLabel(span, $"'{derivedTypeName}' adds fields so inherited '{baseOwnerName}.{methodName}' cannot return '{derivedTypeName}'", source)
            .WithHelp($"declare an explicit 'override' or implementing method for '{methodName}' returning '{derivedTypeName}' on '{derivedTypeName}'");

        if (baseMethodSpan is { } bSpan)
            builder.WithSecondaryLabel(bSpan, $"inherited method declared here returning '{baseReturnType}'", baseMethodSource);

        builder.Report();
    }

    /// <summary> Reports invalid placement or mismatched signature for <c>derive</c> generic arguments or <c>override</c> methods. </summary>
    public void ReportInheritanceOrOverrideError(
        TextSpan span,
        string message,
        SourceText? source = null,
        TextSpan? relatedSpan = null,
        SourceText? relatedSource = null,
        string? relatedLabel = null,
        string? help = null)
    {
        var builder = BuildError("MH0595", message, span, source)
            .WithPrimaryLabel(span, message, source);

        if (relatedSpan is { } rSpan)
            builder.WithSecondaryLabel(rSpan, relatedLabel ?? "related declaration here", relatedSource);

        if (help is not null)
            builder.WithHelp(help);

        builder.Report();
    }

    /// <summary> Reports an invalid <c>literal</c> conversion function signature (parameter kind or return type rule). </summary>
    public void ReportInvalidLiteralFunction(
        TextSpan span,
        string message,
        SourceText? source = null,
        string? help = null)
    {
        var builder = BuildError("MH0596", message, span, source)
            .WithPrimaryLabel(span, message, source);

        if (help is not null)
            builder.WithHelp(help);

        builder.Report();
    }

    /// <summary> Reports a suffixed literal whose suffix does not resolve to any matching literal conversion function. </summary>
    public void ReportUnresolvedLiteralSuffix(
        TextSpan span,
        string suffix,
        Resolution.CompileTimeLiteralKind literalKind,
        bool existsWithDifferentKind,
        SourceText? source = null)
    {
        string kindText = literalKind switch
        {
            Resolution.CompileTimeLiteralKind.Int => "integer",
            Resolution.CompileTimeLiteralKind.Float => "float",
            Resolution.CompileTimeLiteralKind.Str => "string",
            Resolution.CompileTimeLiteralKind.Char => "char",
            Resolution.CompileTimeLiteralKind.Bool => "boolean",
            _ => "literal"
        };

        string message = existsWithDifferentKind
            ? $"literal suffix '{suffix}' does not accept a {kindText} literal"
            : $"unknown literal suffix '{suffix}' for {kindText} literal";

        BuildError("MH2039", message, span, source)
            .WithPrimaryLabel(span, message, source)
            .Report();
    }

    /// <summary> Reports an attempt to derive from or implement a sealed or cross-module closed type. </summary>
    public void ReportCannotDeriveFromSealedOrClosedType(
        TextSpan span,
        string baseTypeName,
        TypeKind baseTypeKind,
        bool isClosed,
        SourceText? source = null,
        TextSpan? baseDeclSpan = null,
        SourceText? baseDeclSource = null)
    {
        string kindText = baseTypeKind switch
        {
            TypeKind.Struct => "struct",
            TypeKind.Class => "class",
            TypeKind.Trait => "trait",
            TypeKind.Enum => "enum",
            TypeKind.Union => "union",
            _ => "type"
        };

        string message = isClosed
            ? $"cannot derive from or implement closed {kindText} '{baseTypeName}' from another module"
            : $"cannot derive from sealed {kindText} '{baseTypeName}'";

        var builder = BuildError("MH0597", message, span, source)
            .WithPrimaryLabel(span, isClosed ? $"'{baseTypeName}' is closed to its declaring module" : $"'{baseTypeName}' is sealed", source);

        if (baseDeclSpan is { } declSpan)
            builder.WithSecondaryLabel(declSpan, $"'{baseTypeName}' declared here", baseDeclSource);

        builder.WithHelp(isClosed
            ? $"mark '{baseTypeName}' as 'unsealed' to allow cross-module derivation or implementation"
            : $"mark '{baseTypeName}' as 'closed' (same module) or 'unsealed' (all modules) to allow deriving");

        builder.Report();
    }

    /// <summary> Reports an attempt to invoke an <c>unsafeonly</c> operation outside of an <c>unsafe</c> context. </summary>
    public void ReportUnsafeOnlyRequiresUnsafeContext(
        TextSpan span,
        string operationKind,
        string targetName,
        SourceText? source = null,
        TextSpan? declSpan = null,
        SourceText? declSource = null)
    {
        string message = $"{operationKind} '{targetName}' is 'unsafeonly' and requires an 'unsafe' context";
        var builder = BuildError("MH2040", message, span, source)
            .WithPrimaryLabel(span, "requires an 'unsafe' block or enclosing 'unsafe'/'unsafeonly' function", source);

        if (declSpan is { } ds)
            builder.WithSecondaryLabel(ds, $"'{targetName}' declared 'unsafeonly' here", declSource);

        builder.WithHelp("wrap this operation in an 'unsafe { ... }' block or mark the enclosing function 'unsafe' or 'unsafeonly'");
        builder.Report();
    }

    /// <summary> Reports a safe <c>Transmute</c> call between types that are not an equal-width integer/float scalar pair. </summary>
    public void ReportInvalidTransmute(
        TextSpan span,
        string sourceTypeName,
        string targetTypeName,
        SourceText? source = null)
    {
        BuildError("MH2048", $"safe 'Transmute' does not support reinterpreting '{sourceTypeName}' as '{targetTypeName}'", span, source)
            .WithPrimaryLabel(span, "only equal-width integer and floating-point scalar pairs are currently allowed in safe 'Transmute'", source)
            .WithHelp("use equal-width integer/float scalar types (e.g. 'UInt64' to 'Float64'), or call 'unsafe { ReinterpAs::<TSrc, TDst>(value) }' for arbitrary same-size reinterpretation")
            .Report();
    }

    /// <summary> Reports a missing or uninferred generic/literal argument on a direct invocation or reference. </summary>
    public void ReportMissingGenericArguments(
        TextSpan span,
        string targetName,
        string paramName,
        bool isLiteralParam,
        SourceText? source = null,
        TextSpan? declSpan = null,
        SourceText? declSource = null)
    {
        string msg = isLiteralParam
            ? $"cannot infer literal generic argument '{paramName}' for '{targetName}'; pass it explicitly with '::<...>' or use a literal suffix"
            : $"cannot infer type argument for generic parameter '{paramName}' of '{targetName}'; specify generic arguments explicitly";

        var builder = BuildError("MH2041", msg, span, source)
            .WithPrimaryLabel(span, isLiteralParam ? $"missing literal generic argument for '{paramName}'" : $"cannot infer generic argument '{paramName}'", source);

        if (declSpan is { } ds)
            builder.WithSecondaryLabel(ds, $"'{targetName}' declared here", declSource);

        if (isLiteralParam)
            builder.WithHelp($"use a suffixed literal (e.g. '42{targetName}') or pass a compile-time literal argument (e.g. '{targetName}::<42>()')");

        builder.Report();
    }

    /// <summary> Reports an explicit generic argument whose kind or value does not satisfy a literal/constant generic parameter. </summary>
    public void ReportInvalidLiteralGenericArgument(
        TextSpan span,
        string targetName,
        string paramName,
        string expectedLiteralKind,
        string foundName,
        SourceText? source = null)
    {
        string msg = $"generic argument '{foundName}' for parameter '{paramName}' of '{targetName}' must be a compile-time {expectedLiteralKind} constant";
        BuildError("MH2042", msg, span, source)
            .WithPrimaryLabel(span, $"expected compile-time {expectedLiteralKind} constant for '{paramName}'", source)
            .Report();
    }

    /// <summary> Reports an ambiguous symbol reference or overloaded call, identifying all conflicting candidates. </summary>
    public void ReportAmbiguousSymbolReference(
        TextSpan span,
        string symbolName,
        bool isCall,
        IReadOnlyList<AmbiguityCandidate> candidates,
        SourceText? source = null)
    {
        string betweenText = FormatBetweenClause(candidates);
        string subject = isCall ? $"call to '{symbolName}'" : $"reference to '{symbolName}'";
        string msg = betweenText.Length > 0
            ? $"{subject} is ambiguous {betweenText}"
            : $"{subject} is ambiguous between multiple declarations";

        var builder = BuildError("MH2043", msg, span, source)
            .WithPrimaryLabel(span, betweenText.Length > 0 ? $"ambiguous {betweenText}" : $"ambiguous {subject}", source);
        AddCandidateLabels(builder, candidates);
        builder.Report();
    }

    /// <summary> Reports a generic argument count mismatch when invoking or referencing a generic function/method. </summary>
    public void ReportGenericArityMismatch(
        TextSpan span,
        string targetName,
        int expectedCount,
        int actualCount,
        SourceText? source = null)
    {
        string msg = $"'{targetName}' expects {expectedCount} generic argument{(expectedCount == 1 ? "" : "s")}, but received {actualCount}";
        BuildError("MH2044", msg, span, source)
            .WithPrimaryLabel(span, $"expected {expectedCount} generic argument{(expectedCount == 1 ? "" : "s")}, got {actualCount}", source)
            .Report();
    }

    /// <summary> Reports an invalid explicit cast between incompatible types. </summary>
    public void ReportInvalidCast(
        TextSpan span,
        string sourceTypeName,
        string targetTypeName,
        string? sourceLabel = null,
        string? targetLabel = null,
        SourceText? source = null)
    {
        string srcDisp = sourceLabel ?? sourceTypeName;
        string dstDisp = targetLabel ?? targetTypeName;
        BuildError("MH2045", $"cannot cast expression of type '{sourceTypeName}' to '{targetTypeName}'", span, source)
            .WithPrimaryLabel(span, $"no conversion from '{srcDisp}' to '{dstDisp}'", source)
            .WithHelp("implement 'ExplicitCast<TTarget>' or ensure the types are compatible")
            .Report();
    }

    /// <summary> Reports a postfix generic index expression (<c>expr&lt;Args...&gt;</c>) with no matching <c>GenericGet</c>/<c>GenericGetMut</c>/<c>GenericSet</c> operator. </summary>
    public void ReportNoMatchingGenericIndexer(
        TextSpan span,
        string targetTypeName,
        string keySummary,
        string? targetLabel = null,
        SourceText? source = null)
    {
        string disp = targetLabel ?? targetTypeName;
        BuildError("MH2046", $"cannot apply generic index '<{keySummary}>' to value of type '{targetTypeName}'", span, source)
            .WithPrimaryLabel(span, $"no matching 'GenericGet'/'GenericGetMut'/'GenericSet' on '{disp}' for '<{keySummary}>'", source)
            .Report();
    }

    /// <summary> Reports that an untagged union cannot be declared <c>managed</c>. </summary>
    public void ReportUntaggedManagedUnionDisallowed(TextSpan span, string unionName, SourceText? source = null) =>
        BuildError("MH0622", $"untagged union '{unionName}' cannot be marked 'managed'", span, source)
            .WithPrimaryLabel(span, "untagged managed union cannot be safely traced by the GC", source)
            .WithHelp("remove 'untagged' so the GC can trace active variants via the discriminant tag, or remove 'managed' if it stores only unmanaged types")
            .Report();

    /// <summary> Reports that an unmanaged aggregate declares a field or variant holding a managed type. </summary>
    public void ReportUnmanagedTypeContainsManagedField(
        TextSpan span,
        string ownerName,
        string memberName,
        string memberTypeName,
        SourceText? source = null) =>
        BuildError("MH0623", $"unmanaged type '{ownerName}' cannot contain managed member '{memberName}' of type '{memberTypeName}'", span, source)
            .WithPrimaryLabel(span, $"managed type '{memberTypeName}' inside unmanaged '{ownerName}'", source)
            .WithHelp($"mark '{ownerName}' as 'managed' (or wrap managed references in an explicit root handle)")
            .Report();

    /// <summary> Reports an invalid conformance or inheritance crossing between unmanaged and managed traits. </summary>
    public void ReportManagedTraitSegregationError(
        TextSpan span,
        string message,
        string label,
        string help,
        SourceText? source = null) =>
        BuildError("MH0624", message, span, source)
            .WithPrimaryLabel(span, label, source)
            .WithHelp(help)
            .Report();

    /// <summary> Reports a <c>ManagedReference</c> (<c>ref T</c>) stored inside a field, variant, or boxed slot. </summary>
    public void ReportByRefTypeCannotBeStoredInField(
        TextSpan span,
        string typeName,
        string contextDescription,
        SourceText? source = null) =>
        BuildError("MH0625", $"managed reference type '{typeName}' is stack-only and cannot be stored {contextDescription}", span, source)
            .WithPrimaryLabel(span, "stack-only 'ref' cannot escape to fields or heap boxes", source)
            .WithHelp("store a class reference directly or keep 'ref' values scoped to locals and parameters")
            .Report();

    /// <summary> Reports that managed types (<c>class</c> and <c>managed struct/enum/union</c>) cannot contain unsized fields. </summary>
    public void ReportManagedTypeUnsizedFieldDisallowed(
        TextSpan span,
        string ownerName,
        string fieldTypeName,
        SourceText? source = null) =>
        BuildError("MH0626", $"managed type '{ownerName}' cannot contain unsized field of type '{fieldTypeName}'", span, source)
            .WithPrimaryLabel(span, $"unsized type '{fieldTypeName}' is not permitted in managed types", source)
            .WithHelp("use a Sized type or remove 'managed' if an unsized tail layout is required")
            .Report();

    /// <summary> Reports managed type instantiation, boxing, or GC reference usage when <c>AllowManaged = false</c>. </summary>
    public void ReportManagedRuntimeDisabled(
        TextSpan span,
        string operationDescription,
        SourceText? source = null) =>
        BuildError("MH2047", $"{operationDescription} is disallowed because managed runtime usage is disabled ('AllowManaged = false' / '#pragma managed disable')", span, source)
            .WithPrimaryLabel(span, "managed runtime is disabled here", source)
            .WithHelp("enable 'AllowManaged' or remove '#pragma managed disable', or confine managed logic inside class/managed declarations without calling it from unmanaged code")
            .Report();

    /// <summary> Reports a <c>global using</c> or <c>global alias</c> declared outside compilation-unit top level. </summary>
    public void ReportGlobalDirectiveMustBeTopLevel(
        TextSpan span,
        string kind,
        SourceText? source = null) =>
        BuildError("MH0162", $"'global {kind}' is only allowed at the top level of a source file", span, source)
            .WithPrimaryLabel(span, $"'global {kind}' cannot appear inside a namespace, type, function, or block", source)
            .WithHelp($"move 'global {kind}' to the file root or remove the 'global' modifier")
            .Report();

    /// <summary> Reports invalid placement or invalid attribute kind for a <c>[module: ...]</c> attribute. </summary>
    public void ReportModuleAttributePlacement(
        TextSpan span,
        string message,
        SourceText? source = null) =>
        BuildError("MH0167", message, span, source)
            .WithPrimaryLabel(span, "invalid module attribute", source)
            .Report();

    /// <summary> Reports invalid placement for a <c>[field: ...]</c> attribute. </summary>
    public void ReportFieldAttributePlacement(
        TextSpan span,
        string message,
        SourceText? source = null) =>
        BuildError("MH0168", message, span, source)
            .WithPrimaryLabel(span, "invalid field attribute target", source)
            .Report();

    /// <summary> Reports invalid usage or argument on <c>[CallingConvention(...)]</c>. </summary>
    public void ReportInvalidCallingConvention(
        TextSpan span,
        string message,
        SourceText? source = null) =>
        BuildError("MH0628", message, span, source)
            .WithPrimaryLabel(span, "invalid calling convention", source)
            .Report();

    /// <summary> Reports invalid usage or duplicate name on <c>[Export]</c>. </summary>
    public void ReportInvalidExport(
        TextSpan span,
        string message,
        SourceText? source = null) =>
        BuildError("MH0629", message, span, source)
            .WithPrimaryLabel(span, "invalid export declaration", source)
            .Report();

    /// <summary> Reports a brace initializer without <c>new</c> targeting a non-variant or non-struct enum variant. </summary>
    public void ReportInvalidVariantCreationTarget(
        TextSpan span,
        string targetDisplay,
        bool isTypeTarget,
        bool isNonStructVariant = false,
        SourceText? source = null)
    {
        var builder = isNonStructVariant
            ? BuildError("MH0630", $"enum variant '{targetDisplay}' is not a struct variant and cannot be constructed with '{{ ... }}'", span, source)
                .WithPrimaryLabel(span, $"'{targetDisplay}' does not accept field initializers", source)
            : BuildError("MH0630", $"'{targetDisplay}' is not an enum variant; brace initialization without 'new' is only valid for struct enum variants", span, source)
                .WithPrimaryLabel(span, $"'{targetDisplay}' is not an enum variant", source);

        if (isTypeTarget)
            builder.WithHelp($"use 'new {targetDisplay} {{ ... }}' to construct a value of this type");

        builder.Report();
    }

    /// <summary> Reports an invalid polarity modifier (<c>?</c> or <c>!</c>) applied to a non-trait type or invalid position. </summary>
    public void ReportInvalidPolarityBound(
        TextSpan span,
        string message,
        SourceText? source = null) =>
        BuildError("MH0631", message, span, source)
            .WithPrimaryLabel(span, "invalid polarity bound", source)
            .Report();

    /// <summary> Reports contradictory polarity bounds on the same generic parameter or base clause (e.g. <c>Sized</c> and <c>!Sized</c>). </summary>
    public void ReportContradictoryPolarityBounds(
        TextSpan span,
        string message,
        SourceText? source = null) =>
        BuildError("MH0632", message, span, source)
            .WithPrimaryLabel(span, "contradictory trait bounds", source)
            .Report();

    /// <summary> Reports an infinite / cyclic type inferred during local type unification (occurs check failure). </summary>
    public void ReportInfiniteType(
        TextSpan span,
        string name,
        string typeDisplay,
        SourceText? source = null) =>
        BuildError("MH0633", $"infinite type inferred for '{name}': '{typeDisplay}' contains itself", span, source)
            .WithPrimaryLabel(span, "cyclic type inference", source)
            .Report();

    /// <summary> Reports that recursive trait solving exceeded the deterministic depth limit. </summary>
    public void ReportTraitSolverRecursionLimit(
        TextSpan span,
        string goalDescription,
        SourceText? source = null) =>
        BuildError("MH0634", $"trait solver recursion limit exceeded while evaluating '{goalDescription}'", span, source)
            .WithPrimaryLabel(span, "recursive trait obligation", source)
            .Report();

    /// <summary> Reports a cyclic associated type projection (e.g. <c>alias A = self.B; alias B = self.A;</c>). </summary>
    public void ReportCyclicAssociatedType(
        TextSpan span,
        string assocName,
        SourceText? source = null) =>
        BuildError("MH0635", $"cyclic associated type definition involving '{assocName}'", span, source)
            .WithPrimaryLabel(span, "cyclic associated type projection", source)
            .Report();

    /// <summary> Reports a trait that is not object-safe when used as a dynamic trait object (<c>Trait&amp;</c>, <c>Box&lt;Trait&gt;</c>). </summary>
    public void ReportTraitNotObjectSafe(
        TextSpan span,
        string traitName,
        string reason,
        SourceText? source = null) =>
        BuildError("MH0636", $"trait '{traitName}' cannot be made into a trait object: {reason}", span, source)
            .WithPrimaryLabel(span, "trait is not object-safe", source)
            .Report();

    /// <summary> Reports unreachable or dead code after an unconditional control transfer. </summary>
    public void ReportUnreachableCode(TextSpan span, SourceText? source = null) =>
        BuildWarning("MH3004", "unreachable code detected", span, source)
            .WithPrimaryLabel(span, "this code will never execute", source)
            .Report();

    /// <summary> Reports a declared local variable that is never read. </summary>
    public void ReportUnusedLocal(TextSpan span, string name, SourceText? source = null) =>
        BuildWarning("MH3005", $"local variable '{name}' is never used", span, source)
            .WithPrimaryLabel(span, $"'{name}' is never read", source)
            .WithHelp($"remove '{name}' or prefix its name with '_' if intentionally unused")
            .Report();

    /// <summary> Reports an unused parameter that can be removed (Hint severity). </summary>
    public void ReportUnusedParameter(TextSpan span, string name, SourceText? source = null) =>
        BuildHint("MH4001", $"parameter '{name}' is never used and can be removed", span, source)
            .WithPrimaryLabel(span, $"'{name}' is never referenced", source)
            .WithHelp($"remove '{name}' or prefix its name with '_' if required by signature")
            .Report();

    /// <summary> Reports an unnecessary side-effect-free initialization that is overwritten before any read (Hint severity). </summary>
    public void ReportUnnecessaryInitialization(TextSpan span, string name, SourceText? source = null) =>
        BuildHint("MH4002", $"initial value assigned to '{name}' is never read before being overwritten; consider moving the assignment into its initializer", span, source)
            .WithPrimaryLabel(span, $"initial value of '{name}' is overwritten before being read", source)
            .WithHelp($"initialize '{name}' directly with the later value")
            .Report();

    /// <summary> Reports a namespace-qualified name whose leading qualifier prefix is redundant in the current scope (Hint severity). </summary>
    public void ReportNameCanBeSimplified(TextSpan redundantSpan, string simplifiedName, SourceText? source = null) =>
        BuildHint("MH4003", "name can be simplified", redundantSpan, source)
            .WithPrimaryLabel(redundantSpan, $"can be simplified to '{simplifiedName}'", source)
            .WithHelp($"simplify to '{simplifiedName}'")
            .WithSuggestion($"simplify to '{simplifiedName}'", redundantSpan, string.Empty, source)
            .Report();

    /// <summary> Reports <c>await</c> or <c>for await</c> used outside an <c>async</c> function or method. </summary>
    public void ReportAwaitOutsideAsync(TextSpan span, string construct, SourceText? source = null) =>
        BuildError("MH0650", $"'{construct}' may only be used inside an 'async' function or method", span, source)
            .WithPrimaryLabel(span, $"'{construct}' requires an enclosing 'async' callable", source).Report();

    /// <summary> Reports <c>await</c> applied to a type that does not implement <c>Future</c>. </summary>
    public void ReportAwaitRequiresFuture(TextSpan span, string typeName, SourceText? source = null) =>
        BuildError("MH0651", $"cannot 'await' expression of type '{typeName}' because it does not implement 'Future'", span, source)
            .WithPrimaryLabel(span, $"type '{typeName}' does not implement 'Future'", source).Report();

    /// <summary> Reports <c>for await</c> applied to a type that does not implement <c>AsyncIterator</c>. </summary>
    public void ReportForAwaitRequiresAsyncIterator(TextSpan span, string typeName, SourceText? source = null) =>
        BuildError("MH0652", $"cannot 'for await' over type '{typeName}' because it does not implement 'AsyncIterator'", span, source)
            .WithPrimaryLabel(span, $"type '{typeName}' does not implement 'AsyncIterator'", source).Report();

    /// <summary> Reports <c>ob.&lt;extension ...&gt;</c> without a trailing <c>.Member</c> or <c>.&lt;Trait&gt;</c> access. </summary>
    public void ReportDanglingExtensionQualification(TextSpan span, SourceText? source = null) =>
        BuildError("MH0653", "extension qualification '<extension ...>' must be followed by '.Member' or '.<Trait>.Member'", span, source)
            .WithPrimaryLabel(span, "expected trailing '.Member' or '.<Trait>.Member'", source).Report();

    /// <summary> Reports a selective <c>using extension Ns for Type;</c> import matching no visible extensions. </summary>
    public void ReportSelectiveExtensionImportEmpty(TextSpan span, string nsName, string targetName, SourceText? source = null) =>
        BuildError("MH0654", $"no visible extensions for '{targetName}' were found in namespace '{nsName}'", span, source)
            .WithPrimaryLabel(span, $"no extensions for '{targetName}' in '{nsName}'", source).Report();

    /// <summary> Reports mismatched variable bindings across alternatives of an <c>or</c> pattern. </summary>
    public void ReportOrPatternBindingMismatch(TextSpan span, string detail, SourceText? source = null) =>
        BuildError("MH0643", detail, span, source).WithPrimaryLabel(span, "incompatible 'or' pattern bindings", source).Report();

    /// <summary> Reports a variable binding inside a <c>not</c> pattern. </summary>
    public void ReportNotPatternBindingDisallowed(TextSpan span, string name, SourceText? source = null) =>
        BuildError("MH0644", $"variable binding '{name}' is not allowed inside a 'not' pattern", span, source)
            .WithPrimaryLabel(span, "remove binding from negated pattern", source).Report();

    /// <summary> Reports a duplicate variable binding inside an <c>and</c> pattern. </summary>
    public void ReportAndPatternDuplicateBinding(TextSpan span, string name, SourceText? source = null) =>
        BuildError("MH0645", $"variable '{name}' is bound more than once in an 'and' pattern", span, source)
            .WithPrimaryLabel(span, "duplicate binding in 'and' pattern", source).Report();

    /// <summary> Reports an invalid or empty range pattern. </summary>
    public void ReportInvalidRangePattern(TextSpan span, string detail, SourceText? source = null) =>
        BuildError("MH0646", detail, span, source).WithPrimaryLabel(span, "invalid range pattern", source).Report();

    /// <summary> Reports an invalid rest/slice/tuple pattern (multiple <c>...</c> or length mismatch). </summary>
    public void ReportInvalidRestOrSlicePattern(TextSpan span, string detail, SourceText? source = null) =>
        BuildError("MH0647", detail, span, source).WithPrimaryLabel(span, "invalid slice/tuple pattern", source).Report();

    /// <summary> Reports a duplicate variant name with conflicting types in a named structural union. </summary>
    public void ReportDuplicateNamedUnionVariant(TextSpan span, string name, SourceText? source = null) =>
        BuildError("MH0648", $"structural union declares variant '{name}' more than once with conflicting types", span, source)
            .WithPrimaryLabel(span, $"conflicting variant '{name}'", source).Report();

    /// <summary> Reports a drop-check (<c>dropck</c>) violation where a value with a custom destructor may observe an already-dropped borrow. </summary>
    public void ReportDropCheckViolation(TextSpan span, string droppedName, string borrowedName, SourceText? source = null) =>
        BuildError("MH0640", $"cannot drop '{droppedName}' because its destructor may access borrowed value '{borrowedName}' which has already been dropped", span, source)
            .WithPrimaryLabel(span, $"'{borrowedName}' does not live long enough for destructor of '{droppedName}'", source)
            .Report();

    /// <summary> Reports <c>[MayDangle]</c> used on a symbol without the required <c>unsafe</c> modifier. </summary>
    public void ReportMayDangleRequiresUnsafe(TextSpan span, string symbolName, SourceText? source = null) =>
        BuildError("MH0641", $"attribute '[MayDangle]' on '{symbolName}' requires the 'unsafe' modifier on the annotated declaration", span, source)
            .WithPrimaryLabel(span, "missing 'unsafe' modifier for '[MayDangle]'", source)
            .Report();

    /// <summary> Reports a non-<c>'static</c> local borrow escaping into global or static storage. </summary>
    public void ReportBorrowEscapesGlobal(TextSpan span, string localName, string globalName, SourceText? source = null) =>
        BuildError("MH0642", $"borrowed local value '{localName}' cannot escape into global/static storage '{globalName}'", span, source)
            .WithPrimaryLabel(span, $"'{localName}' does not have 'static lifetime", source)
            .Report();

    /// <summary> Reports a type or extension implementing an <c>unsafe trait</c> without an <c>unsafe' modifier.</summary>
    public void ReportUnsafeTraitRequiresUnsafeImpl(TextSpan span, string implName, string traitName, bool hasMethods, SourceText? source = null)
    {
        string detail = hasMethods
            ? $"implementing unsafe trait '{traitName}' on '{implName}' requires 'unsafe' on the implementation method(s) or enclosing declaration"
            : $"implementing unsafe marker trait '{traitName}' on '{implName}' requires the 'unsafe' modifier on the declaration or extension";
        BuildError("MH0649", detail, span, source)
            .WithPrimaryLabel(span, $"missing 'unsafe' for unsafe trait '{traitName}'", source)
            .Report();
    }

    /// <summary> Reports returning or falling through with an uninitialized <c>out</c> parameter or constructor receiver. </summary>
    public void ReportOutParameterNotInitialized(TextSpan span, string name, SourceText? source = null) =>
        BuildError("MH0650", $"'out' parameter '{name}' must be definitely initialized before control leaves the current callable", span, source)
            .WithPrimaryLabel(span, $"'{name}' is not definitely initialized here", source)
            .Report();

    /// <summary> Reports an implicit <c>[WhenInitOnly]</c> conversion where initialization cannot be proven. </summary>
    public void ReportWhenInitOnlyUnproven(TextSpan span, string name, SourceText? source = null) =>
        BuildError("MH0651", $"cannot implicitly coerce '{name}' via '[WhenInitOnly]' because it is not proven initialized here", span, source)
            .WithPrimaryLabel(span, "value is not proven initialized", source)
            .Report();

    /// <summary> Reports inline <c>out let</c> used outside a call argument position. </summary>
    public void ReportOutLetInInvalidPosition(TextSpan span, SourceText? source = null) =>
        BuildError("MH0652", "inline 'out let' declarations are only allowed in call argument position", span, source)
            .WithPrimaryLabel(span, "'out let' is not allowed here", source)
            .Report();

    /// <summary> Reports a region/lifetime constraint failure detected by the origin-aware region solver. </summary>
    public void ReportRegionOutlivesError(TextSpan span, string detail, SourceText? source = null) =>
        BuildError("MH0638", detail, span, source)
            .WithPrimaryLabel(span, "borrowed value does not live long enough", source)
            .Report();

    /// <summary> Reports a higher-ranked lifetime (<c>for&lt;'a&gt;</c>) placeholder leak error. </summary>
    public void ReportHigherRankedLifetimeLeak(TextSpan span, string detail, SourceText? source = null) =>
        BuildError("MH0639", detail, span, source)
            .WithPrimaryLabel(span, "higher-ranked lifetime cannot escape its binder", source)
            .Report();

    /// <summary> Reports an unsatisfied <c>where A is B</c> associated-type equality constraint at an instantiation site. </summary>
    public void ReportTypeEqualityConstraintViolated(TextSpan span, string leftType, string rightType, SourceText? source = null) =>
        BuildError("MH0637", $"type equality constraint '{leftType} is {rightType}' is not satisfied", span, source)
            .WithPrimaryLabel(span, $"'{leftType}' is not equal to '{rightType}'", source)
            .Report();

    /// <summary> Reports an unnecessary <c>using</c> directive that is unused, duplicated, or already covered by an enclosing namespace (Hint severity). </summary>
    public void ReportUnnecessaryUsingDirective(TextSpan span, string namespaceName, SourceText? source = null) =>
        BuildHint("MH4004", $"using directive '{namespaceName}' is unnecessary", span, source)
            .WithPrimaryLabel(span, "using directive is unnecessary", source)
            .WithHelp($"remove unused 'using {namespaceName};'")
            .WithSuggestion($"remove 'using {namespaceName};'", span, string.Empty, source)
            .Report();
}
