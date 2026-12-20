# Synqra — Model Substrate

The layer **after `core.md`**. `core.md` defines the non-negotiable invariants (event log is
truth, state is a derived cache, deterministic replay, virtual synchrony). This document defines
the **concrete model substrate** those invariants are expressed in: entities, components, links,
and values — how they are identified, mutated, stored, and navigated.

> **Status:** this is the **target design** for the ECS refactor (collapsing the historical
> Objects / Components / Links split into one substrate). The codebase is converging on it; some
> areas may still show the older three-subsystem shape until their phase lands. **While this refactor
> is in flight**, persisted state is rebuilt fresh rather than migrated — a temporary convenience, not
> a policy — so this document can describe the end state directly. **Seamless upgrade of persisted
> state is a core Synqra goal**, switched on once the substrate settles; the design does not forgo it.

---

## 1. The substrate (ECS)

Synqra's model is **Entity–Component** (the data-model shape of ECS; not its system-scheduling
machinery):

- **Entity** — a bare identity (a `Guid`). Holds no data itself.
- **Component** — a typed unit of data (and optional behaviour) attached to exactly one entity.
  **Everything that carries data is a component**, including the entity's own "primary" data.
- **Link** — a component with a `Target`: a reified relationship from its owner entity to another
  addressable thing. Links are components, not a separate kind.
- **Value** — Tier-B leaf data (`int[]`, small value structs) stored **inline** in a component's
  data, never an entity of its own.

There is **one data mechanism**: components. Links are components; an object's data is a
component. This is the whole point of the substrate — a single uniform mechanism for storage,
mutation, replication, and navigation.

## 2. Identity & addressing

- **Unified id space.** Entities and components share one `Guid` id space (v7 for data). A
  reference is *just a `Guid`*; it can address an entity or a component without a discriminator.
- **Root / existence component.** Each entity's primary data lives in a **root component** with
  the invariant **`_id == _eid == entityId`** (`_eid` = the owning entity id; named `_eid` — not
  `_oid` — because "OID" collides with the object identifier of the security/X.509 RFCs, and
  "entity" is the ECS term). The root component *is*
  the entity's existence: an entity exists iff its root component is present.
- **Component id.** Every component has a first-class `_id` — including unique ones. **Uniqueness
  is a max-cardinality constraint, not an identity-suppressor** (a component can be "at most one
  of this type per entity" *and* still have its own id).
- **`_t`** — the type discriminator (component/link concrete type name). `GetCollection<T>()` is a
  `_t == "T"` query over the root components; there is no separate per-type collection and **no
  `CollectionId`**.
- **`_sid`** — stream id, present on *everything* (events, commands, components). A stream is a
  mandatory security boundary; it is orthogonal to entity/component identity.
- **`Target`** (links only) — a single first-class, indexed `Guid` naming the other endpoint. No
  `TargetKind`: "target an entity" means "target its root component"; targeting a non-root
  component or another link works for free (link-to-component, link-to-link).

Persisted component document shape (single collection): `{ _id, _t, _sid, _eid, ...data, Target? }`.

## 3. Components

- Attach/detach via `AddComponentCommand` / `DeleteComponentCommand`; edit via
  `ChangeComponentPropertyCommand`. Each produces a matching event
  (`ComponentAddedEvent` / `ComponentDeletedEvent` / `ComponentPropertyChangedEvent`).
- **Uniqueness & veto** (arity): `[Component(IsUnique = true)]` on a type or interface caps it at
  one-per-entity; `ICanAddComponent` lets existing components veto an incoming peer. Enforced in
  `ComponentsCollection` at event-apply time. This is how "single-parent vs multi-parent" is
  expressed — a constraint toggle, never a schema change.
- **Component ids are stable across edits** — editing is in-place `ChangeComponentPropertyCommand`
  (same id), never delete+recreate. This is what keeps link `Target`s from dangling on edit.
- The generator emits a `Components` collection for an `IComponentContainer`, routing user-driven
  `.Add`/`.Remove` through the command channel (`StoreBoundComponentsCollection`).

## 4. Links (components with a `Target`)

- A link is a component whose type derives from a `Link` base and carries a `Target`. Its owner
  `_eid` is the **source**; for undirected links the owner is the **canonical `min(A, B)`**
  endpoint (deterministic, so concurrent create-from-both-ends converges — conflict-free dedup).
- **Store-once + reverse-view.** A link is stored exactly once (on the owner). The reverse
  direction is a **query**, never a stored reciprocal: outbound = `_eid == me`, inbound =
  `Target == me`. This is the adjacency index (`ILinkIndex`), and it removes the dual-write /
  drift class of bugs entirely.
- **Entity identity vs structural key.** A link has its own `_id` (used to address it for
  update/delete) *and* a `LinkKey` — the identity-independent dedup key (directed folds endpoints
  ordered; undirected folds them via `min`). Keep both distinct.
- **Navigation** is generated from `[To]` (links from me → their targets), `[From]` (links at me →
  their sources), `[Related]` (undirected, either side). Element type may be the node (primitive
  link, no payload) or the `Link` itself (payload-carrying link). `ILinkAware` fires
  `INotifyPropertyChanged` on both endpoints when an incident link changes (nav props are live
  queries with no backing field).
- **One domain event per link mutation** — the reverse side is a projection-maintained view, not a
  second event.
- **Three kinds, one rule.** *Unidirectional* — a `DirectedLink` whose target declares no `[From]`;
  *bidirectional directed* (parent/children) — the same `DirectedLink`, the target declares `[From]`;
  *related* — an `UndirectedLink`, `[Related]` on both ends, owned by `min(A, B)`. Which ends get a
  named navigation is a declaration on the models, never a storage difference: every link is indexed
  by its target (`(_sid, TargetId)`), so the reverse side of a unidirectional link is still queryable.
- **Arity** is `[Component(IsUnique = true)]` on the link type — at most one per owner (one parent, one
  "runs on"); without it a link type is a collection on its owner.
- **As built.** The target column is `TargetId`; `SourceId` is stored too and always equals the owner
  `_eid`. A link is added, edited and removed with `AddComponentCommand` / `ChangeComponentPropertyCommand`
  / `DeleteComponentCommand`; retargeting is an in-place `TargetId` change (same id, structural key
  re-checked); `SourceId` never changes. Deleting an entity removes the links it owns and the links
  pointing at it.

## 5. Commands & events (two logs)

- **Command log** — *intent*: undo/redo granularity, action history, and compact replication
  transport (client-generated ids make command→event expansion deterministic). Commands may be
  rejected; they are not history.
- **Event log** — *fact*: the deterministic expansion, immutable and append-only, that projections
  fold. State is a derived cache of the event log.
- A rich command (e.g. a reparent) expands to a small set of **structural** events, applied as one
  **atomic event-group fold** (consistency comes from the atomic batch, not from coarser events).
- The concrete component/link type travels as **data** (`_t` / type-id), never as an event-schema
  branch — the projection folds structurally and never switches on a concrete domain type.
- The **CommandVisitor** (command→event generation) is where invariants harden: existence guard
  (reject a link/change against a non-existent id), arity/uniqueness, undirected canonical-owner
  dedup, and cascade DAG-safety.

## 6. Existence, delete, roots

- **Existence = the root component (`_id == entityId`) is present.** A write against an id with no
  live root component fails the consistency guard.
- **Delete is explicit and visible.** Every removal emits an event (`ComponentDeletedEvent`);
  nothing is silently hidden. Deleting an entity deletes its root component and **cascades** its
  components and incident links under a **DAG guarantee** (the cascade terminates). No tombstones.
- **Root entity.** Each stream has a definitional, well-known **root instance** — a reserved v8
  `C0DE` class id (see §8). It is a root *entity* (reachability origin), explicitly **not** the
  retired root-*stream* concept. "Rooting" an object = a link from the real container entity
  (tenant / workspace / user), itself transitively linked to the root. No synthetic per-object
  root.

## 7. GC — error-detector only (for now)

GC is currently a **diagnostic**, not a collector: a scan over the durable projection reporting
components/entities that are **neither reachable-from-root nor explicitly deleted** (leaks /
invariant violations). No physical collection, no tombstones.

**Deferred (parked, do not build yet):** tombstoning (`_deleted`), physical GC / reclamation, the
homomorphic world-hash over the reachable set, snapshot/compaction horizon. When revived: the
alive-set must stay *explicit* (tombstone transitions), never inferred from lazy reachability —
that is the only form that marries with real-time world-hashing (see Historical §H).

## 8. Ids

### 8.1 The three mechanisms at a glance

Synqra mints exactly three shapes of GUID. Which one applies is decided by *what the id names*, never
by the call site's convenience.

| shape | version | used for | minted by | readable? |
|---|---|---|---|---|
| **opaque instance** | **v7** | every runtime instance — entities, components, commands, events | `ISynqraIdProvider` (production) | no — time-ordered only |
| **derived type id** | **v5** | a `[SynqraModel]` type with no explicit id | `TypeMetadataProvider` (SHA-1 over `type.FullName`) | no |
| **structured id** | **v8** `C0DE…` | well-known constants, and test fixtures | hand-written, or `DeterministicSynqraIdProvider` under test | **yes** — carries an allocation mode + a semantic class |

A structured id is the only shape with meaning inside it. The other two are opaque by design and
callers MUST NOT try to read structure out of them — use `Guid.IsStructuredId()` before reading a
mode or a class.

### 8.2 v7 — instance ids

- **v7 GUIDs for all data** (entities, components, links) — monotonic and totally ordered, which the
  undirected `min` folding relies on.
- Production instance ids come from `ISynqraIdProvider` (`CreateComponentId`, `CreateStreamId`,
  `CreateCommandId`, …). Call sites MUST take the provider from DI; there is no ambient static
  factory. `SynqraIdProvider.Default` exists only for the rare non-DI construction path.
- Command ids are minted **spaced by `0x100`**, reserving the low node byte for the events that
  command expands into (§8.9).

### 8.3 v5 — derived type ids

A `[SynqraModel]` type that declares no explicit id gets `CreateVersion5(SynqraTypeNamespaceId,
type.FullName)` — a SHA-1 hash, opaque and high-entropy.

- **`SynqraTypeNamespaceId`** = `C0DEADD0-1032-8000-8000-000000000001` (family `0` code `00`, node
  `1`). It is the fixed salt, and a **persisted contract**: derived type ids are written into stored
  events as the `_t` discriminator, so once data exists it MUST NOT change.
- It was migrated once from the legacy random salt `BAD8F923-FA74-4CA0-9AA3-70BB874ACC76`. Consumer
  types persisted under the old salt carry `[SynqraLegacyTypeId(oldId, when, why)]` aliases so their
  existing events still resolve.
- Because a derived id is unreadable and appears in *every* event of that type, authors SHOULD give a
  type an explicit structured id instead (§8.8). Built-in Synqra types all do.

### 8.4 v8 `C0DE…` — the structured layout

Authoritative source: `Synqra.Model/SynqraGuids.cs`.

This subsection and §8.5–§8.7 describe **CODE v8** itself — a portable convention that any company can
adopt. What the individual families and codes *mean* is a per-adopter profile; Synqra's own profile
starts at §8.8.

```
C0DE yyyy-yyyy 8prs  m F nn  iiiiiiiiiiii
│    │         │     │ │ │   └── node                (48 bits)
│    │         │     │ │ └────── semantic code       (8 bits)  ┐ together the
│    │         │     │ └──────── semantic family     (4 bits)  ┘ 12-bit semantic class
│    │         │     └────────── allocation mode     (4 bits)
│    │         └──────────────── version 8 + project + space
│    └────────────────────────── company hash
└─────────────────────────────── magic prefix
```

- **`C0DE`** — magic prefix (hex-readable "CODE"); marks a structured id at a glance. A v8 GUID
  *without* this prefix is an unrelated hash and MUST NOT be parsed as structured.
- **`yyyy-yyyy`** — company hash: first 4 bytes of SHA-256 of the lowercase company name
  (`synqra` → `ADD0 1032`, `quotaly` → `7F1D 6199`). All-zero = **internal** (framework
  infrastructure and Synqra's own test fixtures, no external company). Every hash whose high half
  is `0000` is reserved for internal use: `0000 xxxx` with `xxxx ≠ 0` carries the creation counter
  of test ids (§8.9). A company whose hash lands there salts its name.
- **`8`** — RFC 9562 **version**, fixed at `8`. This nibble is the version field and MUST stay `8`.
- **`prs`** — **project** + **space**. Both `0` for the default project and space, so group-3 reads
  `8000`. The project/space boundary is deliberately unspecified: within its own company hash each
  company splits these three nibbles as it needs and owns avoiding its own collisions. A company that
  outgrows the region takes a new company hash.
- **`m` (allocation mode)** — the RFC **variant** nibble. Its top 2 bits are fixed at `10`, so it
  ranges `8`/`9`/`A`/`B`; the two free low bits are two independent dimensions (§8.5). This is the only
  place in the id where the RFC leaves bits free — never the version.
- **`F nn` (semantic class)** — 12 bits: a **family** nibble plus a **family-local code** (§8.6).
- **`iiii…` (node)** — 48 bits. Its zero-ness is what separates a type from an instance (§8.7).

**Read group-4 as `m` `F` `nn`.** `8005` is mode `8`, family `0`, code `05` — *not* "family 5". Low
values like `001` and `005` are codes inside family `0`, never families of their own.

**Neither a structured instance nor a structured type id is ever minted at runtime in production** —
production instances are v7 and production type ids are v5 or hand-written constants. Structured ids
are therefore only ever well-known constants, test fixtures, and `DeterministicSynqraIdProvider`
output.

### 8.5 Allocation mode `m` — a 2×2 matrix, not a flat enum

RFC 9562 fixes the variant nibble's top bit and leaves **two free bits**. Those two bits encode two
**orthogonal** dimensions — never a four-value enum:

|  | pinned / manual | generated |
|---|---|---|
| **committed** registry | `8` | `A` |
| **staging** registry | `9` | `B` |

```
8 = 1000    9 = 1001    A = 1010    B = 1011
       ^^          ^^          ^^          ^^
       ││          ││          ││          ││
       │└─ staging bit (registry)
       └── generated bit (provenance)
```

- **registry bit** — which **semantic registry** the family-local code was allocated in. The committed
  and staging registries are **independent**: `8C02` and `9C02` share a class value but need not
  describe the same thing.
- **generated bit** — **provenance only**: was this id pinned by hand in a registry, or minted by a
  provider? It never changes semantic identity.

The two invariants that follow, and the one line to remember:

> **The generated bit preserves semantic identity; the staging bit changes the registry.**

- `8C02 ↔ AC02` and `9C17 ↔ BC17` are the *same* semantic allocation seen as a pinned type and as a
  generated instance. `A` is the generated form of `8`; `B` is the generated form of `9`.
- `9 → 8` is **promotion**, not a bit flip: a fresh allocation in the other registry, which may land on
  a different local code (§8.10).

| mode | `AllocationMode` | meaning |
|---|---|---|
| `8` | `CommittedPinned` | a firm, normative constant; changing it breaks persisted data |
| `9` | `StagingPinned` | hand-pinned but still mutable — fixtures, designs in flight |
| `A` | `CommittedGenerated` | minted by a provider, projecting a committed allocation |
| `B` | `StagingGenerated` | minted by a provider, projecting a staging allocation |

In code the raw nibble is the `[Flags] AllocationMode` enum (`Variant | Staging | Generated`), paired
with bit-level helpers so nothing has to pretend `8`/`9`/`A`/`B` are unrelated values:
`Guid.GetAllocationMode()`, `.IsCommitted()`, `.IsStaging()`, `.IsGenerated()`, `.IsPinned()`.

### 8.6 Semantic class `Fnn`

**`Fnn` is the 12-bit semantic class carried by a structured id.**

```
F nn
│ └── code allocated inside that family and registry (8 bits)
└──── semantic family                                (4 bits)
```

Semantic interpretation is therefore **`registry + Fnn`** — the mode's registry bit selects which
registry the code was allocated in, while the generated bit contributes nothing to meaning. Helpers:
`Guid.GetSemanticClass()` (12 bits), `.GetSemanticFamily()`, `.GetSemanticCode()`.

Worked examples (families are Synqra-profile, §8.8):

| id group-4 | mode | family | code | reads as |
|---|---|---|---|---|
| `8005` | committed + pinned | `0` default | `05` | the well-known stream constant |
| `9A15` | staging + pinned | `A` message | `15` | a staging transport type |
| `AA04` | committed + generated | `A` message | `04` | a generated instance of committed message type `04` |
| `BE15` | staging + generated | `E` event | `15` | a generated instance of staging event type `15` |
| `AC02` | committed + generated | `C` command | `02` | a generated instance of committed command type `02` |

### 8.7 Type ids vs instance ids

The **node** is the discriminator, and it is normative:

| node | the id names | example |
|---|---|---|
| **all-zero** | a **type** | `…-8C01-000000000000` — a command type |
| **non-zero** | one **instance** | `…-8005-000000000001` — stream #1 |

- A type id MUST have an all-zero node. An instance id MUST NOT.
- The semantic class inside an **instance** id is a **human-readability hint only**. Type resolution
  always goes through an explicit type-id field (`TargetTypeId`, `ComponentTypeId`, the `_t`
  discriminator) — never through an instance id. This matters because the registries are independent,
  so the same class value can appear in both for two different types; that ambiguity is harmless
  precisely because nothing resolves a type from an instance id.

---

*Everything below is the **Synqra profile** of CODE v8: what the families and codes mean here.*

### 8.8 Synqra profile — semantic families

The family nibble is a **semantic grouping, not an inheritance root**. Where a family does have an
abstract base type, that base takes local code `00`, intermediate shared bases take `0E`/`0F`, and
concretes take `01`+.

| family | holds |
|---|---|
| `0` | **default / unqualified** — standalone well-known values and plain domain models |
| `A` | **envelopes / messages** — storage and wire envelopes |
| `C` | **commands** |
| `E` | **events** |

There is no generic-model family: a domain model type lives in family `0`. (An earlier draft used `F`
for that; it is dropped, and all `F` allocations were migrated into family `0`.)

Family `0` is a single code space shared by well-known values, core instance kinds and model types —
the node (§8.7) says which of those an id is:

| code | names | note |
|---|---|---|
| `00` | **no semantic type** — a standalone well-known value | e.g. `SynqraTypeNamespaceId` (node `1`) |
| `01` | component / entity | instance counter |
| `02` | collection | **retired** — do not re-allocate |
| `03` | link | **retired** — links fold into components |
| `05` | container / **stream** | instance counter |
| `0C` | — | **never allocate.** `00C` is family `0` code `0C`, not "a command"; commands are family `C` |
| `40`+ | staging-registry test model types | |
| `80`–`FF` | synthesised by `DeterministicSynqraIdProvider` for a type that has no allocated code | visibly "unallocated" |

Instances in the other families: a **command** instance node is spaced by `0x100`, reserving its low
byte for the events it expands into; an **event** instance node is always *derived* from its command
(§8.9), never allocated independently.

### 8.9 Synqra profile — event-id derivation

Events are **derived, not random**: each event a command expands to gets
`SynqraIdDerivation.DeriveEventId(commandId, eventTypeId, ordinal)`. This makes the command→event
expansion reproducible across nodes and replays (core.md §8) with no clock and no shared counter.

The three layers are kept apart deliberately, weakest dependency first: `GuidExtensions` implements
only RFC 9562 and is meant to ship standalone; `CodeGuidExtensions` reads and composes the CODE v8
bits (`IsStructuredId`, `GetAllocationMode`, `GetSemanticClass`, `WithAllocation`, `AdvanceNode`) and
knows nothing about commands or events; `SynqraIdDerivation` sits beside `ISynqraIdProvider` and is
the only one that speaks the domain.

- **Opaque command id (production, v7).** There is nowhere to put a semantic class, so derivation is
  exactly `Derive(commandId, ordinal)` — the command's v7 with its low bytes incremented. The derived
  id stays a time-ordered v7 sorting adjacent to its command, and `Derive(cmd, 0) == cmd`. **Production
  event ids are bit-for-bit unchanged by the structured rules below.**
- **Structured command id (`C0DE` v8).** The result is composed from three sources:

  | field | taken from |
  |---|---|
  | company hash, project/space, base node | the **command instance** |
  | registry bit, semantic family, semantic code | the **event type** |
  | generated bit | the **derivation** itself |

  So a committed event type `8E03` yields `AE03`, and a staging event type `9E15` yields `BE15` —
  never `9E03`, and never the command's own `Cnn`. The command instance's own mode is deliberately
  **not** consulted: a staging-pinned command still derives a committed-generated event from a
  committed event type.
- Only the **48-bit node** advances by `ordinal`, so a carry can never reach the mode or the class.
  Node overflow is an error, not a wrap.
- Consequently `DeriveEventId(cmd, evType, 0) != cmd` for a structured id — the ordinal-0 wrapper names
  its own event type (`8E0E` `CommandCreatedEvent`) instead of aliasing the command.
- A structured command whose **event type has no structured id** is an **error**, not a fallback:
  emitting the command's own `Cnn` as the event's class would be a false semantic claim.

Because the node advances and the class is replaced, fixtures MUST space command ids by `0x100`
(`…-AC01-…000100`, `…-AC01-…000200`) so a command's events fill its low byte without colliding with
the next command: `…-AE0E-…000100` (wrapper, ordinal 0), `…-AE01-…000101`, `…-AE01-…000102`, …

**Test ids.** Under test, `DeterministicSynqraIdProvider` mints `C0DE0000-0000-8{n}-{m}{Fnn}-{node}`
where `n` is **one creation counter shared by every class**, added to the leading 60 bits (groups 1–3
except the version nibble) as one big-endian number: `…-8001`, `…-8002`, …, `C0DE0000-0001-8000`, …,
`C0DEFFFF-FFFF-8FFF`. A test id therefore sorts by creation first and by class second, as a v7 sorts by
time.
- **Capacity.** The first 2⁴⁴ (~1.8 × 10¹³) ids keep the `C0DE` magic. Past that `n` carries into the
  magic (`C0DF…`, `C0E0…`): the id stops being structured (`IsStructuredId` is false), which deep in a
  test is fine, and still sorts in creation order. The last id is `FFFFFFFF-FFFF-8FFF`
  (~2.8 × 10¹⁷); exhaustion throws.
- **No collision.** `n` starts at 1, so the all-zero prefix of hand-written fixtures (`C0DE0000-0000-8000`)
  is never minted and sorts first. Below 2²⁸ (~2.7 × 10⁸) groups 1–2 read `0000 xxxx`, the reserved
  internal block (§8.4). Above it they read as an arbitrary company hash, but still never equal a real
  company's id: production never mints a structured id (§8.4), so every real one is a hand-pinned
  constant (mode `8`/`9`), while every test id is generated (`A`/`B`).
- **Node.** A fixed non-zero node (an instance, §8.7): `1`, or `0x100` for a command so its events
  fill the low byte. The prefix alone carries `n`; a node repeating it would cap commands at 2⁴⁰.
- **Mode.** It keeps the registry of the type being instantiated: a committed type yields `A…`, a staging
  type `B…`; a family-less generic id is never minted.
- **Events.** `DeriveEventId` needs no special case: it keeps the command's leading groups, so every
  event of command `n` sorts after it and before id `n + 1`. Within one command its events sort by class,
  then ordinal; their order is the log's `SequenceId`, never their ids.
- Two providers (two hosts in one test) count independently: their ids may coincide and have no
  mutual order.

### 8.10 Promotion between registries

A staging type that settles is **re-allocated** into the committed registry. Promotion changes the
registry bit *and may change the local code*, because the two registries number independently:

```
before:                        after:
  9A15  pinned staging type      8A04  pinned committed type
  BA15  generated instance       AA04  generated instance
```

- `9A15 → 8A04` — promotion. There is no entitlement to `8A15`; the committed allocator picks the next
  free committed code.
- `8A04 ↔ AA04` and `9A15 ↔ BA15` — the same allocation, pinned vs generated. These pairings are
  guaranteed; the promotion arrow is not.
- Retired committed allocations are not re-used.

### 8.11 Reserved built-in type ids (registry)

Every built-in Synqra type carries an explicit `[SynqraModel("C0DEADD0-1032-8000-<g4>-000000000000")]`:
company hash `ADD0 1032` = `SHA256('synqra')[:4B]`, group-3 `8000` = v8 + default project/space, node
all-zero = the type itself. Group-4 `<g4>` = `<mode><family><nn>`.
**A command and the event it emits share `nn`** (e.g. `8C01` `AddComponentCommand` → `8E01`
`ComponentAddedEvent`). Keep this table in sync when adding a built-in type.

| g4 | type | state | note |
|---|---|---|---|
| `8C00` | `Command` | live | command base |
| `8C0F` | `SingleObjectCommand` | live | abstract shared base |
| `8C01` | `AddComponentCommand` | live | ↔ `8E01` |
| `8C02` | `ChangeComponentPropertyCommand` | live | ↔ `8E02` |
| `8C03` | `DeleteComponentCommand` | live | ↔ `8E03` |
| `8C04` | `BatchCommand` | live | no paired event: its effect is its children's events; its one `CommandCreatedEvent` carries the children |
| `9C01` | `ChangeObjectPropertyCommand` | dying | ↔ `9E01` |
| `9C02` | `DeleteObjectCommand` | dying | (no paired event) |
| `9C03` | `AddLinkCommand` | retired | links ride `AddComponentCommand` (§4) |
| `9C04` | `RemoveLinkCommand` | retired | links ride `DeleteComponentCommand` (§4) |
| `8E00` | `Event` | live | event base |
| `8E0F` | `SingleObjectEvent` | live | abstract shared base |
| `8E0E` | `CommandCreatedEvent` | live | framework wrapper, ordinal 0 of every command |
| `8E01` | `ComponentAddedEvent` | live | ↔ `8C01` |
| `8E02` | `ComponentPropertyChangedEvent` | live | ↔ `8C02` |
| `8E03` | `ComponentDeletedEvent` | live | ↔ `8C03` |
| `9E01` | `ObjectPropertyChangedEvent` | dying | ↔ `9C01` |
| `9E02` | `ObjectDeletedEvent` | dying | ↔ `9C02`; had no id at all until 2026-08-18 — carries a `[SynqraLegacyTypeId]` for the v5 id it resolved to |
| `9E03` | `LinkAddedEvent` | retired | links ride `ComponentAddedEvent` (§4) |
| `9E04` | `LinkRemovedEvent` | retired | links ride `ComponentDeletedEvent` (§4) |
| `9300` | `Link` | live | link base — a component (§4); its id is the component id |
| `8A00` | `Item` | live | File-store envelope |
| `9A00` | `TransportOperation` | staging | wire base — local code `00`, matching `8C00`/`8E00` |
| `9A02` | `EventEnvelope` | staging | carries one event either direction |
| `9A03` | `SubscribeRequest` | staging | client → master, refusable |
| `9A04` | `UnsubscribeRequest` | staging | client → master, refusable |
| `9A05` | `SubscriptionState` | staging | master → client, authoritative set |
| `9A06` | `EventAccepted` | staging | master → client, the sent event is in the log; the outbound cursor moves on it |

`9A01` is **free**: it was `TransportOperation`'s slot before the abstract base moved to the family's
conventional `00`. The concretes were deliberately left where they are rather than compacted, so the
gap is expected.

> **Open question — promote the `9A0x` transport ids.** Family `A` is their permanent home; only the
> registry bit is unsettled. They are production types still sitting in **staging**. Moving them to the
> committed registry is cheap only while no long-lived data carries them — these are ephemeral
> transport messages whose peers deploy together, so the window is now. Per §8.10 they would need fresh
> committed local codes (`8A00` is `Item`); a promotion does not carry the number across.

> **Open question — the `9Cxx`/`9Exx` "dying" built-ins.** `ObjectPropertyChangedEvent` and
> `ObjectDeletedEvent` are shipped, persisted types sitting in
> the *staging* registry, which is now load-bearing: their generated instances derive as `B…` rather
> than `A…`. They are on the way out with the object/link vocabulary, so they are left alone;
> re-allocating them into the committed registry would change persisted identity and needs
> `[SynqraLegacyTypeId]` aliases.

### 8.12 Legacy and retired

- **Retired: the default/root stream reservation.** A stream id is mandatory and has no default.
- **Retired: the MasterId scheme** (term/sequence/collection ordering). There is no master election
  and no monotonic cluster clock.
- **Retired: family `F`** as the generic-model bucket. Domain models live in family `0`; the former
  `F` allocations were migrated, and `F` MUST NOT be re-introduced as a family.
- **Retired family-`0` codes `02` (collection) and `03` (link).** Existing fixtures still carry them;
  they MUST NOT be re-allocated.
- **`00C` is not a command.** It is family `0` code `0C` — a generic "some command" instance class that
  briefly existed and MUST NOT return. Commands are family `C`, and a command instance carries the
  `Cnn` of the concrete command type it is.
- **`E` is never a family for independently-allocated instance ids.** An event instance id is always
  derived from its command (§8.9).
- **Changing a type's id** after data exists requires keeping the previous id as
  `[SynqraLegacyTypeId(oldId, when, why)]` so persisted events still resolve. A brand-new type has no
  history and MUST NOT be given one.
- **Closed gap:** `ObjectDeletedEvent` (namespace exactly `Synqra`) carried no `[SynqraModel]` id at
  all and fell back to a v5 derived id, because the built-in guard tested
  `Namespace.StartsWith("Synqra.")` — with the dot, so the bare namespace slipped through. The guard now
  also matches `Synqra` exactly, and the type has an explicit `9E02` plus a `[SynqraLegacyTypeId]`
  pinning `73117f2b-0223-5059-b1af-3a79facde03c`, the id it used to resolve to.
- **This revision is the baseline.** Committed (`8`) allocations are firm from here; staging (`9`) is
  the working registry; `A`/`B` are their generated projections. No compatibility aliases were added
  for earlier drafts of this convention.

## 9. Storage & projections

- **One shared `Components` collection** per stream, `_sid`-scoped: `{ _id, _t, _sid, _eid, …,
  Target? }`. Root components (`_id == _eid`) are the entities; other components hang off `_eid`;
  links carry `Target`. No per-type object collections; no separate `Links` collection.
- **Every Mongo write is one projection transaction, with the log written in the middle.** A submit runs
  under the projection's per-instance gate and inside one session: first the version precondition and every
  document write the command's events produce (this is the validation: a refusal writes nothing anywhere),
  then the event-log append on the log's own store, then the projection commits. The event store and the
  projection store may be different clusters (by design: different requirements), so the log never joins
  the projection's transaction; appending before the commit makes the only possible gap a projection
  *behind* its log (its final commit failed), never ahead of it, and behind is the repairable direction.
  A retried attempt appends the same events again (ids derive from the command id); the log skips ids it
  already has. The Mongo log appends a multi-event batch in its own transaction, so a batch lands in the
  log whole or not at all; both clusters must therefore be replica sets. Tracked instances change only
  after the projection commits, so an in-process reader never sees half a write, and an abort evicts only
  the entities the write attached. Reads inside the write go through the session, so an event sees what
  earlier events of the same write did. A conflict with a writer in another process is retried by the
  driver (`WithTransaction`).
- **Version on the root document.** `_lev`, the id of the last event applied to an entity or any of its facets,
  is stamped on the root document by the same write (create, root `$set`, or a one-field stamp after a facet or
  link write), so `GetLastEventId` survives a restart. A precondition (`CommandSubmissionOptions.ExpectedLastEventId`,
  a batch's `Expectations`) is compared against the stored `_lev`, read inside the transaction, so a write from
  another process is seen. The in-memory projection checks its precondition under its own submit gate.
- **Committed events.** A projection that applies a locally submitted command raises `ICommittedEventSource.EventsCommitted`
  with exactly the events it appended to the log, its `CommandCreatedEvent` included when commands emit one
  (`CommandHandlerContext.EmitCommandEvents`: an emitted command event is applied, stored and pushed; one that is
  not emitted exists nowhere). The server-side replication endpoint uses it to push writes that did not arrive
  over a socket (REST, background jobs) to every subscribed client.
- **Batches.** `BatchCommand` is its children's events in the one transaction every write already runs in:
  the expectations are checked first, each child produces its events in order, later children see earlier
  ones through the session (a facet added by child 1 counts for child 2's uniqueness check, an entity created by
  child 1 is there for child 2), and a refusal anywhere aborts the whole. Children address targets by id or by
  a tracked instance. The batch is one unit of intent (and of undo): it emits one `CommandCreatedEvent` carrying its
  children, which emit none. Nothing is cloned and nothing is replayed. The
  in-memory projection applies a batch in order under its gate and stores nothing on a refusal; its state is a
  replica of the log. The File projection applies a batch's children in order but refuses expectations
  (it keeps no versions); the SQLite projection is a stub for batches as for every other command.
- **Projections are derived and rebuildable** (core.md §4). Different backends may differ in
  physical layout; the event log is the invariant.
- **A property change is a field-level update; `ReplaceOne` only creates documents.** On Mongo a
  `*PropertyChangedEvent` becomes `UpdateOne({_id|component filter, _sid}, {$set: {field: value}})`
  with the element name and serializer taken from the type's class map, so the write needs no
  materialized instance (an untracked entity is updated by id + stream, and never silently created:
  no match throws). Whole-document writes happen exactly once, at root / facet / link creation.
- **Mongo layout details.** A facet's `_id` is its component id, exactly like a root's `_id` is
  the entity id — no extra id column. `GetCollection<T>()` matches `_t` against every registered
  type assignable to `T`; no root marker is needed there since a type is either a root type or a
  facet type, and the `_id == _eid` test is only applied on single-document lookups. Indexes `(_sid, _t)`,
  `(_sid, _eid)`, `(_sid, _t, _id)` and `(_sid, _t, _eid)` are created by the `components-indexes/2` storage upgrade at host startup. Named collections are refused (`NotSupportedException`)
  — the layout has no column for them and collections are retired (§2).
- **Lookups never walk collections (`IComponentIndex`).** A host serving a generic API asks the store, not its
  collections: `FindComponent(id)` is one `_id` query for the facet's `_eid`, then the owner; `FindObjects` pages roots by
  `(_sid, _t, _id)` through a cursor in id order, a facet filter (`Has`) first collecting owners by `(_sid, _t, _eid)`.
  The in-memory projection answers the same contract from a facet-owner map and its typed collections.
- **Free-text search (`ObjectQuery.Text`).** Every whitespace-separated word must appear, whole and case-insensitive, in the
  object's or one of its facets' text: string values and the `_t` type name. Mongo answers from the `components-text/1`
  index `(_sid, $** text)`: language `none` (no stemming or stop words, any language), a language override no model writes,
  and the stream as the equality prefix every `$text` query needs. Each word is one phrase query whose owners (`_eid`) are
  intersected, so words may sit on different documents of one entity; the roots then page by id like any other filter.
  Results are in id order, not by relevance, so the `After` cursor stays stable. In memory the same rule scans public string
  properties (nested documents are not reached there).
- **Lookup by value (`ObjectQuery.Where`).** A `ComponentMatch(type, property, value)` selects the objects carrying a facet of
  that type (or a registered subtype) whose property equals the value; the matches naming one type hold on the same facet,
  types combine with AND, and the owners join the other query parts as any filter. A property marked `[Indexed]` is served by
  the index `(_sid, _t, <Property>)` on `Components`, named `idx_<Type>_<Property>` and partial on the property existing. The
  Mongo projection ensures those indexes itself, once per instance before its first `Where` query and idempotently: the
  registered types are only known at runtime, so a storage upgrade with a static id cannot enumerate them. A value goes
  through the member's own serializer (a `Guid` as Standard binary, an enum as stored), `null` matches a dropped field too, and
  an unregistered type or unknown property throws `ArgumentException` rather than matching nothing. In memory the same rule
  reads the facets' public properties.
- **Tracking is per-process, lazy and weak.** The Mongo projection keeps id <-> instance in a
  `ConditionalWeakTable` and a map of `WeakReference`s, so it never keeps an entity alive: an entity is
  in memory only while some caller holds it, and is loaded again from Mongo (`ResolveObject`, enumeration)
  when needed. Every create attaches its instance, whether the caller handed one over (`collection.Add`)
  or sent ids only (REST, a job, a batch child, a peer's event). An instance's id slot is dropped by the
  finalizer of its tracking record (which the weak table releases together with the instance), and only
  that slot: a newer instance re-attached under the same id keeps its own. Property changes, facet adds and deletes, entity
  deletes and link writes go to the documents by id; a tracked instance is updated after commit. A
  facet add on an entity nobody holds checks existence and uniqueness on the stored state and loads
  nothing; component vetoes and activation belong to a live container, so they run only when it is
  tracked. The attach race is explained inline at `MongoProjection.AttachWithId`. **A read decides
  tracked-or-not once and holds what it decided**: `FindObjects`/`FindOwners` take the strong references of
  the instances they find tracked before their first Mongo call and serve those from what they hold; every
  other id is served from Mongo with its facets. Asking again after I/O would let the GC turn "tracked" into
  "missing" (an owner reported not found) or into "load it" with the facets skipped (an object without its
  components and links). **A touched instance also stays for a minute**: every instance a read finds or an
  attach publishes is pinned strongly in a sliding `MemoryCache` for `RecentlyTouchedLifetime` after its last
  touch (dropped on the cache's next expiry scan, so one to two lifetimes), so an instance in use is not
  collected and loaded again between two calls. The pin is a cache, never the identity: tracking decides what
  an id resolves to.
- **Events from a peer are a write of their own.** The replication endpoint applies a client's event
  straight through the projection's visitor; outside a submit that event takes the gate and runs in its
  own session and transaction (the endpoint appends the log and broadcasts itself).
- **A synchronous write detaches from the caller's SynchronizationContext.** Collection Add, generated setters and
  links block on `IObjectStore.SubmitCommand` (the one sync path) under `NoSynchronizationContext`: a caller that
  blocks cannot pump its context, so a continuation posted back to it (Blazor's renderer during SSR) never ran.
- **Model names are unique across the process.** The discriminator is the simple name and JSON, Mongo (`_t`) and
  SBX all read one registry, so a second model with the same name is refused when it registers.
- **A catch-up is one write.** The in-memory projection reads its cursor and enumerates the log under its
  gate (`CatchUpAsync`), so a command landing meanwhile waits for it; otherwise the command's events, applied
  once by the submit, were applied again from the log (a unique facet refused the second time). An event the projection refuses
  during a catch-up (a component whose container never arrived, a facet in a slot already filled) is logged at Error and
  stepped over: stopping there left every later event, live pushes included, unapplied on every load.
- **An event log is an append storage keyed by `(StreamId, SequenceId)`.** `IEventLog : IAppendStorage<Event, (Guid Stream,
  Guid Sequence)>`; the sequence is the event's position in THAT log and the log stamps it on append, so a key always means
  order, never identity (EventId is the identity everywhere and a unique field for dedup). A stream is a key prefix:
  `ReadStreamAsync(stream, after)` reads `(stream, after)` strictly after the cursor and stops at the first event of another
  stream. `IBlobStorage` reads a partition (a key's first GUID, stopping at its end) and a cursor (strictly after a key),
  never a prefix key; `BlobAppendStorage` reads `IAppendStorage`'s two-part `from` as partition = its first GUID, after =
  `from` when its second part is set. One log, one
  clock: an event's stamp from another log is never kept — the endpoint clears an inbound event's stamp, a client log
  overwrites the server's.
  - **Server log (`ServerEventLog`): commit order.** A client proposes its EventId as the sequence; the stream's
    `EventSequencer` keeps a proposal that follows the stream's last stamp and runs at most `EventSequencerOptions.MaxAhead`
    (five minutes) ahead of the server clock, and fast-forwards any other past the last stamp
    (`Generator.CreateVersion7OrApprove`, one generator per stream, seeded from the log's tail). A stamp already present is
    a retry of this log's own append (a projection transaction retried): tracked, not stamped again. On Mongo
    (`AddMongoEventStorage` then `AddServerEventLog`) `_id` is the sequence, `_sid` the stream, read
    through the `(_sid, _id)` index; EventId a unique field (`event-sequence/1` backfills legacy logs). A stream read is
    bounded to its stream (`IEventStreamReader`: `_sid ==`), never a key range into later streams, so one stream's
    documents are never deserialized for another: bad data in one stream must not break the rest (fault isolation).
  - **Client log (`ClientEventLog`): arrival order.** Every event, its own or one received, takes the next local stamp, so
    a projection's cursor (the last applied stamp, `IReplayProjection.Cursor`) is a position in arrival order and a
    catch-up from it sees everything that arrived after it, whoever wrote it and whatever its id. (Keyed by EventId, a
    pushed event whose author's clock sorted before the cursor was skipped until the next reload.) A received event is
    filed under the connection's one subscribed stream: the stream is not on the wire.
  - **Browser tabs share one log** (IndexedDB, `AddEventStorageBlobIndexedDb`) and agree through it alone: every tab
    replicates and appends every pushed event. `BlobEventStorage` (the event layer over `BlobAppendStorage`) makes the
    store decide: an append stamps after the store's tail and lands once per EventId, checked and written in one IndexedDB
    transaction (`ITailAppendBlobStorage`), so tabs agree on one arrival order and one copy. A projection never jumps its
    cursor to its own write's stamp (another tab may have appended just before it): it catches up, stepping over its own.
  - **A tab's model follows the log, whichever tab wrote to it.** An append that lands is told to the other tabs
    (`IPeerAppendBlobStorage` → `IPeerAppendStorage`; IndexedDB posts on a BroadcastChannel named after the database and the
    store, after the transaction commits), and each tab's replication client relays it as `EventsReceived`, so its owner
    folds the delta in: with no connection as well. The master cannot be the one to tell: a tab's send loop walks the whole
    log and offers another tab's event itself, so the master's push of it arrives known, and when that tab's copy is the one
    the master stores, the master pushes it to every socket but that tab's.
  - **A page load reads the browser's log once.** The projection's cold fold is the one full read: the replication client
    seeds its dedup from the store's EventId tags (`IEventIdIndex` over `IUniqueTagIndex`, keys only), the log is read a
    page per IndexedDB transaction (`IBlobStorage.EnumerateBlobsAsync`), and the send loop reads only what follows the last event it passed.
    An event received from the master is never sent back; the outbound cursor moves past it once nothing sent is still
    unacknowledged. Every click waits for the fold, so each extra full read (three per load, one per local write, and an echo
    of every received event, its large frames grown through exceptions) left the UI dead for minutes on a large stream.
  - **A blob storage's metadata is data in the storage itself** (`BlobStorageMetadataExtensions`). A metadata record is
    named by a path and stored under the GUID v5 of that path in `SynqraGuids.SynqraMetadataKeyNamespaceId`, its first two bytes zeroed (metadata keys list together); the storage
    shapes the GUID into a key of its own (a GUID key is the GUID; a (stream, sequence) key files it in the metadata partition, `SynqraGuids.SynqraMetadataPartitionId`,
    before every event). Well-known paths: `.system` (the storage itself: properties, configs, format), `.schemas/{slot}`
    (an SBX schema record, kept by `BlobAppendStorage`), `.upgrade/{n}` (a migration of its blobs). A key does not give its
    path back, so the storage is told the path before each write (`RememberMetadataPath`) and may keep it for browsing:
    IndexedDB shows it as the record's JSON. An engine never reads a metadata key as a record (`IsMetadataKey`).
  - **Registration is explicit, no decoration:** register the storage keyed by `x => (x.StreamId, x.SequenceId)`, then
    `AddServerEventLog()` / `AddClientEventLog()` (optionally keyed); consumers ask for `IEventLog`.
  - **The host owns the Mongo database.** Synqra never opens a client: `AddMongoEventStorage(serviceKey, databaseKey)` and
    `AddMongoProjection(serviceKey)` read the host's `IMongoDatabase` by key. Under one feature key the types keep two
    databases apart: the storage takes `IMongoCollection<Event>`, the projection `IMongoDatabase`.
  **The watermark** is the highest committed sequence below the lowest stamp still in flight, read under the commit's own
  lock. Every `EventEnvelope` carries the point a client may resume from once it holds that frame: a live push carries the
  watermark its event was committed under; a backlog frame carries its own sequence, capped by the watermark taken at
  connect (the tail on every frame let a run that ended mid-replay persist a position past events it never got, a hole no
  later connect filled: prod 2026-10-22). The endpoint seeds the watermark from the log's tail before a replay
  (`IEventWatermarks.ReadWatermarkAsync`), so a process that has not written the stream since it started still hands out a
  real position. A client keeps the highest it saw (`EventReplicationState.ServerWatermark`, persisted by the host through
  `IEventReplicationStateStore` after the frame's event is in its log), sends it in HELLO, and the backlog is each subscribed
  stream strictly after it (a known id is never appended twice). An inbound event the log already holds (`IEventLookup`:
  a resend after a lost acknowledgement, offered to a process restarted since) is acknowledged, never applied again; one its
  projection refuses gets `EventRejected`, and the client moves its outbound cursor past it as on an acknowledgement; any other
  failure to apply or store it ends the connection unanswered, and the client offers it again. The client raises
  `IEventReplicationService.EventSettled` for each answer to its own events (stored, or refused with the reason). One broadcaster:
  the push loop fed by the log's committed signal, socket-borne events included (echoed to the sender), so frames reach a
  socket in commit order and a resumed client misses nothing. Ids order by their bytes (`CompareBigEndian`, explicit and
  the same on every target; the Framework's `Guid.CompareTo` is signed per group).
- **Backends:** InMemory / Mongo / Sqlite / File. Parity is required; where a backend cannot yet
  serve a capability it must guard explicitly, not silently no-op.
- **Ceremony:** every command/event/component/link type keeps its `[Schema(...)]` version chain
  and is registered for SBX (binary), Mongo class maps, and Native-AOT `JsonSerializerContext`.
  A member may be any type SBX supports (`Synqra.BinarySerializer/readme.md`, "Supported types"),
  `bool` and `bool?` included; JSON and Mongo carry them natively.

## 10. Seeding a new stream

A stream's first objects (a home view, a welcome item) are written by its **creator** only, once. A client that merely starts
with an empty local log (a fresh browser, a cleared IndexedDB, a Force Resync, a new device) has no proof the stream is new:
its replay may simply not have arrived, and a seed written then duplicates what the stream already holds (prod 2026-10-23: a
second primary Home view, written after an 8 s replay wait). So no replication path ever seeds on a client: no timeout, no
"probably caught up", no offline fallback.

- **The hook.** A host registers `IStreamSeeder`s (`AddStreamSeeder<T>(serviceKey)`); `StreamSeeding` runs them. A seeder
  says *what*, and for which streams, from `StreamSeedContext` (the stream, and its `StreamOrigin`); Synqra says *when*. One
  that has nothing for a stream writes nothing. Its writes should be one command, so a failure leaves no partial seed; a
  failure is a `StreamSeedingException` carrying the seeder's own, and whatever it committed stays, so the stream is not
  seeded again.
- **The master's seed** (`StreamOrigin.EmptyOnMaster`). The replication endpoint calls `SeedIfEmptyAsync` for each stream a
  connection subscribes to (HELLO and `SubscribeRequest`), under the broadcast gate and before reading the stream for that
  subscriber, so the subscriber's replay carries the seed. `StreamSeeding` checks the log and seeds under one lock, so racing
  subscribers seed a new stream once; a stream seeded or found holding events is not read again. The master writes through
  the host's `IObjectStore` (Mongo, multitenant, in the stream's `SynqraStreamContext`), else the stream's projection from
  `IProjectionProvider`. One master process serves a stream (as it does for commit order, §9): the lock is in process, the
  log's emptiness is the proof across restarts.
- **The creator's seed** (`StreamOrigin.CreatedHere`). A node that creates a stream seeds it itself with `SeedCreatedAsync`,
  offline as well: nobody else knows the new id. It is refused (`StreamNotNewException`) for a stream whose log holds events.
  The seed reaches the master as ordinary events with the stream's first connection.
- **A stream has one creator.** A stream a client created reaches the master empty at the client's HELLO (its events are sent
  after it), so a master seeder must not claim it: master seeders serve the streams the server creates (Quotaly: the user's
  main stream), and tell the two apart by stream id and `StreamOrigin`.
- **A seed evolves.** A seeder has a `Version` (1 until it changes); `SeedAsync` writes the current one. On subscribe the master
  calls `SeedOrUpgradeAsync`: an empty stream is seeded; a populated one (`StreamOrigin.PopulatedOnMaster`) is asked, per
  seeder, where its seed stands (`ReadVersionAsync`, from the seeder's own objects: Synqra keeps no record of its own, so no host
  registers a Synqra type for it) and brought to the current version (`UpgradeAsync`), under the seeding lock, once per process.
  `null` from `ReadVersionAsync` leaves the stream alone. An upgrade writes its steps and its new version as one command, so a
  failure is tried again by the next subscriber and a success is never repeated. Only the master evolves a seed, from its log.
- **Guards.** The endpoint asks every `IInboundEventGuard` (`AddInboundEventGuard<T>(serviceKey)`) before applying a peer's event; a
  reason refuses it with `EventRejected`, and it is never applied or stored. The server's own writes (seeders, jobs, the host's
  API) do not pass through a guard: what only automation may change (a system object, its counters) stays changeable by it.
- **Proof of creation on a client is the client's own.** Contoso's browser records a stream it creates in that tab's
  `sessionStorage` and reloads on it; that load, on the stream's own log, consumes the record (record removed first: a
  failure leaves the stream unseeded, never seeded twice) and seeds. Another tab or browser opening the URL has no record.

---

## 11. Erasing a stream

The log is append-only, and a stream is still erasable whole: an account deleted for good takes its stream with it. Nothing short of
the whole stream is erased; an object is deleted with events, as always.

- **The entry point.** The master registers `AddStreamErasure(serviceKey)` and calls `StreamErasure.EraseStreamAsync(stream)`. Each
  party that holds streams implements `IStreamEraser`; the erase runs them in this order:
  1. **The tombstone**, in the log's storage (`IErasedStreams`): Mongo keeps `{ _id: stream, at }` in `<log collection>.erased`, a
     blob log a metadata record `.erased/{stream}`, the in-memory log a set. It holds the id and the time, nothing of the stream.
     From here on the log refuses every append to the stream (`StreamErasedException`).
  2. **The replication endpoint** (enlisted at run time), under its broadcast gate: the stream leaves every subscription and each
     subscriber is sent `StreamErased`, queued behind the pushes before it.
  3. **The projection** (Mongo: every `_sid` document, and the stream's tracked and pinned instances), under the stream's write gate:
     a write in flight commits first and is erased with the rest; a later one fails at its log append and its transaction aborts.
  4. **The projection provider** drops the stream's cached projection; then the host's other `IStreamEraser`s.
  5. **The log's events**, last: an event a write in flight appended before the tombstone goes with them.
- **Idempotent.** Every step deletes what is there and keeps what is gone gone: erasing twice, or a stream never written, succeeds;
  a run that failed part way is finished by running it again. A party that holds streams and cannot erase one (JSON lines, which
  drop the stream on write; the File and SQLite projections; a browser's shared IndexedDB log, which is wiped whole) fails the
  erase with `NotSupportedException`: a store is never skipped.
- **A stale client cannot recreate the stream.** A connection to an erased stream hears `StreamErased` first, before its
  subscription state; a `SubscribeRequest` for one is answered the same way and never added. Every event offered for it is refused
  (`EventRejected`, "stream … was erased") before it is applied, ahead of the dedup that would acknowledge an id the log once held.
  The master never seeds an erased stream: it is out of the subscription set before seeding runs. A client that hears
  `StreamErased` wipes its local log and cursors as a Force Resync does, ends its run for good and sets
  `IEventReplicationService.IsStreamErased` (raising `StatusChanged`); the host leaves the stream. A client of an older build
  cannot read the frame, halts and reloads onto the master's build (§9, `ReloadRequired`), which then wipes.
- **What a caller sees afterwards.** A read of the stream on the master finds nothing (the store is multitenant: an absent stream
  reads empty); a write throws `StreamErasedException`; `StreamErasure.IsErasedAsync` says so. The tombstone is read once per
  stream and process and kept: one master process serves a stream (§9).

## Historical / superseded ideas

Kept so older decisions stay documented and are not re-litigated. **None of the following is
current** — they describe earlier states or roads not taken.

- **Three separate subsystems (Objects / Components / Links).** Objects rode
  `CreateObjectCommand` in per-type collections; links rode a dedicated `AddLinkCommand` parallel
  to components. Superseded by the single-component substrate (§1). The reasons the earlier
  links-as-own-kind decision gave (a link is "an attached fact, not a top-level object"; atomic
  both-endpoints event; a clean hook for `ILinkAware`) are all preserved by links-as-components —
  a link is still an attached fact with one atomic add and a well-defined change moment.
- **`Ref` value type / component-port endpoints.** An earlier `Edge`/`Ref` design flattened
  `(ObjectId, ComponentTypeId, ComponentId, Port)` into endpoints to address component ports.
  Dropped then as "node-to-node is all the framework needs." Component-level targeting is now back
  — but as a **bare `Guid` in the unified id space**, not a `Ref` struct, so the complexity that
  motivated dropping it does not return.
- **`TargetKind` discriminator.** Considered for entity-vs-component targets. Unnecessary once the
  root-component invariant (`_id == entityId`) makes a single `Guid` address anything.
- **Stored `_primary` flag / dedicated `ExistComponent` type.** The primary/root component is
  simply the one where `_id == _eid`; no stored flag and no privileged type are needed.
- **Root *stream*.** A reserved default/root stream id was removed; streams are mandatory and have
  no default. The current **root *entity*** is a different concept (§6).
- **`LinkReparented` / per-edge cascade events / auto-maintained reciprocal component.** Rejected:
  reparent stays a rich command expanding to structural events; cascade is reachability/DAG-based,
  not per-edge; the reverse direction is a query, never a stored reciprocal.
- **H. GC married to real-time hashing via lazy reachability.** Rejected: lazy reachability GC is
  eventual/local and cascades fuzzily, so it cannot back a real-time exact agreement hash. The
  viable form (deferred) is an *explicit* alive-set via eager cascade-tombstone under a DAG
  guarantee, with an incremental homomorphic (LtHash-style) hash over the non-tombstoned set;
  physical reclamation stays separate and never touches the hash; resurrection = a projection that
  ignores tombstones.
