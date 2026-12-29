---
applyTo: "README.md,FeatureLoom.Core/**/*.md,FeatureLoom.Core/**/*.cs"
---
# Documentation

User manuals and XML comments for `FeatureLoom.Core`. Plan and status: `plans/core-improvement/02-docs-concept.md`.
XML comments are the primary documentation for AI tools of package consumers (they ship in the NuGet package), so they must be complete on their own.

## Structure
- Root `README.md`: central access point with the namespace map. Every manual is reachable from there.
- `FeatureLoom.Core/<Namespace>/README.md`: the manual entry point of a namespace (exactly one per folder).
- `FeatureLoom.Core/<Namespace>/docs/NN-topic.md`: optional topic pages for complex areas, always linked from the namespace `README.md`.
- Manuals are for users. Contributor rules belong in `.github/`, plans in `plans/`.

## Manual template (`<Namespace>/README.md`)
1. `# FeatureLoom.<Namespace>` and one sentence purpose.
2. Status line: `Stable`, `Preview`, `Legacy` or `Planned for removal`; link the plan if not stable.
3. Contents.
4. Quick start: the smallest useful compilable example.
5. Core concepts: the mental model in a few paragraphs.
6. Benefits and comparison (`## Benefits and Comparison`): benefit list starting with **Part of one library** (concrete integrations with other FeatureLoom namespaces), then a table `Alternative | Focus | Compared with FeatureLoom` (BCL, common libraries). The table is neutral: the focus of the alternative, then what FeatureLoom adds or lacks as facts. Don't imply that the alternative is the better choice for its focus area; FeatureLoom often covers it as well.
7. Feature catalog: table type → purpose → link to section.
8. Usage per feature / common patterns: short examples.
9. Thread safety, allocations, sync vs. async behavior.
10. Target framework notes (differences on net48/netstandard2.0, net11-only features).
11. Pitfalls and limits.
12. Related namespaces.

Small namespaces may merge sections 5–8. Short sentences, facts, no marketing. In the benefits chapter, state only verifiable properties, name real FeatureLoom limitations as facts, and make performance claims only with a link to measured benchmark results.

## Snippets
- Every manual example is mirrored by a test in `FeatureLoom.Tests/<Namespace>/<Namespace>GuideTests.cs` (precedent: `LogStorageGuideTests`), one test per section, named after it. The root README tour is mirrored by `FeatureLoom.Tests/ReadmeGuideTests.cs`. Change manual and test together.
- Snippets use the public API only and must compile as shown (apart from omitted `using`s).

## XML comment rules
- All public/protected members of public types: `<summary>`, `<param>`, `<typeparam>`, `<returns>`, `<exception>` for exceptions thrown by the member itself.
- Describe behavior and contract, not the name: "Returns … or null if …". State defaults, units (ms, bytes, ticks) and valid ranges.
- Types: `<remarks>` covering thread safety, ownership/disposal, sync-context behavior of async members and allocation behavior on hot paths, where relevant.
- Main entry types: `<example>` with a minimal snippet and a link to the manual in `<remarks>`.
- Overrides and interface implementations: `<inheritdoc/>` unless the behavior differs.
- Cross-link with `<see cref="…"/>`; use `<paramref>`/`<typeparamref>` for parameters.
- Internal helpers and polyfills: no requirement; comment only what is non-obvious.

## Enforcing completeness
- CS1591 is off globally in `.editorconfig`. When a namespace folder has complete XML docs, add a section to `.editorconfig`:
  ```
  [FeatureLoom.Core/<Namespace>/**.cs]
  dotnet_diagnostic.CS1591.severity = warning
  ```
  and make sure the Core build shows no CS1591 warning for it (verified to work on all Core TFMs).
- Storages is excluded while frozen.
