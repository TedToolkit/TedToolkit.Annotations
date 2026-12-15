# TedToolkit.Annotations.Ownership

Document ownership transfer and callback lifetime for disposable resources. The bundled analyzer follows these contracts to detect lifetime mistakes.

## Install

```shell
dotnet add package TedToolkit.Annotations.Ownership
```

No separate analyzer package or configuration is required.

## Use

Annotate the boundary where ownership changes. Returns and `out` parameters transfer ownership by default; ordinary parameters borrow by default. State a non-default contract explicitly:

```csharp
using TedToolkit.Annotations.Ownership;

public sealed class Cache
{
    public void Store([Ownership(OwnershipKind.TRANSFERRED)] IDisposable item)
    {
        // This instance now owns and must dispose item.
    }

    [return: Ownership(OwnershipKind.UNCHANGED)]
    public Stream GetSharedStream() => _stream;
}
```

For `ref` parameters and properties, specify the direction with `OwnershipFlow.INPUT` or `OwnershipFlow.OUTPUT` when their input and output contracts differ. For settable properties, `OwnershipFlow.INPUT` with `OwnershipKind.TRANSFERRED` indicates that the property takes and stores ownership of assigned resources (requiring the containing type to dispose it), while `OwnershipFlow.OUTPUT` (and `OwnershipFlow.DEFAULT`) describes the getter's output contract (borrowed by default).

Annotate `virtual` or `abstract` disposal template hooks with `[ReleaseMethod]` so overrides in derived types satisfy owned-member release analysis across assembly boundaries (standard `Dispose(bool)`, `DisposeAsyncCore()`, and `SafeHandle.ReleaseHandle()` hooks, as well as same-assembly base-class template methods, are recognized automatically):

```csharp
public abstract class GuardBase : IDisposable
{
    public void Dispose() => Exit();

    [ReleaseMethod]
    protected abstract void Exit();
}
```

Annotate callback parameters to show whether they can escape the call:

```csharp
public void Subscribe(
    [CallbackLifetime(CallbackLifetimeKind.SUBSCRIPTION)] Action handler)
{
    _handlers += handler;
}

public void Visit([CallbackLifetime(CallbackLifetimeKind.IMMEDIATE)] Action visitor)
    => visitor();
```

Use `DEFERRED` for a callback retained for later invocation, and `SUBSCRIPTION` for a callback retained until unsubscription or disposal.

## Attribute reference

| Attribute | Effect | Use it when |
| --- | --- | --- |
| `Ownership` | States whether a disposable value is borrowed (`UNCHANGED`) or ownership is transferred (`TRANSFERRED`) across a parameter, return, property, or field boundary. | The analyzer default for the boundary does not describe the API, especially when a callee takes responsibility for a parameter, a property stores assigned resources (`OwnershipFlow.INPUT`), or a getter returns a new/shared resource. |
| `ReleaseMethod` | Marks a `virtual` or `abstract` instance method as a disposal template hook invoked by `Dispose` or `DisposeAsync`. | A base class implements `IDisposable` or `IAsyncDisposable` and delegates cleanup to an overridable hook such as `Exit()` or `ExitAsync()`. |
| `CallbackLifetime` | States whether a callback is invoked only during the call (`IMMEDIATE`), kept for a later call (`DEFERRED`), or retained as a subscription (`SUBSCRIPTION`). | A callback can outlive the invoking call, or callers need to know it definitely cannot escape. |

`Ownership` is not a disposal operation; it documents who is responsible for disposal after the boundary. Use `OwnershipFlow.INPUT` and `OUTPUT` only for `ref` parameters and properties with distinct incoming and outgoing contracts.

## Analyzer diagnostics

The analyzer checks both `IDisposable` and `IAsyncDisposable` lifetimes. It reports double disposal, use after disposal or transfer, leaks, borrowed disposal, callback capture that outlives a resource, unobserved asynchronous disposal, and invalid ownership contracts (`TAO001` through `TAO014`).

## Compatibility

Targets .NET 6.0 through .NET 11.0, .NET Framework 4.7.2 and 4.8, and .NET Standard 2.0 and 2.1.

## Related documentation

- [Repository overview](../README.md)

## License

Licensed under the [GNU Lesser General Public License v3.0](../COPYING.LESSER).
