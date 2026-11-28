# ACP .NET SDK

| Field | Value |
|---|---|
| Version | 0.2.0 |
| Status | Living |
| Date | 2026-11-27 |

This specification defines the public behavior, protocol coverage, and compatibility promises of the DotHarness .NET SDK for the Agent Client Protocol. A .NET application can act as a Client, an Agent, or both on separate connections without depending on a particular host or model provider.

## Protocol authority and coverage

The [ACP specification](https://agentclientprotocol.com/protocol/v1/overview) owns wire and behavioral semantics. The pinned upstream release artifacts own message shapes and method identities. This specification owns .NET behavior where ACP gives an implementation a choice and does not redefine upstream protocol rules. A discrepancy between published prose and release artifacts requires an explicit, traceable disposition before claiming coverage for the affected surface.

| Surface | SDK coverage | Stability |
|---|---|---|
| ACP v1 base | Every defined message, Client and Agent method, notification, and protocol control message | Stable protocol surface |
| ACP v1 extended | The full upstream unstable schema and metadata, including protocol extensions and proxy operations in their declared directions | Experimental API |
| ACP v2 base and extended | The full upstream preview and unstable surfaces, with independent version negotiation, message types, and lifecycle behavior | Preview API |
| ACP stdio | Both ends for all supported versions, with UTF-8 newline-delimited messages and ordered delivery | Follows the selected version |
| Custom transport | A duplex message transport contract that can carry either version without changing ACP semantics | Stable extension point |
| ACP remote transport | Client and Agent transport bindings for both alternatives in the pinned [Streamable HTTP and WebSocket RFD](https://agentclientprotocol.com/rfds/streamable-http-websocket-transport) | Draft-dependent preview, separate from stable stdio |
| ACP Registry | Read and validate the [registry and agent documents](https://github.com/agentclientprotocol/registry), including distribution alternatives and platform selection | Independent from the session protocol |

All upstream methods are reachable through typed calls or typed handlers as applicable to their role. Typed models cover the complete selected schema, not just methods used by samples. The SDK does not claim an application capability just because it has a binding for it. The application supplies authentication, session storage, model execution, permissions, filesystem access, terminals, and other capabilities it advertises. The SDK provides no automatic authorization, installation, or execution of Registry entries. The Registry parser distinguishes strict schema validation from explicit published-index formats. Known published metadata outside the schema is retained as data and does not affect which artifacts are selected.

## Contract generation

The inputs are the upstream schema and method metadata for each pinned version and profile. The lock records the upstream release, the associated specification revision, and the digest of each artifact. Registry schemas and the remote transport draft also record independent provenance. Generation and standard builds use pinned inputs without fetching upstream protocol artifacts. Refreshing the pins is a separate, explicit operation.

A single normalized contract model determines generated DTOs, serializers, method descriptors, dispatch and call bindings, and the coverage inventory. The model preserves namespace and profile identity, request/notification kind, direction, payload references, constraints, field presence, nullability, discriminators, diagnostics, and extension points. Method direction and kind come from upstream metadata and message envelopes, not from naming heuristics. The same contract model serves both roles.

Generated DTOs match wire names and types. They distinguish omitted fields from explicit null where the protocol distinguishes them, preserve unknown open values where permitted, and retain extension data without treating it as authority. Union branches are named from upstream schema discriminators, constant tags, titles, or references rather than positional indices, and tagged union arms reuse their referenced payload DTOs directly with implicit conversions where unambiguous. A raw extension or proxy operation can access original payloads when reserialization would discard information. Raw access does not allow a caller to claim unsupported capabilities or redefine a known method. Protocol extensions use the upstream extension rules.

A contract that the generator cannot represent faithfully fails validation rather than losing fields, inventing fallback types, or releasing a partial typed surface. Unchanged pins and generator inputs reproduce the same files. Generated output and the coverage inventory are reviewable artifacts. Compatibility checks compare both protocol changes and public .NET API changes.

## Connection and lifecycle

Client and Agent operations share a duplex connection. Inbound requests, outbound requests, notifications, error replies, and reverse requests are distinguished on the wire. Pending requests correlate by ID and direction. Concurrent calls and out-of-order replies do not misdeliver results. Invalid envelopes, unsupported operations, capability violations, and wire error data are handled as defined for the negotiated version. A notification does not receive a reply solely because its handler failed. Agent and Client endpoints accept handler factories so peer callers are injected before the read loop starts. Incoming request handlers may register post-reply callbacks via `AcpRequestContext` that execute only after a successful reply frame has been written. Custom `_`-prefixed extensions may be dispatched through `AcpExtensionRouter` and invoked with source-generated `JsonTypeInfo` metadata.

Initialization selects a supported version before interpreting version-specific capabilities. Subsequent calls use the selected version and its required state. Experimental features are explicit at the .NET API boundary and follow their own capability or negotiation rules. Selecting an experimental API profile is not a new flag on the wire. Unknown capabilities grant no authority. A v2 Agent that has not advertised additional directories ignores that field on session creation and resumption, without passing unnegotiated roots to the application handler.

The runtime preserves transport arrival order and applies updates to a session in that order. A long prompt or a permission handler does not block receipt of unrelated replies, cancellations, or reverse requests. For v1, a typed turn completion exposes preceding updates that belong to that turn before reporting the terminal result. For v2, insertion acknowledgement is not completion, and the negotiated session-state events determine when foreground work ends. The SDK does not translate one lifecycle into the other or decide whether an application allows concurrent prompts for a session. Applications that synchronously enqueue mixed inbound requests and notifications can opt into FIFO handler admission. Admission does not await request completion, and protocol sequencing still governs asynchronous session updates.

Stopping a local wait, cancelling an RPC, and cancelling session work are distinct operations. Method-specific cancellation follows the negotiated protocol, including the public result or state that confirms it. Cancelling one operation does not dispose the connection or interrupt the write of a shared frame. On EOF, fault, or disposal, pending operations settle and resources owned by the connection are released. A disconnect is not proof that work did not take effect. The library does not silently replay prompts or other side effects on reconnect.

Stdio keeps protocol messages separate from diagnostics. Transport and stream ownership are explicit. Default diagnostics omit sensitive payloads and authentication data. The SDK does not silently elevate access, auto-approve an operation, or start an agent from Registry metadata.

## Packages and interoperability

The SDK targets .NET 10. The stable package carries the shared connection and v1 base API. A separate experimental package adds the v1 extended and v2 APIs. Registry and draft remote transports are optional and do not pull framework or networking dependencies into the stable protocol package beyond those needed by its own transport surface. Preview surfaces are versioned and identified independently from ACP wire versions. Stable packages do not advertise preview APIs as stable.

The project publishes the exact upstream snapshots and the coverage achieved for each supported profile. An API is complete for a profile when every upstream method and declared schema variant has a supported typed representation and dispatch path, and the applicable behavioral and interoperability checks pass. Client and Agent support must be exercised against independent implementations. The [ACP TCK](https://agentclientprotocol.com/libraries/testing) covers part of Agent behavior and is not a certification or a substitute for Client and extension tests.

## SDK releases

Each SDK release uses a shared `X.Y.Z` version. The stable SDK and Registry packages use that version directly. The experimental SDK and remote transport packages add a `-preview.N` suffix. Package versions are independent of ACP wire versions and schema pins.

A matching `vX.Y.Z` tag on a commit reachable from the default branch starts a release. The tagged source must pass the cross-platform checks and an isolated NuGet consumer test before publishing. NuGet receives the tested package artifacts, with the stable SDK uploaded before its dependents. The GitHub Release is created only after all four packages have been uploaded or are already available at their release versions.

Only the release workflow can publish using the repository's NuGet Trusted Publishing policy. Version edits, branch pushes, pull requests, and upstream schema updates do not publish packages.
