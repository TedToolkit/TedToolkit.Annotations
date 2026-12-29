// -----------------------------------------------------------------------
// <copyright file="ConstContractInference.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Const.Contracts;

namespace TedToolkit.Annotations.Analyzer.Const;

/// <summary>
/// Infers the const contract required by directly invoked, annotated source members.
/// </summary>
internal static class ConstContractInference
{
    /// <summary>
    /// Tries to infer the const contract that a method can publish from its invocation sites.
    /// </summary>
    /// <param name="declaration">The method declaration to inspect.</param>
    /// <param name="semanticModel">The semantic model for <paramref name="declaration"/>.</param>
    /// <param name="cancellationToken">The token that cancels the analysis.</param>
    /// <param name="methodDepths">The inferred depths for the method receiver.</param>
    /// <param name="parameterDepths">The inferred depths for each method parameter.</param>
    /// <returns><see langword="true"/> when every invocation has a const contract and at least one depth is inferred.</returns>
    internal static bool TryInfer(
        MethodDeclarationSyntax declaration,
        SemanticModel semanticModel,
        CancellationToken cancellationToken,
        out uint methodDepths,
        out IReadOnlyDictionary<IParameterSymbol, uint> parameterDepths)
    {
        methodDepths = 0;
        parameterDepths = new Dictionary<IParameterSymbol, uint>(SymbolEqualityComparer.Default);
        if (semanticModel.GetDeclaredSymbol(declaration, cancellationToken) is not IMethodSymbol method
            || ConstContractResolver.TryGetConstDepths(method, out _)
            || method.Parameters.Any(parameter => ConstContractResolver.TryGetConstDepths(parameter, out _)))
        {
            return false;
        }

        var hasContract = false;
        var depthsByParameter = (Dictionary<IParameterSymbol, uint>)parameterDepths;
        foreach (var invocationSyntax in declaration.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (invocationSyntax.FirstAncestorOrSelf<AnonymousFunctionExpressionSyntax>() is not null
                || invocationSyntax.FirstAncestorOrSelf<LocalFunctionStatementSyntax>() is not null
                || semanticModel.GetOperation(invocationSyntax, cancellationToken) is not IInvocationOperation invocation
                || !TryInferInvocation(invocation, method, ref methodDepths, depthsByParameter))
            {
                methodDepths = 0;
                parameterDepths = new Dictionary<IParameterSymbol, uint>(SymbolEqualityComparer.Default);
                return false;
            }

            hasContract = true;
        }

        if (hasContract
            && (methodDepths != 0 || parameterDepths.Count != 0)
            && !HasConflictingMutation(declaration, semanticModel, method, methodDepths, depthsByParameter, cancellationToken))
        {
            return true;
        }

        methodDepths = 0;
        parameterDepths = new Dictionary<IParameterSymbol, uint>(SymbolEqualityComparer.Default);
        return false;
    }

    private static bool TryInferInvocation(
        IInvocationOperation invocation,
        IMethodSymbol containingMethod,
        ref uint methodDepths,
        Dictionary<IParameterSymbol, uint> parameterDepths)
    {
        var methodHasContract = ConstContractResolver.TryGetConstDepths(invocation.TargetMethod, out var calledMethodDepths);
        var parameterContracts = invocation.Arguments
            .Select(GetParameterContract)
            .ToArray();
        if ((!methodHasContract && !parameterContracts.Any(contract => contract.HasContract))
            || invocation.Arguments.Any(argument => argument.Parameter?.RefKind != RefKind.None))
        {
            return false;
        }

        if (methodHasContract && invocation.Instance is not null
            && !TryApplyDepths(
                invocation.Instance,
                calledMethodDepths,
                isReceiver: true,
                containingMethod,
                ref methodDepths,
                parameterDepths))
        {
            return false;
        }

        foreach (var contract in parameterContracts.Where(contract => contract.HasContract))
        {
            if (!TryApplyDepths(
                    contract.Argument.Value,
                    contract.Depths,
                    isReceiver: false,
                    containingMethod,
                    ref methodDepths,
                    parameterDepths))
            {
                return false;
            }
        }

        return true;
    }

    private static (IArgumentOperation Argument, bool HasContract, uint Depths) GetParameterContract(IArgumentOperation argument)
    {
        if (argument.Parameter is not { } parameter
            || !ConstContractResolver.TryGetConstDepths(parameter, out var depths))
        {
            return (argument, false, 0);
        }

        return (argument, true, depths);
    }

    private static bool TryApplyDepths(
        IOperation value,
        uint requiredDepths,
        bool isReceiver,
        IMethodSymbol containingMethod,
        ref uint methodDepths,
        Dictionary<IParameterSymbol, uint> parameterDepths)
    {
        if (!TryGetRoot(value, out var root, out var offset))
        {
            return true;
        }

        uint shiftedDepths;
        if (isReceiver)
        {
            shiftedDepths = root is IParameterReferenceOperation
                ? ConstDepthMask.ShiftLeftSaturating(requiredDepths, offset + 1)
                : ConstDepthMask.ShiftLeftSaturating(requiredDepths, offset);
        }
        else
        {
            var effective = requiredDepths & ~1U;
            if (effective == 0)
            {
                return true;
            }

            if (root is IParameterReferenceOperation)
            {
                shiftedDepths = offset == 0 && requiredDepths == uint.MaxValue
                    ? uint.MaxValue
                    : ConstDepthMask.ShiftLeftSaturating(effective, offset);
            }
            else
            {
                shiftedDepths = offset == 0
                    ? ConstDepthMask.ShiftRightSaturating(effective, 1)
                    : ConstDepthMask.ShiftLeftSaturating(effective, offset - 1);
            }
        }

        switch (root)
        {
            case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance, }:
                methodDepths |= shiftedDepths;
                return true;

            case IParameterReferenceOperation parameterReference
                when SymbolEqualityComparer.Default.Equals(parameterReference.Parameter.ContainingSymbol, containingMethod):
                parameterDepths.TryGetValue(parameterReference.Parameter, out var existingDepths);
                parameterDepths[parameterReference.Parameter] = existingDepths | shiftedDepths;
                return true;

            default:
                return true;
        }
    }

    private static bool HasConflictingMutation(
        MethodDeclarationSyntax declaration,
        SemanticModel semanticModel,
        IMethodSymbol containingMethod,
        uint methodDepths,
        Dictionary<IParameterSymbol, uint> parameterDepths,
        CancellationToken cancellationToken)
    {
        var bodySyntax = (SyntaxNode?)declaration.Body ?? declaration.ExpressionBody;
        if (bodySyntax is null || semanticModel.GetOperation(bodySyntax, cancellationToken) is not { } bodyOperation)
        {
            return false;
        }

        var walker = new MutationConflictWalker(containingMethod, methodDepths, parameterDepths);
        walker.Visit(bodyOperation);
        return walker.HasConflict;
    }

    private static bool TryGetRoot(IOperation operation, out IOperation root, out int offset)
    {
        offset = 0;
        while (true)
        {
            switch (operation)
            {
                case IConversionOperation conversion:
                    operation = conversion.Operand;
                    continue;

                case IParenthesizedOperation parenthesized:
                    operation = parenthesized.Operand;
                    continue;

                case IFieldReferenceOperation field when field.Instance is not null:
                    offset++;
                    operation = field.Instance;
                    continue;

                case IPropertyReferenceOperation property when property.Instance is not null:
                    offset++;
                    operation = property.Instance;
                    continue;

                case IArrayElementReferenceOperation arrayElement:
                    offset++;
                    operation = arrayElement.ArrayReference;
                    continue;

                case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance, }:
                    root = operation;
                    return true;

                case IParameterReferenceOperation:
                    root = operation;
                    return true;

                default:
                    root = operation;
                    return false;
            }
        }
    }

    private sealed class MutationConflictWalker(
        IMethodSymbol containingMethod,
        uint methodDepths,
        Dictionary<IParameterSymbol, uint> parameterDepths) : OperationWalker
    {
        internal bool HasConflict { get; private set; }

        public override void VisitSimpleAssignment(ISimpleAssignmentOperation operation)
        {
            CheckTarget(operation.Target);
            base.VisitSimpleAssignment(operation);
        }

        public override void VisitCompoundAssignment(ICompoundAssignmentOperation operation)
        {
            CheckTarget(operation.Target);
            base.VisitCompoundAssignment(operation);
        }

        public override void VisitCoalesceAssignment(ICoalesceAssignmentOperation operation)
        {
            CheckTarget(operation.Target);
            base.VisitCoalesceAssignment(operation);
        }

        public override void VisitIncrementOrDecrement(IIncrementOrDecrementOperation operation)
        {
            CheckTarget(operation.Target);
            base.VisitIncrementOrDecrement(operation);
        }

        public override void VisitEventAssignment(IEventAssignmentOperation operation)
        {
            CheckTarget(operation.EventReference);
            base.VisitEventAssignment(operation);
        }

        public override void VisitAddressOf(IAddressOfOperation operation)
        {
            CheckTarget(operation.Reference);
            base.VisitAddressOf(operation);
        }

        public override void VisitArgument(IArgumentOperation operation)
        {
            if (operation.Parameter?.RefKind is RefKind.Ref or RefKind.Out)
            {
                CheckTarget(operation.Value);
            }

            base.VisitArgument(operation);
        }

        public override void VisitReturn(IReturnOperation operation)
        {
            if (containingMethod.ReturnsByRef && operation.ReturnedValue is { } returnedValue)
            {
                CheckTarget(returnedValue);
            }

            base.VisitReturn(operation);
        }

        private void CheckTarget(IOperation target)
        {
            if (HasConflict)
            {
                return;
            }

            var current = target;
            while (current is IConversionOperation or IParenthesizedOperation)
            {
                current = current is IConversionOperation conv ? conv.Operand : ((IParenthesizedOperation)current).Operand;
            }

            if (current is IFieldReferenceOperation { Field: var mutableField, }
                && ConstContractResolver.IsMutableField(mutableField))
            {
                return;
            }

            if (target is ITupleOperation tuple)
            {
                foreach (var element in tuple.Elements)
                {
                    CheckTarget(element);
                }

                return;
            }

            if (!TryGetRoot(target, out var root, out var offset))
            {
                return;
            }

            switch (root)
            {
                case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance, }
                    when offset > 0 && ConstDepthMask.IsDepthProtected(methodDepths, offset - 1):
                    HasConflict = true;
                    break;

                case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance, }
                    when offset == 0 && ConstDepthMask.IsDepthProtected(methodDepths, 0):
                    HasConflict = true;
                    break;

                case IParameterReferenceOperation parameterReference
                    when SymbolEqualityComparer.Default.Equals(parameterReference.Parameter.ContainingSymbol, containingMethod)
                    && parameterDepths.TryGetValue(parameterReference.Parameter, out var depths)
                    && ConstDepthMask.IsDepthProtected(depths, offset):
                    HasConflict = true;
                    break;
            }
        }
    }
}