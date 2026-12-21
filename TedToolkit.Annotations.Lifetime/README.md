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

## Core Scenarios & Examples

### 1. Affine Ownership, Moves, and `using` Lock-In (`[Owned]`)

Moving an owned resource into an `[Owned]` parameter, field, or property transfers disposal responsibility and invalidates the previous local variable (`TAL003` on subsequent use or double move). A `using`-managed resource cannot be moved (`TAL011`) or returned (`TAL005`).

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

    public void Dispose() => Current?.Dispose();
}

void Example(Cache cache)
{
    var stream = new MemoryStream();
    cache.Store(stream);
    // stream.WriteByte(1); // TAL003: ownership already moved to cache
}
```

### 2. NLL Borrowing, Transitive & Multi-Source Borrows, and Static Lifetime (`[Borrow]`)

`[Borrow]` works on both disposable and non-disposable types and permits multiple simultaneous borrows. Under NLL, a borrow ends at its last reachable use:

```csharp
using TedToolkit.Annotations.Lifetime;

public sealed class RaiiGuard<T> : IDisposable where T : IDisposable
{
    [Owned]
    private T _value;

    internal RaiiGuard([Owned] T value) => _value = value;

    // Instance members without [Borrow] parameters default to borrowing `this`.
    [Borrow]
    public T Value => _value;

    public void Dispose() => _value.Dispose();
}

void NllExample([Owned] RaiiGuard<MemoryStream> guard)
{
    var b1 = guard.Value;
    var b2 = guard.Value; // Multiple simultaneous borrows are allowed.
    b1.WriteByte(1);
    b2.WriteByte(2);      // Last use of b1 & b2; borrows end here.
    guard.Dispose();      // Valid!
}
```

Bind non-disposable views, transitive borrows, primary-constructor wrappers, owned-wrapper factories, multi-source borrows, or static shared resources cleanly by annotating parameters directly (no `nameof` strings):

```csharp
public sealed class ReadOnlyView { }

public sealed class DisposableReader([Borrow] Stream stream) : IDisposable
{
    public void Dispose() { }
}

public sealed class ViewHost : IDisposable
{
    // Combines `this` and `other` as borrow hosts.
    [return: Borrow(IncludeThis = true)]
    public ReadOnlyView Combine([Borrow] ReadOnlyView other) => new();

    public void Dispose() { }
}

public static class Views
{
    [return: Borrow]
    public static ReadOnlyView Slice([Borrow] byte[] buffer) => new();

    [return: Borrow]
    public static MemoryStream Pick([Borrow] MemoryStream a, [Borrow] MemoryStream b) => a;

    // Returns an owned DisposableReader (caller must dispose) that borrows `stream`.
    public static DisposableReader CreateReader([Borrow] Stream stream) => new(stream);

    [return: Borrow]
    public static Stream NullStream() => Stream.Null;

    [return: Borrow(Static = true)]
    public static Stream GetCached(string key) => Stream.Null;
}
```

### 3. `ref` Ownership Swap and Consume-and-Clear (`[Owned] ref` / `[Release] ref`)

```csharp
public static class StreamOps
{
    public static void Swap([Owned] ref MemoryStream current)
    {
        current.Dispose();
        current = new MemoryStream();
    }

    public static void DisposeAndClear([Release] ref MemoryStream? current)
    {
        current?.Dispose();
        current = null;
    }
}
```

### 4. Conditional Ownership (`Try*` and `leaveOpen`)

```csharp
public sealed class Factory
{
    public bool TryOpen([Owned(true)] out FileStream? stream)
    {
        stream = File.OpenRead("data.bin");
        return true;
    }
}

public sealed class Wrapper : IDisposable
{
    // Takes ownership when leaveOpen == false; borrows stream when leaveOpen == true.
    public Wrapper([Owned(nameof(leaveOpen), false)] Stream stream, bool leaveOpen = false) { }

    public void Dispose() { }
}
```

### 5. Non-Disposable Rent/Release and Cross-Assembly `[Release]` Hooks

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

### 6. Scoped vs. Escaping Callbacks

Ordinary / `[Borrow]` delegate parameters are scoped and may safely capture local resources. `[Owned]` delegate parameters, `+=` event subscriptions, and `Task.Run` / `Timer` callbacks escape the call and forbid capturing short-lived local owned or borrowed resources (`TAL010`), including method groups such as `ms.Flush`:

```csharp
public sealed class Runner
{
    public void RunScoped(Action action) => action();
    public void Subscribe([Owned] Action action) { }
}
```

## Configuration

Control analyzer strictness per-file or globally in `.editorconfig`:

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
| `TAL013` | Warning | Owned member is not released in the containing type's release method | Add member disposal |
| `TAL014` | Error | Invalid lifetime contract | — |
| `TAL015` | Error | Lifetime contract conflicts with base or interface member | — |

## Compatibility

Targets .NET 6.0 through .NET 11.0, .NET Framework 4.7.2 and 4.8, and .NET Standard 2.0 and 2.1.

## Related documentation

- [Repository overview](../README.md)

## License

Licensed under the [GNU Lesser General Public License v3.0](../COPYING.LESSER).
