# 04 – Restructuring: Statemachines → Helpers, TCP/RPC → MessageFlow

Sub-plan of [00-overview.md](00-overview.md), phase 4. FeatureLoom is alpha: breaking namespace changes are accepted, but all consumers in the repo are updated in the same step.

## Part 1 – Statemachines → Helpers ✅
Before: `FeatureLoom.Statemachines` (5 files, 370 lines): `Statemachine<T>` with `State`, `Job`, `IStatemachineJob`, `ExecutionState`. 0 % coverage. Now `Helpers/Statemachine/`, namespace `FeatureLoom.Helpers`.
Consumers: `FeatureLoom.Forms\StatemachineApplicationContext.cs`, `Playground`, `FormsPlayground` (Deprecated Workflows have their own `StateMachine`; verify no dependency).

Steps:
| # | Step | Status |
|---|---|---|
| 1 | Review scan + characterization tests on the current code (start/continue/step, pause, cancel, exception, awaiting a job, `ForceAsyncRun`, update source) | ✅ `StatemachineTests` (22 tests, 12 failed on the old code) |
| 2 | Move files to `Helpers/Statemachine/`, namespace `FeatureLoom.Helpers`; update consumers | ✅ |
| 3 | Fix findings, XML comments, section (or `docs/` page) in the Helpers manual | ✅ E169–E177 |

Decided: target namespace is `FeatureLoom.Helpers`. `Job.UpdateSource` is an `IMessageSource`, but Helpers already used MessageFlow (`UndoRedo`, `TestHelper`), so no new dependency is introduced.

## Part 2 – TCP and RPC → MessageFlow ✅
### State before the rework
- **RPC** (before the rework: 14 files, ~1070 lines, namespace `FeatureLoom.RPC`): `RpcCaller`/`RpcCallee`/`QueuingRpcCallee`/`StringRpcCaller`, request/response types. Message-flow based already (`IMessageSource`, `IMessageSink`, `IRequester`). Consumer: `FeatureLoom.Web\HttpServerRpcAdapter`. 57 % coverage, 2 % XML.
- **TCP** (15 files, ~1090 lines, namespace `FeatureLoom.TCP`): `TcpServerEndpoint`, `TcpClientEndpoint`, `TcpConnection`, framing (`VariantStreamReader/Writer`), typed JSON stream reader/writer, SSL upgraders, `ConnectionRoutingWrapper`. 64 % coverage, 2 % XML.
- TCP depended on the old Storages: `Settings : Configuration`, certificate lookup via `Storage.GetReader("certificate")`.

### Known issues resolved in the rework
- Bugs A5–A8, B1–B3 and E1/E2 of [01-bugs.md](01-bugs.md) were fixed in phase 1 (EOF, partial frames, buffer compaction, max message size, receive-loop exit, null stream, write position, reader failure skip); regression tests in `FeatureLoom.Tests\MessageFlow\Tcp\VariantStreamReaderTests.cs` and `TcpTests.cs` still pass.
- ✅ **Untrusted type information** (01-bugs C3): only allowed types are created (E192, E193, E202).
- ✅ Compact JSON and a versioned frame format (C9 → E195).
- ✅ Connections are disposed and disconnected (C2 → E191); the receive loop ends on persistent errors (C4 → E194).
- ✅ `EncodedMessage`/`IEncoder`/`IDeserializer` removed (C5, C12).
- ✅ Reconnect and disposal lifecycle (E191, E196–E198, E200, E201).
- ✅ RPC: timeout handling via a recurring schedule per caller; string-based calls (`StringRpcCaller`) parse arguments from strings → review robustness (E182, E183).

### Target layout (D8, decided 2026-12-29)
- Folders `MessageFlow/Rpc/` and `MessageFlow/Tcp/`.
- User-facing elements (`RpcCaller`, `RpcCallee`, `TcpServerEndpoint`, `TcpClientEndpoint`, …) in namespace `FeatureLoom.MessageFlow`, like all other connectors/endpoints.
- Framing/stream infrastructure (`IGeneral/ISpecificMessageStreamReader/Writer`, `VariantStream*`, upgraders) in `FeatureLoom.MessageFlow.Transport`, so the main namespace stays focused.
- TCP settings become plain options classes (no `Configuration` base); certificates are passed as `X509Certificate2` or a provider delegate. Removes TCP from the Object Storage migration list.

### Steps
| # | Step | Status |
|---|---|---|
| 1 | Characterization tests: loopback TCP (ports via `PortPoolService`), fragmented frames (custom slow stream), EOF mid-frame, TLS with a self-signed cert created via BCL `CertificateRequest` (not `CertificateBuilder`, see Security decision), RPC call/timeout/multi-response | ✅ RPC: `RpcErrorAndTimeoutTests` (27 tests failed on the old code); TCP: 10 temporary tests failed on the old code, now part of `MessageFlow\Tcp\*Tests` |
| 2 | Move RPC (smaller, already MessageFlow-shaped) first and rework it; update Web `HttpServerRpcAdapter` | ✅ E178–E187; the adapter maps unknown method → 404, failed method → 500, invalid text → 400 |
| 3 | TCP rework: options without `Configuration`, framing hardening (max size, EOF, partial frames), type allow-list, lifecycle (start/stop/reconnect/dispose), `ConfiguredAwait()` | ✅ E191–E202 |
| 4 | Move TCP; update Web/Playground | ✅ |
| 5 | XML comments; MessageFlow `docs/` pages: request/response + RPC, remote messaging over TCP (incl. security notes: TLS, type allow-list, max message size) | ✅ `docs/01-request-response-rpc.md`, `docs/02-tcp.md`, snippets mirrored by `RequestResponseRpcGuideTests` and `TcpGuideTests` |
| 6 | Remove TCP/RPC rows from the namespace board, update root README | ✅ |

Decided:
- TCP wire format may change freely; no compatibility with the old format (confirmed 2026-12-29). The new framing gets a version marker so later changes can stay compatible.
- `StringRpcCaller`: the functionality (text-based RPC, e.g. for consoles/web) stays; its implementation and API may change in the rework (confirmed 2026-12-29).
