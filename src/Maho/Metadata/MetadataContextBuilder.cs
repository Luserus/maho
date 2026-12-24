using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Maho.Diagnostics;
using Maho.Resolution;
using Maho.Syntax;
using ResolutionTypeKind = Maho.Resolution.TypeKind;

namespace Maho.Metadata;

/// <summary>
/// Hydrates a read-only <see cref="ResolutionContext"/> (<c>IsMetadataOnly = true</c>) and <see cref="Compilation"/>
/// directly from a canonical <see cref="ISymbolMetadataProvider"/> without running syntax passes.
/// </summary>
internal static class MetadataContextBuilder
{
    /// <summary> Builds an immutable metadata-backed <see cref="Compilation"/> from <paramref name="provider"/>. </summary>
    public static Compilation BuildCompilation(
        ISymbolMetadataProvider provider,
        IReadOnlyList<Compilation>? referencedCompilations = null,
        CompilationOptions? baseOptions = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider is EishoSymbolMetadataProvider eishoProvider)
            return Maho.Lowering.Metadata.MetadataLoader.BuildCompilation(eishoProvider.Reader, referencedCompilations, baseOptions);
        var table = provider.ReadTable();
        var header = table.Header;

        var options = (baseOptions ?? CompilationOptions.Default) with
        {
            ModuleName = CompilationOptions.NormalizeModuleIdentifier(header.ModuleName),
            AllowManaged = header.AllowManaged,
            GlobalAliases = header.GlobalAliases is not null
                ? new Dictionary<string, string>(header.GlobalAliases, StringComparer.Ordinal)
                : new Dictionary<string, string>()
        };

        var refContexts = referencedCompilations?
            .Where(c => c.Context != null)
            .Select(c => c.Context!)
            .ToList();

        var context = BuildContext(table, options, refContexts);

        return new Compilation(
            header.ProjectName,
            [],
            options,
            referencedCompilations ?? [],
            context,
            []);
    }

    /// <summary> Hydrates symbols, types, signatures, constants, aliases, and conformances into a <see cref="ResolutionContext"/>. </summary>
    public static ResolutionContext BuildContext(
        CompilerMetadataTable table,
        CompilationOptions options,
        IReadOnlyList<ResolutionContext>? referencedProjects = null)
    {
        var context = new ResolutionContext(
            [],
            referencedProjects: referencedProjects,
            diagnostics: new DiagnosticsManager(),
            options: options)
        {
            IsMetadataOnly = true
        };

        if (table.Header.DeriveHelperAttributes is { Count: > 0 } helpers)
        {
            foreach (string h in helpers)
                context.DeriveHelperAttributes.Add(h);
        }

        // Track metadata types by full qualified name so fields/params/conformances can cross-reference them cleanly.
        var localTypesByKey = new Dictionary<string, TypeSymbol>(StringComparer.Ordinal);
        var pendingTypes = new List<(MetadataTypeDescriptor Desc, TypeSymbol Symbol, Scope OwnerScope)>();

        // 1. Pre-declare namespaces and nominal type headers
        foreach (var typeDesc in table.Types)
        {
            var nsNode = GetOrDeclareNamespace(context.GlobalNamespace, typeDesc.NamespacePath);
            int arity = typeDesc.GenericParameters?.Count ?? 0;
            var typeKind = MapTypeKind(typeDesc.TypeKind);
            var typeSym = context.CreateTypeSymbol(context.GlobalScope, new SymbolPart(typeDesc.Name, arity), typeKind, nsNode, syntax: null);
            typeSym.Flags = MapTypeFlags(typeDesc.Modifiers);
            var typeHandle = ResolutionContext.GetHandle(typeSym);
            var typeScope = context.CreateScope(context.GlobalScope);
            typeScope.OwnerSymbol = typeHandle;
            context.GlobalScope.ChildScopes[typeHandle] = typeScope;

            if (typeDesc.GenericParameters is { Count: > 0 } gps)
            {
                var gpHandles = new List<SymbolHandle>(gps.Count);
                foreach (var gpDesc in gps)
                {
                    var gpSym = context.CreateGenericParameterSymbol(
                        typeScope,
                        new SymbolPart(gpDesc.Name),
                        typeSym,
                        MapGenericKind(gpDesc.Kind),
                        gpDesc.IsVariadic);
                    gpHandles.Add(ResolutionContext.GetHandle(gpSym));
                }
                typeSym.GenericParameters = gpHandles;
            }

            string key = string.IsNullOrWhiteSpace(typeDesc.NamespacePath)
                ? typeDesc.Name
                : $"{typeDesc.NamespacePath}.{typeDesc.Name}";
            localTypesByKey[key] = typeSym;
            localTypesByKey.TryAdd(typeDesc.Name, typeSym);
            pendingTypes.Add((typeDesc, typeSym, typeScope));
        }

        // 2. Hydrate aliases before resolving field/signature types so alias targets are available
        var pendingAliases = new List<(MetadataAliasDescriptor Desc, AliasSymbol Symbol)>();
        foreach (var aliasDesc in table.Aliases)
        {
            var nsNode = GetOrDeclareNamespace(context.GlobalNamespace, aliasDesc.NamespacePath);
            var aliasSym = context.CreateAliasSymbol(context.GlobalScope, new SymbolPart(aliasDesc.Name), nsNode, syntax: null);
            aliasSym.Flags = (ulong)(aliasDesc.IsPublic ? TypeFlags.Public : TypeFlags.Internal);
            pendingAliases.Add((aliasDesc, aliasSym));
        }

        foreach (var (aliasDesc, aliasSym) in pendingAliases)
            aliasSym.Target = ResolveTypeName(aliasDesc.TargetTypeName, context, localTypesByKey, TypeScopeForResolve(null));

        // 3. Populate type base types, fields, and methods
        foreach (var (typeDesc, typeSym, typeScope) in pendingTypes)
        {
            var typeHandle = ResolutionContext.GetHandle(typeSym);

            if (typeDesc.BaseTypeNames is { Count: > 0 } baseNames)
            {
                foreach (string baseName in baseNames)
                {
                    var baseRef = ResolveTypeName(baseName, context, localTypesByKey, typeScope);
                    if (!baseRef.IsUnresolved && baseRef != TypeRef.Error)
                        typeSym.BaseTypes.Add(baseRef);
                }
            }

            if (typeSym is ProductTypeSymbol productSym)
            {
                if (typeDesc.Fields is { Count: > 0 } fields)
                {
                    foreach (var fieldDesc in fields)
                    {
                        var fieldSym = context.CreateFieldSymbol(typeScope, new SymbolPart(fieldDesc.Name), typeHandle, syntax: null);
                        fieldSym.Flags = MapVariableFlags(fieldDesc.Modifiers);
                        fieldSym.DirectAccessibility = MapVarAccessibility(fieldDesc.Modifiers, isTopLevel: false);
                        fieldSym.ExtensionAccessibility = fieldSym.DirectAccessibility;
                        fieldSym.IsVariadicPack = fieldDesc.IsVariadicPack;
                        fieldSym.Type = ResolveTypeName(fieldDesc.TypeName, context, localTypesByKey, typeScope);
                        productSym.Fields.Add(ResolutionContext.GetHandle(fieldSym));
                    }
                }

                if (typeDesc.Methods is { Count: > 0 } methods)
                {
                    foreach (var methodDesc in methods)
                    {
                        int mArity = methodDesc.GenericParameters?.Count ?? 0;
                        var mSym = context.CreateMemberMethodSymbol(typeScope, new SymbolPart(methodDesc.Name, mArity), typeHandle, syntax: null);
                        mSym.Flags = MapFunctionFlags(methodDesc.Modifiers);
                        mSym.IntrinsicSignature = methodDesc.IntrinsicSignature;
                        mSym.IntrinsicConstSignature = methodDesc.IntrinsicConstSignature;
                        var mHandle = ResolutionContext.GetHandle(mSym);
                        var mScope = context.CreateScope(typeScope);
                        mScope.OwnerSymbol = mHandle;
                        typeScope.ChildScopes[mHandle] = mScope;

                        if (methodDesc.GenericParameters is { Count: > 0 } mGps)
                        {
                            var mgpHandles = new List<SymbolHandle>(mGps.Count);
                            foreach (var gpDesc in mGps)
                            {
                                var gpSym = context.CreateGenericParameterSymbol(mScope, new SymbolPart(gpDesc.Name), mSym, MapGenericKind(gpDesc.Kind), gpDesc.IsVariadic);
                                mgpHandles.Add(ResolutionContext.GetHandle(gpSym));
                            }
                            mSym.GenericParameters = mgpHandles;
                        }

                        if (methodDesc.Parameters is { Count: > 0 } mParams)
                        {
                            foreach (var pDesc in mParams)
                            {
                                var pSym = context.CreateParameterSymbol(mScope, new SymbolPart(pDesc.Name), mHandle, syntax: null);
                                pSym.Flags = MapVariableFlags(pDesc.Modifiers);
                                pSym.Type = ResolveTypeName(pDesc.TypeName, context, localTypesByKey, mScope);
                                mSym.Parameters.Add(ResolutionContext.GetHandle(pSym));
                            }
                        }

                        mSym.ReturnType = ResolveTypeName(methodDesc.ReturnTypeName, context, localTypesByKey, mScope);
                        mSym.Type = TypeRef.Function(
                            mSym.ReturnType,
                            mSym.Parameters.Select(ph => context.GetParameterSymbol(ph)?.Type ?? TypeRef.Error).ToList());
                        productSym.Methods.Add(mHandle);
                    }
                }
            }
        }

        // 4. Hydrate functions
        foreach (var fnDesc in table.Functions)
        {
            var nsNode = GetOrDeclareNamespace(context.GlobalNamespace, fnDesc.NamespacePath);
            int arity = fnDesc.GenericParameters?.Count ?? 0;
            var fnSym = context.CreateFunctionSymbol(context.GlobalScope, new SymbolPart(fnDesc.Name, arity), nsNode, syntax: null);
            fnSym.Flags = MapFunctionFlags(fnDesc.Modifiers);
            fnSym.IntrinsicSignature = fnDesc.IntrinsicSignature;
            fnSym.IntrinsicConstSignature = fnDesc.IntrinsicConstSignature;
            var fnHandle = ResolutionContext.GetHandle(fnSym);
            var fnScope = context.CreateScope(context.GlobalScope);
            fnScope.OwnerSymbol = fnHandle;
            context.GlobalScope.ChildScopes[fnHandle] = fnScope;

            if (fnDesc.GenericParameters is { Count: > 0 } gps)
            {
                var gpHandles = new List<SymbolHandle>(gps.Count);
                foreach (var gpDesc in gps)
                {
                    var gpSym = context.CreateGenericParameterSymbol(fnScope, new SymbolPart(gpDesc.Name), fnSym, MapGenericKind(gpDesc.Kind), gpDesc.IsVariadic);
                    gpHandles.Add(ResolutionContext.GetHandle(gpSym));
                }
                fnSym.GenericParameters = gpHandles;
            }

            if (fnDesc.Parameters is { Count: > 0 } parameters)
            {
                foreach (var pDesc in parameters)
                {
                    var pSym = context.CreateParameterSymbol(fnScope, new SymbolPart(pDesc.Name), fnHandle, syntax: null);
                    pSym.Flags = MapVariableFlags(pDesc.Modifiers);
                    pSym.Type = ResolveTypeName(pDesc.TypeName, context, localTypesByKey, fnScope);
                    fnSym.Parameters.Add(ResolutionContext.GetHandle(pSym));
                }
            }

            fnSym.ReturnType = ResolveTypeName(fnDesc.ReturnTypeName, context, localTypesByKey, fnScope);
            fnSym.Type = TypeRef.Function(
                fnSym.ReturnType,
                fnSym.Parameters.Select(ph => context.GetParameterSymbol(ph)?.Type ?? TypeRef.Error).ToList());
        }

        // 5. Hydrate constants
        foreach (var constDesc in table.Constants)
        {
            var nsNode = GetOrDeclareNamespace(context.GlobalNamespace, constDesc.NamespacePath);
            var cSym = context.CreateConstantSymbol(context.GlobalScope, new SymbolPart(constDesc.Name), nsNode, syntax: null);
            cSym.Flags = MapVariableFlags(constDesc.Modifiers) | VariableFlags.Const;
            cSym.Type = ResolveTypeName(constDesc.TypeName, context, localTypesByKey, null);
            cSym.Value = ParseConstantValue(constDesc.Value);
        }

        // 6. Hydrate explicit trait conformances
        foreach (var confDesc in table.Conformances)
        {
            var targetRef = ResolveTypeName(confDesc.TargetTypeName, context, localTypesByKey, null);
            var traitRef = ResolveTypeName(confDesc.TraitTypeName, context, localTypesByKey, null);
            if (targetRef.Handle is { } targetH && traitRef.Handle is { } traitH)
            {
                context.RegisterConformance(
                    targetRef,
                    traitRef,
                    traitH,
                    confDesc.Accessibility,
                    targetH,
                    isExtension: false,
                    syntax: null);
            }
        }

        return context;
    }

    private static Scope? TypeScopeForResolve(Scope? scope) => scope;

    private static NamespaceTrieNode GetOrDeclareNamespace(NamespaceTrieNode root, string? namespacePath)
    {
        if (string.IsNullOrWhiteSpace(namespacePath))
            return root;

        var curr = root;
        foreach (string seg in namespacePath.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var key = new SymbolPart(seg);
            if (!curr.Next.TryGetValue(key, out var next))
            {
                next = new NamespaceTrieNode { Name = key, Parent = curr };
                curr.Next[key] = next;
            }
            curr = next;
        }
        return curr;
    }

    private static TypeRef ResolveTypeName(
        string rawTypeName,
        ResolutionContext context,
        Dictionary<string, TypeSymbol> localTypesByKey,
        Scope? lookupScope)
    {
        string trimmed = rawTypeName.Trim();
        if (trimmed is "()" or "Void")
            return TypeRef.EmptyTuple;
        if (trimmed is "never" or "Never")
            return TypeRef.Never;

        if (trimmed.EndsWith("mut*", StringComparison.Ordinal))
            return TypeRef.Pointer(ResolveTypeName(trimmed[..^4], context, localTypesByKey, lookupScope), isMutable: true);
        if (trimmed.EndsWith('*'))
            return TypeRef.Pointer(ResolveTypeName(trimmed[..^1], context, localTypesByKey, lookupScope), isMutable: false);
        if (trimmed.EndsWith("mut&", StringComparison.Ordinal))
            return TypeRef.Reference(ResolveTypeName(trimmed[..^4], context, localTypesByKey, lookupScope), isMutable: true);
        if (trimmed.EndsWith('&'))
            return TypeRef.Reference(ResolveTypeName(trimmed[..^1], context, localTypesByKey, lookupScope), isMutable: false);
        if (trimmed.EndsWith('?'))
            return TypeRef.Optional(ResolveTypeName(trimmed[..^1], context, localTypesByKey, lookupScope));

        if (lookupScope is not null)
        {
            var genericParamMatches = lookupScope.GetSymbols(new SymbolPart(trimmed));
            foreach (var sym in genericParamMatches)
            {
                if (sym is GenericParameterSymbol)
                    return TypeRef.Resolved(ResolutionContext.GetHandle(sym));
            }
        }

        int ltIdx = trimmed.IndexOf('<');
        if (ltIdx > 0 && trimmed.EndsWith('>'))
        {
            string baseName = trimmed[..ltIdx].Trim();
            string argsPart = trimmed[(ltIdx + 1)..^1];
            var argNames = SplitTopLevelTypeArgs(argsPart);
            var baseRef = ResolveTypeName(baseName, context, localTypesByKey, lookupScope);
            if (baseRef.Handle is { } baseHandle)
            {
                var argRefs = argNames.Select(a => ResolveTypeName(a, context, localTypesByKey, lookupScope)).ToList();
                return TypeRef.Generic(baseHandle, baseName, argRefs);
            }
        }

        if (localTypesByKey.TryGetValue(trimmed, out var localSym))
            return TypeRef.Resolved(ResolutionContext.GetHandle(localSym));

        foreach (var mod in context.GetAllModules())
        {
            if (TryFindTypeInNamespace(mod.GlobalNamespace, trimmed, mod.ProjectId, out var sym))
                return TypeRef.Resolved(ResolutionContext.GetHandle(sym));
        }

        return TypeRef.Error;
    }

    private static bool TryFindTypeInNamespace(NamespaceTrieNode root, string dottedName, int projectId, out Symbol symbol)
    {
        string[] parts = dottedName.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var curr = root;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (!curr.Next.TryGetValue(new SymbolPart(parts[i]), out var next))
            {
                symbol = null!;
                return false;
            }
            curr = next;
        }

        if (parts.Length > 0 && curr.SymbolsByName.TryGetValue(new SymbolPart(parts[^1]), out var matches))
        {
            foreach (var m in matches)
            {
                if (m.ProjectId == projectId && ResolutionContext.IsTypeSymbol(m))
                {
                    symbol = m;
                    return true;
                }
            }
        }

        symbol = null!;
        return false;
    }

    private static List<string> SplitTopLevelTypeArgs(string argsPart)
    {
        var result = new List<string>();
        int depth = 0;
        int start = 0;
        for (int i = 0; i < argsPart.Length; i++)
        {
            char c = argsPart[i];
            if (c is '<' or '(') depth++;
            else if (c is '>' or ')') depth--;
            else if (c == ',' && depth == 0)
            {
                result.Add(argsPart[start..i].Trim());
                start = i + 1;
            }
        }
        if (start < argsPart.Length)
            result.Add(argsPart[start..].Trim());
        return result;
    }

    private static ResolutionTypeKind MapTypeKind(MetadataTypeKind kind) => kind switch
    {
        MetadataTypeKind.Struct => ResolutionTypeKind.Struct,
        MetadataTypeKind.Class => ResolutionTypeKind.Class,
        MetadataTypeKind.Trait => ResolutionTypeKind.Trait,
        MetadataTypeKind.Attribute => ResolutionTypeKind.Attribute,
        MetadataTypeKind.Union => ResolutionTypeKind.Union,
        MetadataTypeKind.Enum => ResolutionTypeKind.Enum,
        _ => ResolutionTypeKind.Struct
    };

    private static GenericParameterKind MapGenericKind(MetadataGenericParamKind kind) => kind switch
    {
        MetadataGenericParamKind.Const => GenericParameterKind.Constant,
        MetadataGenericParamKind.IntLiteral => GenericParameterKind.Integer,
        MetadataGenericParamKind.FloatLiteral => GenericParameterKind.Float,
        MetadataGenericParamKind.StringLiteral => GenericParameterKind.Str,
        MetadataGenericParamKind.CharLiteral => GenericParameterKind.Char,
        MetadataGenericParamKind.Lifetime => GenericParameterKind.Lifetime,
        MetadataGenericParamKind.Any => GenericParameterKind.Any,
        _ => GenericParameterKind.Type
    };

    private static TypeFlags MapTypeFlags(MetadataTypeModifiers m)
    {
        TypeFlags flags = TypeFlags.None;
        if (m.HasFlag(MetadataTypeModifiers.Public)) flags |= TypeFlags.Public;
        if (m.HasFlag(MetadataTypeModifiers.Internal)) flags |= TypeFlags.Internal;
        if (m.HasFlag(MetadataTypeModifiers.Private)) flags |= TypeFlags.Private;
        if (m.HasFlag(MetadataTypeModifiers.Protected)) flags |= TypeFlags.Protected;
        if (m.HasFlag(MetadataTypeModifiers.Static)) flags |= TypeFlags.Static;
        if (m.HasFlag(MetadataTypeModifiers.Sealed)) flags |= TypeFlags.Sealed;
        if (m.HasFlag(MetadataTypeModifiers.Readonly)) flags |= TypeFlags.Readonly;
        if (m.HasFlag(MetadataTypeModifiers.Unsafe)) flags |= TypeFlags.Unsafe;
        if (m.HasFlag(MetadataTypeModifiers.Intrinsic)) flags |= TypeFlags.Intrinsic;
        if (m.HasFlag(MetadataTypeModifiers.Untagged)) flags |= TypeFlags.Untagged;
        if (m.HasFlag(MetadataTypeModifiers.Closed)) flags |= TypeFlags.Closed;
        if (m.HasFlag(MetadataTypeModifiers.NonInherit)) flags |= TypeFlags.NonInherit;
        if (m.HasFlag(MetadataTypeModifiers.Const)) flags |= TypeFlags.Const;
        if (m.HasFlag(MetadataTypeModifiers.ConstOnly)) flags |= TypeFlags.ConstOnly;
        if (m.HasFlag(MetadataTypeModifiers.Managed)) flags |= TypeFlags.Managed;
        return flags;
    }

    private static FunctionFlags MapFunctionFlags(MetadataFunctionModifiers m)
    {
        FunctionFlags flags = FunctionFlags.None;
        if (m.HasFlag(MetadataFunctionModifiers.Public)) flags |= FunctionFlags.Public;
        if (m.HasFlag(MetadataFunctionModifiers.Internal)) flags |= FunctionFlags.Internal;
        if (m.HasFlag(MetadataFunctionModifiers.Private)) flags |= FunctionFlags.Private;
        if (m.HasFlag(MetadataFunctionModifiers.Protected)) flags |= FunctionFlags.Protected;
        if (m.HasFlag(MetadataFunctionModifiers.Static)) flags |= FunctionFlags.Static;
        if (m.HasFlag(MetadataFunctionModifiers.Virtual)) flags |= FunctionFlags.Virtual;
        if (m.HasFlag(MetadataFunctionModifiers.Override)) flags |= FunctionFlags.Override;
        if (m.HasFlag(MetadataFunctionModifiers.Readonly)) flags |= FunctionFlags.Readonly;
        if (m.HasFlag(MetadataFunctionModifiers.Unsafe)) flags |= FunctionFlags.Unsafe;
        if (m.HasFlag(MetadataFunctionModifiers.UnsafeOnly)) flags |= FunctionFlags.UnsafeOnly;
        if (m.HasFlag(MetadataFunctionModifiers.Intrinsic)) flags |= FunctionFlags.Intrinsic;
        if (m.HasFlag(MetadataFunctionModifiers.Const)) flags |= FunctionFlags.Const;
        if (m.HasFlag(MetadataFunctionModifiers.ConstOnly)) flags |= FunctionFlags.ConstOnly;
        if (m.HasFlag(MetadataFunctionModifiers.Extern)) flags |= FunctionFlags.Extern;
        return flags;
    }

    private static VariableFlags MapVariableFlags(MetadataVariableModifiers m)
    {
        VariableFlags flags = VariableFlags.None;
        if (m.HasFlag(MetadataVariableModifiers.Public)) flags |= VariableFlags.Public;
        if (m.HasFlag(MetadataVariableModifiers.Internal)) flags |= VariableFlags.Internal;
        if (m.HasFlag(MetadataVariableModifiers.Private)) flags |= VariableFlags.Private;
        if (m.HasFlag(MetadataVariableModifiers.Protected)) flags |= VariableFlags.Protected;
        if (m.HasFlag(MetadataVariableModifiers.Static)) flags |= VariableFlags.Static;
        if (m.HasFlag(MetadataVariableModifiers.Readonly)) flags |= VariableFlags.Readonly;
        if (m.HasFlag(MetadataVariableModifiers.Const)) flags |= VariableFlags.Const;
        if (m.HasFlag(MetadataVariableModifiers.Mut)) flags |= VariableFlags.Mut;
        return flags;
    }

    private static Accessibility MapVarAccessibility(MetadataVariableModifiers m, bool isTopLevel)
    {
        if (m.HasFlag(MetadataVariableModifiers.Public)) return Accessibility.Public;
        if (m.HasFlag(MetadataVariableModifiers.Internal)) return Accessibility.Internal;
        if (m.HasFlag(MetadataVariableModifiers.Private)) return Accessibility.Private;
        if (m.HasFlag(MetadataVariableModifiers.Protected)) return Accessibility.Protected;
        return isTopLevel ? Accessibility.Internal : Accessibility.Private;
    }

    private static ConstantValue ParseConstantValue(MetadataConstantValue v) => v.Kind switch
    {
        MetadataConstantKind.Unit => ConstantValue.Unit,
        MetadataConstantKind.Bool => ConstantValue.FromBool(bool.TryParse(v.RawValue, out bool b) && b),
        MetadataConstantKind.Int => ConstantValue.FromInt(BigInteger.TryParse(v.RawValue, CultureInfo.InvariantCulture, out var i) ? i : BigInteger.Zero),
        MetadataConstantKind.Float => ConstantValue.FromFloat(double.TryParse(v.RawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0.0),
        MetadataConstantKind.Char => ConstantValue.FromChar(v.RawValue is { Length: > 0 } ? (uint)char.ConvertToUtf32(v.RawValue, 0) : 0u),
        MetadataConstantKind.Str => ConstantValue.FromStr(v.RawValue ?? string.Empty),
        _ => ConstantValue.None
    };
}
