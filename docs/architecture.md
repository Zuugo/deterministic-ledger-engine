# Deterministic Ledger Engine: Architecture

This document is the specification for the engine's single-partition core
and its replication (see [Replication](#replication)). Partitions and
cross-partition transactions are listed under
[Not yet designed](#not-yet-designed).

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

With replication, "durable" means committed: durable on a majority of
replicas (see [Replication](#replication)).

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

With replication, "durable" becomes "committed" (see
[Replication](#replication)).

## Storage

### Input log files

- The log is a folder of **segment files**, each up to 64 MB, named by the
  position of their first entry (`00000000000000000001.seg`). A block never
  spans two segments. Old segments can be archived once a snapshot covers
  them.
- Each block is written and synced as one **sealed unit**:

```
"LBLK" | format version | hash algorithm | term | entry count | payload length
payload: per entry { length | entry bytes | chain hash }
checksum: SHA-256 of everything above
```

- **Terms.** Every block holds the Raft term it was written in, and a block
  never mixes terms. Terms never go down along the log. Term 0 means written
  by a single replica without replication. Blocks in format 1, written before
  terms existed, have no term field and are read as term 0, so older logs
  still open with the same entries and chain hashes.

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
  - A block in a format this build does not know also stops it. It is never
    mistaken for a torn write and cut off.
- **Cutting the tail.** Raft sometimes has a follower remove uncommitted
  entries from the end of its log. A sealed block cannot be changed, only kept
  or thrown away whole, so a cut that falls inside a block needs a new block
  for the entries before it. The steps are ordered so that a power cut at any
  moment leaves the start of the old log with every entry before the cut:
  1. Delete whole segments that start at or after the cut, newest first.
  2. Write a new copy of the segment holding the cut: its whole blocks before
     the cut, plus a new block with the entries of the cut block that stay.
  3. Sync the copy, rename it over the old segment in one step, sync the
     folder. A copy left behind by a crash before the rename is deleted on open.

  A test acts out a crash after every one of these steps. Cuts are rare (only
  after a leader change), so rewriting one segment of up to 64 MB is fine.
- The hash chain only proves history was not edited if the latest hash also
  lives somewhere an attacker cannot change (other replicas, an auditor).

### Vote file

One small file per replica, `vote`: "LVOT", a format version, the current
term, whom the replica voted for in it (if anyone), then a SHA-256 checksum.
Saved atomically like a snapshot, before any message that depends on it is
sent. A damaged file, or one in an unknown format, stops the replica from
starting: guessing "no vote" could let it vote twice in a term. The store also
refuses to move the term backwards or to change a vote within a term.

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

## Replication

Three replicas keep the same input log with Raft, and each one runs it. The
cluster keeps working while any one replica is down.

### Shape

- **Three replicas** (2f + 1 with f = 1) on separate machines, power and
  buildings. Membership is fixed at three; membership changes are not designed.
- **One log.** The input log is Raft's log: a Raft entry number is a log
  position. Each block stores its term, and a block never mixes terms.
- **Replicate inputs, execute everywhere.** Every replica runs every committed
  entry. Each block's outcomes feed a SHA-256 outcome fingerprint chain that
  replicas compare; a replica whose fingerprint differs halts.
- **Our own Raft**, tested by deterministic simulation from the start (see
  [Testing replication](#testing-replication)).

### Committing and executing

- An entry is **committed** once it is durable on a majority (2 of 3). A leader
  counts copies only for entries from its own term; earlier entries become
  committed together with them.
- A new leader immediately writes a **new-term entry**, so earlier entries
  commit without waiting for client traffic. The executor skips it.
- A replica **executes only committed entries**, so nothing it computes is ever
  undone. The outcome store, snapshots and the balance view only see committed
  positions, the same rule as before with "durable" replaced by "committed".
- Replies wait for commit and execution, with the same reply timeout
  (Accepted or Pending after 2 s).
- On restart a replica replays its own log only up to the last position it
  knows was committed (the outcome store's high-water mark). Later entries wait
  for the leader.

### The log under Raft

- A follower may cut the tail of its log when the leader's log differs there.
  Only uncommitted entries can be cut; a request to cut a committed entry is a
  bug, and the replica halts.
- A leader never cuts or rewrites its own log.

### Sending entries to followers

- **One batch on its way per follower.** A batch holds up to 1,000 entries. The
  next batch goes when the follower answers. A batch with no answer for a full
  election timeout is treated as lost and sent again. Heartbeats still go out
  on time, empty while a batch is on its way.
- A follower that falls behind therefore catches up at one batch per round
  trip: about two million entries a second at 1,000 entries per batch and a
  0.5 ms round trip. Sending several batches at once (pipelining) is a later
  optimization if it is ever needed.
- **Busy leader.** When the leader's log is more than 10,000 entries ahead of
  what is committed, it turns proposals away until followers catch up, and
  clients get 503. This bounds memory and reply times when followers are slow.

### Votes

- Each replica keeps a **vote file** with its current term and whom it voted
  for in that term. It is saved whenever either changes, and **before** any
  message that depends on it is sent.
- It is written like a snapshot: temp file, fsync, rename, fsync directory.
- If saving fails, the replica stops rather than sending the vote anyway.

### Elections

- **Pre-Vote:** before raising its term, a replica asks whether the others would
  vote for it. A replica says yes only if it has not heard from a leader for a
  full election timeout and the asker's log is at least as up to date. A
  replica cut off from the network therefore never raises its term, and
  rejoins without forcing an election.
- **CheckQuorum:** a leader that has not heard from a majority for a full
  election timeout steps down.
- A replica that has heard from a live leader recently ignores vote requests
  with a higher term.

### Time

- The leader stamps each block with the **larger of its own clock and the last
  timestamp in the log**, so log time never goes backwards across leader
  changes.
- **Clock checks.** Heartbeats and replies carry clock readings, so each replica
  estimates its offset from the others. A replica more than the maximum offset
  (default 500 ms) away from the majority will not stand for election, steps
  down if it leads, and raises an alarm. Followers do not vote for such a
  candidate.
- **Per-block check.** A follower does not accept a block stamped more than the
  maximum offset ahead of its own clock. To Raft this looks like a lost
  message; the block cannot commit and the leader steps down.
- Raft's safety never depends on clocks. These checks protect the ledger's time
  rules (the ID window and `CreatedInFuture`).
- **Known limit:** two wrong clocks outvote one good one. Each machine should
  use a different time source.

### Catching up

- When a follower needs entries the leader no longer keeps, the leader sends
  its latest snapshot in checksummed chunks, then the blocks after it. The
  follower writes the snapshot atomically and its log restarts after N.
- Snapshots gain two fields: the **term of block N**, needed to check that
  block N + 1 follows on, and the **outcome fingerprint at N**, so the
  fingerprint chain continues.
- **Outcome backfill.** A replica that caught up from a snapshot copies older
  outcomes from another replica in the background, oldest first, in batches
  that each move a low-water mark. Until it finishes, a status lookup for an
  unknown transaction ID returns 503 ("try another replica"), never "not found".

### Writes and reads

- Clients may send writes to any replica. A follower runs the checks at the
  door, forwards the request to the leader and passes the reply back.
- If the leader changes while a request is being forwarded, the follower
  returns 202 Pending with the transaction ID; the client checks the status or
  retries with the same ID.
- With no leader, the follower waits up to the reply timeout, then returns 503.
- Reads go to any replica with a `minPosition`; the replica waits about 1 s to
  reach it, else returns 503.

### Testing replication

- **The Raft core is a pure state machine** (`Ledger.Consensus`). It takes
  events (a tick, a message, a proposal) and returns actions (save the vote,
  write to the log, send a message, entries committed, role changed). It never
  uses threads, I/O or the clock, and its randomness comes from a seeded
  generator passed in.
- **Driver contract:** perform the actions in order, and make every save
  durable before performing any later action.
- **The simulator** (`tests/Ledger.Simulation`) runs all replicas on one thread.
  A single seed controls the network (delay, loss, duplication, reordering,
  partitions including one-way ones), the disk (crashes in the middle of a
  write), clock speed differences, crashes and restarts. The same seed always
  gives the same run.
- It checks Raft's safety properties throughout the run: at most one leader
  per term, matching logs, leaders holding every committed entry, and every
  replica applying the same entry at each position. It also checks that a
  replica's memory matches its disk after every step, and that a leader never
  cuts its own log.
- **Recovery check.** After the faults stop, clients keep writing for 2 s, then
  stop. By the end there must be one leader, everything it holds must be
  committed, and every replica must have applied it.
- **Timing rule.** Raft can only elect a leader when a round trip fits inside the
  election timeout, so the simulator refuses settings that break this. Its
  profiles keep the shortest timeout at one and a half of the longest round
  trips.
- **Two profiles.** `ForSeed` picks the fault rates from the seed, so a sweep
  covers calm runs, stormy runs and everything between. `Stormy` has two
  crashes a second, 30% of them in the middle of a save, restarts within
  milliseconds, a network cut every second and batches of 1 to 3 entries.
- **Injected bugs.** Tests switch on three deliberate bugs and check that the
  simulator catches each one for the right reason: voting without checking the
  candidate's log (a new leader is missing committed entries), committing an
  old-term entry by counting copies (the same), and sending a vote before
  saving it (two leaders in one term).
- **Running more seeds:** `SIM_SEEDS=3000 SIM_FIRST_SEED=1 dotnet test
  tests/Ledger.Consensus.Tests`. To study one seed, replay it with a log:
  `new Simulator(SimulationOptions.ForSeed(seed), Console.WriteLine).Run()`.

### What the simulator found while the core was built

- A leader answered every reply by sending again, even with a batch still on
  its way, and every heartbeat started another chain. One run sent 1.87
  million messages instead of about 7,000. Fixed by keeping one batch on its
  way per follower.
- Correct Raft "failed" stormy runs whose election timeout was shorter than a
  round trip, which is Raft's timing rule. The rule is now enforced.
- With one-entry batches over slow links, a lagging follower could not catch
  up while clients kept writing: the one-batch-per-round-trip limit above.

### Build status

- **Built:** the Raft core and the simulator (12,000 simulated runs pass every
  check); terms in log blocks, safe cuts of the log's tail and the vote file
  in storage.
- **Not built yet:** the engine running on the commit position; the network
  between replicas; forwarding; clock checks; catch-up from snapshots and
  outcome backfill.

## Layering (Clean Architecture)

Dependencies point inward only, enforced by project references.

| Project | Responsibility | Depends on |
|---|---|---|
| `Ledger.Domain` | Money, transactions, ledger state, rule sets, deterministic executor | nothing |
| `Ledger.Consensus` | Raft as a pure state machine: elections, log replication, commit rule | nothing |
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
- Partitioning by state ownership and cross-partition transactions
- External side effects (payment providers, notifications)
- Log archiving: moving old segments out once a snapshot covers them
- Formal invariants and property-based tests across failures
