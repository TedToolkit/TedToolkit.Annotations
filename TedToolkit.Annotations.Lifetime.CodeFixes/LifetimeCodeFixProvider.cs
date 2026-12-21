// -----------------------------------------------------------------------
// <copyright file="LifetimeCodeFixProvider.cs" company="TedToolkit">
// Copyright (c) TedToolkit. All rights reserved.
// Licensed under the LGPL-3.0 license. See COPYING, COPYING.LESSER file in the project root for full license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Collections.Immutable;
using System.Composition;
using System.Globalization;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using TedToolkit.Annotations.Analyzer.Lifetime.Contracts;

namespace TedToolkit.Annotations.Analyzer;

/// <summary>
/// Provides automated code fixes for <c>TAL004</c>, <c>TAL007</c>, and <c>TAL013</c>.
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(LifetimeCodeFixProvider))]
[Shared]
public sealed class LifetimeCodeFixProvider : CodeFixProvider
{
    /// <inheritdoc />
    public override ImmutableArray<string> FixableDiagnosticIds
    {
        get
        {
            return ImmutableArray.Create(
                LifetimeDiagnostics.UNRELEASED_RESOURCE_ID,
                LifetimeDiagnostics.UNOBSERVED_ASYNC_DISPOSE_ID,
                LifetimeDiagnostics.OWNED_MEMBER_NOT_RELEASED_ID);
        }
    }

    /// <inheritdoc />
    public override FixAllProvider GetFixAllProvider()
    {
        return WellKnownFixAllProviders.BatchFixer;
    }

    /// <inheritdoc />
    /// <param name="context">The context.</param>
    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var semanticModel = await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
        if (root is null || semanticModel is null)
        {
            return;
        }

        var node = root.FindNode(context.Span, getInnermostNodeForTie: true);
        foreach (var diagnostic in context.Diagnostics)
        {
            switch (diagnostic.Id)
            {
                case LifetimeDiagnostics.UNRELEASED_RESOURCE_ID:
                    TryRegisterAddUsingFix(context, diagnostic, node, semanticModel);
                    break;

                case LifetimeDiagnostics.UNOBSERVED_ASYNC_DISPOSE_ID:
                    TryRegisterAwaitDisposeAsyncFix(context, diagnostic, node);
                    break;

                case LifetimeDiagnostics.OWNED_MEMBER_NOT_RELEASED_ID:
                    TryRegisterDisposeMemberFix(context, diagnostic, node, semanticModel);
                    break;
            }
        }
    }

    private static void TryRegisterAddUsingFix(
        CodeFixContext context,
        Diagnostic diagnostic,
        SyntaxNode node,
        SemanticModel semanticModel)
    {
        var declaration = node.FirstAncestorOrSelf<LocalDeclarationStatementSyntax>();
        if (declaration is null || declaration.UsingKeyword != default)
        {
            return;
        }

        ITypeSymbol? variableType;
        if (declaration.Declaration.Type.IsVar)
        {
            if (declaration.Declaration.Variables.FirstOrDefault()?.Initializer?.Value is { } initExpr)
            {
                variableType = semanticModel.GetTypeInfo(initExpr, context.CancellationToken).Type;
            }
            else
            {
                variableType = null;
            }
        }
        else
        {
            variableType = semanticModel.GetTypeInfo(declaration.Declaration.Type, context.CancellationToken).Type;
        }

        var contract = DisposableContract.Create(semanticModel.Compilation);
        if (variableType is null || !contract.IsDisposable(variableType))
        {
            return;
        }

        var isSyncDisposable = contract.IsSynchronouslyDisposable(variableType);
        var isAsyncDisposable = contract.IsAsynchronouslyDisposable(variableType);
        var isAsyncFunction = IsInsideAsyncFunction(declaration);
        if (!isSyncDisposable && (!isAsyncDisposable || !isAsyncFunction))
        {
            return;
        }

        var useAwait = !isSyncDisposable && isAsyncDisposable && isAsyncFunction;

        context.RegisterCodeFix(
            CodeAction.Create(
                DiagnosticResources.Get("TAL004CodeFixTitle").ToString(CultureInfo.CurrentCulture),
                cancellationToken => AddUsingAsync(context.Document, declaration, useAwait, cancellationToken),
                equivalenceKey: nameof(LifetimeCodeFixProvider) + "_AddUsing"),
            diagnostic);
    }

    private static void TryRegisterAwaitDisposeAsyncFix(
        CodeFixContext context,
        Diagnostic diagnostic,
        SyntaxNode node)
    {
        var invocation = node.FirstAncestorOrSelf<InvocationExpressionSyntax>();
        if (invocation is null || invocation.Parent is AwaitExpressionSyntax || !IsInsideAsyncFunction(invocation))
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                DiagnosticResources.Get("TAL007CodeFixTitle").ToString(CultureInfo.CurrentCulture),
                cancellationToken => AwaitInvocationAsync(context.Document, invocation, cancellationToken),
                equivalenceKey: nameof(LifetimeCodeFixProvider) + "_AwaitDisposeAsync"),
            diagnostic);
    }

    private static void TryRegisterDisposeMemberFix(
        CodeFixContext context,
        Diagnostic diagnostic,
        SyntaxNode node,
        SemanticModel semanticModel)
    {
        var memberDecl = node.FirstAncestorOrSelf<MemberDeclarationSyntax>();
        var typeDecl = memberDecl?.Parent as TypeDeclarationSyntax;
        if (memberDecl is null || typeDecl is null)
        {
            return;
        }

        var memberSymbol = memberDecl switch
        {
            FieldDeclarationSyntax fieldDecl => fieldDecl.Declaration.Variables
                .Select(v => semanticModel.GetDeclaredSymbol(v, context.CancellationToken))
                .FirstOrDefault(s => s is not null),
            PropertyDeclarationSyntax propDecl => semanticModel.GetDeclaredSymbol(propDecl, context.CancellationToken),
            _ => null,
        };

        if (memberSymbol is null)
        {
            return;
        }

        var memberType = memberSymbol is IFieldSymbol f ? f.Type : ((IPropertySymbol)memberSymbol).Type;
        var contract = DisposableContract.Create(semanticModel.Compilation);
        if (!contract.IsDisposable(memberType))
        {
            return;
        }

        var isAsyncOnly = !contract.IsSynchronouslyDisposable(memberType) && contract.IsAsynchronouslyDisposable(memberType);
        var releaseMethod = FindTargetReleaseMethod(typeDecl, semanticModel, contract, isAsyncOnly, context.CancellationToken);
        if (releaseMethod?.Body is null)
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                DiagnosticResources.Get("TAL013CodeFixTitle").ToString(CultureInfo.CurrentCulture),
                cancellationToken => DisposeMemberInReleaseMethodAsync(
                    context.Document,
                    releaseMethod,
                    memberSymbol.Name,
                    isAsyncOnly,
                    cancellationToken),
                equivalenceKey: nameof(LifetimeCodeFixProvider) + "_DisposeMember"),
            diagnostic);
    }

    private static async Task<Document> AddUsingAsync(
        Document document,
        LocalDeclarationStatementSyntax declaration,
        bool useAwait,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        var leadingTrivia = declaration.GetLeadingTrivia();
        var updated = declaration
            .WithLeadingTrivia(SyntaxTriviaList.Empty)
            .WithUsingKeyword(SyntaxFactory.Token(SyntaxKind.UsingKeyword).WithTrailingTrivia(SyntaxFactory.Space));

        if (useAwait)
        {
            updated = updated.WithAwaitKeyword(SyntaxFactory.Token(SyntaxKind.AwaitKeyword).WithTrailingTrivia(SyntaxFactory.Space));
        }

        updated = updated.WithLeadingTrivia(leadingTrivia);
        return document.WithSyntaxRoot(root.ReplaceNode(declaration, updated));
    }

    private static async Task<Document> AwaitInvocationAsync(
        Document document,
        InvocationExpressionSyntax invocation,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        var awaitExpr = SyntaxFactory.AwaitExpression(
                SyntaxFactory.Token(SyntaxKind.AwaitKeyword).WithTrailingTrivia(SyntaxFactory.Space),
                invocation.WithoutTrivia())
            .WithTriviaFrom(invocation);

        return document.WithSyntaxRoot(root.ReplaceNode(invocation, awaitExpr));
    }

    private static async Task<Document> DisposeMemberInReleaseMethodAsync(
        Document document,
        MethodDeclarationSyntax releaseMethod,
        string memberName,
        bool isAsyncOnly,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null || releaseMethod.Body is null)
        {
            return document;
        }

        var isAsyncMethod = releaseMethod.Modifiers.Any(SyntaxKind.AsyncKeyword);
        var statementText = isAsyncOnly && isAsyncMethod
            ? $"await {memberName}.DisposeAsync().ConfigureAwait(false);"
            : $"{memberName}.Dispose();";

        var statement = SyntaxFactory.ParseStatement(statementText)
            .WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed);

        var updatedBody = releaseMethod.Body.AddStatements(statement);
        return document.WithSyntaxRoot(root.ReplaceNode(releaseMethod.Body, updatedBody));
    }

    private static MethodDeclarationSyntax? FindTargetReleaseMethod(
        TypeDeclarationSyntax typeDecl,
        SemanticModel semanticModel,
        DisposableContract contract,
        bool isAsyncOnly,
        CancellationToken cancellationToken)
    {
        MethodDeclarationSyntax? fallback = null;
        foreach (var methodDecl in typeDecl.Members.OfType<MethodDeclarationSyntax>())
        {
            if (methodDecl.Body is null)
            {
                continue;
            }

            var symbol = semanticModel.GetDeclaredSymbol(methodDecl, cancellationToken);
            if (symbol is null)
            {
                continue;
            }

            if (isAsyncOnly)
            {
                var isAsyncCapable = contract.IsAsynchronousRelease(symbol)
                    || contract.IsDisposeAsyncCoreMethod(symbol)
                    || (LifetimeContractSemantics.IsReleaseMethod(symbol)
                        && methodDecl.Modifiers.Any(SyntaxKind.AsyncKeyword));
                if (!isAsyncCapable)
                {
                    continue;
                }

                if (methodDecl.Modifiers.Any(SyntaxKind.AsyncKeyword))
                {
                    return methodDecl;
                }

                fallback ??= methodDecl;
                continue;
            }

            if (contract.IsSynchronousRelease(symbol)
                || contract.IsAsynchronousRelease(symbol)
                || DisposableContract.IsDisposeBoolMethod(symbol)
                || contract.IsDisposeAsyncCoreMethod(symbol)
                || LifetimeContractSemantics.IsReleaseMethod(symbol))
            {
                return methodDecl;
            }
        }

        return fallback;
    }

    private static bool IsInsideAsyncFunction(SyntaxNode node)
    {
        for (var current = node.Parent; current is not null; current = current.Parent)
        {
            switch (current)
            {
                case MethodDeclarationSyntax method:
                    return method.Modifiers.Any(SyntaxKind.AsyncKeyword);

                case LocalFunctionStatementSyntax localFunc:
                    return localFunc.Modifiers.Any(SyntaxKind.AsyncKeyword);

                case AnonymousFunctionExpressionSyntax anonymous:
                    return anonymous.AsyncKeyword != default;
            }
        }

        return false;
    }
}