using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution.Passes;

/// <summary>
/// Propagates <see cref="FunctionFlags.ReflectsReadonly"/> and <see cref="FunctionFlags.ReflectsEmit"/>
/// transitively bottom-up across direct call and property-access edges within the compilation.
/// Cross-module callees already carry these flags via <c>FuncDefRow.PackedFlags</c> loaded by <c>MetadataLoader</c>.
/// </summary>
internal sealed class ReflectionFlagPropagationPass : ResolutionPass
{
    private const FunctionFlags EffectMask = FunctionFlags.ReflectsReadonly | FunctionFlags.ReflectsEmit;

    private struct ReferenceCollector(ResolvedTree resolvedTree, List<SymbolHandle> targets) : ISyntaxChildVisitor
    {
        public void Visit(string propertyName, SyntaxNode child)
        {
            if (child is Expression expr && resolvedTree.TryGetReference(expr, out var target) && target != default)
                targets.Add(target);
            SyntaxSpan.VisitChildren(child, ref this);
        }
    }

    private sealed class CallerNode(Symbol symbol, List<SymbolHandle> callees, bool isSetter = false)
    {
        public Symbol Symbol { get; } = symbol;
        public List<SymbolHandle> Callees { get; } = callees;
        public bool IsSetter { get; } = isSetter;
    }

    public override void Resolve(ResolutionContext context)
    {
        var nodes = new List<CallerNode>();
        var resolved = context.ResolvedTree;

        foreach (var fn in context.FunctionSymbols)
        {
            if (fn.Syntax?.Body is { } body && body is not FunctionEmptyBody)
            {
                var callees = new List<SymbolHandle>();
                CollectRefs(resolved, body, callees);
                if (callees.Count > 0)
                    nodes.Add(new CallerNode(fn, callees));
            }
        }

        foreach (var method in context.MethodSymbols)
        {
            if (method.Syntax?.Body is { } body && body is not FunctionEmptyBody)
            {
                var callees = new List<SymbolHandle>();
                CollectRefs(resolved, body, callees);
                if (callees.Count > 0)
                    nodes.Add(new CallerNode(method, callees));
            }
        }

        foreach (var prop in context.PropertySymbols)
        {
            if (prop.Syntax?.Body?.Accessors is not { Count: > 0 } accessors)
                continue;

            foreach (var acc in accessors)
            {
                if (acc.Body is not { } aBody || aBody is FunctionEmptyBody)
                    continue;
                var callees = new List<SymbolHandle>();
                CollectRefs(resolved, aBody, callees);
                if (callees.Count > 0)
                    nodes.Add(new CallerNode(prop, callees, isSetter: acc.Kind == PropertyAccessorKind.Set));
            }
        }

        if (nodes.Count == 0)
            return;

        // Fixed-point loop handles arbitrary call depth and mutual recursion cleanly.
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var node in nodes)
            {
                FunctionFlags propagated = FunctionFlags.None;
                foreach (var callee in node.Callees)
                    propagated |= GetEffectFlags(context, callee);

                if (propagated == FunctionFlags.None)
                    continue;

                switch (node.Symbol)
                {
                    case FunctionSymbol fn when (fn.Flags & propagated) != propagated:
                        fn.Flags |= propagated;
                        changed = true;
                        break;
                    case MethodSymbol method when (method.Flags & propagated) != propagated:
                        method.Flags |= propagated;
                        changed = true;
                        break;
                    case PropertySymbol prop:
                        if (node.IsSetter)
                        {
                            if ((prop.SetterFlags & propagated) != propagated || (prop.Flags & propagated) != propagated)
                            {
                                prop.SetterFlags |= propagated;
                                prop.Flags |= propagated;
                                changed = true;
                            }
                        }
                        else
                        {
                            if ((prop.GetterFlags & propagated) != propagated || (prop.Flags & propagated) != propagated)
                            {
                                prop.GetterFlags |= propagated;
                                prop.Flags |= propagated;
                                changed = true;
                            }
                        }
                        break;
                }
            }
        }
    }

    private static void CollectRefs(ResolvedTree resolved, SyntaxNode root, List<SymbolHandle> targets)
    {
        if (root is Expression expr && resolved.TryGetReference(expr, out var rootTarget) && rootTarget != default)
            targets.Add(rootTarget);
        var visitor = new ReferenceCollector(resolved, targets);
        SyntaxSpan.VisitChildren(root, ref visitor);
    }

    private static FunctionFlags GetEffectFlags(ResolutionContext context, SymbolHandle handle)
    {
        return context.GetSymbol(handle) switch
        {
            FunctionSymbol fn => fn.Flags & EffectMask,
            MethodSymbol method => method.Flags & EffectMask,
            PropertySymbol prop => prop.Flags & EffectMask,
            _ => FunctionFlags.None
        };
    }
}
