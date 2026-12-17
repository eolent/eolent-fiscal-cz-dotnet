# Conformance material for `fiscal-cz`

The shared test material that every implementation of the [fiscal-cz add-on](../../docs/prd/fiscal-cz.md) (the .NET sidecar, later the Kotlin one) must pass: [ADR 0030](../../docs/adr/0030-fiscal-cz-contact-payments-own-outbox-sidecar-only.md), section 11 of the PRD. Unlike the other folders of `conformance/` it is not a black-box HTTP suite against a deployment: the add-on is a sidecar that calls a tax authority, so the material is **data that each stack's tests load** plus a small **fake authority** to run its client against. Nothing here is code to copy into a sidecar.

Everything is checked in this repository by [`selfcheck.test.mjs`](selfcheck.test.mjs) (part of `npm run validate`, so CI runs it): it recomputes every digest and signature, replays every scenario through a reference model, validates every sample event against the hub's schemas and runs the fake authority. A vector that has drifted fails the check.

## What is here

| Path | What it is | PRD |
|---|---|---|
| [`vectors/signature.json`](vectors/signature.json) | Fixed sales (the six values, `uuid_zpravy`, `dat_odesl`, `prvni_zaslani`), each with the canonical `soap:Body`, its SHA-256 digest, the canonical `SignedInfo`, the RSA-SHA256 signature value and the whole signed envelope; and a non-canonical spelling of the first body that must give the same bytes | T1, signature |
| [`vectors/authority-answers.json`](vectors/authority-answers.json) | The scripted answers of the fake authority: acknowledgement, a POK ending in `-ff`, the test mark, warnings, errors `0`, `-1`, `2`, `3`, `4`, `6`, `7`, `8`, HTTP 500 and 503, a timeout, no answer, a wrong `uuid_zpravy`, and acknowledgements signed by a signer that must not be trusted. Each has the `class` a sidecar makes of it | T2, T3, T8 |
| [`vectors/answer-rules.json`](vectors/answer-rules.json) | The table of T9: which answer counts in `production` and in the `playground`, in operational and in verification mode | T9 |
| [`vectors/retry-scenarios.json`](vectors/retry-scenarios.json) | Scenarios driven by a fake clock: backoff, no fixed end, final errors, resend, crashed claim, wrong address, overdue marks, late, drain rate, each with what must be true | T1 to T3, T7, T9 to T11 |
| [`fixtures/sale-derivation.json`](fixtures/sale-derivation.json) | Sample `payments.payment.*` event data (valid against [`modules/events/`](../../modules/events/)) with the sale each creates, or none, or a rejection | F1 to F7 |
| [`fixtures/payments-listing.json`](fixtures/payments-listing.json) | A scripted listing of the Payments API for the last 72 hours (payments, refunds, reversals, pages, a refund before its original, an original before the window) with the sales reconciliation must create | I2, O2 |
| [`fake-authority/server.mjs`](fake-authority/server.mjs) | The fake authority: a scripted answer server that signs acknowledgements with the test key and records every request | T2, T3, T8, T9 |
| [`pki/`](pki/README.md) | **Test-only** keys and certificates: the signer of the requests, a test CA chain for the acknowledgement, and negative cases | T5, T8 |
| [`lib/`](lib), [`tools/`](tools) | The reference code the self-check uses (exclusive C14N, message builder, signer, answer reader, outbox model, sale derivation) and the generator of the signature vectors | |

## What an implementation must do with it

1. **Signature (E4).** Build the `soap:Body` of each vector from its six values and header, canonicalize it with Exclusive C14N, and get `canonicalBody` and `digestValue` byte for byte. Sign the canonical `SignedInfo` with the test key `pki/taxpayer.key.pem` and get `signatureValue` (RSA PKCS#1 v1.5 with SHA-256 is deterministic, so every stack gets the same bytes). Also read `nonCanonicalInput`: the body as written there must canonicalize to the same bytes as the first vector.
2. **Fake authority.** Start it (`npm run conformance:fiscal-cz-authority`, or `createFakeAuthority` from the module), point the client at it, script the answers with `PUT /_control/script` and read what was sent with `GET /_control/requests` (the control interface is described at the top of the server). Check the client's behaviour for every answer of `authority-answers.json` against its `class`. The server's only clock is its wall clock, used for `receivedAt` and the date of the answer header, `dat_prij` or `dat_odmit` (`createFakeAuthority` takes a `now` function to fix it); the client's timeout must be shorter than `--timeout-delay-ms` for the `timeout` answer.
3. **Retry and state rules.** For each scenario of `retry-scenarios.json` run the sidecar's scheduler on a fake clock, with the authority answering each attempt with the next entry of `authority`, and compare what the scenario's `expect` says: attempts (`prvni_zaslani`, a new `uuid_zpravy`, the same six values, the wait before it), states at moments, published events, final state. The file's `$comment` defines the time axis and the tolerance. [`lib/outbox-model.mjs`](lib/outbox-model.mjs) is an executable reading of the scenarios, not a design to copy.
4. **Answer checks.** Apply `answer-rules.json`; check the signature of an acknowledgement with a chain and subject you configure (the test chain in `pki/`: trusted roots `test-root`, intermediate `test-intermediate`, subject `EOLENT TEST ONLY Authority Signer`), and refuse the signers of the negative cases.
5. **Input.** Run each case of `sale-derivation.json` through the sidecar's domain code and compare the six values; run the listing through the reconciliation job against a Payments API stub that serves it, and compare `expectCreatedInOrder`, then run it again and expect nothing new.

## Decisions the vectors fix (to confirm in the PRD)

- An answer that is not an acknowledgement **of this attempt** (a wrong `uuid_zpravy`, a signature or subject that does not verify) is treated as no answer: a transient failure, the sale goes to `retryWait`. It is never an acknowledgement and never a final rejection. PRD T8 says so.
- The waits of T2 run from the moment the previous attempt ended (its answer, or the client's limit for a timeout or no answer) and conform within 20 percent either way, which is the jitter the PRD leaves open.
- A sale whose sender crashed after sending is claimable again at the end of its claim and its next attempt is a repeat (`prvni_zaslani` false), because the first one may have reached the authority.
- `fiscal-cz.sale.overdue` is published once for each of the 12-hour and the 40-hour mark, for a rejected sale too, within the 15 minutes of the job, and measured from `dat_trzby`.

## What is real-world, and still to verify

The vectors and the fake authority are built from the hub's record of the public interface description and from nothing else. Of the four points below, the first is checked and the other three are **not** proven by the vectors and must be checked before a production send, in the playground run (step E6 of the plan) and against the authority's own published material:

1. **Names and namespace.** Checked on 2026-12-17 against the public WSDL and XSD (schema version 4.1) that the authority publishes on its developer documents page: the message namespace is the XSD's target namespace, and the element and attribute names (`Trzba`, `Hlavicka`, `Data`, `Odpoved`, `Potvrzeni`, `Chyba`, `Varovani` and their attributes) and the SOAPAction are the published ones. The request bodies of the vectors validate against that XSD; this was a manual check, not repeated by `npm run validate`, so a later change to a name or to `PROFILE.eet` is not caught automatically. To repeat the check, download `EETXMLSchema.xsd` and `EETServiceSOAP.wsdl` from the authority's page of documents for developers (the page titled "Dokumenty k EET 2.0" on the authority's public site, whose address is left out of the repository like every other address; the files are not copied here, to keep the repository free of third-party files), read the `targetNamespace` and the SOAPAction from them, and run `xmllint --noout --schema EETXMLSchema.xsd <body>.xml` on the `eet:Trzba` element of each vector's envelope with its namespace declared. The scripted answers follow the schema's answer header: `dat_prij` in an acknowledgement and `dat_odmit` in an error. Which of the two the real system sets on each kind of answer is unchecked until the playground run (E6). Still unchecked: that the authority accepts the full envelope, see 2.
2. **The signature layout.** WS-Security details (the order of the elements, how the token is referenced, whether the signature covers more than the body) must be checked against the interface description and the authority's own sample messages, which this repository does not copy. A request that the real system accepts is the final proof; the vectors only pin what a correct implementation of this profile produces.
3. **The authority's chain.** `pki/` is an invented CA chain. The real acknowledgements are signed by a certificate of the authority whose issuer chain and subject must be taken from the authority's published CA certificates; the sidecar's trust anchors and expected subject are deployment configuration. The checks (signature, chain, validity, subject) are what the vectors prove, not the values.
4. **Real limits and addresses.** Addresses, response-time limits, windows and the maintenance period are deployment configuration from the operator's own documents; they appear in no file here, and the self-check fails if a web address under `.gov.cz` (other than the SOAPAction name and the message namespace of the public WSDL and XSD) is written into this folder; it cannot know other addresses, so reviewers must watch for them.

## Running it

```bash
node --test conformance/fiscal-cz/selfcheck.test.mjs   # the self-check, also run by npm run validate
node conformance/fiscal-cz/tools/generate-vectors.mjs  # after changing lib/message.mjs, the profile or the pki/ files
npm run conformance:fiscal-cz-authority                # the fake authority on 127.0.0.1:8099
```
