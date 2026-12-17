# AGENTS.md

Guidance for AI coding agents (and humans) working in this repository.

## What this repository is

The C# implementation of the **fiscal-cz** add-on of Eolent (hub [ADR 0030](https://github.com/eolent/eolent/blob/main/docs/adr/0030-fiscal-cz-contact-payments-own-outbox-sidecar-only.md)). It is a sidecar: a service of its own, fed by webhooks. The specification is in the hub, [eolent/eolent](https://github.com/eolent/eolent): `docs/prd/fiscal-cz.md` and the conformance material in `conformance/fiscal-cz/`. When this code and the specification disagree, the specification wins, and the fix is a pull request in one of the two repositories.

## Layout

```
src/Eolent.FiscalCz/Eolent.FiscalCz.Core   kernel-independent core: message, answers, decisions
tests/Eolent.FiscalCz.Core.Tests           tests; Hub/ is the hub's conformance material (scripts/sync-hub.sh), do not edit it by hand
scripts/sync-hub.sh                        copies the hub's material and records its commit in Hub/HUB_REF
```

The module layer projects live at `src/Eolent.FiscalCz/<Project>/`, as the globs of the hub's standards rules expect.

## Rules

1. Warnings are errors. Run `dotnet format` before pushing (the CI job `format` checks it).
2. Target `net10.0`.
3. A new NuGet dependency must be permissive (hub ADR 0005), and its version goes to `Directory.Packages.props` only. Take a version without a known vulnerability: the build fails on one.
4. Sign off every commit (`git commit -s`).
5. Never commit secrets, credentials or personal data. The only private keys here are the hub's freshly generated TEST keys under `Hub/pki`.
6. Money is never a floating-point number: amounts are `decimal` with two places.
7. Keep pull requests small and tied to one plan item.
8. This repository is public. A file, test or commit message names no customer, employer, internal project or private repository, and holds no path of a machine. The addresses, windows and limits in the operator's access documents are deployment configuration and appear in no file here.
9. Before you build a new feature, check the hub's [list of planned commercial add-ons](https://github.com/eolent/eolent/blob/main/docs/free-and-commercial.md#planned-commercial-add-ons). A feature on it is not added to the open-source repositories; tell the person you work for instead.
10. The tests of a requirement of the PRD say so with `[Trait("requirement", "T8")]` once the repository runs the hub's requirements check.

## Standards

ReviewBot holds pull requests here to the rules the hub generates from its ADRs; see [`.reviewbot.yaml`](.reviewbot.yaml).
