# TedToolkit.Annotations.Const

Declare and verify C++-inspired object-graph immutability contracts. The bundled analyzer is enabled by default in `balanced` mode, reporting writes, incompatible calls, and escapes that violate a `Const` contract.

## Install

```shell
dotnet add package TedToolkit.Annotations.Const
```

No separate analyzer package or configuration is required.

## Use

Apply `[Const]` to a type (`class`, `struct`, `interface`, or `record`), parameter, method, property, field, or return value. `DEPTH0_OR_GREATER` (the default `ConstDepth.ALL`) means the annotated object and every reachable member depth must not be mutated:

```csharp
using TedToolkit.Annotations.Const;

public sealed class Printer
{
    [Mutable]
    private int _renderCount;

    [Const]
    private readonly Order _defaultOrder = new();

    [Const(ConstDepth.DEPTH0_OR_GREATER)]
    [return: Const]
    public Order Describe([Const] Order order)
    {
        _renderCount++; // Allowed because _renderCount is [Mutable].
        // order.Status = Status.Processed; // TAC300: mutation at depth 1 is not allowed.
        return order;
    }
}
```

For a local contract, wrap the assignment with `AsConst.Local`:

```csharp
var snapshot = AsConst.Local(order, ConstDepth.DEPTH1_OR_GREATER);
```

`DEPTH0` protects the parameter variable (or direct fields of `this`) itself; `DEPTH1` protects one member hop, and each next depth adds one further hop. Depth 31 (`DEPTH31` / `DEPTH31_OR_GREATER`) saturates to protect depth 31 and all greater object-graph depths (`31+`), so `DEPTHn_OR_GREATER` and `ConstDepth.ALL` protect unbounded object-graph depth.

## Defaults & Elision

You do not need to annotate every parameter or member. `TedToolkit.Annotations.Const` infers defaults from declaration shapes and type-level contracts:

| Position / Pattern | Default behavior | Opt-out / Override |
| --- | --- | --- |
| **Type-level `[Const]`** (`class`, `struct`, `interface`, `record`) | Instance methods and properties default to `[Const]` (excluding constructors, `init` accessors, and static members); values (locals, parameters, fields, returns) inherit protection at `DEPTH1+` | Mark specific fields or members `[Mutable]` (cannot weaken inherited interface/base `[Const]`) |
| **`in` / `ref readonly` parameter** (`balanced` & `strict`) | Treated as `[Const]` (protects the referenced object graph, not just the `readonly` alias) | Mark parameter `[Mutable]` |
| **`Equals`, `GetHashCode`, `ToString`, `CompareTo`** | Treated as read-only at call sites (`balanced` & `strict`) and checked in `strict` mode | Mark override or parameter `[Mutable]` |
| **Unannotated property accessors** | Getters are treated as read-only at call sites (`balanced`); `strict` mode also enforces `ALL` on getters and `DEPTH1_OR_GREATER` on setters | Annotate accessor explicitly or mark `[Mutable]` |
| **Deeply immutable types & `readonly struct`** | Primitives, enums, `string`, BCL immutables, and sealed all-`readonly` immutable graphs are exempt from mutation/escape checks; `readonly` value-type members guarantee `DEPTH0` | — |

## Core Scenarios & Examples

### 1. Type-level `[Const]` and `[Mutable]` Opt-out

```csharp
[Const]
public sealed class Snapshot
{
    public int Value;

    [Mutable]
    private int _accessCount;

    public Snapshot(int value) => Value = value;

    public int Read()
    {
        _accessCount++; // Allowed: [Mutable] field.
        return Value;
    }

    [Mutable]
    public void Reset(int value) => Value = value;
}

void Inspect(Snapshot snapshot)
{
    // snapshot.Value = 1; // TAC300: Snapshot values default to [Const(DEPTH1_OR_GREATER)].
    // snapshot.Reset(1);  // TAC304: calling [Mutable] member on protected Snapshot.
    _ = snapshot.Read();
}
```

### 2. Return & View Escape Prevention (`TAC306`)

```csharp
[return: Const]
Node SafeGetChild([Const] Node node) => node.Child;

// Node LeakChild([Const] Node node) => node.Child; // TAC306: discards Const contract.

void ReadViews([Const] int[] numbers, [Const] List<Node> nodes)
{
    ReadOnlySpan<int> ro = numbers;         // Allowed.
    var roList = nodes.AsReadOnly();        // Allowed; elements remain protected.
    // Span<int> bad = numbers;             // TAC306: mutable view discards Const.
    // var copy = nodes.ToList();           // TAC306: mutable materialization discards Const.
    // roList[0].Value = 1;                 // TAC300: element mutation is still blocked.
}
```

### 3. `in` / `ref readonly` Parameters & Standard Read-only Methods

```csharp
sealed class Sample
{
    public static int ReadIn(in Node node)
    {
        // node.Value = 1; // TAC300 in balanced/strict: `in` protects the target graph.
        _ = node.ToString();
        _ = node.GetHashCode();
        return node.Value;
    }
}
```

## Configuration

Control analyzer strictness per-file or globally in `.editorconfig`:

```ini
[*.cs]
tedtoolkit_const_mode = balanced # disabled | annotated_only | balanced | strict
```

Or globally in MSBuild:

```xml
<PropertyGroup>
  <TedToolkitConstMode>balanced</TedToolkitConstMode>
</PropertyGroup>
```

- `balanced` (default): Enforces explicit, inherited, and type-level `[Const]` contracts, `AsConst.Local`, `in`/`ref readonly` parameter defaults, and built-in immutability, LINQ, view, and collection contracts; treats unannotated property getters and `Equals`/`GetHashCode`/`ToString`/`CompareTo` as read-only at call sites without checking unannotated getter or standard object-method bodies.
- `annotated_only`: Enforces only explicit, inherited, and type-level `[Const]` contracts and `AsConst.Local`, without enforcing `in`/`ref readonly` defaults, standard object-method defaults, or reporting unverifiable external calls (`TAC305`).
- `strict`: Additionally enforces default contracts on unannotated property accessors (`ALL` for getters, `DEPTH1_OR_GREATER` for setters) and unannotated `Equals`/`GetHashCode`/`ToString`/`CompareTo` bodies.
- `disabled`: Disables const diagnostics. (The legacy `<TedToolkitEnableConstAnalysis>` MSBuild property is also supported: `false` maps to `disabled` and `true` maps to `strict`.)

## Attribute reference

| Attribute | Effect | Use it when |
| --- | --- | --- |
| `Const` | Declares selected object-graph depths must not be mutated; the analyzer reports incompatible writes, calls, and escapes. | An API observes data without changing it, a type/field/return value exposes protected state, or an instance member must preserve part of its own state. Apply it to classes, structs, interfaces, methods, properties, parameters, fields, and return values. |
| `Mutable` | Exempts an internal auxiliary field from enclosing `Const` checks (like C++ `mutable`), or opts a member, parameter, or return value out of type-level or default `Const` protection. | A logically read-only method updates an internal cache, lock, or counter, or a member/parameter/`in` parameter intentionally opts out of default `Const`. Never combine with `Const` or weaken an inherited `Const` contract. |

Use the narrowest depth that expresses the contract. Do not apply `[Const]` to an `out` parameter: their value is produced by the callee, not supplied by the caller.

## Analyzer diagnostics

| ID | Severity | Description | CodeFix |
| --- | --- | --- | --- |
| `TAC300` | Error | Mutation at a protected depth violates a `Const` contract | — |
| `TAC301` | Error | `Const` cannot annotate an `out` parameter | — |
| `TAC302` | Error | `AsConst.Local` usage is invalid | — |
| `TAC303` | Hidden | Const contract can be generated from annotated invocations | Generate Const contract |
| `TAC304` | Error | Source method or constructor requires a compatible `Const` contract | — |
| `TAC305` | Info | External method or delegate has no compatible `Const` contract | — |
| `TAC306` | Error | Assignment, return, or mutable view (`Span<T>` / `Memory<T>`) discards a `Const` contract | — |
| `TAC307` | Error | `Const` contract weakens an inherited contract or conflicts with `[Mutable]` | — |
| `TAC308` | Warning | `ConstDepth.DEPTH0` alone on a by-value parameter only prevents local reassignment | — |

## Compatibility

Targets .NET 6.0 through .NET 11.0, .NET Framework 4.7.2 and 4.8, and .NET Standard 2.0 and 2.1.

## Related documentation

- [Repository overview](../README.md)

## License

Licensed under the [MIT License](../LICENSE).