# TedToolkit.Annotations.Lifetime

Inspired by Rust's affine ownership, borrowing, and non-lexical lifetime (NLL) model, `TedToolkit.Annotations.Lifetime` brings zero-runtime-overhead compile-time resource safety to .NET.

- **Ownership & Rent (`[Owned]`)**: Every owned or rented resource must be released or moved at most once. Moving ownership invalidates the previous owner.
- **Borrowing & NLL (`[Borrow]`)**: Multiple simultaneous borrows are allowed (mutability is handled separately by [`TedToolkit.Annotations.Const`](../TedToolkit.Annotations.Const/README.md)). A host cannot be released, moved, or overwritten while any borrow is still live up to its last use.
- **Release (`[Release]`)**: Marks disposal template hooks (`Exit()` / `ExitAsync()`), non-disposable instance release methods, and terminal return sinks (`ArrayPool<T>.Return`).

> Replaces the deprecated `TedToolkit.Annotations.Ownership` package.

## Install

```shell
dotnet add package TedToolkit.Annotations.Lifetime
```

Analysis is enabled by default in `balanced` mode. No separate analyzer package is required.

## Core Attributes

### `[Owned]` — Ownership, Moves, Conditions, and Escaping Callbacks

```csharp
using TedToolkit.Annotations.Lifetime;

public sealed class Cache : IDisposable
{
    [Owned]
    public Stream? Current { get; set; }

    public void Store([Owned] Stream stream)
    {
        Current?.Dispose();
        Current = stream;
    }

    public bool TryOpen([Owned(true)] out FileStream? stream)
    {
        stream = File.OpenRead("data.bin");
        return true;
    }

    public void Subscribe([Owned] Action handler)
    {
        // Escaping callback: callers cannot capture short-lived local resources.
    }

    public void Dispose() => Current?.Dispose();
}
```

Use `[Owned(nameof(leaveOpen), false)]` for `leaveOpen`-style constructors:

```csharp
public sealed class Wrapper([Owned(nameof(leaveOpen), false)] Stream stream, bool leaveOpen = false);
```

### `[Borrow]` — Non-Owning Borrows and Lifetime Binding

`[Borrow]` works on both disposable and non-disposable types:

```csharp
public sealed class RaiiGuard<T> : IDisposable where T : IDisposable
{
    [Owned]
    private T _value;

    internal RaiiGuard([Owned] T value) => _value = value;

    // Defaults to Lifetime.This on instance members.
    [Borrow]
    public T Value => _value;

    public void Dispose() => _value.Dispose();
}

public static class BufferViews
{
    [return: Borrow(nameof(buffer))]
    public static ReadOnlyView Slice(Buffer buffer) => new(buffer);

    [return: Borrow(Lifetime.Static)]
    public static HttpClient GetSharedClient() => SharedClient;
}
```

Under NLL, a borrow ends at its last reachable use:

```csharp
var guard = RaiiGuard.From(new MemoryStream());
var stream = guard.Value;
stream.WriteByte(1); // Last use of 'stream'; borrow ends here.
guard.Dispose();     // Valid!
```

### `[Release]` — Disposal Hooks and Terminal Sinks

```csharp
public abstract class GuardBase : IDisposable
{
    public void Dispose() => Exit();

    [Release]
    protected abstract void Exit();
}

public sealed class BufferPool
{
    [return: Owned(ReleasedBy = nameof(Return))]
    public byte[] Rent(int size) => new byte[size];

    public void Return([Release] byte[] array)
    {
        // Terminal sink: no leak warning inside Return.
    }
}
```

## Configuration

Control analyzer strictness in `.editorconfig` or MSBuild:

```ini
[*.cs]
tedtoolkit_lifetime_mode = balanced # disabled | annotated_only | balanced | strict
```

- `balanced` (default): Analyzes local/member lifetimes with built-in BCL contracts (`Task` exemption, `StreamReader`/`BinaryReader` `leaveOpen`, `ArrayPool<T>.Rent`/`Return`, `CancellationTokenSource.Token`, `IMemoryOwner<T>.Memory`, `Task.Run` / event `+=`).
- `annotated_only`: Checks only resources involving explicit lifetime annotations or built-in contracts for gradual adoption.
- `strict`: Enforces full analysis without conservative fallbacks.
- `disabled`: Disables lifetime diagnostics.

## Diagnostics & Code Fixes

| ID | Severity | Description | CodeFix |
| --- | --- | --- | --- |
| `TAL001` | Error | Resource is released more than once | — |
| `TAL002` | Error | Resource is used after release | — |
| `TAL003` | Error | Resource is used or transferred again after ownership moved | — |
| `TAL004` | Warning | Locally owned resource is not released or transferred | Add `using` / `await using` |
| `TAL005` | Error | Released or `using`-managed resource is returned | — |
| `TAL006` | Warning | Owned resource or member is overwritten before release | — |
| `TAL007` | Warning | `DisposeAsync()` result is not awaited or returned | Add `await` |
| `TAL008` | Error | Borrowed resource cannot be released or moved | — |
| `TAL009` | Error | Borrow lifetime violation (host released while live or borrow escapes) | — |
| `TAL010` | Error | Escaping callback captures a short-lived local resource | — |
| `TAL011` | Error | Ownership cannot be moved out of a `using`-managed resource | — |
| `TAL012` | Warning | Type owning a member lacks a compatible release contract | — |
| `TAL013` | Warning | Owned member is not released in the type's release method | Add member disposal |
| `TAL014` | Error | Invalid lifetime contract | — |
| `TAL015` | Error | Lifetime contract conflicts with base or interface member | — |

## Compatibility

Targets .NET 6.0 through .NET 11.0, .NET Framework 4.7.2 and 4.8, and .NET Standard 2.0 and 2.1.

## Related documentation

- [Repository overview](../README.md)

## License

Licensed under the [GNU Lesser General Public License v3.0](../COPYING.LESSER).
