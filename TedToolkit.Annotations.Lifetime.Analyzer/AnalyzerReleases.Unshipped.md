; Contract for rules introduced or changed in the next NuGet package release.
; Move each row to AnalyzerReleases.Shipped.md unchanged when that package is published.
; Format: https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
TAL001 | Lifetime | Error | Resource is released more than once
TAL002 | Lifetime | Error | Resource is used after release
TAL003 | Lifetime | Error | Resource is used or moved after ownership transfer
TAL004 | Lifetime | Warning | Locally owned resource is not released or transferred
TAL005 | Lifetime | Error | Released or using-managed resource is returned
TAL006 | Lifetime | Warning | Owned resource or member is overwritten before release
TAL007 | Lifetime | Warning | Asynchronous disposal result is not observed
TAL008 | Lifetime | Error | Borrowed resource cannot be released or moved
TAL009 | Lifetime | Error | Borrow lifetime violation
TAL010 | Lifetime | Error | Escaping callback captures a short-lived local resource
TAL011 | Lifetime | Error | Ownership cannot be moved out of a using-managed resource
TAL012 | Lifetime | Warning | Type owning a member lacks a compatible release contract
TAL013 | Lifetime | Warning | Owned member is not released in the containing type's release method
TAL014 | Lifetime | Error | Lifetime contract is invalid
TAL015 | Lifetime | Error | Lifetime contract conflicts with base or interface member
