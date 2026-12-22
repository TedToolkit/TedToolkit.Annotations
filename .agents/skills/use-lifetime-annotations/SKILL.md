---
name: use-lifetime-annotations
description: >-
  Specify Rust-inspired affine ownership, non-lexical borrowing, and release lifetime contracts
  with TedToolkit.Annotations.Lifetime ([Owned], [Borrow], [Release]).
---

# Use TedToolkit.Annotations.Lifetime

Express resource ownership, non-owning borrows, and release hooks with three minimal attributes:
`[Owned]`, `[Borrow]`, and `[Release]`.

## Defaults & Elision (Annotate Only What Differs)

Resource types (`IDisposable`, `IAsyncDisposable` excluding `Task`, or types with an instance `[Release]` method) and `[Borrow]`-annotated view types follow these defaults without explicit attributes:

- **Method returns & `out` parameters**: Resource returns and non-`Try*` `out` parameters default to `[return: Owned]` / `[Owned]`; `bool Try*(out Resource?)` and `[NotNullWhen(true)]` default to `[Owned(true)]` (while collection `TryGetValue`/`TryPeek` default to `[Borrow]`); `[Borrow]` view types and `ref struct` views on resource types default to `[return: Borrow]` / `[Borrow]`.
- **Properties & static/external fields**: Instance resource/`[Borrow]`/`ref struct` reads default to `[Borrow]` (`this`); static resource/`[Borrow]` properties and fields default to `[Borrow(Static = true)]`.
- **`leaveOpen` convention**: A single resource parameter paired with `bool leaveOpen` on a resource constructor or factory defaults to `[Owned(nameof(leaveOpen), false)]`.
- **Borrow source elision**: Instance borrows without `[Borrow]` parameters bind to `this`; parameterless `static` borrows default to `Static = true`; `static` methods/constructors with a single candidate host parameter automatically bind to that parameter (use explicit `[Borrow]` when multiple candidates exist, or `Static = true` when key-only).
- **Members & `ReleasedBy`**: Resource fields and auto-properties assigned owned resources are inferred as `[Owned]`; `[return: Owned(ReleasedBy = nameof(Return))]` automatically treats the matching `Return(...)` parameter as `[Release]`.

## Usage

- **`[Owned]`**: Transfers affine ownership into a parameter, field, property, return value, or escaping callback.
  - `[Owned(true)]` on an `out` parameter transfers ownership only when the `bool`-returning method returns `true`.
  - `[Owned(nameof(leaveOpen), false)]` transfers ownership only when `leaveOpen == false`; otherwise the wrapper borrows the resource.
  - `[return: Owned(ReleasedBy = nameof(Return))]` marks non-disposable rented resources.
- **`[Borrow]`**: Declares a non-owning borrow bound to a host lifetime (supports non-disposable views).
  - `[Borrow]` on an instance member without `[Borrow]` parameters defaults to borrowing `this`.
  - `[Borrow]` on a parameter binds the return value, constructed instance, or `[Borrow] out` parameter to that parameter's lifetime (multiple `[Borrow]` parameters allowed; set `IncludeThis = true` on the return/`out` attribute to also borrow `this`).
  - `[Borrow]` on a parameterless `static` member or `[Borrow(Static = true)]` marks process-wide or externally managed resources that never dangle.
- **`[Release]`**: Marks `virtual`/`abstract` disposal template hooks (`Exit()`/`ExitAsync()`), non-disposable instance release methods, or terminal return sinks (`Return([Release] byte[] array)`).

## Configuration

Set strictness in `.editorconfig`:

```ini
tedtoolkit_lifetime_mode = balanced # disabled | annotated_only | balanced | strict
```
