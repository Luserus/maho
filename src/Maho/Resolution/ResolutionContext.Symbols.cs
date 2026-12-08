using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Maho.Diagnostics;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

internal sealed partial class ResolutionContext
{
    public Scope CreateScope(Scope? parent)
    {
        var scope = new Scope(parent);
        Scopes.Add(scope);

        return scope;
    }

    public TypeSymbol CreateTypeSymbol(Scope enclosingScope, SymbolPart name, TypeKind typeKind, NamespaceTrieNode? containingNamespace, TypeDeclaration? syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : typeID++;
        TypeSymbol symbol;

        if (typeKind is TypeKind.Struct or TypeKind.Class or TypeKind.Interface)
            symbol = new ProductTypeSymbol(id, enclosingScope, name, typeKind, containingNamespace, syntax);
        else
            symbol = new SumTypeSymbol(id, enclosingScope, name, typeKind, containingNamespace, syntax);

        TrackSymbol(symbol);
        if (isSink)
        {
            SinkSymbols.TypeSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            TypeSymbols.Add(symbol);

        Register(enclosingScope, symbol, containingNamespace);
        return symbol;
    }

    public MemberTypeSymbol CreateMemberTypeSymbol(Scope enclosingScope, SymbolPart name, TypeKind typeKind, SymbolHandle? parent, TypeDeclaration? syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : nestedTypeID++;
        MemberTypeSymbol symbol;

        if (typeKind is TypeKind.Struct or TypeKind.Class or TypeKind.Interface)
            symbol = new MemberProductTypeSymbol(id, enclosingScope, name, typeKind, parent, syntax);
        else
            symbol = new MemberSumTypeSymbol(id, enclosingScope, name, typeKind, parent, syntax);

        TrackSymbol(symbol);
        if (isSink)
        {
            SinkSymbols.NestedTypeSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            NestedTypeSymbols.Add(symbol);

        Register(enclosingScope, symbol);
        return symbol;
    }

    public LocalTypeSymbol CreateLocalTypeSymbol(Scope enclosingScope, SymbolPart name, TypeKind typeKind, SymbolHandle? parent, TypeDeclaration? syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : nestedTypeID++;
        LocalTypeSymbol symbol;

        if (typeKind is TypeKind.Struct or TypeKind.Class or TypeKind.Interface)
            symbol = new LocalProductTypeSymbol(id, enclosingScope, name, typeKind, parent, syntax);
        else
            symbol = new LocalSumTypeSymbol(id, enclosingScope, name, typeKind, parent, syntax);

        TrackSymbol(symbol);
        if (isSink)
        {
            SinkSymbols.NestedTypeSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            NestedTypeSymbols.Add(symbol);

        Register(enclosingScope, symbol);
        return symbol;
    }

    public AttributeSymbol CreateAttributeSymbol(Scope enclosingScope, SymbolPart name, NamespaceTrieNode? containingNamespace, AttributeSignature? syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : attributeID++;
        var symbol = TrackSymbol(new AttributeSymbol(id, name, enclosingScope, containingNamespace, syntax));

        if (isSink)
        {
            SinkSymbols.AttributeSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            AttributeSymbols.Add(symbol);

        Register(enclosingScope, symbol, containingNamespace);
        return symbol;
    }

    public MemberAttributeSymbol CreateMemberAttributeSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? parent, AttributeSignature? syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : nestedAttributeID++;
        var symbol = TrackSymbol(new MemberAttributeSymbol(id, name, enclosingScope, parent, syntax));

        if (isSink)
        {
            SinkSymbols.NestedAttributeSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            NestedAttributeSymbols.Add(symbol);

        Register(enclosingScope, symbol);
        return symbol;
    }

    public LocalAttributeSymbol CreateLocalAttributeSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? parent, AttributeSignature? syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : nestedAttributeID++;
        var symbol = TrackSymbol(new LocalAttributeSymbol(id, name, enclosingScope, parent, syntax));

        if (isSink)
        {
            SinkSymbols.NestedAttributeSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            NestedAttributeSymbols.Add(symbol);

        Register(enclosingScope, symbol);
        return symbol;
    }

    public FunctionSymbol CreateFunctionSymbol(Scope enclosingScope, SymbolPart name, NamespaceTrieNode? containingNamespace, FunctionDeclaration? syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : functionID++;
        var symbol = TrackSymbol(new FunctionSymbol(id, enclosingScope, name, containingNamespace, syntax));

        if (isSink)
        {
            SinkSymbols.FunctionSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            FunctionSymbols.Add(symbol);

        Register(enclosingScope, symbol, containingNamespace);
        return symbol;
    }

    public MemberMethodSymbol CreateMemberMethodSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? parent, FunctionDeclaration? syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : methodID++;
        var symbol = TrackSymbol(new MemberMethodSymbol(id, enclosingScope, name, parent, syntax));

        if (isSink)
        {
            SinkSymbols.MethodSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            MethodSymbols.Add(symbol);

        Register(enclosingScope, symbol);
        return symbol;
    }

    public LocalFunctionSymbol CreateLocalFunctionSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? parent, FunctionDeclaration? syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : methodID++;
        var symbol = TrackSymbol(new LocalFunctionSymbol(id, name, enclosingScope, parent, syntax));

        if (isSink)
        {
            SinkSymbols.MethodSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            MethodSymbols.Add(symbol);

        Register(enclosingScope, symbol);
        return symbol;
    }

    public GlobalVariableSymbol CreateGlobalVariableSymbol(Scope enclosingScope, SymbolPart name, NamespaceTrieNode? containingNamespace, VariableDeclaration? syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : globalVariableID++;
        var symbol = TrackSymbol(new GlobalVariableSymbol(id, enclosingScope, name, containingNamespace, syntax));

        if (isSink)
        {
            SinkSymbols.GlobalVariableSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            GlobalVariableSymbols.Add(symbol);

        Register(enclosingScope, symbol, containingNamespace);
        return symbol;
    }

    public ConstantSymbol CreateConstantSymbol(Scope enclosingScope, SymbolPart name, NamespaceTrieNode? containingNamespace, ConstantDeclaration? syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : constantID++;
        var symbol = TrackSymbol(new ConstantSymbol(id, enclosingScope, name, containingNamespace, syntax));

        if (isSink)
        {
            SinkSymbols.ConstantSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            ConstantSymbols.Add(symbol);

        Register(enclosingScope, symbol, containingNamespace);
        return symbol;
    }

    public FieldSymbol CreateFieldSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? parent, VariableDeclaration? syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : fieldID++;
        var symbol = TrackSymbol(new FieldSymbol(id, enclosingScope, name, parent, syntax));

        if (isSink)
        {
            SinkSymbols.FieldSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
        {
            FieldSymbols.Add(symbol);
        }

        Register(enclosingScope, symbol);
        return symbol;
    }

    public ParameterSymbol CreateParameterSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? containingSymbol, Parameter? syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : parameterID++;
        var symbol = TrackSymbol(new ParameterSymbol(id, enclosingScope, name, containingSymbol, syntax));

        if (isSink)
        {
            SinkSymbols.ParameterSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            ParameterSymbols.Add(symbol);

        Register(enclosingScope, symbol);
        return symbol;
    }

    public LocalVariableSymbol CreateLocalVariableSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? parent, VariableDeclaration? syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        if (isSink)
        {
            var sinkSym = TrackSymbol(new LocalVariableSymbol(new SymbolID(sinkID--), enclosingScope, name, parent, syntax));
            sinkLocalVariables.Add(sinkSym);
            sinkSymbolsByHandle[GetHandle(sinkSym)] = sinkSym;

            if (name.Text != "_")
            {
                if (parent is { Kind: SymbolKind.Function })
                {
                    var func = GetFunctionSymbol(parent.Value);
                    func?.LocalVariables.Add(sinkSym);
                }
                else if (parent is { Kind: SymbolKind.Method })
                {
                    var method = GetMethodSymbol(parent.Value);
                    method?.LocalVariables.Add(sinkSym);
                }
                else if (parent is { Kind: SymbolKind.ProcMacro })
                {
                    var pm = GetProcMacroSymbol(parent.Value);
                    pm?.LocalVariables.Add(sinkSym);
                }
            }

            Register(enclosingScope, sinkSym);
            return sinkSym;
        }

        SymbolID id = 0;
        if (parent is { Kind: SymbolKind.Function, ID: var funcId } && (int)funcId >= 0 && (int)funcId < FunctionSymbols.Count)
        {
            var func = FunctionSymbols[funcId];
            id = new SymbolID(func.LocalVariables.Count);
            var symbol = TrackSymbol(new LocalVariableSymbol(id, enclosingScope, name, parent, syntax));
            func.LocalVariables.Add(symbol);
            Register(enclosingScope, symbol);
            return symbol;
        }
        else if (parent is { Kind: SymbolKind.Method, ID: var methodId } && (int)methodId >= 0 && (int)methodId < MethodSymbols.Count)
        {
            var method = MethodSymbols[methodId];
            id = new SymbolID(method.LocalVariables.Count);
            var symbol = TrackSymbol(new LocalVariableSymbol(id, enclosingScope, name, parent, syntax));
            method.LocalVariables.Add(symbol);
            Register(enclosingScope, symbol);
            return symbol;
        }
        else if (parent is { Kind: SymbolKind.ProcMacro, ID: var procMacroId } && (int)procMacroId >= 0 && (int)procMacroId < ProcMacroSymbols.Count)
        {
            var pm = ProcMacroSymbols[procMacroId];
            id = new SymbolID(pm.LocalVariables.Count);
            var symbol = TrackSymbol(new LocalVariableSymbol(id, enclosingScope, name, parent, syntax));
            pm.LocalVariables.Add(symbol);
            Register(enclosingScope, symbol);
            return symbol;
        }
        else
        {
            var symbol = TrackSymbol(new LocalVariableSymbol(id, enclosingScope, name, parent, syntax));
            Register(enclosingScope, symbol);
            return symbol;
        }
    }

    public PropertySymbol CreatePropertySymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? parent, bool hasBacking, MemberPropertyDeclaration? syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : propertyID++;
        var symbol = TrackSymbol(new PropertySymbol(id, enclosingScope, name, parent, hasBacking, syntax));

        if (isSink)
        {
            SinkSymbols.PropertySymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            PropertySymbols.Add(symbol);

        Register(enclosingScope, symbol);
        return symbol;
    }

    public GenericParameterSymbol CreateGenericParameterSymbol(Scope enclosingScope, SymbolPart name, Symbol genericSymbol, GenericParameterKind parameterKind, bool isVariadic, GenericParameterSyntax? syntax = null)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : genericParameterID++;
        var symbol = TrackSymbol(new GenericParameterSymbol(id, enclosingScope, name, genericSymbol, parameterKind, isVariadic, syntax));

        if (isSink)
        {
            SinkSymbols.GenericParameterSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            GenericParameterSymbols.Add(symbol);

        Register(enclosingScope, symbol);
        return symbol;
    }

    public LabelSymbol CreateLabelSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? containingFunction, SyntaxNode? syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : labelID++;
        var symbol = TrackSymbol(new LabelSymbol(id, enclosingScope, name, containingFunction, syntax));

        if (isSink)
        {
            SinkSymbols.LabelSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            LabelSymbols.Add(symbol);

        Register(enclosingScope, symbol);
        return symbol;
    }

    public AliasSymbol CreateAliasSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? containingSymbol, AliasDeclaration? syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : aliasID++;
        var symbol = TrackSymbol(new AliasSymbol(id, enclosingScope, name, containingSymbol, syntax));

        if (isSink)
        {
            SinkSymbols.AliasSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            AliasSymbols.Add(symbol);

        Register(enclosingScope, symbol);
        return symbol;
    }

    public AliasSymbol CreateAliasSymbol(Scope enclosingScope, SymbolPart name, NamespaceTrieNode? containingNamespace, AliasDeclaration? syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : aliasID++;
        var symbol = TrackSymbol(new AliasSymbol(id, enclosingScope, name, containingNamespace, syntax));

        if (isSink)
        {
            SinkSymbols.AliasSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            AliasSymbols.Add(symbol);

        Register(enclosingScope, symbol, containingNamespace);
        return symbol;
    }

    public MacroSymbol CreateMacroSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? containingSymbol, MacroDeclaration syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : macroID++;
        var symbol = TrackSymbol(new MacroSymbol(id, enclosingScope, name, containingSymbol, syntax));

        if (isSink)
        {
            SinkSymbols.MacroSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            MacroSymbols.Add(symbol);

        Register(enclosingScope, symbol);
        return symbol;
    }

    public MacroSymbol CreateMacroSymbol(Scope enclosingScope, SymbolPart name, NamespaceTrieNode? containingNamespace, MacroDeclaration syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : macroID++;
        var symbol = TrackSymbol(new MacroSymbol(id, enclosingScope, name, containingNamespace, syntax));

        if (isSink)
        {
            SinkSymbols.MacroSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            MacroSymbols.Add(symbol);

        Register(enclosingScope, symbol, containingNamespace);
        return symbol;
    }

    public ProcMacroSymbol CreateProcMacroSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? containingSymbol, ProcMacroDeclaration syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : procMacroID++;
        var symbol = TrackSymbol(new ProcMacroSymbol(id, enclosingScope, name, containingSymbol, syntax));

        if (isSink)
        {
            SinkSymbols.ProcMacroSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            ProcMacroSymbols.Add(symbol);

        Register(enclosingScope, symbol);
        return symbol;
    }

    public ProcMacroSymbol CreateProcMacroSymbol(Scope enclosingScope, SymbolPart name, NamespaceTrieNode? containingNamespace, ProcMacroDeclaration syntax)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : procMacroID++;
        var symbol = TrackSymbol(new ProcMacroSymbol(id, enclosingScope, name, containingNamespace, syntax));

        if (isSink)
        {
            SinkSymbols.ProcMacroSymbols.Add(symbol);
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            ProcMacroSymbols.Add(symbol);

        Register(enclosingScope, symbol, containingNamespace);
        return symbol;
    }

    public ProcMacroSymbol? GetProcMacroSymbol(SymbolHandle handle)
    {
        if (handle.Kind != SymbolKind.ProcMacro)
            return null;

        if (handle.ID.Value < 0)
            return sinkSymbolsByHandle.TryGetValue(handle, out var sink) ? sink as ProcMacroSymbol : null;

        return handle.ID.Value < ProcMacroSymbols.Count ? ProcMacroSymbols[handle.ID.Value] : null;
    }

    public EnumVariantSymbol CreateEnumVariantSymbol(
        Scope enclosingScope,
        SymbolPart name,
        EnumVariantKind variantKind,
        SymbolHandle containingType,
        EnumVariant? syntax,
        Expression? explicitValue = null)
    {
        bool isSink = name.Text == "_" || enclosingScope.IsSink;
        SymbolID id = isSink ? new SymbolID(sinkID--) : enumVariantID++;
        var symbol = TrackSymbol(new EnumVariantSymbol(id, enclosingScope, name, variantKind, containingType, syntax, explicitValue));

        if (isSink)
        {
            sinkSymbolsByHandle[GetHandle(symbol)] = symbol;
        }
        else
            EnumVariantSymbols.Add(symbol);

        Register(enclosingScope, symbol);
        return symbol;
    }

    public FunctionSymbol? GetFunctionSymbol(SymbolHandle handle)
    {
        if (handle.Kind != SymbolKind.Function)
            return null;
        if (handle.ProjectId != 0 && handle.ProjectId != ProjectId)
        {
            if (TryGetReferencedContext(handle.ProjectId, out var refContext))
                return refContext.GetFunctionSymbol(handle);
            return null;
        }

        if (handle.ID.Value >= 0 && handle.ID.Value < FunctionSymbols.Count)
            return FunctionSymbols[handle.ID];
        if (sinkSymbolsByHandle.TryGetValue(handle, out var s) && s is FunctionSymbol func)
            return func;

        if (handle.ProjectId == 0)
        {
            foreach (var refProj in ReferencedProjects)
            {
                if (refProj.GetFunctionSymbol(handle) is { } refFn)
                    return refFn;
            }
        }

        return null;
    }

    public MethodSymbol? GetMethodSymbol(SymbolHandle handle)
    {
        if (handle.Kind != SymbolKind.Method)
            return null;
        if (handle.ProjectId != 0 && handle.ProjectId != ProjectId)
        {
            if (TryGetReferencedContext(handle.ProjectId, out var refContext))
                return refContext.GetMethodSymbol(handle);
            return null;
        }

        if (handle.ID.Value >= 0 && handle.ID.Value < MethodSymbols.Count)
            return MethodSymbols[handle.ID];
        if (sinkSymbolsByHandle.TryGetValue(handle, out var s) && s is MethodSymbol method)
            return method;

        if (handle.ProjectId == 0)
        {
            foreach (var refProj in ReferencedProjects)
            {
                if (refProj.GetMethodSymbol(handle) is { } refMethod)
                    return refMethod;
            }
        }

        return null;
    }

    public TypeSymbol? GetTypeSymbol(SymbolHandle handle)
    {
        if (handle.Kind != SymbolKind.Type)
            return null;
        if (handle.ProjectId != 0 && handle.ProjectId != ProjectId)
        {
            if (TryGetReferencedContext(handle.ProjectId, out var refContext))
                return refContext.GetTypeSymbol(handle);
            return null;
        }

        if (handle.ID.Value >= 0 && handle.ID.Value < TypeSymbols.Count)
            return TypeSymbols[handle.ID];
        if (sinkSymbolsByHandle.TryGetValue(handle, out var s) && s is TypeSymbol t)
            return t;

        if (handle.ProjectId == 0)
        {
            foreach (var refProj in ReferencedProjects)
            {
                if (refProj.GetTypeSymbol(handle) is { } refType)
                    return refType;
            }
        }

        return null;
    }

    public NestedTypeSymbol? GetNestedTypeSymbol(SymbolHandle handle)
    {
        if (handle.Kind != SymbolKind.NestedType)
            return null;
        if (handle.ProjectId != 0 && handle.ProjectId != ProjectId)
        {
            if (TryGetReferencedContext(handle.ProjectId, out var refContext))
                return refContext.GetNestedTypeSymbol(handle);
            return null;
        }

        if (handle.ID.Value >= 0 && handle.ID.Value < NestedTypeSymbols.Count)
            return NestedTypeSymbols[handle.ID];
        if (sinkSymbolsByHandle.TryGetValue(handle, out var s) && s is NestedTypeSymbol t)
            return t;

        if (handle.ProjectId == 0)
        {
            foreach (var refProj in ReferencedProjects)
            {
                if (refProj.GetNestedTypeSymbol(handle) is { } refType)
                    return refType;
            }
        }

        return null;
    }

    public AliasSymbol? GetAliasSymbol(SymbolHandle handle)
    {
        if (handle.Kind != SymbolKind.Alias)
            return null;
        if (handle.ProjectId != 0 && handle.ProjectId != ProjectId)
        {
            if (TryGetReferencedContext(handle.ProjectId, out var refContext))
                return refContext.GetAliasSymbol(handle);
            return null;
        }

        if (handle.ID.Value >= 0 && handle.ID.Value < AliasSymbols.Count)
            return AliasSymbols[handle.ID];
        if (sinkSymbolsByHandle.TryGetValue(handle, out var s) && s is AliasSymbol a)
            return a;

        if (handle.ProjectId == 0)
        {
            foreach (var refProj in ReferencedProjects)
            {
                if (refProj.GetAliasSymbol(handle) is { } refAlias)
                    return refAlias;
            }
        }

        return null;
    }

    public GenericParameterSymbol? GetGenericParameterSymbol(SymbolHandle handle)
    {
        if (handle.Kind != SymbolKind.GenericParameter)
            return null;
        if (handle.ProjectId != 0 && handle.ProjectId != ProjectId)
        {
            if (TryGetReferencedContext(handle.ProjectId, out var refContext))
                return refContext.GetGenericParameterSymbol(handle);
            return null;
        }

        if (handle.ID.Value >= 0 && handle.ID.Value < GenericParameterSymbols.Count)
            return GenericParameterSymbols[handle.ID];
        if (sinkSymbolsByHandle.TryGetValue(handle, out var s) && s is GenericParameterSymbol gp)
            return gp;

        if (handle.ProjectId == 0)
        {
            foreach (var refProj in ReferencedProjects)
            {
                if (refProj.GetGenericParameterSymbol(handle) is { } refGp)
                    return refGp;
            }
        }

        return null;
    }

    public ParameterSymbol? GetParameterSymbol(SymbolHandle handle)
    {
        if (handle.Kind != SymbolKind.Parameter)
            return null;
        if (handle.ProjectId != 0 && handle.ProjectId != ProjectId)
        {
            if (TryGetReferencedContext(handle.ProjectId, out var refContext))
                return refContext.GetParameterSymbol(handle);
            return null;
        }

        if (handle.ID.Value >= 0 && handle.ID.Value < ParameterSymbols.Count)
            return ParameterSymbols[handle.ID];
        if (sinkSymbolsByHandle.TryGetValue(handle, out var s) && s is ParameterSymbol p)
            return p;

        if (handle.ProjectId == 0)
        {
            foreach (var refProj in ReferencedProjects)
            {
                if (refProj.GetParameterSymbol(handle) is { } refP)
                    return refP;
            }
        }

        return null;
    }

    public AttributeSymbol? GetAttributeSymbol(SymbolHandle handle)
    {
        if (handle.Kind != SymbolKind.Attribute)
            return null;
        if (handle.ProjectId != 0 && handle.ProjectId != ProjectId)
        {
            if (TryGetReferencedContext(handle.ProjectId, out var refContext))
                return refContext.GetAttributeSymbol(handle);
            return null;
        }

        if (handle.ID.Value >= 0 && handle.ID.Value < AttributeSymbols.Count)
            return AttributeSymbols[handle.ID];
        if (sinkSymbolsByHandle.TryGetValue(handle, out var s) && s is AttributeSymbol a)
            return a;

        if (handle.ProjectId == 0)
        {
            foreach (var refProj in ReferencedProjects)
            {
                if (refProj.GetAttributeSymbol(handle) is { } refAttr)
                    return refAttr;
            }
        }

        return null;
    }

    public NestedAttributeSymbol? GetNestedAttributeSymbol(SymbolHandle handle)
    {
        if (handle.Kind != SymbolKind.NestedAttribute)
            return null;
        if (handle.ProjectId != 0 && handle.ProjectId != ProjectId)
        {
            if (TryGetReferencedContext(handle.ProjectId, out var refContext))
                return refContext.GetNestedAttributeSymbol(handle);
            return null;
        }

        if (handle.ID.Value >= 0 && handle.ID.Value < NestedAttributeSymbols.Count)
            return NestedAttributeSymbols[handle.ID];
        if (sinkSymbolsByHandle.TryGetValue(handle, out var s) && s is NestedAttributeSymbol a)
            return a;

        if (handle.ProjectId == 0)
        {
            foreach (var refProj in ReferencedProjects)
            {
                if (refProj.GetNestedAttributeSymbol(handle) is { } refAttr)
                    return refAttr;
            }
        }

        return null;
    }

    public FieldSymbol? GetFieldSymbol(SymbolHandle handle)
    {
        if (handle.Kind != SymbolKind.Field)
            return null;
        if (handle.ProjectId != 0 && handle.ProjectId != ProjectId)
        {
            if (TryGetReferencedContext(handle.ProjectId, out var refContext))
                return refContext.GetFieldSymbol(handle);
            return null;
        }

        if (handle.ID.Value >= 0 && handle.ID.Value < FieldSymbols.Count)
            return FieldSymbols[handle.ID];
        if (sinkSymbolsByHandle.TryGetValue(handle, out var s) && s is FieldSymbol f)
            return f;

        if (handle.ProjectId == 0)
        {
            foreach (var refProj in ReferencedProjects)
            {
                if (refProj.GetFieldSymbol(handle) is { } refField)
                    return refField;
            }
        }

        return null;
    }

    private int extensionID;

    public ExtensionSymbol CreateExtensionSymbol(Scope enclosingScope, Scope extensionScope, SymbolPart name, TypeSyntax targetTypeSyntax, ExtensionDeclaration? syntax)
    {
        var id = new SymbolID(extensionID++);
        var symbol = new ExtensionSymbol(id, enclosingScope, extensionScope, name, targetTypeSyntax, syntax);
        TrackSymbol(symbol);
        ExtensionSymbols.Add(symbol);
        Register(enclosingScope, symbol);
        return symbol;
    }

    public ExtensionSymbol? GetExtensionSymbol(SymbolHandle handle)
    {
        if (handle.Kind != SymbolKind.Extension)
            return null;
        if (handle.ProjectId != 0 && handle.ProjectId != ProjectId)
        {
            if (TryGetReferencedContext(handle.ProjectId, out var refContext))
                return refContext.GetExtensionSymbol(handle);
            return null;
        }

        if (handle.ID.Value >= 0 && handle.ID.Value < ExtensionSymbols.Count)
            return ExtensionSymbols[handle.ID];
        if (sinkSymbolsByHandle.TryGetValue(handle, out var s) && s is ExtensionSymbol ext)
            return ext;

        if (handle.ProjectId == 0)
        {
            foreach (var refProj in ReferencedProjects)
            {
                if (refProj.GetExtensionSymbol(handle) is { } refSym)
                    return refSym;
            }
        }

        return null;
    }

    public PropertySymbol? GetPropertySymbol(SymbolHandle handle)
    {
        if (handle.Kind != SymbolKind.Property)
            return null;
        if (handle.ProjectId != 0 && handle.ProjectId != ProjectId)
        {
            if (TryGetReferencedContext(handle.ProjectId, out var refContext))
                return refContext.GetPropertySymbol(handle);
            return null;
        }

        if (handle.ID.Value >= 0 && handle.ID.Value < PropertySymbols.Count)
            return PropertySymbols[handle.ID];
        if (sinkSymbolsByHandle.TryGetValue(handle, out var s) && s is PropertySymbol p)
            return p;

        if (handle.ProjectId == 0)
        {
            foreach (var refProj in ReferencedProjects)
            {
                if (refProj.GetPropertySymbol(handle) is { } refProp)
                    return refProp;
            }
        }

        return null;
    }

    public EnumVariantSymbol? GetEnumVariantSymbol(SymbolHandle handle)
    {
        if (handle.Kind != SymbolKind.EnumVariant)
            return null;
        if (handle.ProjectId != 0 && handle.ProjectId != ProjectId)
        {
            if (TryGetReferencedContext(handle.ProjectId, out var refContext))
                return refContext.GetEnumVariantSymbol(handle);
            return null;
        }

        if (handle.ID.Value >= 0 && handle.ID.Value < EnumVariantSymbols.Count)
            return EnumVariantSymbols[handle.ID];
        if (sinkSymbolsByHandle.TryGetValue(handle, out var s) && s is EnumVariantSymbol v)
            return v;

        if (handle.ProjectId == 0)
        {
            foreach (var refProj in ReferencedProjects)
            {
                if (refProj.GetEnumVariantSymbol(handle) is { } refEnum)
                    return refEnum;
            }
        }

        return null;
    }

    public GlobalVariableSymbol? GetGlobalVariableSymbol(SymbolHandle handle)
    {
        if (handle.Kind != SymbolKind.GlobalVariable)
            return null;
        if (handle.ProjectId != 0 && handle.ProjectId != ProjectId)
        {
            if (TryGetReferencedContext(handle.ProjectId, out var refContext))
                return refContext.GetGlobalVariableSymbol(handle);
            return null;
        }

        if (handle.ID.Value >= 0 && handle.ID.Value < GlobalVariableSymbols.Count)
            return GlobalVariableSymbols[handle.ID];
        if (sinkSymbolsByHandle.TryGetValue(handle, out var s) && s is GlobalVariableSymbol g)
            return g;

        if (handle.ProjectId == 0)
        {
            foreach (var refProj in ReferencedProjects)
            {
                if (refProj.GetGlobalVariableSymbol(handle) is { } refGlob)
                    return refGlob;
            }
        }

        return null;
    }

    public ConstantSymbol? GetConstantSymbol(SymbolHandle handle)
    {
        if (handle.Kind != SymbolKind.Constant)
            return null;
        if (handle.ProjectId != 0 && handle.ProjectId != ProjectId)
        {
            if (TryGetReferencedContext(handle.ProjectId, out var refContext))
                return refContext.GetConstantSymbol(handle);
            return null;
        }

        if (handle.ID.Value >= 0 && handle.ID.Value < ConstantSymbols.Count)
            return ConstantSymbols[handle.ID];
        if (sinkSymbolsByHandle.TryGetValue(handle, out var s) && s is ConstantSymbol c)
            return c;

        if (handle.ProjectId == 0)
        {
            foreach (var refProj in ReferencedProjects)
            {
                if (refProj.GetConstantSymbol(handle) is { } refConst)
                    return refConst;
            }
        }

        return null;
    }

    public Symbol? GetSymbol(SymbolHandle handle)
    {
        if (handle.ProjectId != 0 && handle.ProjectId != ProjectId)
        {
            if (TryGetReferencedContext(handle.ProjectId, out var refContext))
                return refContext.GetSymbol(handle);

            return null;
        }

        var sym = handle.Kind switch
        {
            SymbolKind.Type => GetTypeSymbol(handle),
            SymbolKind.NestedType => GetNestedTypeSymbol(handle),
            SymbolKind.Function => GetFunctionSymbol(handle),
            SymbolKind.Method => GetMethodSymbol(handle),
            SymbolKind.GlobalVariable => GetGlobalVariableSymbol(handle),
            SymbolKind.Constant => GetConstantSymbol(handle),
            SymbolKind.Variable => sinkSymbolsByHandle.TryGetValue(handle, out var sl) ? sl : null,
            SymbolKind.Field => GetFieldSymbol(handle),
            SymbolKind.Property => GetPropertySymbol(handle),
            SymbolKind.Alias => GetAliasSymbol(handle),
            SymbolKind.GenericParameter => GetGenericParameterSymbol(handle),
            SymbolKind.Parameter => GetParameterSymbol(handle),
            SymbolKind.Attribute => GetAttributeSymbol(handle),
            SymbolKind.NestedAttribute => GetNestedAttributeSymbol(handle),
            SymbolKind.EnumVariant => GetEnumVariantSymbol(handle),
            SymbolKind.Extension => GetExtensionSymbol(handle),
            SymbolKind.ProcMacro => GetProcMacroSymbol(handle),
            _ => sinkSymbolsByHandle.TryGetValue(handle, out var s) ? s : null
        };

        if (sym is not null)
            return sym;

        if (handle.ProjectId == 0)
        {
            foreach (var refProj in ReferencedProjects)
            {
                if (refProj.GetSymbol(handle) is { } refSym)
                    return refSym;
            }
        }

        return null;
    }

    /// <summary> Tests whether a symbol was declared in the current compilation context rather than imported from a referenced project. </summary>
    public bool IsDeclaredInCurrentProject(SymbolHandle handle) =>
        handle.ProjectId == 0 || handle.ProjectId == ProjectId;

    public static SymbolHandle GetHandle(Symbol symbol) => new(symbol.Kind, symbol.ID, symbol.ProjectId);

    public static void BindChildScope(Scope parent, Symbol owner, Scope child) => parent.ChildScopes[GetHandle(owner)] = child;

    public void RegisterSyntaxScope(SyntaxNode syntax, Scope scope) => SyntaxScopes[syntax] = scope;

    public Scope? ResolveSyntaxScope(SyntaxNode syntax) => SyntaxScopes.TryGetValue(syntax, out var scope) ? scope : null;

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
            string intrinsicName = typeRef.SpecialType is FunctionSemanticType { IsDelegate: true }
                ? KnownIntrinsics.Delegate
                : KnownIntrinsics.Function;
            return DiscoveredIntrinsics.TryGet(intrinsicName, out var fnH) ? fnH : null;
        }

        if (!typeRef.IsResolved || typeRef.Handle is not { } handle)
            return null;

        var current = handle;
        var visited = new HashSet<SymbolHandle>();

        while (visited.Add(current))
        {
            switch (current.Kind)
            {
                case SymbolKind.Type when GetTypeSymbol(current) is not null:
                case SymbolKind.NestedType when GetNestedTypeSymbol(current) is not null:
                    return current;

                case SymbolKind.Alias:
                    var alias = GetAliasSymbol(current);
                    if (alias is null || !alias.Target.IsResolved || alias.Target.Handle is not { } target)
                        return null;

                    current = target;
                    break;

                default:
                    return null;
            }
        }

        return null;
    }

    /// <summary>
    /// Unwraps any aliases transitively, returning the underlying <see cref="TypeRef"/>.
    /// </summary>
    public TypeRef UnwrapAlias(TypeRef typeRef)
    {
        if (typeRef.Kind == TypeRefKind.Untagged && typeRef.SpecialType is UntaggedSemanticType untagged)
            return TypeRef.Untagged(UnwrapAlias(untagged.InnerType));

        var current = typeRef;
        var visited = new HashSet<SymbolHandle>();

        while (current.Kind == TypeRefKind.Resolved && current.Handle is { Kind: SymbolKind.Alias } aliasHandle && visited.Add(aliasHandle))
        {
            var alias = GetAliasSymbol(aliasHandle);

            if (alias is null || !alias.Target.IsResolved)
                break;

            current = alias.Target;
        }

        return current;
    }

    /// <summary>
    /// Unwraps any aliases transitively, returning the underlying symbol handle.
    /// </summary>
    public SymbolHandle UnwrapAlias(SymbolHandle handle)
    {
        var visited = new HashSet<SymbolHandle>();
        var curr = handle;
        while (curr.Kind == SymbolKind.Alias && visited.Add(curr))
        {
            var alias = GetAliasSymbol(curr);
            if (alias is null || !alias.Target.IsResolved || alias.Target.Handle is not { } targetH)
                break;
            curr = targetH;
        }
        return curr;
    }

    private void Register(Scope scope, Symbol symbol, NamespaceTrieNode? containingNamespace = null)
    {
        if (symbol.Name.Text == "_")
            return;

        var handle = GetHandle(symbol);
        string? treePath = CurrentTreeFilePath ?? GetSymbolSourceFilePath(symbol);
        if (treePath != null)
            TrackTreeSymbol(treePath, handle);

        scope.Symbols[handle] = symbol;

        if (containingNamespace != null && containingNamespace != GlobalNamespace)
        {
            containingNamespace.RegisterSymbol(symbol);

            if (symbol is AliasSymbol)
            {
                var key = symbol.Name.WithoutSyntaxContext();
                ref var symbols = ref CollectionsMarshal.GetValueRefOrAddDefault(scope.SymbolsByName, key, out _);
                symbols ??= [];
                symbols.Add(symbol);
            }
        }
        else
        {
            var key = symbol.Name.WithoutSyntaxContext();
            ref var symbols = ref CollectionsMarshal.GetValueRefOrAddDefault(scope.SymbolsByName, key, out _);
            symbols ??= [];
            symbols.Add(symbol);
        }
    }


    public static SymbolName GetSymbolName(TypeSyntax typeSyntax)
    {
        var listOfParts = new List<SymbolPart>();

        AddTypeNameParts(typeSyntax, listOfParts);

        SymbolPart[] parts = [.. listOfParts];

        return new SymbolName(parts);
    }

    private static string? GetModuleNameForSymbol(Symbol sym, ResolutionContext? context)
    {
        if (context is null)
            return null;

        if (sym.ProjectId != 0 && sym.ProjectId != context.ProjectId && context.TryGetReferencedContext(sym.ProjectId, out var owner))
            return owner.ModuleName;

        return null;
    }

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

    public static string GetAliasDeclarationQualifiedName(AliasSymbol alias, ResolutionContext? context, bool includeModule = true) =>
        FormatNamespaceQualifiedMember(alias.ContainingNamespace, alias.Name.Text, alias, context, includeModule);

    public static string GetQualifiedSymbolName(SymbolHandle handle, ResolutionContext? context, bool includeModule = false)
    {
        if (context is null)
            return handle.ToString() ?? string.Empty;

        var sym = (Symbol?)context.GetTypeSymbol(handle) ??
                  (Symbol?)context.GetNestedTypeSymbol(handle) ??
                  (Symbol?)context.GetAliasSymbol(handle) ??
                  (Symbol?)context.GetGenericParameterSymbol(handle) ??
                  context.GetSymbol(handle);

        if (sym is null)
            return handle.ToString() ?? string.Empty;

        return GetQualifiedSymbolName(sym, context, includeModule);
    }

    internal static (TextSpan? Span, SourceText? Source) GetSymbolDeclarationLocation(Symbol sym) => sym switch
    {
        FunctionSymbol fn => (fn.Syntax?.Signature.Identifier.GetSpan() ?? fn.Syntax?.GetSpan(), fn.Syntax?.GetSource()),
        MethodSymbol m => (m.Syntax?.Signature.Identifier.GetSpan() ?? m.Syntax?.GetSpan(), m.Syntax?.GetSource()),
        PropertySymbol p => (p.Syntax?.Identifier.GetSpan() ?? p.Syntax?.GetSpan(), p.Syntax?.GetSource()),
        FieldSymbol f => (f.Syntax?.GetSpan(), f.Syntax?.GetSource()),
        GlobalVariableSymbol g => (g.Syntax?.GetSpan(), g.Syntax?.GetSource()),
        ConstantSymbol c => (c.Syntax?.GetSpan(), c.Syntax?.GetSource()),
        TypeSymbol t => (t.Syntax?.Name.GetSpan() ?? t.Syntax?.GetSpan(), t.Syntax?.GetSource()),
        NestedTypeSymbol nt => (nt.Syntax?.Name.GetSpan() ?? nt.Syntax?.GetSpan(), nt.Syntax?.GetSource()),
        AliasSymbol al => (al.Syntax?.Name.GetSpan() ?? al.Syntax?.GetSpan(), al.Syntax?.GetSource()),
        _ => (null, null)
    };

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
                    MethodSymbol m => m.Parameters,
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
                if (symbols[i] is not TypeSymbol other || other.Name != firstType.Name || other.ContainingNamespace != firstType.ContainingNamespace || !other.Flags.HasFlag(TypeFlags.Partial))
                    return false;

            return true;
        }

        if (first is NestedTypeSymbol firstNested)
        {
            if (!firstNested.Flags.HasFlag(TypeFlags.Partial))
                return false;

            for (int i = 1; i < symbols.Count; i++)
                if (symbols[i] is not NestedTypeSymbol other || other.Name != firstNested.Name || other.Parent != firstNested.Parent || !other.Flags.HasFlag(TypeFlags.Partial))
                    return false;

            return true;
        }

        return false;
    }

}
