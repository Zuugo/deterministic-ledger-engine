# Deterministic Ledger Engine: Architecture

This document is the specification for the engine's single-partition core.
Distribution (consensus, partitions, cross-partition transactions) is designed
on top of this core and is listed under [Not yet designed](#not-yet-designed).

## Core idea

The engine follows a Calvin-style model: **order first, then execute
deterministically.**

1. Every accepted request is appended to an **input log**. Its position in the
   log is its authoritative order.
2. A **deterministic executor** applies log entries one at a time, in position
   order. The same log, run under the same rules, always produces the same
   state and the same outcomes on every replica.

Because outcomes follow from the log, a transaction that is in the input log
never has an UNKNOWN outcome inside the system.

## The three records

| Record | Authoritative? | Contains |
|---|---|---|
| Input log | Yes, for order | Every sequenced input, including ones that will be rejected, and rule upgrades |
| Ledger history | Derived from the input log | Only successful state changes (postings) |
| Processing history | No, descriptive only | Lifecycle events: received, format-rejected, retried, acknowledged |

```
request → format validation ─ invalid → processing history only (never sequenced)
                            └ valid   → input log (authoritative order)
                                          → deterministic execution
                                               ├ success  → ledger history
                                               └ rejected → recorded outcome, no ledger entry
```

Processing history never overrides the input log or the ledger.

## Invariants

1. The input log is the source of truth for order; ledger state is a
   deterministic function of it.
2. Sequenced inputs are never removed. A rejected input stays in the log with
   its rejection as its outcome.
3. A transaction ID maps to at most one authoritative outcome.
4. Replay executes log entries again under the rules in force at their
   position; it never treats them as new transactions.
5. Money is conserved: postings always balance, so the sum of all balances in
   a currency is zero.
6. Execution never reads the wall clock, generates random values, iterates
   unordered collections, or calls external systems.

## Determinism rules

- **Time:** the sequencer stamps each entry with a log timestamp (Unix
  milliseconds) that never decreases. Execution only ever uses that value.
- **Ordering:** any collection that is iterated or serialized is sorted first
  (ordinal string comparison).
- **Money:** integer minor units only (see [Money](#money)).
- **Rules:** business rules are versioned (see [Rule versions](#rule-versions)).

## Commit and acknowledgement

The commit point is the **durable append to the input log**. A client may be
told "succeeded" once:

1. the input is durably in the input log, and
2. the executor has produced a success outcome for it.

Ledger history and snapshots are derived output. They do not need to be on
disk before acknowledging, because replay reproduces them. One durable write
per transaction allows group commit (one fsync covering a batch of inputs).

A client may also be told "accepted at position N" as soon as step 1 holds,
but not "succeeded".

In the distributed version, "durable" means replicated to a quorum.

## Transaction identity and duplicates

- Clients supply a transaction ID and a creation time with every request.
- The **executor's** duplicate check is authoritative, because it runs in log
  order and cannot race. The API may pre-check to keep obvious retries out of
  the log, but that check is only an optimization.
- A duplicate (same ID, same contents) produces no new ledger entry and
  returns the original outcome, including an original rejection. To try again
  after a rejection, a client uses a new ID.
- The same ID with **different contents** is rejected as a conflict.

### ID window

IDs are remembered for a bounded window measured in log time, not any
replica's clock:

- An input created before `log timestamp - window` is rejected as **expired**.
- An input created after `log timestamp + max clock skew` is rejected as
  **created in the future**.
- An ID is forgotten once `created at + window` is behind the log timestamp.

Every copy of a transaction is therefore either still remembered or rejected
as expired. The window length is part of the API contract: clients must finish
retrying within it.

## Ordering between a client's transactions

There are no per-sender nonces. The log provides the order and the ID window
catches duplicates. When a client needs one transaction to follow another
(for example, top up then buy), it waits for the first acknowledgement before
sending the second. An optional `depends_on` field that rejects (never
buffers) can be added later if a real use case needs it.

## Rule versions

- Each rule set has a version. Window length, clock skew and rounding rules
  belong to the rule set, because changing them changes outcomes.
- A rule change is itself a log entry (`UpgradeRules`). Every replica switches
  at exactly that position, regardless of when the new code was deployed.
- Older rule sets stay in the codebase until a verified snapshot after the
  upgrade exists and the older log has been archived.

## Money

- Stored and hashed as **integer minor units** (`long`) plus a currency code.
  The currency defines the number of decimal places (USD 2, JPY 0, KWD 3).
- `decimal` is only used inside calculations (fees, percentages, FX), followed
  by one explicit, versioned rounding rule back to minor units.
- Arithmetic is overflow-checked and never mixes currencies.

## Snapshots and recovery

A snapshot at log position N contains:

| Item | Why |
|---|---|
| Balances | State to resume from |
| Position N | Where replay continues |
| ID window | Duplicate detection across the restart |
| Active rule version | Correct rules from N + 1, even if earlier log is archived |
| Hash of the log up to N | Proves the snapshot belongs to this log |

It never contains processing history, which is descriptive and differs between
replicas. Two replicas at the same position must produce byte-identical
snapshots, so snapshot hashes can be compared to detect divergence.

Snapshots are written atomically: temp file, fsync, rename, fsync directory.
If the newest snapshot fails verification, recovery falls back to the previous
one.

Recovery: load the newest valid snapshot, then replay the input log from
N + 1.

## Engine pipeline

```
requests → writer loop ──block──→ input log (one fsync per block)
                 │
                 └──block──→ executor loop ──→ publisher loop ──→ replies, outcome store, snapshots
                                                    ▲
                                    waits until the block is durable
```

- **One executor.** A single loop owns the deterministic executor and applies
  entries strictly in log order, like a blockchain node running each block's
  transactions one after another.
- **Blocks.** The writer loop groups waiting requests into a block, gives each
  entry its position and the block one timestamp (never earlier than the
  previous block's), and appends the whole block with one fsync.
- **Execute ahead, publish after.** The executor may run a block while it is
  still being written. Nothing derived from a block (replies, outcome store,
  snapshots) is released until the block is durable.
- **Write failure stops the engine.** If an append fails, the executor's
  memory may include entries that are not on disk, and retrying an fsync can
  falsely report success. The engine stops; restarting recovers from the
  snapshot and the log.
- **Replies.** A submit waits up to 2 seconds. It returns the outcome, or
  `Accepted` (durable at position N, outcome not published yet), or `Pending`
  (not durable yet). Clients then check by transaction ID, or retry with the
  same ID.
- **Status lookup.** In-flight requests are answered from memory; finished
  ones from the outcome store, which keeps the outcome each ID is bound to.
- **Snapshots.** The executor copies its state between two entries at every
  snapshot interval. A background task saves the copy, with the log's hash at
  that position, once that position is durable.

Rule that follows from execute-ahead: **derived output is only written for
durable positions.** Otherwise a crash could leave an outcome or snapshot
describing an entry the log never kept.

## Balance reads

- **Reads see only durable state.** Balances come from a separate view kept by
  the publisher, never from the executor, whose memory runs ahead of the disk.
- **Each view is complete and never changes.** The publisher applies a durable
  block to a copy and swaps the new view in with one reference write. A reader
  sees a whole block's changes or none of them, so money never appears missing
  mid-transfer. Read several accounts from the same view for a consistent
  picture.
- **Every view carries its position.** "Balances as of position N."
- **Read your own writes.** The new view is swapped in before replies are
  sent, so a client told "succeeded" always sees its transfer.
- The view uses `ImmutableDictionary`, so each new version shares unchanged
  balances with the previous one instead of copying them.

In the distributed version, "durable" becomes "replicated to a quorum".

## Storage

### Input log files

- The log is a folder of **segment files**, each up to 64 MB, named by the
  position of their first entry (`00000000000000000001.seg`). A block never
  spans two segments. Old segments can be archived once a snapshot covers
  them.
- Each block is written and synced as one **sealed unit**:

```
"LBLK" | format version | hash algorithm | entry count | payload length
payload: per entry { length | entry bytes | chain hash }
checksum: SHA-256 of everything above
```

- **Hash chain.** Each entry's chain hash is SHA-256 of the previous entry's
  chain hash plus the entry's exact stored bytes. Every block records which
  hash algorithm it uses, so a future switch (for example to SHA-3) can happen
  at a set position, like a rule upgrade.
- **Damage rule on open.** A power cut can only tear the last block, because
  block N + 1 is never written before block N is durable.
  - A torn block at the very end of the log is cut off, and the engine
    carries on. Nothing in it was ever published.
  - A damaged block with an intact block after it, or damage in an older
    segment, stops the engine with `LogCorruptedException`.
- The hash chain only proves history was not edited if the latest hash also
  lives somewhere an attacker cannot change (other replicas, an auditor).

### Encoding

One binary format for everything stored: fixed-width little-endian numbers,
length-prefixed UTF-8 strings, integer minor units. The same data always
produces the same bytes. Rejection codes are stored as numbers and must never
be renumbered.

### Snapshot files

`<position>.snap` files: "LSNP", a format version, the snapshot in canonical
order, then a SHA-256 checksum. Saved atomically (temp file, sync, rename,
sync folder). A damaged snapshot is skipped in favour of an older one.

### Outcome store

A single SQLite file with full sync on every commit and one transaction per
block. It records how far it has got ("recorded through position P"). A
snapshot ahead of the outcome store is not used, so a lost or deleted outcome
store is rebuilt by replaying the log.

### Syncing to disk

On macOS a plain `fsync` only reaches the drive's own cache, so the engine
uses `F_FULLFSYNC` there (and SQLite's `fullfsync`). New and renamed files
also sync their folder, so the file itself survives a power cut.

## Api

### Endpoints

| Method and path | Purpose |
|---|---|
| `POST /transfers` | Submit a transfer |
| `GET /transfers/{transactionId}` | Check what happened to a transfer |
| `GET /accounts/{account}/balances` | Durable balances, with the position they are as of |
| `GET /health` | Whether the engine is running (no key needed) |

### Amounts

Clients send whole minor units and a currency code:
`{"amountMinor": 5000, "currency": "USD"}`. The server keeps the list of
supported currencies and their decimal places; a currency's decimal places
must never change once used. Amounts above 9,007,199,254,740,991 (2^53 − 1,
the largest whole number JavaScript holds exactly) are refused.

### What each status tells the client

| Status | Meaning | Client should |
|---|---|---|
| 200 | Succeeded (also for a retry of a success, with `replayed: true`) | Carry on |
| 202 | Accepted or pending | Check `GET /transfers/{id}` later, or retry with the same ID |
| 400 | Malformed request, never put in the log | Fix the request |
| 401 / 403 | Missing or wrong key / not allowed on that account | Fix the key or the account |
| 409 | The ID was already used for a different transfer | Use a new ID |
| 422 | Refused by the ledger, for example `InsufficientFunds` | Don't retry the same ID; it gets the same answer |
| 503 | The engine has stopped or is starting | Retry later with the same ID |

### Permission

- Every caller sends an API key in `X-Api-Key`. Configuration stores only the
  key's SHA-256, compared in constant time.
- A client may spend from and view only accounts matching its patterns
  (`shop:*` or an exact name). Only an admin key may move money out of
  `@world`.
- `GET /transfers/{id}` shows postings only to a caller allowed on one of
  their accounts.
- Signed transfers checked by every replica are planned for the replica
  design, where independent checkers make them worthwhile.

### Checks at the door

Before anything is put in the log, the API checks only what the request can
show by itself: required fields, valid IDs and account names, a supported
currency, a positive whole amount under the cap, a creation time, and the
caller's permission. Business rules, such as whether there is enough money,
stay in the executor, which knows the balance at the request's exact position.

## Layering (Clean Architecture)

Dependencies point inward only, enforced by project references.

| Project | Responsibility | Depends on |
|---|---|---|
| `Ledger.Domain` | Money, transactions, ledger state, rule sets, deterministic executor | nothing |
| `Ledger.Application` | The engine pipeline (sequence, execute, publish, recover) and ports: `IInputLog`, `ISnapshotStore`, `IOutcomeStore`, `IClock` | Domain |
| `Ledger.Infrastructure` | Segmented input log files, snapshot files, SQLite outcome store, system clock | Application, Domain |
| `Ledger.Api` | HTTP endpoints, API key permission, door checks, wiring everything together | Application, Infrastructure |

Storage ports describe what the storage is (an append-only log, snapshots),
not generic repositories. The Application layer owns the commit rule even
though the file I/O lives in Infrastructure.

## Decisions made during implementation (to review)

- **World account.** Money enters and leaves through `@world`, the only
  account allowed to go negative under rule set v1. This replaces the old
  `SYSTEM` sender and keeps the conservation invariant.
- **Rejection codes.** Execution rejections are explicit codes (for example
  `InsufficientFunds`, `Expired`, `Conflict`) rather than free text.

## Not yet designed

- Signed transfers verified by every replica (research plan in
  [research.md](research.md))
- An admin endpoint for rule upgrades
- Consensus protocol and leader terms for the input log
- Partitioning by state ownership and cross-partition transactions
- External side effects (payment providers, notifications)
- Log archiving: moving old segments out once a snapshot covers them
- Formal invariants and property-based tests across failures
