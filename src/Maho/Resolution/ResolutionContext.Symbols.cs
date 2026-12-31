using System.Collections.Generic;
using System.Runtime.InteropServices;
using EishoCodec;
using Maho.Diagnostics;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

internal sealed partial class ResolutionContext
{
    /// <summary>Fallback handle lookup for cold paths where a <see cref="Symbol"/> is held without its handle; probes <see cref="Scope.SymbolsByName"/> in O(1) first.</summary>
    internal static SymbolHandle FindHandleInScope(Symbol symbol)
    {
        if (symbol.EnclosingScope is { } scope)
        {
            if (scope.SymbolsByName.TryGetValue(symbol.Name, out var entries))
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    if (ReferenceEquals(entries[i].Symbol, symbol))
                        return entries[i].Handle;
                }
            }

            foreach (var (h, s) in scope.Symbols)
            {
                if (ReferenceEquals(s, symbol))
                    return h;
            }
        }
        return default;
    }

    /// <summary>Constructs a project-qualified <see cref="SymbolHandle"/> from an Eisho <see cref="TableId"/> and 0-based row index.</summary>
    public SymbolHandle MakeHandle(TableId table, int row) => new(MetaToken.Make(table, (uint)row), ProjectId);

    /// <summary>Constructs a project-qualified <see cref="SymbolHandle"/> from a <see cref="SymbolKind"/> and signed row index.</summary>
    public SymbolHandle MakeHandle(SymbolKind kind, int id) => new(kind, id, ProjectId);

    /// <summary>Creates a new <see cref="Scope"/> with the specified parent and tracks it in <see cref="Scopes"/>.</summary>
    public Scope CreateScope(Scope? parent)
    {
        var scope = new Scope(parent);
        Scopes.Add(scope);

        return scope;
    }

    private SymbolHandle AllocateHandle(bool isSink, TableId table, int count) =>
        isSink ? MakeHandle(GetKindForTable(table), sinkID--) : MakeHandle(table, count);

    private SymbolHandle AllocateSyntheticHandle(bool isSink, SymbolKind kind, int count) =>
        isSink ? MakeHandle(kind, sinkID--) : MakeHandle(kind, count);

    private static SymbolKind GetKindForTable(TableId table) => table switch
    {
        TableId.AliasDef => SymbolKind.Alias,
        TableId.Namespace => SymbolKind.Namespace,
        TableId.AttrDef => SymbolKind.Attribute,
        TableId.TypeDef => SymbolKind.Type,
        TableId.FuncDef => SymbolKind.Function,
        TableId.PropertyDef => SymbolKind.Property,
        TableId.ParamDef => SymbolKind.Parameter,
        TableId.GenericParamDef => SymbolKind.GenericParameter,
        TableId.FieldDef => SymbolKind.Field,
        TableId.GlobalDef => SymbolKind.GlobalVariable,
        TableId.ConstDef => SymbolKind.Constant,
        TableId.VariantDef => SymbolKind.EnumVariant,
        TableId.ExtensionDef => SymbolKind.Extension,
        TableId.ModuleRef => SymbolKind.Module,
        _ => SymbolKind.Alias
    };

    /// <summary>Creates and registers a top-level <see cref="TypeSymbol"/>, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public TypeSymbol CreateTypeSymbol(Scope enclosingScope, SymbolPart name, TypeKind typeKind, NamespaceTrieNode? containingNamespace, TypeDeclaration? syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateHandle(isSink, TableId.TypeDef, TypeSymbols.Count);
        TypeSymbol symbol;

        if (typeKind is TypeKind.Struct or TypeKind.Class or TypeKind.Trait)
            symbol = new ProductTypeSymbol(enclosingScope, name, typeKind, containingNamespace, syntax);
        else
            symbol = new SumTypeSymbol(enclosingScope, name, typeKind, containingNamespace, syntax);

        TrackSymbol(symbol);
        if (isSink)
        {
            SinkSymbols.TypeSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            TypeSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol, containingNamespace);
        return symbol;
    }

    /// <summary>Creates and registers a nested member <see cref="TypeSymbol"/> inside <paramref name="parent"/>, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public TypeSymbol CreateMemberTypeSymbol(Scope enclosingScope, SymbolPart name, TypeKind typeKind, SymbolHandle? parent, TypeDeclaration? syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateHandle(isSink, TableId.TypeDef, TypeSymbols.Count);
        TypeSymbol symbol;

        if (typeKind is TypeKind.Struct or TypeKind.Class or TypeKind.Trait)
            symbol = new ProductTypeSymbol(enclosingScope, name, typeKind, parent, isLocal: false, syntax);
        else
            symbol = new SumTypeSymbol(enclosingScope, name, typeKind, parent, isLocal: false, syntax);

        TrackSymbol(symbol);
        if (isSink)
        {
            SinkSymbols.TypeSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            TypeSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol);
        return symbol;
    }

    /// <summary>Creates and registers a local <see cref="TypeSymbol"/> scoped to a local block or function, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public TypeSymbol CreateLocalTypeSymbol(Scope enclosingScope, SymbolPart name, TypeKind typeKind, SymbolHandle? parent, TypeDeclaration? syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateHandle(isSink, TableId.TypeDef, TypeSymbols.Count);
        TypeSymbol symbol;

        if (typeKind is TypeKind.Struct or TypeKind.Class or TypeKind.Trait)
            symbol = new ProductTypeSymbol(enclosingScope, name, typeKind, parent, isLocal: true, syntax);
        else
            symbol = new SumTypeSymbol(enclosingScope, name, typeKind, parent, isLocal: true, syntax);

        TrackSymbol(symbol);
        if (isSink)
        {
            SinkSymbols.TypeSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            TypeSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol);
        return symbol;
    }

    /// <summary>Creates and registers a top-level <see cref="AttributeSymbol"/>, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public AttributeSymbol CreateAttributeSymbol(Scope enclosingScope, SymbolPart name, NamespaceTrieNode? containingNamespace, AttributeSignature? syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateHandle(isSink, TableId.AttrDef, AttributeSymbols.Count);
        var symbol = TrackSymbol(new AttributeSymbol(name, enclosingScope, containingNamespace, syntax));

        if (isSink)
        {
            SinkSymbols.AttributeSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            AttributeSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol, containingNamespace);
        return symbol;
    }

    /// <summary>Creates and registers a nested member <see cref="AttributeSymbol"/> inside <paramref name="parent"/>, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public AttributeSymbol CreateMemberAttributeSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? parent, AttributeSignature? syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateHandle(isSink, TableId.AttrDef, AttributeSymbols.Count);
        var symbol = TrackSymbol(new AttributeSymbol(name, enclosingScope, parent, isLocal: false, syntax));

        if (isSink)
        {
            SinkSymbols.AttributeSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            AttributeSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol);
        return symbol;
    }

    /// <summary>Creates and registers a local <see cref="AttributeSymbol"/> in a local scope, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public AttributeSymbol CreateLocalAttributeSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? parent, AttributeSignature? syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateHandle(isSink, TableId.AttrDef, AttributeSymbols.Count);
        var symbol = TrackSymbol(new AttributeSymbol(name, enclosingScope, parent, isLocal: true, syntax));

        if (isSink)
        {
            SinkSymbols.AttributeSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            AttributeSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol);
        return symbol;
    }

    /// <summary>Creates and registers a top-level <see cref="FunctionSymbol"/>, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public FunctionSymbol CreateFunctionSymbol(Scope enclosingScope, SymbolPart name, NamespaceTrieNode? containingNamespace, FunctionDeclaration? syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateHandle(isSink, TableId.FuncDef, FunctionSymbols.Count);
        var symbol = TrackSymbol(new FunctionSymbol(enclosingScope, name, containingNamespace, syntax));

        if (isSink)
        {
            SinkSymbols.FunctionSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            FunctionSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol, containingNamespace);
        return symbol;
    }

    /// <summary>Creates and registers a member method <see cref="FunctionSymbol"/> owned by <paramref name="parent"/>, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public FunctionSymbol CreateMemberMethodSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? parent, FunctionDeclaration? syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateHandle(isSink, TableId.FuncDef, FunctionSymbols.Count);
        var symbol = TrackSymbol(new FunctionSymbol(enclosingScope, name, parent, isLocal: false, syntax));

        if (isSink)
        {
            SinkSymbols.FunctionSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            FunctionSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol);
        return symbol;
    }

    /// <summary>Creates and registers a local <see cref="FunctionSymbol"/> in a local scope, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public FunctionSymbol CreateLocalFunctionSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? parent, FunctionDeclaration? syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateHandle(isSink, TableId.FuncDef, FunctionSymbols.Count);
        var symbol = TrackSymbol(new FunctionSymbol(enclosingScope, name, parent, isLocal: true, syntax));

        if (isSink)
        {
            SinkSymbols.FunctionSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            FunctionSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol);
        return symbol;
    }

    /// <summary>Creates and registers a top-level <see cref="GlobalVariableSymbol"/>, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public GlobalVariableSymbol CreateGlobalVariableSymbol(Scope enclosingScope, SymbolPart name, NamespaceTrieNode? containingNamespace, VariableDeclaration? syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateHandle(isSink, TableId.GlobalDef, GlobalVariableSymbols.Count);
        var symbol = TrackSymbol(new GlobalVariableSymbol(enclosingScope, name, containingNamespace, syntax));

        if (isSink)
        {
            SinkSymbols.GlobalVariableSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            GlobalVariableSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol, containingNamespace);
        return symbol;
    }

    /// <summary>Creates and registers a top-level <see cref="ConstantSymbol"/>, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public ConstantSymbol CreateConstantSymbol(Scope enclosingScope, SymbolPart name, NamespaceTrieNode? containingNamespace, ConstantDeclaration? syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateHandle(isSink, TableId.ConstDef, ConstantSymbols.Count);
        var symbol = TrackSymbol(new ConstantSymbol(enclosingScope, name, containingNamespace, syntax));

        if (isSink)
        {
            SinkSymbols.ConstantSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            ConstantSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol, containingNamespace);
        return symbol;
    }

    /// <summary>Creates and registers a <see cref="FieldSymbol"/> owned by <paramref name="parent"/>, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public FieldSymbol CreateFieldSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? parent, VariableDeclaration? syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateHandle(isSink, TableId.FieldDef, FieldSymbols.Count);
        var symbol = TrackSymbol(new FieldSymbol(enclosingScope, name, parent, syntax));

        if (isSink)
        {
            SinkSymbols.FieldSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
        {
            FieldSymbols.Add(symbol);
        }

        Register(enclosingScope, handle, symbol);
        return symbol;
    }

    /// <summary>Creates and registers a <see cref="ParameterSymbol"/> owned by <paramref name="containingSymbol"/>, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public ParameterSymbol CreateParameterSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? containingSymbol, Parameter? syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateHandle(isSink, TableId.ParamDef, ParameterSymbols.Count);
        var symbol = TrackSymbol(new ParameterSymbol(enclosingScope, name, containingSymbol, syntax));

        if (isSink)
        {
            SinkSymbols.ParameterSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            ParameterSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol);
        return symbol;
    }

    /// <summary>
    /// Creates and registers a <see cref="LocalVariableSymbol"/>, assigning a per-callable local ID
    /// when <paramref name="parent"/> is a valid function or proc-macro, or a standalone/sink ID otherwise.
    /// </summary>
    public LocalVariableSymbol CreateLocalVariableSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? parent, VariableDeclaration? syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        if (isSink)
        {
            handle = MakeHandle(SymbolKind.Variable, sinkID--);
            var sinkSym = TrackSymbol(new LocalVariableSymbol(enclosingScope, name, parent, syntax));
            sinkLocalVariables.Add(sinkSym);
            sinkSymbolsByHandle[handle] = sinkSym;

            if (name.Text != "_")
            {
                if (parent is { Kind: SymbolKind.Function })
                {
                    var func = GetFunctionSymbol(parent.Value);
                    func?.LocalVariables.Add(sinkSym);
                }
                else if (parent is { Kind: SymbolKind.ProcMacro })
                {
                    var pm = GetProcMacroSymbol(parent.Value);
                    pm?.LocalVariables.Add(sinkSym);
                }
            }

            Register(enclosingScope, handle, sinkSym);
            return sinkSym;
        }

        if (parent is { Table: TableId.FuncDef } funcH && (uint)funcH.RowIndex < (uint)FunctionSymbols.Count)
        {
            var func = FunctionSymbols[funcH.RowIndex];
            handle = MakeHandle(SymbolKind.Variable, func.LocalVariables.Count);
            var symbol = TrackSymbol(new LocalVariableSymbol(enclosingScope, name, parent, syntax));
            func.LocalVariables.Add(symbol);
            Register(enclosingScope, handle, symbol);
            return symbol;
        }
        else if (parent is { Kind: SymbolKind.ProcMacro } pmH && !pmH.IsSink && (uint)pmH.RowIndex < (uint)ProcMacroSymbols.Count)
        {
            var pm = ProcMacroSymbols[pmH.RowIndex];
            handle = MakeHandle(SymbolKind.Variable, pm.LocalVariables.Count);
            var symbol = TrackSymbol(new LocalVariableSymbol(enclosingScope, name, parent, syntax));
            pm.LocalVariables.Add(symbol);
            Register(enclosingScope, handle, symbol);
            return symbol;
        }
        else if (parent is { Table: TableId.PropertyDef } propH && (uint)propH.RowIndex < (uint)PropertySymbols.Count)
        {
            var prop = PropertySymbols[propH.RowIndex];
            handle = SymbolHandle.MakeStandaloneVariable(standaloneLocalVariables.Count, ProjectId);
            var symbol = TrackSymbol(new LocalVariableSymbol(enclosingScope, name, parent, syntax));
            standaloneLocalVariables.Add(symbol);

            bool isSetterLocal = false;
            if (prop.Syntax?.Body?.Accessors is { Count: > 0 } accs)
            {
                foreach (var acc in accs)
                {
                    if (ResolveSyntaxScope(acc.Body) is not { } accScope)
                        continue;
                    for (var cur = enclosingScope; cur is not null; cur = cur.Parent)
                    {
                        if (ReferenceEquals(cur, accScope))
                        {
                            isSetterLocal = acc.Kind == PropertyAccessorKind.Set;
                            goto FoundAccessor;
                        }
                    }
                }
            }
        FoundAccessor:
            if (isSetterLocal)
                prop.SetterLocalVariables.Add(handle);
            else
                prop.GetterLocalVariables.Add(handle);

            Register(enclosingScope, handle, symbol);
            return symbol;
        }
        else
        {
            handle = SymbolHandle.MakeStandaloneVariable(standaloneLocalVariables.Count, ProjectId);
            var symbol = TrackSymbol(new LocalVariableSymbol(enclosingScope, name, parent, syntax));
            standaloneLocalVariables.Add(symbol);
            Register(enclosingScope, handle, symbol);
            return symbol;
        }
    }

    /// <summary>Creates and registers a <see cref="PropertySymbol"/> owned by <paramref name="parent"/>, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public PropertySymbol CreatePropertySymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? parent, bool hasBacking, MemberPropertyDeclaration? syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateHandle(isSink, TableId.PropertyDef, PropertySymbols.Count);
        var symbol = TrackSymbol(new PropertySymbol(enclosingScope, name, parent, hasBacking, syntax));

        if (isSink)
        {
            SinkSymbols.PropertySymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            PropertySymbols.Add(symbol);

        Register(enclosingScope, handle, symbol);
        return symbol;
    }

    /// <summary>Creates and registers a <see cref="GenericParameterSymbol"/> on <paramref name="genericSymbol"/>, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public GenericParameterSymbol CreateGenericParameterSymbol(Scope enclosingScope, SymbolPart name, Symbol genericSymbol, GenericParameterKind parameterKind, bool isVariadic, out SymbolHandle handle, GenericParameterSyntax? syntax = null)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateHandle(isSink, TableId.GenericParamDef, GenericParameterSymbols.Count);
        var symbol = TrackSymbol(new GenericParameterSymbol(enclosingScope, name, genericSymbol, parameterKind, isVariadic, syntax));

        if (isSink)
        {
            SinkSymbols.GenericParameterSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            GenericParameterSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol);
        return symbol;
    }

    /// <summary>Creates and registers a <see cref="LabelSymbol"/> in <paramref name="enclosingScope"/>, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public LabelSymbol CreateLabelSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? containingFunction, SyntaxNode? syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateSyntheticHandle(isSink, SymbolKind.Label, LabelSymbols.Count);
        var symbol = TrackSymbol(new LabelSymbol(enclosingScope, name, containingFunction, syntax));

        if (isSink)
        {
            SinkSymbols.LabelSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            LabelSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol);
        return symbol;
    }

    /// <summary>Creates and registers a member or local <see cref="AliasSymbol"/> owned by <paramref name="containingSymbol"/>, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public AliasSymbol CreateAliasSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? containingSymbol, AliasDeclaration? syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateHandle(isSink, TableId.AliasDef, AliasSymbols.Count);
        var symbol = TrackSymbol(new AliasSymbol(enclosingScope, name, containingSymbol, syntax));

        if (isSink)
        {
            SinkSymbols.AliasSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            AliasSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol);
        return symbol;
    }

    /// <summary>Creates and registers a namespace-scoped <see cref="AliasSymbol"/>, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public AliasSymbol CreateAliasSymbol(Scope enclosingScope, SymbolPart name, NamespaceTrieNode? containingNamespace, AliasDeclaration? syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateHandle(isSink, TableId.AliasDef, AliasSymbols.Count);
        var symbol = TrackSymbol(new AliasSymbol(enclosingScope, name, containingNamespace, syntax));

        if (isSink)
        {
            SinkSymbols.AliasSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            AliasSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol, containingNamespace);
        return symbol;
    }

    /// <summary>Creates and registers a member or local <see cref="MacroSymbol"/> owned by <paramref name="containingSymbol"/>, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public MacroSymbol CreateMacroSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? containingSymbol, MacroDeclaration syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateSyntheticHandle(isSink, SymbolKind.Macro, MacroSymbols.Count);
        var symbol = TrackSymbol(new MacroSymbol(enclosingScope, name, containingSymbol, syntax));

        if (isSink)
        {
            SinkSymbols.MacroSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            MacroSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol);
        return symbol;
    }

    /// <summary>Creates and registers a namespace-scoped <see cref="MacroSymbol"/>, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public MacroSymbol CreateMacroSymbol(Scope enclosingScope, SymbolPart name, NamespaceTrieNode? containingNamespace, MacroDeclaration syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateSyntheticHandle(isSink, SymbolKind.Macro, MacroSymbols.Count);
        var symbol = TrackSymbol(new MacroSymbol(enclosingScope, name, containingNamespace, syntax));

        if (isSink)
        {
            SinkSymbols.MacroSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            MacroSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol, containingNamespace);
        return symbol;
    }

    /// <summary>Creates and registers a member or local <see cref="ProcMacroSymbol"/> owned by <paramref name="containingSymbol"/>, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public ProcMacroSymbol CreateProcMacroSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? containingSymbol, ProcMacroDeclaration syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateSyntheticHandle(isSink, SymbolKind.ProcMacro, ProcMacroSymbols.Count);
        var symbol = TrackSymbol(new ProcMacroSymbol(enclosingScope, name, containingSymbol, syntax));

        if (isSink)
        {
            SinkSymbols.ProcMacroSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            ProcMacroSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol);
        return symbol;
    }

    /// <summary>Creates and registers a namespace-scoped <see cref="ProcMacroSymbol"/>, routing sink declarations to <see cref="SinkSymbols"/>.</summary>
    public ProcMacroSymbol CreateProcMacroSymbol(Scope enclosingScope, SymbolPart name, NamespaceTrieNode? containingNamespace, ProcMacroDeclaration syntax, out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateSyntheticHandle(isSink, SymbolKind.ProcMacro, ProcMacroSymbols.Count);
        var symbol = TrackSymbol(new ProcMacroSymbol(enclosingScope, name, containingNamespace, syntax));

        if (isSink)
        {
            SinkSymbols.ProcMacroSymbols.Add(symbol);
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            ProcMacroSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol, containingNamespace);
        return symbol;
    }

    private Symbol? GetSyntheticSymbol(SymbolHandle handle)
    {
        if (handle.IsSink)
            return sinkSymbolsByHandle.TryGetValue(handle, out var sink) ? sink : null;

        int row = handle.RowIndex;
        return handle.Kind switch
        {
            SymbolKind.UnionVariant => (uint)row < (uint)UnionVariantSymbols.Count ? UnionVariantSymbols[row] : null,
            SymbolKind.ProcMacro => (uint)row < (uint)ProcMacroSymbols.Count ? ProcMacroSymbols[row] : null,
            SymbolKind.Macro => (uint)row < (uint)MacroSymbols.Count ? MacroSymbols[row] : null,
            SymbolKind.Label => (uint)row < (uint)LabelSymbols.Count ? LabelSymbols[row] : null,
            SymbolKind.Variable => handle.IsStandaloneVariable && (uint)row < (uint)standaloneLocalVariables.Count ? standaloneLocalVariables[row] : null,
            _ => sinkSymbolsByHandle.TryGetValue(handle, out var s) ? s : null
        };
    }

    /// <summary>Resolves a <see cref="ProcMacroSymbol"/> by <paramref name="handle"/> in the current context (including sink symbols).</summary>
    public ProcMacroSymbol? GetProcMacroSymbol(SymbolHandle handle)
    {
        if (handle.Kind != SymbolKind.ProcMacro)
            return null;

        if (handle.IsSink)
            return sinkSymbolsByHandle.TryGetValue(handle, out var sink) ? sink as ProcMacroSymbol : null;

        int row = handle.RowIndex;
        return (uint)row < (uint)ProcMacroSymbols.Count ? ProcMacroSymbols[row] : null;
    }

    /// <summary>Creates and registers an <see cref="EnumVariantSymbol"/> belonging to <paramref name="containingType"/>, routing sink declarations to <c>sinkSymbolsByHandle</c>.</summary>
    public EnumVariantSymbol CreateEnumVariantSymbol(
        Scope enclosingScope,
        SymbolPart name,
        EnumVariantKind variantKind,
        SymbolHandle containingType,
        EnumVariant? syntax,
        out SymbolHandle handle,
        Expression? explicitValue = null)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateHandle(isSink, TableId.VariantDef, EnumVariantSymbols.Count);
        var symbol = TrackSymbol(new EnumVariantSymbol(enclosingScope, name, variantKind, containingType, syntax, explicitValue));

        if (isSink)
        {
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            EnumVariantSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol);
        return symbol;
    }

    /// <summary>Creates and registers a <see cref="UnionVariantSymbol"/> belonging to <paramref name="containingType"/>.</summary>
    public UnionVariantSymbol CreateUnionVariantSymbol(
        Scope enclosingScope,
        SymbolPart name,
        int variantIndex,
        SymbolHandle containingType,
        UnionVariantDeclaration? syntax,
        out SymbolHandle handle)
    {
        bool isSink = name.IsWildcard || enclosingScope.IsSink;
        handle = AllocateSyntheticHandle(isSink, SymbolKind.UnionVariant, UnionVariantSymbols.Count);
        var symbol = TrackSymbol(new UnionVariantSymbol(enclosingScope, name, variantIndex, containingType, syntax));

        if (isSink)
        {
            sinkSymbolsByHandle[handle] = symbol;
        }
        else
            UnionVariantSymbols.Add(symbol);

        Register(enclosingScope, handle, symbol);
        return symbol;
    }

    /// <summary>Creates and registers an <see cref="ExtensionSymbol"/> with its dedicated <paramref name="extensionScope"/>.</summary>
    public ExtensionSymbol CreateExtensionSymbol(Scope enclosingScope, Scope extensionScope, SymbolPart name, TypeSyntax targetTypeSyntax, ExtensionDeclaration? syntax, out SymbolHandle handle)
    {
        handle = MakeHandle(TableId.ExtensionDef, ExtensionSymbols.Count);
        var symbol = new ExtensionSymbol(enclosingScope, extensionScope, name, targetTypeSyntax, syntax);
        TrackSymbol(symbol);
        ExtensionSymbols.Add(symbol);
        Register(enclosingScope, handle, symbol);
        return symbol;
    }

    /// <summary>Resolves a <see cref="FunctionSymbol"/> by <paramref name="handle"/> in O(1) via <see cref="TableId.FuncDef"/>.</summary>
    public FunctionSymbol? GetFunctionSymbol(SymbolHandle handle) =>
        GetSymbolFast(handle, TableId.FuncDef) as FunctionSymbol;

    /// <summary>Resolves a <see cref="TypeSymbol"/> by <paramref name="handle"/> in O(1) via <see cref="TableId.TypeDef"/>.</summary>
    public TypeSymbol? GetTypeSymbol(SymbolHandle handle) =>
        GetSymbolFast(handle, TableId.TypeDef) as TypeSymbol;

    /// <summary>Resolves an <see cref="AliasSymbol"/> by <paramref name="handle"/> in O(1) via <see cref="TableId.AliasDef"/>.</summary>
    public AliasSymbol? GetAliasSymbol(SymbolHandle handle) =>
        GetSymbolFast(handle, TableId.AliasDef) as AliasSymbol;

    /// <summary>Resolves a <see cref="GenericParameterSymbol"/> by <paramref name="handle"/> in O(1) via <see cref="TableId.GenericParamDef"/>.</summary>
    public GenericParameterSymbol? GetGenericParameterSymbol(SymbolHandle handle) =>
        GetSymbolFast(handle, TableId.GenericParamDef) as GenericParameterSymbol;

    /// <summary>Resolves a <see cref="ParameterSymbol"/> by <paramref name="handle"/> in O(1) via <see cref="TableId.ParamDef"/>.</summary>
    public ParameterSymbol? GetParameterSymbol(SymbolHandle handle) =>
        GetSymbolFast(handle, TableId.ParamDef) as ParameterSymbol;

    /// <summary>Resolves an <see cref="AttributeSymbol"/> by <paramref name="handle"/> in O(1) via <see cref="TableId.AttrDef"/>.</summary>
    public AttributeSymbol? GetAttributeSymbol(SymbolHandle handle) =>
        GetSymbolFast(handle, TableId.AttrDef) as AttributeSymbol;

    /// <summary>Resolves a <see cref="FieldSymbol"/> by <paramref name="handle"/> in O(1) via <see cref="TableId.FieldDef"/>.</summary>
    public FieldSymbol? GetFieldSymbol(SymbolHandle handle) =>
        GetSymbolFast(handle, TableId.FieldDef) as FieldSymbol;

    /// <summary>Resolves an <see cref="ExtensionSymbol"/> by <paramref name="handle"/> in O(1) via <see cref="TableId.ExtensionDef"/>.</summary>
    public ExtensionSymbol? GetExtensionSymbol(SymbolHandle handle) =>
        GetSymbolFast(handle, TableId.ExtensionDef) as ExtensionSymbol;

    /// <summary>Resolves a <see cref="PropertySymbol"/> by <paramref name="handle"/> in O(1) via <see cref="TableId.PropertyDef"/>.</summary>
    public PropertySymbol? GetPropertySymbol(SymbolHandle handle) =>
        GetSymbolFast(handle, TableId.PropertyDef) as PropertySymbol;

    /// <summary>Resolves an <see cref="EnumVariantSymbol"/> by <paramref name="handle"/> in O(1) via <see cref="TableId.VariantDef"/>.</summary>
    public EnumVariantSymbol? GetEnumVariantSymbol(SymbolHandle handle) =>
        GetSymbolFast(handle, TableId.VariantDef) as EnumVariantSymbol;

    /// <summary>Resolves a <see cref="UnionVariantSymbol"/> by <paramref name="handle"/> in O(1).</summary>
    public UnionVariantSymbol? GetUnionVariantSymbol(SymbolHandle handle) =>
        handle.Kind == SymbolKind.UnionVariant ? GetSymbolCore(handle, searchReferences: true) as UnionVariantSymbol : null;

    /// <summary>Resolves a <see cref="GlobalVariableSymbol"/> by <paramref name="handle"/> in O(1) via <see cref="TableId.GlobalDef"/>.</summary>
    public GlobalVariableSymbol? GetGlobalVariableSymbol(SymbolHandle handle) =>
        GetSymbolFast(handle, TableId.GlobalDef) as GlobalVariableSymbol;

    /// <summary>Resolves a <see cref="ConstantSymbol"/> by <paramref name="handle"/> in O(1) via <see cref="TableId.ConstDef"/>.</summary>
    public ConstantSymbol? GetConstantSymbol(SymbolHandle handle) =>
        GetSymbolFast(handle, TableId.ConstDef) as ConstantSymbol;

    private Symbol? GetSymbolFast(SymbolHandle handle, TableId expectedTable)
    {
        if (handle.Table != expectedTable && !handle.IsSink)
            return null;
        return GetSymbolCore(handle, searchReferences: true);
    }

    /// <summary>Resolves any <see cref="Symbol"/> by <paramref name="handle"/>, dispatching directly on <see cref="SymbolHandle.Table"/>.</summary>
    public Symbol? GetSymbol(SymbolHandle handle) => GetSymbolCore(handle, searchReferences: true);
    private Symbol? GetSymbolCore(SymbolHandle handle, bool searchReferences)
    {
        if (handle.ProjectId != 0 && handle.ProjectId != ProjectId)
        {
            if (TryGetReferencedContext(handle.ProjectId, out var refContext))
                return refContext.GetSymbolCore(handle, searchReferences: false);

            return null;
        }

        uint row = handle.Token.Row;
        Symbol? sym = handle.Table switch
        {
            TableId.TypeDef => row < (uint)TypeSymbols.Count ? TypeSymbols[(int)row] : null,
            TableId.FuncDef => row < (uint)FunctionSymbols.Count ? FunctionSymbols[(int)row] : null,
            TableId.GlobalDef => row < (uint)GlobalVariableSymbols.Count ? GlobalVariableSymbols[(int)row] : null,
            TableId.ConstDef => row < (uint)ConstantSymbols.Count ? ConstantSymbols[(int)row] : null,
            TableId.FieldDef => row < (uint)FieldSymbols.Count ? FieldSymbols[(int)row] : null,
            TableId.PropertyDef => row < (uint)PropertySymbols.Count ? PropertySymbols[(int)row] : null,
            TableId.AliasDef => row < (uint)AliasSymbols.Count ? AliasSymbols[(int)row] : null,
            TableId.GenericParamDef => row < (uint)GenericParameterSymbols.Count ? GenericParameterSymbols[(int)row] : null,
            TableId.ParamDef => row < (uint)ParameterSymbols.Count ? ParameterSymbols[(int)row] : null,
            TableId.AttrDef => row < (uint)AttributeSymbols.Count ? AttributeSymbols[(int)row] : null,
            TableId.VariantDef => row < (uint)EnumVariantSymbols.Count ? EnumVariantSymbols[(int)row] : null,
            TableId.ExtensionDef => row < (uint)ExtensionSymbols.Count ? ExtensionSymbols[(int)row] : null,
            TableId.RuntimeSynthetic => GetSyntheticSymbol(handle),
            _ => sinkSymbolsByHandle.TryGetValue(handle, out var s) ? s : null
        };

        if (sym is not null)
            return sym;

        if (handle.ProjectId == 0 && searchReferences)
        {
            for (int i = 0; i < allReferencedProjects.Count; i++)
            {
                if (allReferencedProjects[i].GetSymbolCore(handle, searchReferences: false) is { } refSym)
                    return refSym;
            }
        }

        return null;
    }

    /// <summary> Tests whether a symbol was declared in the current compilation context rather than imported from a referenced project. </summary>
    public bool IsDeclaredInCurrentProject(SymbolHandle handle) =>
        handle.ProjectId == 0 || handle.ProjectId == ProjectId;

    /// <summary>Binds <paramref name="child"/> as the child scope owned by <paramref name="owner"/> inside <paramref name="parent"/>.</summary>
    public static void BindChildScope(Scope parent, SymbolHandle owner, Scope child)
    {
        parent.ChildScopes[owner] = child;
        child.OwnerSymbol = owner;
    }

    /// <summary>Associates <paramref name="scope"/> with <paramref name="syntax"/> in <see cref="SyntaxScopes"/>.</summary>
    public void RegisterSyntaxScope(SyntaxNode syntax, Scope scope) => SyntaxScopes[syntax] = scope;

    /// <summary>Returns the <see cref="Scope"/> registered for <paramref name="syntax"/>, or <c>null</c> if none exists.</summary>
    public Scope? ResolveSyntaxScope(SyntaxNode syntax) => SyntaxScopes.TryGetValue(syntax, out var scope) ? scope : null;

    /// <summary>Returns the <see cref="Scope"/> registered for <paramref name="syntax"/>, or <paramref name="fallback"/> if none exists.</summary>
    public Scope GetSyntaxScope(SyntaxNode syntax, Scope fallback) => SyntaxScopes.TryGetValue(syntax, out var scope) ? scope : fallback;

    /// <summary>
    /// Gets the underlying type <see cref="SymbolHandle"/> (global or nested) referenced by a <see cref="TypeRef"/>,
    /// unwrapping any aliases transitively. Returns <c>null</c> if unresolved or not a type.
    /// </summary>
    public SymbolHandle? GetType(TypeRef typeRef)
    {
        if (typeRef.Kind == TypeRefKind.Untagged && typeRef.SpecialType is UntaggedSemanticType untagged)
            return GetType(untagged.InnerType);

        if (typeRef.Kind == TypeRefKind.Function)
        {
            string intrinsicName = typeRef.SpecialType is FunctionSemanticType { IsMethod: true }
                ? KnownIntrinsics.Method
                : KnownIntrinsics.Function;
            return DiscoveredIntrinsics.TryGet(intrinsicName, out var fnH) ? fnH : null;
        }

        if (typeRef.SpecialType is ArraySemanticType && typeRef.Handle is null)
            return DiscoveredIntrinsics.TryGet(KnownIntrinsics.Array, out var arrH) ? arrH : null;

        if (typeRef.SpecialType is SliceSemanticType && typeRef.Handle is null)
            return DiscoveredIntrinsics.TryGet(KnownIntrinsics.Slice, out var sliceH) ? sliceH : null;

        if (!typeRef.IsResolved || typeRef.Handle is not { } handle)
            return null;

        if (handle.Kind == SymbolKind.Type)
            return GetTypeSymbol(handle) is not null ? handle : null;
        if (handle.Kind != SymbolKind.Alias)
            return null;

        var current = handle;
        HashSet<SymbolHandle>? visited = null;
        int hops = 0;

        while (true)
        {
            switch (current.Kind)
            {
                case SymbolKind.Type when GetTypeSymbol(current) is not null:
                    return current;

                case SymbolKind.Alias:
                    var alias = GetAliasSymbol(current);
                    if (alias is null || !alias.Target.IsResolved || alias.Target.Handle is not { } target)
                        return null;

                    if (target == current || target == handle)
                        return null;

                    if (hops >= 2)
                    {
                        visited ??= [handle];
                        if (!visited.Add(current))
                            return null;
                    }
                    hops++;
                    current = target;
                    break;

                default:
                    return null;
            }
        }
    }

    /// <summary>
    /// Unwraps any aliases transitively, returning the underlying <see cref="TypeRef"/>.
    /// </summary>
    public TypeRef UnwrapAlias(TypeRef typeRef)
    {
        if (typeRef.Kind == TypeRefKind.Untagged && typeRef.SpecialType is UntaggedSemanticType untagged)
            return TypeRef.Untagged(UnwrapAlias(untagged.InnerType));

        if (typeRef.Kind != TypeRefKind.Resolved || typeRef.Handle is not { Kind: SymbolKind.Alias } firstHandle)
            return typeRef;

        var current = typeRef;
        HashSet<SymbolHandle>? visited = null;
        int hops = 0;

        while (current.Kind == TypeRefKind.Resolved && current.Handle is { Kind: SymbolKind.Alias } aliasHandle)
        {
            if (hops >= 2)
            {
                visited ??= [firstHandle];
                if (!visited.Add(aliasHandle))
                    break;
            }
            var alias = GetAliasSymbol(aliasHandle);
            if (alias is null || !alias.Target.IsResolved)
                break;
            if (alias.Target.Handle == aliasHandle || (hops > 0 && alias.Target.Handle == firstHandle))
                break;

            hops++;
            current = alias.Target;
        }

        return current;
    }

    /// <summary>
    /// Unwraps any aliases transitively, returning the underlying symbol handle.
    /// </summary>
    public SymbolHandle UnwrapAlias(SymbolHandle handle)
    {
        if (handle.Kind != SymbolKind.Alias)
            return handle;

        var curr = handle;
        HashSet<SymbolHandle>? visited = null;
        int hops = 0;

        while (curr.Kind == SymbolKind.Alias)
        {
            if (hops >= 2)
            {
                visited ??= [handle];
                if (!visited.Add(curr))
                    break;
            }
            var alias = GetAliasSymbol(curr);
            if (alias is null || !alias.Target.IsResolved || alias.Target.Handle is not { } targetH)
                break;
            if (targetH == curr || (hops > 0 && targetH == handle))
                break;

            hops++;
            curr = targetH;
        }
        return curr;
    }

    /// <summary>
    /// Registers <paramref name="handle"/> and <paramref name="symbol"/> in <paramref name="scope"/>, tracks its source-tree ownership,
    /// and indexes it in <paramref name="containingNamespace"/> or <see cref="Scope.SymbolsByName"/> (ignoring <c>_</c> discards).
    /// </summary>
    private void Register(Scope scope, SymbolHandle handle, Symbol symbol, NamespaceTrieNode? containingNamespace = null)
    {
        if (symbol.Name.IsWildcard)
            return;

        string? treePath = CurrentTreeFilePath ?? GetSymbolSourceFilePath(symbol);
        if (treePath != null)
            TrackTreeSymbol(treePath, handle);

        scope.Symbols[handle] = symbol;

        if (containingNamespace != null && containingNamespace != GlobalNamespace)
        {
            containingNamespace.RegisterSymbol(handle, symbol);

            if (symbol is AliasSymbol)
                scope.RegisterSymbolByName(symbol.Name.WithoutSyntaxContext(), new SymbolEntry(handle, symbol));
        }
        else
        {
            scope.RegisterSymbolByName(symbol.Name.WithoutSyntaxContext(), new SymbolEntry(handle, symbol));
        }
    }


    /// <summary>Converts a <see cref="TypeSyntax"/> node into its structured <see cref="SymbolName"/> parts.</summary>
    public static SymbolName GetSymbolName(TypeSyntax typeSyntax)
    {
        var listOfParts = new List<SymbolPart>();

        AddTypeNameParts(typeSyntax, listOfParts);

        SymbolPart[] parts = [.. listOfParts];

        return new SymbolName(parts);
    }

    /// <summary>Returns the owning module name for <paramref name="sym"/> when declared in a referenced project, or <c>null</c> otherwise.</summary>
    private static string? GetModuleNameForSymbol(Symbol sym, ResolutionContext? context)
    {
        if (context is null)
            return null;

        if (sym.ProjectId != 0 && sym.ProjectId != context.ProjectId && context.TryGetReferencedContext(sym.ProjectId, out var owner))
            return string.IsNullOrEmpty(owner.ModuleName) ? null : owner.ModuleName;

        return null;
    }

    /// <summary>Formats <paramref name="memberName"/> with its enclosing namespace path and optional module qualifier.</summary>
    private static string FormatNamespaceQualifiedMember(
        NamespaceTrieNode? containingNamespace,
        string memberName,
        Symbol sym,
        ResolutionContext? context,
        bool includeModule)
    {
        string qualified = memberName;
        if (containingNamespace != null && containingNamespace != context?.GlobalNamespace)
        {
            var ns = GetNamespacePath(containingNamespace, context?.GlobalNamespace);
            if (!string.IsNullOrEmpty(ns))
                qualified = $"{ns}.{memberName}";
        }

        if (includeModule && GetModuleNameForSymbol(sym, context) is { Length: > 0 } modName)
            return $"{modName}::{qualified}";

        return qualified;
    }

    /// <summary>Returns the namespace- (and optionally module-) qualified name of an <see cref="AliasSymbol"/> declaration.</summary>
    public static string GetAliasDeclarationQualifiedName(AliasSymbol alias, ResolutionContext? context, bool includeModule = true) =>
        alias.ContainingSymbol is { } parentH && context?.GetSymbol(parentH) is TypeSymbol
            ? $"{GetQualifiedSymbolName(parentH, context, includeModule)}.{alias.Name.Text}"
            : FormatNamespaceQualifiedMember(alias.ContainingNamespace, alias.Name.Text, alias, context, includeModule);

    /// <summary>Resolves <paramref name="handle"/> in <paramref name="context"/> and returns its qualified display name.</summary>
    public static string GetQualifiedSymbolName(SymbolHandle handle, ResolutionContext? context, bool includeModule = false)
    {
        if (context is null)
            return handle.ToString() ?? string.Empty;

        var sym = (Symbol?)context.GetTypeSymbol(handle) ??
                  (Symbol?)context.GetAliasSymbol(handle) ??
                  (Symbol?)context.GetGenericParameterSymbol(handle) ??
                  context.GetSymbol(handle);

        if (sym is null)
            return handle.ToString() ?? string.Empty;

        return GetQualifiedSymbolName(sym, context, includeModule);
    }

    /// <summary>Extracts the primary declaration <see cref="TextSpan"/> and <see cref="SourceText"/> for <paramref name="sym"/> from its syntax node.</summary>
    internal static (TextSpan? Span, SourceText? Source) GetSymbolDeclarationLocation(Symbol sym) => sym switch
    {
        FunctionSymbol fn => (fn.Syntax?.Signature.Identifier.GetSpan() ?? fn.Syntax?.GetSpan(), fn.Syntax?.GetSource()),
        PropertySymbol p => (p.Syntax?.Identifier.GetSpan() ?? p.Syntax?.GetSpan(), p.Syntax?.GetSource()),
        FieldSymbol f => (f.Syntax?.GetSpan(), f.Syntax?.GetSource()),
        GlobalVariableSymbol g => (g.Syntax?.GetSpan(), g.Syntax?.GetSource()),
        ConstantSymbol c => (c.Syntax?.GetSpan(), c.Syntax?.GetSource()),
        TypeSymbol t => (t.Syntax?.Name.GetSpan() ?? t.Syntax?.GetSpan(), t.Syntax?.GetSource()),
        AliasSymbol al => (al.Syntax?.Name.GetSpan() ?? al.Syntax?.GetSpan(), al.Syntax?.GetSource()),
        _ => (null, null)
    };

    /// <summary>
    /// Builds diagnostic <see cref="AmbiguityCandidate"/> entries for <paramref name="symbols"/> with
    /// module-qualified names, declaration locations, and optional parameter type signatures.
    /// </summary>
    internal static List<AmbiguityCandidate> BuildAmbiguityCandidates(
        ResolutionContext? context,
        IEnumerable<Symbol> symbols,
        bool includeParamSignature = false)
    {
        var list = new List<AmbiguityCandidate>();
        foreach (var sym in symbols)
        {
            string baseName = GetQualifiedSymbolName(sym, context, includeModule: true);
            if (includeParamSignature && context is not null)
            {
                IReadOnlyList<SymbolHandle>? paramHandles = sym switch
                {
                    FunctionSymbol fn => fn.Parameters,
                    _ => null
                };
                if (paramHandles is not null)
                {
                    var paramTypes = new List<string>(paramHandles.Count);
                    foreach (var pH in paramHandles)
                    {
                        if (context.GetParameterSymbol(pH) is { } p)
                            paramTypes.Add(p.Type.ToDisplayString(context));
                    }
                    baseName = $"{baseName}({string.Join(", ", paramTypes)})";
                }
            }
            var (span, source) = GetSymbolDeclarationLocation(sym);
            list.Add(new AmbiguityCandidate(baseName, span, source));
        }
        return list;
    }

    /// <summary>Returns whether all <paramref name="symbols"/> represent partial declarations of the same type or nested type.</summary>
    internal static bool AreSamePartialType(IReadOnlyList<Symbol> symbols)
    {
        if (symbols.Count <= 1)
            return false;

        var first = symbols[0];
        if (first is TypeSymbol firstType)
        {
            if (!firstType.Flags.HasFlag(TypeFlags.Partial))
                return false;

            for (int i = 1; i < symbols.Count; i++)
                if (symbols[i] is not TypeSymbol other || other.Name != firstType.Name || other.ContainingNamespace != firstType.ContainingNamespace || other.Parent != firstType.Parent || !other.Flags.HasFlag(TypeFlags.Partial))
                    return false;

            return true;
        }

        return false;
    }

}
