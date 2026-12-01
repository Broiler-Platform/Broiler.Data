# Design Principles: Broiler.Data

Broiler.Data adheres to the fundamental architectural philosophy of the Broiler platform:

1. **Asymptotic Simplicity:** Every component should approach the simplicity of a "Hello World" application.
2. **Independent Comprehensibility:** Individual projects should be understandable in isolation without requiring knowledge of the wider Broiler ecosystem.
3. **Bounded Source Complexity:** Individual projects should remain strictly compact (well below 2.6 MB of human-authored source code).
4. **Local Reasoning:** Reading and changing code must require understanding as little unrelated code as possible.

Complexity must emerge from **composition**, not unnecessary abstraction.

---

## 1. Asymptotic Simplicity

A storage engine should not begin with complex storage hierarchies, buffer pools, write-ahead logs, or query engines. Instead, the core abstraction begins with a key-value interface that can be understood in 30 seconds.

- If an interface can be expressed with 4 essential operations (`Put`, `Get`, `Delete`, `Contains`), it should not contain 20 convenience methods.
- Methods should have unmistakable parameters and return types.
- The default behavior should be the most deterministic and least surprising behavior possible.

## 2. Independent Comprehensibility

Any engineer inspecting `Broiler.Data.Core` or `Broiler.Data.Memory` should be able to comprehend the entire data flow and guarantees without consulting any other repository or module in the Broiler ecosystem.

- Zero third-party runtime dependencies.
- Rely purely on standard .NET runtime primitives (`System.Collections.Concurrent`, `System`, `System.Threading`).
- Contracts and data boundaries are self-contained.

## 3. Bounded Source Complexity

Monolithic database engines collapse under the weight of accumulated abstractions, indirection layers, and speculative hooks. Broiler enforces bounded source complexity.

- Codebases must remain compact and auditable in a single sitting.
- No class hierarchies where a simple struct or concrete class suffices.
- No unused abstractions, factory-factories, or speculative plugin hooks.

## 4. Local Reasoning

When modifying a line of code or debugging a behavior in `Broiler.Data`, the developer should not need to trace global state, thread-local hidden contexts, ambient singletons, or deep inheritance graphs.

- All state is encapsulated within the store instance.
- Explicit parameters and explicit return values.
- Explicit lifetime managed via `IDisposable`.
- Mutation isolation guarantees that caller-side changes cannot leak into store state.

## 5. Composition Over Abstraction

Higher-level storage concepts (indexing, secondary lookups, structured document models, persistent log-structured merge trees, transactions) must be composed on top of minimal, rock-solid primitives rather than baked into the base contract.

Speculative extensibility is strictly avoided. Every abstraction must justify its existence against a current, concrete requirement.
