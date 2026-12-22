// -----------------------------------------------------------------------
// <copyright file="MemberHierarchyCallCollector.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;

namespace TedToolkit.Annotations.Analyzer.Lifetime.Analysis.Members;

/// <summary>
/// Collects instance method calls within a type hierarchy so <c>Dispose()</c> overrides (such as <c>Exit()</c>) are recognized.
/// </summary>
/// <param name="containingType">The containing type being analyzed.</param>
internal sealed class MemberHierarchyCallCollector(INamedTypeSymbol containingType) : OperationWalker
{
    /// <summary>
    /// Gets the set of instance methods invoked on the current instance within the type hierarchy.
    /// </summary>
    internal HashSet<IMethodSymbol> CalledMethods { get; } = new(SymbolEqualityComparer.Default);

    /// <inheritdoc />
    public override void VisitInvocation(IInvocationOperation operation)
    {
        base.VisitInvocation(operation);
        if (operation.TargetMethod.IsStatic
            || operation.TargetMethod.MethodKind != MethodKind.Ordinary
            || !LifetimeOperationHelpers.IsCurrentInstanceReference(operation.Instance, containingType)
            || !OwnedMemberLifetimeAnalysis.IsInTypeHierarchy(containingType, operation.TargetMethod.ContainingType))
        {
            return;
        }

        CalledMethods.Add(operation.TargetMethod);
    }
}