# Deterministic Ledger Engine

A transaction ledger built around one guarantee: the same ordered input
always produces the same state, on every replica, after any crash.

The engine is being rebuilt in C# (.NET 10) using Clean Architecture and a
Calvin-style design: requests are ordered in a durable input log first, then
executed deterministically. The earlier Python version is preserved at the
`python-final` tag.

## Status

- [x] Solution structure (Domain, Application, Infrastructure, Api)
- [x] Domain: money, transactions, versioned rules, deterministic executor
- [x] Application: engine pipeline, recovery, snapshots
- [x] Infrastructure: segmented log files, snapshot files, SQLite outcome store
- [ ] Api: HTTP endpoints
- [ ] Distribution: consensus and partitions

## Design

See [docs/architecture.md](docs/architecture.md).

## Build and test

Requires the .NET 10 SDK.

```
dotnet build
dotnet test
```

## Structure

```
src/
  Ledger.Domain/          core model and deterministic executor (no dependencies)
  Ledger.Application/     engine pipeline and storage ports
  Ledger.Infrastructure/  log files, snapshots, SQLite outcome store
  Ledger.Api/             HTTP endpoints
tests/
  Ledger.Domain.Tests/
  Ledger.Application.Tests/
  Ledger.Infrastructure.Tests/
docs/
  architecture.md
```

## Author

Backend-focused engineer building systems with strong guarantees around
correctness and reliability.
