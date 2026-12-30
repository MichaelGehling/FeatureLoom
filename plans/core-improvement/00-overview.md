# FeatureLoom.Core Improvement – Overview

Goal: every namespace of `FeatureLoom.Core` is tested, fully XML-documented, has a user manual, and is free of known bugs. Restructure the parts that don't fit (TCP, RPC, Statemachines) and decide the future of Security.

Baseline (numbers, coverage blockers, bug candidates): [../core-quality-overview.md](../core-quality-overview.md).

## Decisions
| # | Decision | Status |
|---|---|---|
| D1 | TCP and RPC are integrated into MessageFlow, with rework. See [04-restructuring.md](04-restructuring.md) | decided |
| D2 | Statemachines moves to Helpers. See [04-restructuring.md](04-restructuring.md) | decided |
| D3 | Storages stays as it is until the Object Storage replaces it (`storage-revamp/overview.md`). No tests, docs or fixes beyond security-relevant one-liners | decided |
| D4 | Security moved from Core to `FeatureLoom.Web` (done, namespace unchanged). Later replaced by the ASP.NET-based Web redesign (D9). See [05-security-decision.md](05-security-decision.md) | ✅ |
| D5 | AI support focuses on complete XML comments for now; packaged AI instructions later | decided |
| D6 | Manuals: one `README.md` per namespace folder as entry point, extra pages in `<Namespace>/docs/` when topics get complex; root `README.md` is the central access point (complete rewrite). See [02-docs-concept.md](02-docs-concept.md) | decided |
| D7 | Obvious bugs are fixed directly with a regression test; everything else goes to [01-bugs.md](01-bugs.md) first | decided |
| D8 | TCP/RPC layout: folders `MessageFlow/Rpc/` and `MessageFlow/Tcp/`; user-facing elements in `FeatureLoom.MessageFlow`, stream/framing infrastructure in `FeatureLoom.MessageFlow.Transport`; TCP options without `Configuration`. See [04-restructuring.md](04-restructuring.md) | decided |
| D9 | After Core is up to date, `FeatureLoom.Web` is redesigned: embrace ASP.NET (minimal APIs) and connect it with Core concepts via extensions/builders; security topics go the same way. Separate package, so Core stays free of dependencies. Out of scope of this plan | decided, later |

## Definition of done (per namespace)
1. Review scan done; findings fixed or listed in [01-bugs.md](01-bugs.md).
2. Every public type is exercised by tests; line coverage ≥ 85 %, branch ≥ 75 % (net11.0 run). Lower values only with a written reason (e.g. platform-specific code).
3. Every public/protected member has XML comments following [02-docs-concept.md](02-docs-concept.md); CS1591 enabled for the namespace folder.
4. Manual exists and follows the template; snippets are compile-checked.
5. Full test suite passes.

## Phases
Status: ✅ done, 🔄 in progress, ⬜ open.

| Phase | Content | Sub-plan | Status |
|---|---|---|---|
| 1 | Fix obvious bugs, verify unconfirmed candidates, scan the not yet reviewed namespaces | [01-bugs.md](01-bugs.md) | ✅ |
| 2 | Docs infrastructure: manual template, XML doc rules, CS1591 per-folder mechanism, snippet tests, root README skeleton | [02-docs-concept.md](02-docs-concept.md) | ✅ |
| 3 | Namespace work (tests + XML + manual) in waves | [03-namespace-work.md](03-namespace-work.md) | 🔄 |
| 4 | Restructuring: Statemachines → Helpers, TCP/RPC → MessageFlow | [04-restructuring.md](04-restructuring.md) | ⬜ |
| 5 | Security decision and execution | [05-security-decision.md](05-security-decision.md) | ✅ moved to Web |
| 6 | Root README final version, PackageReadmeFile | [02-docs-concept.md](02-docs-concept.md) | ⬜ |

Order: 1 → 2 → 3 (wave A/B) → 4 → 3 (remaining waves) → 6.
TCP/RPC get no separate test/doc work in phase 3; they are covered by phase 4.
JSON deserializer strict mode (C57, C58) implemented with the recommended defaults of [06-strict-mode-proposal.md](06-strict-mode-proposal.md) (user may revisit). Pair-array reading rule (C70) decided and fixed (E156). Open low-priority decisions: serializer element settings for pair arrays (C72); non-string `$type`/`$id` values rejected instead of read as data (C73).

## Namespace status board
| Namespace | Line % (baseline) | XML % | Manual | Scope |
|---|---:|---:|---|---|
| Collections | 80 → 99 | 89 → 100 | ✔ | ✅ phase 3, wave B (E68–E77) |
| DependencyInversion | 92 | 77 → 100 | ✔ | ✅ phase 3, wave B (E62–E67) |
| Extensions | 35 | 14 → 100 | ✔ | ✅ phase 3, wave A (E26–E45) |
| Helpers | 78 → 96 | 88 → 100 | ✔ | ✅ phase 3, wave C (E93–E115, E119) (+ Statemachine from phase 4) |
| Logging | 51 → 97 | 0 → 100 | ✔ | ✅ phase 3, wave B (E78–E92) |
| LogStorage | 96 | 72 → 100 | ✔ | ✅ phase 3, wave D (XML only) |
| MessageFlow | 60–73 → 97 | 90+ → 100 | ✔ | ✅ phase 3, wave C (E116–E118) (+ TCP/RPC from phase 4) |
| RPC | 57 | 2 | – | phase 4 |
| Scheduling | 73 | 15 → 100 | ✔ | ✅ phase 3, wave A (E22–E25) |
| ~~Security~~ | – | – | – | moved to `FeatureLoom.Web` (D4) |
| Serialization | 78 → 96 (Serialization tests, net11+net48) | 31 → 100 | ✔ (JSON) | 🔄 phase 3, wave C (E120–E133, E136–E167 fixed; C72, C73 open) |
| Statemachines | 0 | 28 | – | phase 4 |
| Storages | 23 | 0 | – | frozen (D3) |
| Synchronization | 70 | 74 → 100 | ✔ | ✅ phase 3, wave B (E46–E58) |
| TCP | 64 | 2 | – | phase 4 |
| Time | 55 | 2 → 100 | ✔ | ✅ phase 3, wave A (E17–E21, C13) |
