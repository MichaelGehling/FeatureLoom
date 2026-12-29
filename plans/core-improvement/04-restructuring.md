# 04 – Restructuring: Statemachines → Helpers, TCP/RPC → MessageFlow

Sub-plan of [00-overview.md](00-overview.md), phase 4. FeatureLoom is alpha: breaking namespace changes are accepted, but all consumers in the repo are updated in the same step.

## Part 1 – Statemachines → Helpers
Current: `FeatureLoom.Statemachines` (5 files, 370 lines): `Statemachine<T>` with `State`, `Job`, `IStatemachineJob`, `ExecutionState`. 0 % coverage.
Consumers: `FeatureLoom.Forms\StatemachineApplicationContext.cs`, `Playground`, `FormsPlayground` (Deprecated Workflows have their own `StateMachine`; verify no dependency).

Steps:
| # | Step | Status |
|---|---|---|
| 1 | Review scan + characterization tests on the current code (start/continue/step, pause, cancel, exception, awaiting a job, `ForceAsyncRun`, update source) | ⬜ |
| 2 | Move files to `Helpers/Statemachine/`, namespace `FeatureLoom.Helpers`; update consumers | ⬜ |
| 3 | Fix findings, XML comments, section (or `docs/` page) in the Helpers manual | ⬜ |

Note: `Job.UpdateSource` is an `IMessageSource` → Helpers then depends on MessageFlow. Acceptable inside one assembly; alternative is `FeatureLoom.MessageFlow` as target namespace. Decide in step 2.

## Part 2 – TCP and RPC → MessageFlow
### Current state
- **RPC** (14 files, ~1070 lines): `RpcCaller`/`RpcCallee`/`QueuingRpcCallee`/`StringRpcCaller`, request/response types. Message-flow based already (`IMessageSource`, `IMessageSink`, `IRequester`). Consumer: `FeatureLoom.Web\HttpServerRpcAdapter`. 57 % coverage, 2 % XML.
- **TCP** (15 files, ~1090 lines): `TcpServerEndpoint`, `TcpClientEndpoint`, `TcpConnection`, framing (`VariantStreamReader/Writer`), typed JSON stream reader/writer, SSL upgraders, `ConnectionRoutingWrapper`. 64 % coverage, 2 % XML.
- TCP depends on the old Storages: `Settings : Configuration`, certificate lookup via `Storage.GetReader("certificate")`.

### Known issues to resolve in the rework
- Bugs A5–A8, B1–B3 and E1/E2 of [01-bugs.md](01-bugs.md) are fixed in phase 1 (EOF, partial frames, buffer compaction, max message size, receive-loop exit, null stream, write position, reader failure skip); regression tests in `FeatureLoom.Tests\TCP\VariantStreamReaderTests.cs` and `MessageFlow\Endpoints\TcpTests.cs` must survive the rework.
- **Untrusted type information** (01-bugs C3): `TypedJsonMessageStreamReader` deserializes into the type named by the remote peer. Needs an allow-list / type mapping (JSON type mappings exist in the serializer) so a peer can't instantiate arbitrary types. To verify how the reader resolves types today.
- `TypedJsonMessageStreamWriter` uses indented JSON (C9); `FlushAsync` token/`ConfiguredAwait()` fixed (E2).
- `TcpServerEndpoint.HandleDisconnections` removes connections without `Dispose`/`DisconnectFrom` → leak (C2); receive loop continues after unexpected exceptions (C4).
- `Serialization\EncodedMessage`/`IEncoder` stub: finish as part of the wire format or remove (C5).
- Fire-and-forget receive tasks; reconnect and disposal lifecycle.
- RPC: timeout handling via a recurring schedule per caller; string-based calls (`StringRpcCaller`) parse arguments from strings → review robustness.

### Target layout (D8, decided 2026-12-29)
- Folders `MessageFlow/Rpc/` and `MessageFlow/Tcp/`.
- User-facing elements (`RpcCaller`, `RpcCallee`, `TcpServerEndpoint`, `TcpClientEndpoint`, …) in namespace `FeatureLoom.MessageFlow`, like all other connectors/endpoints.
- Framing/stream infrastructure (`IGeneral/ISpecificMessageStreamReader/Writer`, `VariantStream*`, upgraders) in `FeatureLoom.MessageFlow.Transport`, so the main namespace stays focused.
- TCP settings become plain options classes (no `Configuration` base); certificates are passed as `X509Certificate2` or a provider delegate. Removes TCP from the Object Storage migration list.

### Steps
| # | Step | Status |
|---|---|---|
| 1 | Characterization tests: loopback TCP (ports via `PortPoolService`), fragmented frames (custom slow stream), EOF mid-frame, TLS with a self-signed cert created via BCL `CertificateRequest` (not `CertificateBuilder`, see Security decision), RPC call/timeout/multi-response | ⬜ |
| 2 | Move RPC (smaller, already MessageFlow-shaped) first; update Web `HttpServerRpcAdapter` | ⬜ |
| 3 | TCP rework: options without `Configuration`, framing hardening (max size, EOF, partial frames), type allow-list, lifecycle (start/stop/reconnect/dispose), `ConfiguredAwait()` | ⬜ |
| 4 | Move TCP; update Web/Playground | ⬜ |
| 5 | XML comments; MessageFlow `docs/` pages: request/response + RPC, remote messaging over TCP (incl. security notes: TLS, type allow-list, max message size) | ⬜ |
| 6 | Remove TCP/RPC rows from the namespace board, update root README | ⬜ |

Decided:
- TCP wire format may change freely; no compatibility with the old format (confirmed 2026-12-29). The new framing gets a version marker so later changes can stay compatible.
- `StringRpcCaller`: the functionality (text-based RPC, e.g. for consoles/web) stays; its implementation and API may change in the rework (confirmed 2026-12-29).
