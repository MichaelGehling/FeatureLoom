# Copilot Instructions

FeatureLoom — a multi-target .NET utility library (.NET Framework 4.8, netstandard2.0/2.1, .NET 8, .NET 10, .NET 11).  
Solution: `FeatureProjects.sln`.  

| Project | Role |
|---|---|
| `FeatureLoom.Core` | main library (serialization, collections, helpers) |
| `FeatureLoom.Tests` | xUnit tests |
| `FeatureLoom.PerformanceTests` | BenchmarkDotNet benchmarks |
| `FeatureLoom.Web`, `.Forms`, `.Deprecated` | peripheral |

## Communication
- Use short efficient language
- Keep explanations short until asked for details
- Report results and facts, not intentions. No restating of the plan before every step.
- State uncertainty explicitly instead of guessing; ask rather than assume when a decision has real consequences.
- Ask if instructions are unclear or if information is missing and cannot easily be found.
- Give a very brief feedback if a request seems rational, unclear or potentially harmful. If harmful ask for clarification before proceeding.

## Working rules
- For extensive/complex tasks prepare a plan first (create .md files in /plans folder) and update it as you go. Use the plan to communicate progress and decisions. Split bigger plans into an overview and smaller sub-plans.
- Read before editing; make minimal, targeted changes.
- When editing .md files, always replace complete lines (never partial-line substrings) and re-read the edited lines afterwards to verify nothing was cut at line beginnings.
- Keep production hot paths free of diagnostic and test-only instrumentation. Verify behavior through public/configurable seams where possible; if instrumentation is unavoidable, compile it out of production builds.
- Never claim something was measured, tested or verified unless it actually was.
- A negative result (no gain, idea reverted) is a valid outcome — report it rather than forcing a change through.
- Prefer FeatureLoom's own tools over external libraries (e.g. `JsonSerializer` over `System.Text.Json`) unless there is a compelling reason to do otherwise.
- Always add/update tests for new/changed behavior. The test suite must pass before a change is considered complete.
- Add comments for non-obvious decisions. Trivial code does not need comments. Add XML comments for public APIs.
- Propose to add/adapt a skill file for any new domain area. Skills are the primary way to communicate domain knowledge and conventions.
- Never degrade performance/allocations of shared code to achieve .NET Framework 4.8 (netstandard2.0) compatibility, especially in hot paths; use conditional compilation blocks (#if NETSTANDARD2_0) for compatibility-specific code instead.
- When a feature needs a dedicated helper that FeatureLoom lacks, build it as a general reusable helper in the fitting FeatureLoom namespace (e.g. FeatureLoom.Helpers, Collections, Extensions) with XML docs and tests, rather than as feature-internal code. Check existing FeatureLoom tools (SlicedBuffer, Pool, SharedPool, LazyValue, LazyList, LazyDictionary, ByteSegment) before using BCL alternatives like ArrayPool.
- **Package policy**: `FeatureLoom.Core` (planned rename to `FeatureLoom`) must stay free of external dependencies and hosts everything that needs none; optional `FeatureLoom.XXX` packages exist mainly for parts requiring additional dependencies. `net48/netstandard2.0` must stay compatible but are not the main focus; modern .NET (`net8/net10/net11/netstandard2.1`) is primary. Features that need .NET 11 APIs (e.g. the LogStorage Zstd codec) are offered only in the `net11.0` build of Core (`#if NET11_0_OR_GREATER`) instead of adding packages.
- Let a sub-agent with fresh context review work results.

## Synchronization
- Prefer FeatureLoom's own synchronization primitives over BCL `lock`/object locks: default to `MicroLock`, use `FeatureLock` when async locking is needed, and `MicroValueLock` when memory size matters.

## Token discipline
- Read the specific file range you need, not whole files; use search to locate first.
- Never re-read what is already in context.
- Batch independent tool calls.
- Prefer one targeted benchmark/test run over broad repeated runs.

## Topic instructions
Detailed rules live in `.github/skills/` and load automatically by file scope:  
`csharp` · `documentation` · `json-serialization` · `log-storage` · `optimization` · `testing`
- Update the instructions if you find them incomplete or unclear. Add a new topic if needed.

## Performance Considerations
- FeatureLoom's `Service<T>.Instance/Get` accessors are intended to be nearly free on the steady-state path, without requiring callers to cache the service reference except in very hot loops. Be mindful of synchronization changes that may introduce access overhead.
- In FeatureLoom code, use FeatureLoom's `.ConfiguredAwait()` (FeatureLoom.Synchronization.AwaitConfig) instead of `.ConfigureAwait(false)`.
- For FeatureLoom batch/async APIs, avoid per-item allocations (tasks, lists, CTS registrations); treat a batch call (e.g. AppendManyAsync) as one atomic queue item with a single completion and cancellation unit.
