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
- [x] Api: HTTP endpoints, API keys, door checks
- [ ] Distribution: consensus and partitions

## Design

See [docs/architecture.md](docs/architecture.md).

## Research

The research question, quantum-safe signed transfers without ledger bloat,
is in [docs/research.md](docs/research.md).

## Build and test

Requires the .NET 10 SDK.

```
dotnet build
dotnet test
```

## Run the API

```
ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/Ledger.Api
```

Development configuration has two keys, for local use only:
`dev-admin-key` (admin) and `dev-shop-key` (may use `shop:*` accounts).
Data is stored in `src/Ledger.Api/data/`.

```
curl -H "X-Api-Key: dev-admin-key" -H "Content-Type: application/json" \
  -d '{"transactionId":"mint-1","from":"@world","to":"shop:alice","amountMinor":5000,"currency":"USD","createdAtMs":'$(date +%s000)'}' \
  http://localhost:5000/transfers

curl -H "X-Api-Key: dev-shop-key" http://localhost:5000/accounts/shop:alice/balances
```

Use the port printed when the app starts.

## Structure

```
src/
  Ledger.Domain/          core model and deterministic executor (no dependencies)
  Ledger.Application/     engine pipeline and storage ports
  Ledger.Infrastructure/  log files, snapshots, SQLite outcome store
  Ledger.Api/             HTTP endpoints, API keys, wiring
tests/
  Ledger.Domain.Tests/
  Ledger.Application.Tests/
  Ledger.Infrastructure.Tests/
  Ledger.Api.Tests/
docs/
  architecture.md         design and decisions
  research.md             research question and plan
```

## Author

Backend-focused engineer building systems with strong guarantees around
correctness and reliability.
