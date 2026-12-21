// -----------------------------------------------------------------------
// <copyright file="IdempotentDisposeGuard.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Members;

/// <summary>
/// Evaluates canonical idempotent <c>Dispose()</c> re-entrancy guards on release methods.
/// </summary>
internal static class IdempotentDisposeGuard
{
    /// <summary>
    /// Creates a branch evaluator for <paramref name="graph"/> that assumes the initial un-disposed state.
    /// </summary>
    /// <param name="graph">The control-flow graph of the release method.</param>
    /// <param name="ownerType">The containing type symbol.</param>
    /// <returns>A branch evaluator suitable for <see cref="LifetimeControlFlow.BuildSuccessors"/>.</returns>
    internal static Func<IOperation?, bool?> CreateBranchEvaluator(ControlFlowGraph graph, INamedTypeSymbol ownerType)
    {
        var guardBoolFields = CollectBoolGuardFields(graph, ownerType);
        return branchValue => TryEvaluate(branchValue, guardBoolFields, ownerType);
    }

    private static HashSet<IFieldSymbol> CollectBoolGuardFields(ControlFlowGraph graph, INamedTypeSymbol ownerType)
    {
        var setTrue = new HashSet<IFieldSymbol>(SymbolEqualityComparer.Default);
        var resetFalse = new HashSet<IFieldSymbol>(SymbolEqualityComparer.Default);
        var collector = new BoolGuardAssignmentCollector(ownerType, setTrue, resetFalse);
        foreach (var block in graph.Blocks)
        {
            foreach (var operation in block.Operations)
            {
                collector.Visit(operation);
            }

            collector.Visit(block.BranchValue);
        }

        setTrue.ExceptWith(resetFalse);
        return setTrue;
    }

    private static bool? TryEvaluate(
        IOperation? operation,
        HashSet<IFieldSymbol> guardBoolFields,
        INamedTypeSymbol ownerType)
    {
        operation = LifetimeControlFlow.UnwrapConversions(operation);
        switch (operation)
        {
            case IUnaryOperation { OperatorKind: UnaryOperatorKind.Not, } unary:
                return TryEvaluate(unary.Operand, guardBoolFields, ownerType) is { } inner ? !inner : null;

            case IFieldReferenceOperation fieldRef
                when LifetimeContractSemantics.IsCurrentInstanceReference(fieldRef.Instance, ownerType)
                && guardBoolFields.Contains(fieldRef.Field):
                return false;

            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals, } binary:
                var isEquals = binary.OperatorKind == BinaryOperatorKind.Equals;
                if (TryEvaluateBoolGuardBinary(binary.LeftOperand, binary.RightOperand, guardBoolFields, ownerType, isEquals, out var bRes)
                    || TryEvaluateBoolGuardBinary(binary.RightOperand, binary.LeftOperand, guardBoolFields, ownerType, isEquals, out bRes))
                {
                    return bRes;
                }

                if (TryEvaluateInterlockedBinary(binary.LeftOperand, binary.RightOperand, ownerType, isEquals, out var iRes)
                    || TryEvaluateInterlockedBinary(binary.RightOperand, binary.LeftOperand, ownerType, isEquals, out iRes))
                {
                    return iRes;
                }

                return null;

            default:
                return null;
        }
    }

    private static bool TryEvaluateBoolGuardBinary(
        IOperation expr,
        IOperation constant,
        HashSet<IFieldSymbol> guardBoolFields,
        INamedTypeSymbol ownerType,
        bool isEquals,
        out bool result)
    {
        if (constant.ConstantValue is { HasValue: true, Value: bool constantValue, }
            && TryEvaluate(expr, guardBoolFields, ownerType) is { } evaluated)
        {
            var equal = evaluated == constantValue;
            result = isEquals ? equal : !equal;
            return true;
        }

        result = false;
        return false;
    }

    private static bool TryEvaluateInterlockedBinary(
        IOperation expr,
        IOperation constant,
        INamedTypeSymbol ownerType,
        bool isEquals,
        out bool result)
    {
        if (TryGetIntConstant(constant, out var constantValue) && IsInterlockedDisposeGuardCall(expr, ownerType))
        {
            var equal = constantValue == 0;
            result = isEquals ? equal : !equal;
            return true;
        }

        result = false;
        return false;
    }

    private static bool IsInterlockedDisposeGuardCall(IOperation? operation, INamedTypeSymbol ownerType)
    {
        if (LifetimeControlFlow.UnwrapConversions(operation) is not IInvocationOperation invocation
            || invocation.TargetMethod.ContainingType?.Name != "Interlocked"
            || invocation.TargetMethod.ContainingType.ContainingNamespace?.ToDisplayString() != "System.Threading")
        {
            return false;
        }

        if (invocation.Arguments.Length == 2
            && invocation.TargetMethod.Name == "Exchange"
            && IsInstanceGuardField(invocation.Arguments[0].Value, ownerType)
            && TryGetIntConstant(invocation.Arguments[1].Value, out var exchangeValue))
        {
            return exchangeValue != 0;
        }

        return invocation.Arguments.Length == 3
            && invocation.TargetMethod.Name == "CompareExchange"
            && IsInstanceGuardField(invocation.Arguments[0].Value, ownerType)
            && TryGetIntConstant(invocation.Arguments[1].Value, out var swapValue)
            && swapValue != 0
            && TryGetIntConstant(invocation.Arguments[2].Value, out var comparand)
            && comparand == 0;
    }

    private static bool IsInstanceGuardField(IOperation operation, INamedTypeSymbol ownerType)
    {
        return LifetimeControlFlow.UnwrapConversions(operation) is IFieldReferenceOperation fieldRef
            && !fieldRef.Field.IsStatic
            && LifetimeContractSemantics.IsCurrentInstanceReference(fieldRef.Instance, ownerType);
    }

    private static bool TryGetIntConstant(IOperation operation, out long value)
    {
        if (operation.ConstantValue is { HasValue: true, Value: int or long, })
        {
            value = operation.ConstantValue.Value is int intValue ? intValue : (long)operation.ConstantValue.Value;
            return true;
        }

        value = 0;
        return false;
    }

    private sealed class BoolGuardAssignmentCollector(
        INamedTypeSymbol ownerType,
        HashSet<IFieldSymbol> setTrue,
        HashSet<IFieldSymbol> resetFalse) : OperationWalker
    {
        public override void VisitSimpleAssignment(ISimpleAssignmentOperation operation)
        {
            base.VisitSimpleAssignment(operation);
            if (operation.Target is not IFieldReferenceOperation fieldRef
                || fieldRef.Field.IsStatic
                || fieldRef.Field.Type.SpecialType != SpecialType.System_Boolean
                || !LifetimeContractSemantics.IsCurrentInstanceReference(fieldRef.Instance, ownerType)
                || operation.Value.ConstantValue is not { HasValue: true, Value: bool assigned, })
            {
                return;
            }

            if (assigned)
            {
                setTrue.Add(fieldRef.Field);
            }
            else
            {
                resetFalse.Add(fieldRef.Field);
            }
        }
    }
}