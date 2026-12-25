# AGENTS.md

Guidance for AI coding agents (and humans) working in this repository.

## What this repository is

The C# implementation of the **fiscal-cz** add-on of Eolent (hub [ADR 0030](https://github.com/eolent/eolent/blob/main/docs/adr/0030-fiscal-cz-contact-payments-own-outbox-sidecar-only.md)). It is a sidecar: a service of its own, fed by webhooks. The specification is in the hub, [eolent/eolent](https://github.com/eolent/eolent): `docs/prd/fiscal-cz.md` and the conformance material in `conformance/fiscal-cz/`. When this code and the specification disagree, the specification wins, and the fix is a pull request in one of the two repositories.

## Layout

```
src/Eolent.FiscalCz/Eolent.FiscalCz.Core   kernel-independent core: message, answers, decisions
tests/Eolent.FiscalCz.Core.Tests           tests; Hub/ is the hub's conformance material (scripts/sync-hub.sh), do not edit it by hand
openapi/fiscal-cz.v1.json                  the golden OpenAPI description of the module's API; eolent-fiscal-cz-react generates its types from it. Rewrite it with EOLENT_UPDATE_OPENAPI=1 (OpenApiTests), check the diff, commit
scripts/sync-hub.sh                        copies the hub's material and records its commit in Hub/HUB_REF
```

The module layer projects live at `src/Eolent.FiscalCz/<Project>/`, as the globs of the hub's standards rules expect.

## The module on the kernel (E5)

The module is the five layer projects and the package `Eolent.FiscalCz`, built on the released `Eolent.Kernel*` packages; the kernel-independent rules stay in `Eolent.FiscalCz.Core`.

- `Domain`: `Taxpayer`, `RegisteredSale` (the sale outbox) and `SaleAttempt` (the signed request and the answer of each attempt, O4).
- `Application`: the stores and `SaleIntakeService`, the one place the webhook and the reconciliation job turn a payment record into a stored sale (F1 to F7, O1 to O3).
- `Infrastructure`: `FiscalCzModel` (the tables and the indexes that enforce O2, O3, F1, F6 and T1) and the EF stores.
- `Contracts`: the events the module publishes.
- `Api`: `FiscalCzModule`, the manifest `module.json` (an embedded resource) and the endpoint groups.

Things worth knowing:

- The six values that identify a sale are unique per tenant and environment in the database (`ux_fiscalcz_sale_six_values`), a payment id creates at most one sale (`ux_fiscalcz_sale_payment`), and the counter `n` of an invoice is unique (`ux_fiscalcz_sale_invoice_counter`), so two events of one invoice that read the same count cannot both be saved. The loser of that race gets a unique violation and the caller repeats.
- `dat_trzby` is stored as a UTC instant, because PostgreSQL keeps no offset; `SaleDerivation.SoldAt` writes it in Europe/Prague with its offset when the message is built.
- A record the rules reject (F5 without a CZK accounting amount, F6 number) is kept as a `rejected` sale with its reason and no six values; it holds nulls in the unique indexes, so it neither counts for the invoice's counter nor blocks anything.
- `SaleSender` sends (E5 sender slice): it claims a due sale and saves the claim and a new `SaleAttempt` first, calls the authority through `ISaleTransport` outside any transaction, then settles the sale with the Core's `SaleOutbox` rules and publishes the event in the same commit. Two senders race on the row's version: the loser does nothing (T7). A fault of the transport is a transient failure and its text is only the kind of the exception. `EetSaleTransport` is the real `ISaleTransport` (settings slice): it opens the taxpayer's certificate and sends through the client of the taxpayer's environment; a certificate or an environment that is not set up makes the sale wait (transient, with a problem code), never reject.
- The jobs are `FiscalCz.Sales.Send` (no schedule) and `FiscalCz.Sales.CheckOverdue` (every 15 minutes). The jobs contract has no sub-minute schedule, so `SaleSweepService` starts the send job every 15 seconds (T6); `SaleSenderOptions` (`FiscalCz:Sender`) holds the sweep interval and the most sales per run (T11).
- The settings slice: `Taxpayer` holds the certificate and its password as secrets of the record (ADR 0026): `CertificateProtected` and `CertificatePasswordProtected` are protected with the kernel's `RecordSecret` under a purpose that names module, entity, property and the taxpayer's id (`FiscalCzSecretColumns`, registered for re-encryption in `FiscalCzModule`), are listed in the manifest's `sensitiveProperties`, and are never returned, evented or logged. `TaxpayerCertificates` is the only code that reads them. A new or cleared certificate switches the taxpayer off; `EnableAsync` checks that the certificate is valid and its common name is the EIC. `TaxpayerSettingsService` also keeps registration units and points of sale (C2; a unit number that breaks the soft rule is saved with a warning). `CertificateExpiryService` and the daily job `FiscalCz.Certificates.CheckExpiry` publish `fiscal-cz.certificate.expiring` at 30 and 7 days from the public expiry date alone (C4).
- The authority's address, the roots and intermediates its answers must chain to, and the subject of its signer are deployment configuration, `FiscalCz:Authority:Playground` and `FiscalCz:Authority:Production` (`AuthorityOptions`); none is a constant of this code.
- The webhook slice: `POST /webhooks/fiscal-cz/{tenant}/payments` (`PaymentsWebhook`) is the kernel's incoming-webhook helper (Standard Webhooks, the tenant from the address, the signing secret in the tenant's secret setting `FiscalCz.Payments.WebhookSecret`, one effect per event id). The handler turns the three `payments.payment.*` event types into stored sales through `SaleIntakeService`, ignores other types, answers `422` to a body that is not a payment record, and starts the send job after a sale is stored; that start is best effort, and the call to the authority is made by the job, never in the handler (ADR 0030). The segment of the address is the tenant's id; a tenant that never set the secret cannot be verified.
- The reconciliation slice (I2): `ReconciliationService` lists the last 72 hours (`FiscalCz:Reconciliation:Window`) of every enabled taxpayer's seller through `IPaymentsSource`, orders the records by time, handles an original before the refunds and reversals that point at it (fetching one before the window by id), and creates the sales through the same `SaleIntakeService` as the webhook, so a record that has a sale creates nothing. The job `FiscalCz.Payments.Reconcile` runs hourly and `ReconcileOnStartService` starts it once after start-up. `PaymentsApiClient` is the kernel's outgoing client (`AddEolentHttpClient`): its base address and its bearer token are the tenant's settings `FiscalCz.Payments.BaseAddress` and the secret setting `FiscalCz.Payments.ApiToken`, and it maps the listing's `id` to the `paymentId` the Core reads. The Payments API's items are not guessed: a record that cannot be read is left out.
- The sales API slice (A1 to A3), under `/api/v1/fiscal-cz/sales` (`SalesApi`): list (cursor, `filter[taxpayerId]`, `filter[state]`, a range of `filter[createdAt]`, newest first) and read with the attempts; `POST .../{id}/resend` (`SaleCommandService.ResendAsync`: rejected with its six values goes back to `pending`; 409 if not rejected, 422 if it was rejected before it had its values); `POST /sales` registers directly with `Idempotency-Key` kept by the module itself (`RequestHash` and `IdempotencyKey` on the sale, same key and body returns the first sale, another body is `422 Eolent.IdempotencyKeyReuse`), answers `202`, and `?wait=<seconds, at most 10>` polls the stored sale until the sender settles it. The handlers store the sale and start the send job; the authority is called only by the job. The manifest's `operations` are generated from the endpoints: run the tests with `EOLENT_UPDATE_MANIFESTS=1`, build, and run them again. The error codes have messages in `i18n/en.json` and `i18n/cs.json`, which the manifest's `localization` names.
- The settings API slice (A4), under `/api/v1/fiscal-cz/taxpayers`, `/units` and `/points-of-sale` (`SettingsApi`, all `FiscalCz.Settings.Manage`): list (oldest first, `filter[sellerId|taxpayerId|unitId]`, paged in memory because the sets are small), read, create, PATCH. A taxpayer PATCH changes `authorisingEic`, `multiTaxpayer`, `responseTimeLimitSeconds`, `defaultUnit`, `defaultPointOfSale` and `enabled`; the seller, EIC and environment never change, a unit's number and a point's code never change (sales carry them). The certificate is set with `PUT .../certificate` (Base64 PKCS#12 and password, write-only) and removed with `DELETE`; the responses only say `certificateIsSet`, when, and the expiry. `POST .../test` and enabling both send a verification-mode message (`AttemptSender.VerifyAsync`, `IConnectionProbe`, `overeni=true`, zero amount, `TEST/1`), which registers nothing; enabling is refused unless it passes. Refusals are `FiscalCz.Settings.Invalid` (400, the item names the field, the `reason` argument says why) and `FiscalCz.Settings.Conflict` (409).
- The playground run (E6) is described in [docs/playground-run.md](docs/playground-run.md): which values it needs (all deployment configuration, none in this repository because the access document is TLP:AMBER), how it was run, and what it showed.
- The data contract (`tests/Eolent.FiscalCz.Tests/DatabaseTests.cs`) runs on PostgreSQL and SQL Server through the kernel's test packages (Docker); the traits `Category=Database` and `Database=<name>` select it, and the CI job `data` runs it.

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
