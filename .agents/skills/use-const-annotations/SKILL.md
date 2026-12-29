---
name: use-const-annotations
description: >-
  Specify C# object-graph non-mutation contracts with TedToolkit.Annotations.Const. Use when a
  project that references the package needs a verifiable read-only boundary for a type, parameter,
  method, property, field, return value, or local alias.
---

# Use TedToolkit.Annotations.Const

Make the real mutation boundary explicit. Read
[attribute-arguments.md](references/attribute-arguments.md) before drafting annotation text.
Keep resource ownership, callback lifetime, and operational behavior separate from the non-mutation contract.

## Steps

1. Confirm that the active project references `TedToolkit.Annotations.Const`; otherwise report the
   failed package gate.
2. Trace assignments, aliases, property access, and invoked members for every in-scope contract.
   Complete when the deepest protected graph edge and every possible write are accounted for.
3. Draft the narrowest accurate depth with equivalent XML documentation. Show the draft and wait
   for explicit approval before editing source.
4. After approval, build with the analyzer. Complete when the selected depth is proved, overrides
   and interface implementations compose correctly, and every remaining diagnostic is explained.

## Usage

```csharp
[Const(ConstDepth.DEPTH0_OR_GREATER)]
public string Describe([Const] Order order) => order.Customer.Name;

var snapshot = AsConst.Local(order, ConstDepth.DEPTH1_OR_GREATER);
```

- `[Const]` targets `Class | Struct | Interface | Method | Property | Parameter | Field | ReturnValue`.
- `[Mutable]` targets `Method | Property | Parameter | Field | ReturnValue` (like C++ `mutable` on
  fields, or explicit opt-out from type-level/default `[Const]` on members, parameters, and returns).
- `DEPTH0` on a parameter protects reassignment of that parameter variable (use `DEPTH1` or
  `DEPTH1_OR_GREATER` on by-value parameters to avoid `TAC308`); each deeper value protects one
  further member access, and `DEPTH31` saturates to protect depth 31 and all greater depths (`31+`).
- On an instance method or type, `DEPTH0` protects direct state on `this`. Prefer `DEPTHn_OR_GREATER`
  for a depth and every deeper depth, or the default `ALL` only when the whole reachable graph is
  truly non-mutating. Do not apply `[Const]` to an `out` parameter (`TAC301`).

### Modes & Defaults

The analyzer runs by default in `balanced` mode (`tedtoolkit_const_mode` in `.editorconfig` or
`TedToolkitConstMode` in MSBuild; `disabled | annotated_only | balanced | strict`):

- `balanced` (default): enforces explicit, inherited, and type-level `[Const]` contracts,
  `AsConst.Local`, `in` / `ref readonly` parameter defaults, and built-in immutability/LINQ/view
  contracts; treats unannotated property getters and `Equals`/`GetHashCode`/`ToString`/`CompareTo`
  as read-only at call sites without checking unannotated getter or standard object-method bodies.
- `annotated_only`: checks only explicit, inherited, and type-level `[Const]` contracts and
  `AsConst.Local`, without enforcing `in`/`ref readonly` defaults, standard object-method defaults,
  or reporting `TAC305` on external calls.
- `strict`: additionally checks unannotated property bodies (`ALL` for getters, `DEPTH1_OR_GREATER`
  for setters) and unannotated `Equals`/`GetHashCode`/`ToString`/`CompareTo` bodies.

## Apply the contract deliberately

Use a type-level `[Const]` contract for immutable models/interfaces, a parameter contract for
caller-owned objects (`in` / `ref readonly` parameters default to `[Const]` in `balanced` and
`strict` modes), a method or field contract for instance or static state, `[return: Const]` when
returning protected mutable objects (`TAC306` prevents discarding contracts on return/storage/views),
`[Mutable]` for internal caches/locks or opting out of default/type-level `[Const]` (never combine
with `[Const]` or weaken an inherited contract: `TAC307`), and `AsConst.Local` for a scoped
read-only alias.

## Verify the result

Treat a `TAC305` diagnostic on an external call as an unresolved proof obligation until that API's
behavior is established, and ensure `TAC300`–`TAC308` are resolved or intentionally justified.