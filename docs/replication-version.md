# A client on another build: the version reply and `ReloadRequired`

**Read this before touching reload, versions, builds or schemas on the replication path.** This is the third attempt
at this feature, so do not build a parallel mechanism. Earlier attempts that never landed:
- Synqra#207 + Quotaly branch `claude/restart-no-reload-e4d6b7`, 2026-11-14: `ServerVersion` pushed over the socket,
  plus an admin "reload every tab" button.
- Synqra#208 on #209's `SchemasBundle`, 2026-11-17: closed when #215 replaced #209.

## Why

A browser tab keeps running the build it loaded. After a deploy it connects to a master on a newer build. SBX frames
name no schema versions; only the local log (#215) and snapshot headers do. So a tab reading a changed type at its own
version would misread it, and so would the master reading the tab's uploads. It would get wrong values and keep them,
with no error. A newer build may also carry new client code even when no schema changed.

## Owner's rulings

- A tab reloads itself onto the master's build. The master serves the matching client.
- Another build triggers a reload, even when the schemas agree (2026-12-03). This replaces the 2026-11-17 ruling
  "equal schemas proceed, no reload".
- Skipping a record the client cannot read is illegal, because it changes the graph. The run halts where the record is.
- A type only one side maps is no conflict. Quotaly's server maps a server-only graph.

## Wire

1. The client adds `synqra-version=1` to the WebSocket URL's query (`EventReplicationService.AddVersionQuery`). An old
   master ignores an unknown query parameter, so the HELLO itself is unchanged.
2. A master that sees the parameter answers the HELLO with one frame
   (`ReplicationTransportExtensions.CreateHelloReply`):
   `magic (8 bytes) | varint byte length + UTF-8 build (0 = none) | schema record (the rest; empty = no SBX)`.
   The schema record is `SbxFrames.SchemaRecord`, in the #215 format: zigzag(-4), a count, then per map id its id, its
   16-byte type id, its f32 version and its name. Because the version is part of the reply, it comes before every other
   frame.
   A master that does not see the parameter answers with the 8-byte magic alone, as before. Clients from before this
   change read exactly 8 bytes.
3. The query value is the reply's layout. A changed layout takes `2`; it never redefines `1`.

## What the client does (`EventReplicationService.CheckMaster`)

The client checks the reply before it reads any other frame, and it sends nothing after the HELLO until the check
passes: no `CatchUpRequest`, no upload.

| The master's reply | `ReloadRequired` | The run |
|---|---|---|
| Magic alone: a master older than this client | yes | halts |
| A map id both sides map, at another version or naming another type | yes | halts |
| A reply this build cannot parse | yes | halts |
| Another build, and the shared schemas agree | yes | **replicates on** until the host reloads |
| The same build (or either side names none), and the shared schemas agree | no | replicates |
| Later: a frame this build cannot deserialize, such as a type only the master maps | yes | halts at that frame |

The check covers every type both sides map, including one that never goes over the wire. `EventReplicationState` is a client's
own record, yet a field added to it halts every open client of an older build until it reloads, like a change to any event.
Leaving client-only types out of the reply's schema record would lift that; nothing does it today.

A halted run:
- applies nothing more and moves no watermark past what it applied;
- starts no new send pass (a pass already under way may finish; its frames read right at the master, because the schemas
  agreed);
- opens no connection again;
- ends `ExecuteTask`.

The local log keeps unsent writes, and the reloaded build uploads them.

`ReloadRequired` is set once and never cleared. Its change raises `StatusChanged`.

## What the host must do

- **Reload the page when `ReloadRequired` turns true.** Synqra core has no Blazor dependency, so it cannot reload the
  page itself.
- **Guard against a reload loop.** A stale cached page can land on the same build again. Note the build you leave, for
  example in sessionStorage, and back off when you land on it again. The Quotaly branch above has a tested guard
  (`TabReload`, Case_73).
- **Make both sides name the same build.** The default on both sides is the entry assembly's informational version:
  `EventReplicationConfig.Build` on the client and `SynqraReplicationEndpointOptions.Build` on the master. If the
  server's and the WASM client's assemblies stamp different strings, every tab reloads forever. Set both explicitly, or
  set both to null to turn the build check off.

## Not covered

- An old client, which never asks, against a new master: it is unprotected, as before. The master still reads its
  uploads without a check.

## Tests

`Tests/Synqra.Tests/Syncronization/MasterVersionSyncronizationTests.cs`.
