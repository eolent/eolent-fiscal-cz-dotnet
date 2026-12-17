# eolent-fiscal-cz-dotnet

The .NET implementation of the **fiscal-cz** add-on of Eolent: it reports the contact payments of a Czech taxpayer to the tax authority (EET 2.0). The specification is the hub's [PRD](https://github.com/eolent/eolent/blob/main/docs/prd/fiscal-cz.md) and [ADR 0030](https://github.com/eolent/eolent/blob/main/docs/adr/0030-fiscal-cz-contact-payments-own-outbox-sidecar-only.md); the conformance material it must pass is the hub's [`conformance/fiscal-cz`](https://github.com/eolent/eolent/tree/main/conformance/fiscal-cz).

## What is here

| Project | What it holds |
|---|---|
| `src/Eolent.FiscalCz/Eolent.FiscalCz.Core` | The part that needs no kernel or database: the signed message (WS-Security, XML Signature of the body, Exclusive C14N, RSA-SHA256), the answer and its checks (the authority's signature and chain, the taxpayer's certificate), and the decision on an answer (PRD T2, T3, T8, T9). |
| `tests/Eolent.FiscalCz.Core.Tests` | Tests against the hub's vectors, copied into `Hub/` by `scripts/sync-hub.sh` at the commit in `Hub/HUB_REF`; `scripts/check-hub-drift.sh` (CI job `hub drift`) fails when the copy was edited and warns, or fails nightly, when the hub has moved on. The client tests run the hub's own fake authority, a Node program: Node 20 or later must be installed. |

The core also holds the sale outbox rules (T1 to T3, T7, T10), the local checks (T5, F6's number) and the HTTP client with its response-time limit and connection lifetime (T4); every address and limit comes from the settings.

Not built yet: the sale derivation (F1 to F7), reconciliation (I2), the persistence, the webhook and the host (step E5 of the plan).

The keys under `tests/Eolent.FiscalCz.Core.Tests/Hub/pki` are **freshly generated test keys** that protect nothing; they come from the hub and are never used for anything real.

## Build and test

```bash
dotnet test
```

See [`AGENTS.md`](AGENTS.md) for the rules of this repository.
