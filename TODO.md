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
  - what a second snapshot in one log (two tabs opened together) does today, with no compaction. These fail now, so they have no
    test yet: it repeats every facet a node may hold several of (two equal labels), and it brings back a node deleted before it;
  - an edit of the master's entity that is in the log before its only snapshot (one tab resyncs while another writes): the entity
    is not there yet when the edit is folded, so the resynced tab and every reload show the old value. It fails now too.
- [ ] **Force Resync with another tab open can leave a hole (on main too).** The other tab stores a live event and its high
  watermark into the cleared log, and the resyncing tab resumes from that watermark, past history it never took (review of
  #231: 1 of 4 items, with "caught up" showing). A resync must hold off the other tabs' writes, or resume from the floor.
  One event stored between the wipe and the reload is enough, whether the other tab wrote it or received it: the resynced tab
  shows 0 nodes and "caught up", and the other tab does too once it reloads. The schema records make no difference to this.
- [ ] **Force Resync in one tab stops another from sending.** The wipe (`clearStore`) takes the log's schema records too, and a tab
  still open keeps writing records that point at them. Once its cached copy of such a record is collected, reading it back throws
  ("No schema record is known for slot 1"), and that tab sends nothing more while it shows as online. Its writes stay in the shared
  log and reach the master once any tab over that log opens again: opening it writes the schema record back.
- [ ] **Server log retention.** Nothing truncates the master's Mongo log. Snapshots make a cold client independent of
  history, so a retention policy (keep N days, or everything after the oldest watermark a client still resumes from) is now
  possible; decide it with the undo/audit needs of the command log.
- [ ] **A stored snapshot a later build refuses.** `InMemoryProjection` steps over a `StreamSnapshotEvent` whose header it
  cannot read (logged as an error), and the projection then lacks that state. Drop the local log and its replication state
  instead, and fetch a fresh snapshot.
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
