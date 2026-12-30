# Research: quantum-safe signed transfers without ledger bloat

Status: question agreed, design in progress. This is the project's main
research goal. A stretch goal (scale-out with hot accounts) is at the end.

## Question

Can a crash-tolerant, deterministic ledger require a quantum-safe signature on
every transfer, checked by every replica, while keeping its permanent log
close to the size of an unsigned ledger, and still let an auditor prove any
past transfer was authorized?

## Why it matters

A signature lets the ledger prove that the account owner, not the operator or
an attacker, authorized a transfer. Classical signatures (ECDSA, Ed25519, RSA)
will not survive a large quantum computer. NIST finalized ML-DSA as FIPS 204 in
2024, and a NIST draft transition plan deprecates quantum-vulnerable
algorithms at 112-bit strength after 2030 and disallows them after 2035.

Quantum-safe signatures are large:

| Scheme | Signature | Public key | Status |
|---|---|---|---|
| ML-DSA-44 | 2,420 B | 1,312 B | Final (FIPS 204) |
| ML-DSA-65 | 3,309 B | 1,952 B | Final (FIPS 204) |
| ML-DSA-87 | 4,627 B | 2,592 B | Final (FIPS 204) |
| FN-DSA-512 (Falcon) | about 666 B | 897 B | Draft (FIPS 206), final expected late 2026 or early 2027 |
| Ed25519, for comparison | 64 B | 32 B | Not quantum-safe |

In this ledger a typical transfer takes about 115 bytes on disk: a 79-byte
entry, its 4-byte length and its 32-byte chain hash (worked out from the codec
layout; to be measured). A signature multiplies that:

| Scheme | Bytes per transfer | Times bigger |
|---|---|---|
| None | 115 | 1 |
| FN-DSA-512 | 781 | 6.8 |
| ML-DSA-44 | 2,535 | 22 |
| ML-DSA-65 | 3,424 | 30 |
| ML-DSA-87 | 4,742 | 41 |

At a steady 1,000 transfers per second (31.5 billion a year) the unsigned log
grows about 3.6 TB a year. ML-DSA-44 signatures add about 76 TB a year per
copy, or about 229 TB across three replicas.

## What others have already done

### Measuring the cost

- Jain (2026) built a single-node blockchain prototype that swaps between
  Dilithium, Falcon and Hawk and measured signing, checking and storage.
- A November 2026 study compared 13 classical, post-quantum and hybrid
  set-ups and projected them onto five public blockchains. Storage, more than
  checking time, came out as the main cost for nodes that check and store the
  ledger.
- A 2026 measurement on Hyperledger Fabric found ML-DSA raised per-peer growth
  from 1.9 TB to 10.6–19.0 TB a year at 10 events per second, mostly because
  of how Fabric stores identities.
- PQFabric (2020) added hybrid classical plus post-quantum signatures to
  Fabric.

These measure the problem. None reduces it in a permissioned, deterministic
ledger.

### Combining many signatures into one (aggregation)

- A 2026 survey covers more than 30 post-quantum multi-party signing and
  aggregation schemes from 2021 to 2026 and finds the work concentrated on
  blockchain validator consensus.
- Aerie (2026) aggregates Falcon signatures with a lattice-based proof system.
  Another 2026 paper aggregates ML-DSA signatures without recursion. Earlier
  LaBRADOR-based work reached about 74 KB for 10,000 Falcon signatures.
- Ethereum's EIP-8288 (draft, June 2026) aggregates a block's signatures into
  one recursive STARK. A 2026 survey notes such proofs are 128–377 KiB, more
  than a beacon block's signature data today: they make post-quantum
  consensus workable, not smaller.

Aggregation is heavy and needs proof-system expertise. It is a possible later
comparison here, not the contribution.

### Moving signatures out of the way

- Bitcoin's SegWit keeps signatures out of the transaction ID but only
  discounts them in block weight. The bytes are still stored.
- A post-quantum blockchain design for smart cities stores the signature data
  in IPFS and keeps a hash pointer in the block.
- Pruning, for example in the Lattice settlement layer that inherits Bitcoin
  Core's pruning, lets a node drop old blocks, but a new node still has to
  download and check the full history.

In a public blockchain nobody trusts anybody, so a newcomer must re-check
history and signatures stay on the critical path forever.

### Keeping evidence valid for decades

An IETF draft on post-quantum evidence records and a 2025 paper on
post-quantum audit evidence show how signed records can stay verifiable as
algorithms age, by re-stamping them under newer algorithms. That helps the
archive here; it is not a competing design.

### Ledgers without client signatures

TigerBeetle, the closest existing design (deterministic, replicated, built for
money), does not check end-user signatures. It trusts the application in
front of it.

## The gap

Here the replicas are run by one operator and are assumed to fail only by
crashing, never by lying. A new replica starts from a snapshot the others
produced. So once every replica has checked a signature, nobody needs it again
to work out balances or to recover. Its only remaining job is evidence:
proving to an auditor later that the owner authorized the transfer.

That makes it safe to move signatures off the replicas' fast disks into an
archive, leaving a hash in the log. No work found so far combines:

1. deterministic (Calvin-style) execution with crash-tolerant consensus,
2. a quantum-safe signature on every transfer, checked by every replica,
3. signatures moved to an archive after checking, bound to the log by hash,
   with audit proofs, and
4. deterministic simulation tests showing that no unsigned transfer is ever
   applied, across crashes and leader changes.

## What this claims, and what it doesn't

- It does not make signature bytes disappear. The archive in D2 holds about
  as many bytes as the signatures in D1. They move off the replicas' disks and
  out of the recovery path, onto storage with its own cost, number of copies
  and retention period. Balance history can be kept forever while signatures
  are kept for the legal audit period.
- What has to be shown: replica disk use, recovery time and catch-up time
  close to D0, with audit evidence intact.
- Threat model: replicas crash but don't lie. Clients and the network may be
  malicious (forged or altered transfers). The archive is untrusted storage:
  the hashes in the log detect any altered signature, and loss is handled by
  keeping copies.

## Designs compared

| Design | Like | Signatures |
|---|---|---|
| D0 | TigerBeetle | None. The ledger trusts the application. Lower bound for size and cost. |
| D1 | Blockchain | Stored in the log with each transfer, forever, on every replica. |
| D2 | This work | Checked by every replica, then moved to an archive; the log keeps a hash commitment. |

All three run on the same engine, codec and consensus, so any difference
comes only from how signatures are handled.

## Hypotheses

1. **D1 is much bigger.** Storing ML-DSA-44 signatures in the log makes it
   about 20 times bigger than D0 (estimate above: 22 times).
2. **D2 stays small.** The log on each replica stays within 30% of D0 with
   one hash per transfer, or within a few percent with one root per block.
3. **Checking doesn't slow the executor.** Signatures are checked in
   parallel before the single executor, so they cost CPU cores, not executor
   throughput: with enough checking threads, D1 and D2 stay within 10% of D0's
   throughput.
4. **Safety holds under failure.** Under simulated crashes, torn writes,
   leader changes and archive damage, no replica applies a transfer without a
   valid signature, all replicas agree, and every archived signature matches
   its commitment in the log, or the damage is detected.

## Measurements

- Bytes per transfer on a replica's disk, and in the archive
- Projected growth per year at 100, 1,000 and 10,000 transfers per second
- Throughput, and commit time (median and 99th percentile)
- CPU time per signature check: ML-DSA-44 and ML-DSA-65, FN-DSA-512 once final
- Time and bytes for a new replica to catch up
- Audit proof size and checking time, for one transfer and for a range
- Simulation runs: seeds, faults injected, invariant violations (must be zero)

Workloads come from a seeded generator, with accounts chosen evenly and with a
skewed (Zipf) spread. The skewed one also feeds the stretch goal. Results are
reported on Apple Silicon (macOS) and on Linux.

## Implementation choices

- **ML-DSA-44 first**, because it is a final standard. ML-DSA-65 as a
  sensitivity check. FN-DSA-512 is added once FIPS 206 is final.
- **One pinned verifier.** Every replica must accept and reject exactly the
  same signatures, or the replicas drift apart. The verifier is BouncyCastle
  for C# (managed code, supports FIPS 204), and its version is part of the
  versioned rule set. .NET 10's built-in `MLDsa` depends on the operating
  system's crypto library, so at most it serves as a cross-check in tests.
- **Signatures never feed the transaction ID**, as with SegWit, so archiving a
  signature can't change a transfer's identity.

## Open design questions (to decide together)

1. Where a signature is checked: before the entry enters the log (at the door,
   and again by each follower before accepting the entry), or inside the
   executor with a new rejection code. This decides whether replay ever needs
   the archive.
2. Which key a signature is checked against when keys are registered, rotated
   or revoked through the log, so every replica gets the same answer.
3. What the log commits to: a hash per transfer (simple, 32 bytes each) or
   one root per block (smaller log, slightly bigger audit proofs).
4. When signatures move: straight after checking, or once a snapshot covers
   them.
5. Where the archive lives, how many copies it keeps, and for how long.
6. Exactly what is signed: the canonical transfer bytes, plus a context string
   naming the ledger so a signature can't be replayed on another ledger.

## Order of work

1. Raft with deterministic simulation testing: three fixed nodes, no
   membership changes, per-block outcome fingerprints.
2. Signed transfers: key registration through the log and the pinned
   verifier. D1 first, as the simplest signed design.
3. Archive, log commitments and audit proofs (D2).
4. Benchmarks and simulation campaigns for D0, D1 and D2.
5. Write-up.

## Stretch goal: scale-out with hot accounts

TigerBeetle scales up on one cluster, and partitioned ledgers slow down when
many transfers hit the same few accounts. After the main research, test
whether partitioning by account, combined with deterministic ordering, copes
with hot accounts. Not designed yet.

## References

Standards and status

- NIST, FIPS 204, Module-Lattice-Based Digital Signature Standard: https://doi.org/10.6028/NIST.FIPS.204
- NIST, FIPS 206 (FN-DSA) status update, 2025: https://csrc.nist.gov/csrc/media/presentations/2025/fips-206-fn-dsa-%28falcon%29/images-media/fips_206-perlner_2.1.pdf
- Encryption Consulting, FN-DSA status and sizes: https://www.encryptionconsulting.com/fn-dsa-compact-post-quantum-signatures/
- IETF, FN-DSA in X.509 certificates (key sizes): https://datatracker.ietf.org/doc/html/draft-turner-lamps-fn-dsa-certificates-00

Measuring the cost

- Jain, Performance Analysis of Quantum-Secure Digital Signature Algorithms in Blockchain, 2026: https://arxiv.org/html/2601.17785v1
- Evaluating Post-Quantum and Hybrid Signatures for Blockchains: Performance, Storage and Ledger Growth, 2026: https://arxiv.org/pdf/2611.34229
- ML-DSA on Hyperledger Fabric, ledger storage measurement, 2026: https://www.preprints.org/manuscript/202611.0133
- Holcomb et al., PQFabric, 2020: https://arxiv.org/abs/2010.06571

Aggregation

- Kumar, SoK: The Landscape of Post-Quantum Multi-Party Signature Aggregation, 2026: https://eprint.iacr.org/2026/2222
- Centelles, Dao, Badakhshan, Thaler, Aerie: Efficient Aggregation of Falcon Signatures, 2026: https://eprint.iacr.org/2026/2501
- Zhang and Zhang, Aggregating ML-DSA Signatures Without Recursion, 2026: https://eprint.iacr.org/2026/2936
- Nevado, Kim, Stopar, Lattice-based signature aggregation: https://ethresear.ch/t/lattice-based-signature-aggregation/22282
- Buterin, Coratger, EIP-8288: In-mempool signature and proof aggregation (draft), 2026: https://eips.ethereum.org/EIPS/eip-8288
- From Aggregate Signatures to Aggregate Proofs: A Survey of Ethereum's Post-Quantum Consensus, 2026: https://hackmd.io/@goatresearch/H1G2tOCwGx

Moving signatures out of the way

- The Cost of Quantum Resistance: A Hash-Based Commit-Reveal Alternative (SegWit accounting), 2026: https://arxiv.org/pdf/2605.06853
- On the Construction of a Post-Quantum Blockchain for Smart City: https://arxiv.org/pdf/2012.15799
- Lattice: A Post-Quantum Settlement Layer (pruning), 2026: https://arxiv.org/pdf/2603.07947

Long-term evidence

- IETF, PQC Evidence Records (draft): https://www.ietf.org/archive/id/draft-alhemeiri-wathiqa-pqc-ers-02.html
- Kao, Post-Quantum-Resilient Audit Evidence for Long-Lived Regulated Systems, 2025: https://arxiv.org/html/2512.00110

Tools and related systems

- Bouncy Castle specifications (ML-DSA in C#): https://www.bouncycastle.org/specifications.html
- .NET `MLDsa` class: https://learn.microsoft.com/dotnet/api/system.security.cryptography.mldsa
- TigerBeetle: https://tigerbeetle.com
