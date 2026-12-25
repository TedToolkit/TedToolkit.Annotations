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

## Defaults & Lifetime Elision

You rarely need to annotate every member. `TedToolkit.Annotations.Lifetime` infers contracts from **type classification** and **declaration shape**, so you only write attributes when overriding a default or resolving ambiguity.

### Type Categories

1. **Resource types**: `IDisposable`, `IAsyncDisposable` (excluding `Task` / `Task<T>`), or any type declaring an instance `[Release]` method (such as `Close()`).
2. **Borrow view types**: any `class`, `struct`, or `interface` annotated with `[Borrow]`.
3. **Ordinary types**: regular GC types (no default lifetime tracking unless explicitly annotated).

### Default Behavior When Unannotated

| Position | Default behavior | Equivalent attribute | When to annotate explicitly |
| --- | --- | --- | --- |
| **Method return** (resource type) | Transfers ownership to caller | `[return: Owned]` | Returning a non-owning view (`[return: Borrow]` or `[return: Borrow(Static = true)]`) |
| **Method return** (`[Borrow]` type, `ref struct` on a resource type, or non-resource return with `[Borrow]` input) | Borrows from resolved host | `[return: Borrow]` | Adding `this` alongside `[Borrow]` inputs (`IncludeThis = true`) or marking `Static = true` |
| **Instance property / external field read** (resource, `[Borrow]`, or `ref struct` on resource) | Borrows `this` / receiver | `[Borrow]` | Factory-like property returning fresh ownership (`[return: Owned]`) |
| **Static property / static field** (resource or `[Borrow]` type) | Process-wide static borrow | `[Borrow(Static = true)]` | — |
| **Normal parameter** (resource type or delegate) | Scoped borrow (caller keeps ownership; delegate may capture locals) | `[Borrow]` (scoped) | Taking ownership or escaping callback (`[Owned]`), terminal sink (`[Release]`), or disambiguating multi-source borrow (`[Borrow]`) |
| **`out` parameter** (`bool Try*(...)` or `[NotNullWhen(true)]` / `[MaybeNullWhen(false)]` resource) | Transfers ownership only when returning `true` | `[Owned(true)]` | Returning a borrow (`[Borrow]`); standard collection `TryGetValue`/`TryPeek` already default to `[Borrow]` |
| **`out` parameter** (other resource methods) | Unconditional ownership transfer | `[Owned]` | Returning a borrow (`[Borrow]`) |
| **`out` parameter** (`[Borrow]` type) | Borrows from resolved host | `[Borrow]` | Setting `IncludeThis = true` or `Static = true` |
| **`leaveOpen` parameter** (ctor or factory with 1 resource param + `bool leaveOpen`) | Transfers when `leaveOpen == false`, borrows when `true` | `[Owned(nameof(leaveOpen), false)]` | Different parameter name or inverted boolean meaning |
| **Instance fields & auto-properties** (resource type) | Inferred `[Owned]` if assigned an owned value in initializers, ctors, or methods; non-owning if only assigned from normal parameters (e.g. DI) | Member `[Owned]` / `[Borrow]` | Public writable property accepting external ownership (`[Owned]`), or opting out of inference (`[Borrow]`) |
| **`ReleasedBy` target** (`[return: Owned(ReleasedBy = nameof(Return))]`) | Matching parameter on `Return(...)` (or instance method) acts as `[Release]` | `[Release]` on target | — |

### Borrow Source Elision

When a member produces a borrow (via `[return: Borrow]`, `[Borrow] out`, or a `[Borrow]` view type) without explicit `[Borrow]` input parameters:

1. **Instance member**: binds to `this`.
2. **Parameterless `static` member** (or `out`-only `static` method): treated as `Static = true`.
3. **`static` method or constructor with 1 candidate host parameter**: automatically binds to that parameter (Tier 1: resource or `[Borrow]` type; Tier 2: array, `ref struct`, generic type parameter, `Memory<T>` / `ReadOnlyMemory<T>`, or non-`string`/`object`/`Type` reference type).
4. **`static` method with 0 or 2+ candidate host parameters**: reports `TAL014` so you explicitly mark `Static = true` or `[Borrow]` on the intended source parameter(s).

> Explicit attributes that match the defaults are always valid and are useful when documenting public APIs or targeting `annotated_only` mode.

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
    private T _value; // Inferred [Owned] from constructor assignment.

    internal RaiiGuard([Owned] T value) => _value = value;

    // Resource-type instance properties default to borrowing `this`.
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

Use type-level `[Borrow]` on non-disposable view types to eliminate per-method annotations, and use explicit `[Borrow]` / `IncludeThis = true` / `Static = true` when disambiguating multi-source or key-only static factories:

```csharp
[Borrow]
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
    // Single candidate input: elides [Borrow] on `buffer` and `return`.
    public static ReadOnlyView Slice(byte[] buffer, int start) => new();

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

`bool Try*(out Resource?)` (or `[NotNullWhen(true)]`) defaults to `[Owned(true)]`, and a single resource parameter paired with `bool leaveOpen` defaults to `[Owned(nameof(leaveOpen), false)]`. Annotate explicitly only when overriding the convention:

```csharp
public sealed class Factory
{
    // Defaults to [Owned(true)] without needing an attribute.
    public bool TryOpen(out FileStream? stream)
    {
        stream = File.OpenRead("data.bin");
        return true;
    }
}

public sealed class Wrapper : IDisposable
{
    // Defaults to [Owned(nameof(leaveOpen), false)]: owns when false, borrows when true.
    public Wrapper(Stream stream, bool leaveOpen = false) { }

    public void Dispose() { }
}
```

### 5. Non-Disposable Rent/Release and Cross-Assembly `[Release]` Hooks

Marking an instance method with `[Release]` makes the declaring type a managed resource type with the same defaults as `IDisposable`. With `ReleasedBy`, the target release method parameter is linked automatically:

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

    // Automatically treated as a [Release] sink via ReleasedBy.
    public void Return(byte[] array)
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

- `balanced` (default): Analyzes local/member lifetimes with defaults, elision, and built-in BCL contracts (`Task` exemption, `StreamReader`/`BinaryReader` `leaveOpen`, custom `leaveOpen`/`Try*` conventions, collection `TryGetValue`/`TryPeek` and `WeakReference<T>.TryGetTarget`, `IServiceProvider.GetService`/`GetRequiredService`, `await using (x.ConfigureAwait(false))`, `Interlocked.Exchange`/`CompareExchange` and `Volatile.Read`/`Write` ownership transfers, `ArrayPool<T>.Rent`/`Return`, `CancellationTokenSource.Token`, `IMemoryOwner<T>.Memory`, `ref struct` views on resource types, `Task.Run` / event `+=`).
- `annotated_only`: Checks only resources involving explicit lifetime attributes (`[Owned]`, `[Borrow]` including type-level `[Borrow]`, `[Release]` including `[Release]`-method types) or built-in contracts for gradual adoption.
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
