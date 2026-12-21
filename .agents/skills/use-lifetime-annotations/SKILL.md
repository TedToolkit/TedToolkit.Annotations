---
name: use-lifetime-annotations
description: >-
  Specify Rust-inspired affine ownership, non-lexical borrowing, and release lifetime contracts
  with TedToolkit.Annotations.Lifetime ([Owned], [Borrow], [Release]).
---

# Use TedToolkit.Annotations.Lifetime

Express resource ownership, non-owning borrows, and release hooks with three minimal attributes:
`[Owned]`, `[Borrow]`, and `[Release]`.

## Usage

- **`[Owned]`**: Transfers affine ownership into a parameter, field, property, return value, or escaping callback.
  - `[Owned(true)]` on an `out` parameter transfers ownership only when the `bool`-returning method returns `true`.
  - `[Owned(nameof(leaveOpen), false)]` transfers ownership only when `leaveOpen == false`; otherwise the wrapper borrows the resource.
  - `[return: Owned(ReleasedBy = nameof(Return))]` marks non-disposable rented resources.
- **`[Borrow]`**: Declares a non-owning borrow bound to a host lifetime (supports non-disposable views).
  - `[Borrow]` on an instance member defaults to `Lifetime.This`.
  - `[Borrow(nameof(buffer))]` binds to a specific parameter (multiple sources allowed).
  - `[Borrow(Lifetime.Static)]` marks process-wide or externally managed resources that never dangle.
- **`[Release]`**: Marks `virtual`/`abstract` disposal template hooks (`Exit()`/`ExitAsync()`), non-disposable instance release methods, or terminal return sinks (`Return([Release] byte[] array)`).

## Configuration

Set strictness in `.editorconfig`:

```ini
tedtoolkit_lifetime_mode = balanced # disabled | annotated_only | balanced | strict
```
