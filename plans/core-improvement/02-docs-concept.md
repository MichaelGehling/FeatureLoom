# 02 – Documentation Concept

Sub-plan of [00-overview.md](00-overview.md), phases 2 and 6.

## Structure
```
README.md                                  central access point (rewrite)
FeatureLoom.Core/<Namespace>/README.md     manual entry per namespace (required)
FeatureLoom.Core/<Namespace>/docs/NN-*.md  optional topic pages for complex areas
```
- Every namespace folder has exactly one `README.md` as entry point. Topic pages are linked from it, never only from elsewhere.
- Existing manuals are aligned, not rewritten: Helpers, MessageFlow, LogStorage (move `FileFormats.md` to `LogStorage/docs/`), Serialization (add `Serialization/README.md` as entry: JSON → `docs/README.md`, plus the non-JSON parts).
- Contributor rules stay in `.github/`; manuals are for users only.

## Manual template (`<Namespace>/README.md`)
1. `# FeatureLoom.<Namespace>` + one sentence purpose.
2. Status line: `Stable` / `Preview` / `Legacy` / `Planned for removal` (+ link to the plan if not stable).
3. Contents.
4. Quick start: smallest useful compilable example.
5. Core concepts: the mental model in a few paragraphs.
6. Benefits and comparison: benefit list starting with "Part of one library" (concrete integrations), plus a neutral table `Alternative | Focus | Compared with FeatureLoom` (BCL, common libraries).
7. Feature catalog: table type → purpose → link to section.
8. Usage per feature / common patterns: short examples.
9. Thread safety, allocations, sync vs. async behavior.
10. Target framework notes (differences on net48/netstandard2.0).
11. Pitfalls / limits.
12. Related namespaces.

Small namespaces may merge sections 5–8. Style: short sentences, facts, no marketing; the benefits chapter states verifiable properties only, names FeatureLoom limitations as facts (without implying the alternative is generally better), and cites performance only with links to measured benchmarks.

## Snippet checking
- Every manual example also exists as a test in `FeatureLoom.Tests/<Namespace>/<Namespace>GuideTests.cs` (precedent `LogStorageGuideTests`, keeps the mirrored test layout), one test per manual section. Keeps examples compilable and correct (also resolves the open point in `serialization-docs.md`).

## XML comment rules (primary AI documentation, D5)
- All public/protected members of public types: `<summary>`, `<param>`, `<typeparam>`, `<returns>`, `<exception>` for thrown exceptions.
- Summaries describe behavior and contract, not the name ("Returns … or null if …"). State defaults, units (ms, bytes, ticks) and ranges.
- Types: `<remarks>` with thread safety, ownership/disposal, sync-context behavior of async members, allocation behavior on hot paths.
- Main entry points: `<example>` with a minimal snippet.
- Interface implementations and overrides: `<inheritdoc/>` unless behavior differs.
- Cross-links with `<see cref="…"/>`; link the manual in the remarks of the main entry types.
- Polyfills/internal helpers: no requirement.

## Enforcing XML completeness
- Today `NoWarn 1591` hides missing docs globally.
- Done: `NoWarn 1591` removed from the Core csproj; root `.editorconfig` sets `dotnet_diagnostic.CS1591.severity = none`, finished folders get a `[FeatureLoom.Core/<Namespace>/**.cs]` section with `warning`. Verified on all four Core TFMs (experiment with `Time/`: warnings only from that folder).
- Goal: once all namespaces are finished, CS1591 is a warning everywhere (Storages excluded while frozen).

## Root README (rewrite)
Current content is outdated (mentions Newtonsoft-based serialization, Workflows, Supervision, Diagnostics; misses LogStorage details, new JSON serializer, Synchronization primitives).
Sections:
1. What FeatureLoom is (3–5 lines) and design principles (lean, performance, sync + async).
2. Packages and target frameworks (Core, Web, Forms, Deprecated; net48/netstandard2.0/2.1/net8/net10/net11; package policy).
3. Installation + 5-minute tour (one tiny example each for MessageFlow, JSON, LogStorage, Synchronization).
4. Namespace map: table namespace → purpose → status → link to manual.
5. Performance notes with links to benchmark results.
6. Building, testing, contributing; license.
- Packaging (phase 6): `PackageReadmeFile` = a package variant of the root README with absolute GitHub links (nuget.org can't resolve relative links). Manuals stay on GitHub for now (D5).

## Steps
| # | Step | Status |
|---|---|---|
| 1 | Template + rules as new skill `.github/skills/documentation.md` (registered in `copilot-instructions.md`) | ✅ |
| 2 | CS1591 per-folder mechanism verified and set up | ✅ |
| 3 | Snippet test convention `<Namespace>GuideTests` (in the documentation skill) | ✅ |
| 4 | Root README skeleton with namespace map (links filled as manuals appear); tour mirrored by `ReadmeGuideTests` | ✅ |
| 5 | Align existing manuals (Helpers, MessageFlow, LogStorage, Serialization) to the template | ✅ status lines, TFM notes, related namespaces; `LogStorage/docs/FileFormats.md`; new `Serialization/README.md` + `SerializationGuideTests` |
| 6 | Root README final, `PackageReadmeFile` | ⬜ |
