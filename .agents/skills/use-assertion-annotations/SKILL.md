---
name: use-assertion-annotations
description: >-
  Enforce and document parameter preconditions backed by TedToolkit.Assertions using
  source-generated *PreconditionAttribute attributes from TedToolkit.Annotations.Assertions.
  Use when a project references TedToolkit.Annotations.Assertions and declares or enforces
  assertion-backed parameter contracts.
---

# Use TedToolkit.Annotations.Assertions

Pair `TedToolkit.Assertions` assertion items with source-generated `*PreconditionAttribute`
parameter attributes so parameter preconditions are both caller-visible and checked in the method
body by the bundled Roslyn analyzer.

## Steps

1. Confirm that the active project references `TedToolkit.Annotations.Assertions` (and `TedToolkit.Assertions`); otherwise report the failed package gate.
2. Identify the `IAssertionItem<T>` assertion items available in scope. The bundled source generator emits a `*PreconditionAttribute` for each assertion item:
   - Attribute-compatible parameter types keep their original types.
   - Other parameter types are represented as `string`.
   - Generic assertion items emit both a generic attribute and a non-generic `string`-parameterized attribute, each ending with an optional `Type` exception parameter.
3. Apply the generated attribute directly on method parameters (for example, `[BeGreaterThanPrecondition(0)] int limit`).
4. Ensure the method body actually enforces the declared precondition using the corresponding `TedToolkit.Assertions` call, or apply the bundled analyzer's code fix to insert the assertion automatically.
5. For broader API contract annotations (`PreconditionAttribute`, `PostconditionAttribute`, `BehaviorCase`, etc.), use the companion `use-documentation-annotations` skill shipped in `TedToolkit.Annotations.Documentations`.

## Verification

- Build the project in Release or Debug configuration and confirm no `TedToolkit.Annotations.Assertions` analyzer warnings/errors remain for unenforced preconditions.
- Run the project's unit tests to confirm invalid arguments trigger the expected assertion failure / exception type.
