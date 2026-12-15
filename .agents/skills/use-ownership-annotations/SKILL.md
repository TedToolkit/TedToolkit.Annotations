---
name: use-ownership-annotations
description: >-
  Specify disposable-resource ownership transfer, disposal release hooks, and callback lifetime with
  TedToolkit.Annotations.Ownership. Use when a project that references the package exposes borrowed,
  transferred, stored, deferred, or subscription-lifetime values across a C# API boundary, or
  defines virtual/abstract disposal template hooks.
---

# Use TedToolkit.Annotations.Ownership

Make responsibility and lifetime explicit at the API boundary. Read
[attribute-arguments.md](references/attribute-arguments.md) before drafting annotation text.
Keep non-mutation and other operational behavior separate from the ownership contract.

## Steps

1. Confirm that the active project references `TedToolkit.Annotations.Ownership`; otherwise report
   the failed package gate.
2. Trace every in-scope disposable and callback through normal return, exception, cancellation,
   replacement, and disposal paths. Complete when each path names the responsible owner and lifetime.
3. Draft the smallest matching `Ownership`, `ReleaseMethod`, or `CallbackLifetime` annotation with
   equivalent XML text. Show it and wait for explicit approval before editing.
4. After approval, run the analyzer and affected tests. Complete when every path has exactly one
   disposal responsibility, callback escape is represented, and no leak or double-dispose is hidden.

## Usage

Returns and `out` parameters transfer ownership by default; ordinary parameters and property getters
borrow by default. State a non-default contract explicitly:

```csharp
public void Store([Ownership(OwnershipKind.TRANSFERRED)] IDisposable item) => _item = item;

[return: Ownership(OwnershipKind.UNCHANGED)]
public Stream GetSharedStream() => _stream;

public void Subscribe([CallbackLifetime(CallbackLifetimeKind.SUBSCRIPTION)] Action handler) => _handlers += handler;
```

For `ref` parameters and properties, specify `OwnershipFlow.INPUT` or `OwnershipFlow.OUTPUT` when
the two directions differ. For settable properties, `OwnershipFlow.INPUT` with `TRANSFERRED` marks
a property that takes and stores ownership (requiring the containing type to dispose it), while
`OwnershipFlow.OUTPUT` (and `DEFAULT`) describes the getter (borrowed by default).

Annotate `virtual` or `abstract` disposal template hooks with `[ReleaseMethod]` so overrides in
derived types satisfy owned-member release analysis across assembly boundaries:

```csharp
public abstract class GuardBase : IDisposable
{
    public void Dispose() => Exit();

    [ReleaseMethod]
    protected abstract void Exit();
}
```

Use `IMMEDIATE` for a callback invoked before the method returns, `DEFERRED` for later invocation,
and `SUBSCRIPTION` for retention until unsubscription or disposal.

## Decide the boundary contract

Use `TRANSFERRED` when responsibility to dispose crosses into or out of the API. Use `UNCHANGED` when
a value remains borrowed despite a boundary default that would imply transfer. Annotate fields (or
`OwnershipFlow.INPUT` properties) when a type stores and later disposes a resource; reading an owned
field or property inside the owning type does not transfer ownership to callers, so use
`[return: Ownership(OwnershipKind.UNCHANGED)]` when returning a borrowed view from a method. Apply
`[ReleaseMethod]` to `virtual` or `abstract` disposal hooks invoked by `Dispose` or `DisposeAsync`
(standard `Dispose(bool)`, `DisposeAsyncCore()`, and `SafeHandle.ReleaseHandle()` hooks are
recognized automatically). For callbacks, use `IMMEDIATE` only when invocation cannot outlive the
call; use `DEFERRED` or `SUBSCRIPTION` when the delegate can escape.

## Verify ownership documentation

The XML comment states who disposes each resource in plain language and matches the annotation.
Change an annotation only when the actual ownership contract changes.
