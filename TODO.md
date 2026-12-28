# Synqra TODO

Deferred / known-improvement items. Prefer referencing an entry here over leaving a silent
`// TODO` in code, so the work is discoverable and tracked.

## Projection.MongoDb

- [ ] **`MongoStoreCollection<T>` enumerator should stream, not materialize.**
  `Synqra.Projection.MongoDb/MongoStoreCollection.cs` → `IEnumerable<T>.GetEnumerator()` calls
  `_mongo.Find(Scope).ToList()`, which eagerly loads the entire (scoped) collection into memory
  before yielding anything. Switch to lazy cursor streaming (e.g. `Find(Scope).ToEnumerable()`, or
  explicit `ToCursor()` iteration) so `yield return` pulls documents on demand and large
  collections aren't fully materialized. Mind cursor lifetime/disposal across the `yield`.

## Replication / stream snapshots (plans/snapshot.md)

- [ ] **Client log compaction.** A client's log starts with the snapshot it loaded (`StreamSnapshotEvent`) and then grows
  with every event after it. Rewrite the snapshot from the in-memory state (`SnapshotChunkWriter`, the same record format)
  once the log past it grows beyond a threshold, append it, and only then truncate the log below it; the client's IndexedDB
  log then stays proportional to state, not history (plans/snapshot.md §6).
  A first version (#230) was taken out: its fold rebuilt what differed from a snapshot and undid the client's own writes. It
  comes back only with the tests of `StreamSnapshotOwnWritesTests.cs` green, and with tests for:
  - a write made while the compaction's own snapshot is being cut, by this tab or by another one over the same log;
  - a compaction snapshot that cannot be read or stored: the records before it stay, and it is not asked for again on every reconnect;
  - a second, newer snapshot in one log. It is folded over the first: what is held by the same id stays, so a node this client deleted
    before the master heard of it comes back, and an entity it holds keeps its own data. (One no newer than the first adds nothing.)
  - an edit of the master's entity that is in the log before its only snapshot (one tab resyncs while another writes): the entity
    is not there yet when the edit is folded, so the resynced tab and every reload show the old value. It fails now too.
- [ ] **A Force Resync over a store of several streams may be refused for nothing.** Another stream's events past its saved position
  count as unsent, though they may have come from the master: this connection does not know what the other stream's run received.
  Only a store not pinned to one stream holds several.
- [ ] **Server log retention.** Nothing truncates the master's Mongo log. Snapshots make a cold client independent of
  history, so a retention policy (keep N days, or everything after the oldest watermark a client still resumes from) is now
  possible; decide it with the undo/audit needs of the command log.
- [ ] **A stored snapshot that cannot be read has no way back but a cleared log.** `InMemoryProjection` stops the load
  (`SnapshotUnreadableException`) at a `StreamSnapshotEvent` a later build refuses, whose bytes are damaged, or that holds a record
  it cannot take, and every load stops there again. The host has to offer clearing the local log, which fetches a fresh snapshot.
- [ ] **A catch-up steps over an event the projection refuses.** `InMemoryProjection.CatchUpAsync` logs an `InvalidOperationException`
  and goes on, so the projection silently differs from the log there. Only a snapshot stops the load.
- [ ] **Outbox cap during a cold catch-up.** `ReplicationOutbox` cuts off a client 10,000 pushes behind, and that is most likely
  while its pushes are held for a snapshot: a busy stream and a slow link can fill the queue before the snapshot ends. The client
  reconnects still cold and asks again; after two cut-short snapshots it falls back to replay, so it ends, at the cost of two full
  transfers. Count only the pushes queued after the hold, or give the hold a cap of its own.
- [ ] **Missing events in a browser log.** A prod browser log held 12,928 of the master's 14,594 events after a full
  catch-up (plans/snapshot.md §7). A snapshot load bypasses the cause; it is still unknown.
- [ ] **Header names every mapping.** `SnapshotSchema.DescribeSnapshot` lists the writer's full map, so a client lacking
  any one mapped type (even one the stream never uses) refuses the whole snapshot and replays. Collect the ids the chunks
  actually wrote instead, if that becomes a deployment problem.
- [ ] **Mongo reads racing a delete.** `MongoProjection` drops a deleted entity from its tracking after the commit, so a reader
  that enumerated the entity a moment earlier gets "The object is not attached to this MongoProjection" from `GetId`. Found by
  the Contoso master listing a scene while a browser's delete landed (CI build 14977); the scene readers skip such a node. A
  store-level answer (`TryGetId`, or ids handed out with the enumeration) would spare every caller that.
- [ ] **A Mongo collection's `ToList` is two queries.** `List<T>`/`ToList` over a `MongoStoreCollection` size their array by
  `Count` (one query) and fill it by `CopyTo` (another). `CopyTo` now stops at the array's end when a root was added in between,
  but a root deleted in between leaves the list's last slot null, and `ICollection<T>`'s two calls give `CopyTo` no way to
  shrink it. Callers that must not see a torn read enumerate once (`ContosoScene`). A store-level answer: collections that
  do not expose `Count` and `CopyTo` as separate reads, or a `Count` served from the same read.
- [ ] **A failed command is not rolled back.** `InMemoryProjection` applies a command's events before it stores them, and
  events carry no inverse: when the append fails the model keeps the edit until it is built from the log again.
  `ICommandFailureSource.CommandFailed` tells the app (`AppliedNotStored`); only it does so, the Mongo, SQLite and file stores
  do not implement it yet. A real rollback, or storing before applying, is its own design.
