# The playground run (E6)

How the sidecar was checked against the authority's non-production environment (the playground), and what it showed. This file holds no address, certificate, password or limit of the playground: the access document that has them is marked TLP:AMBER, so they are deployment configuration and stay out of this repository.

## What you need

All of it is published by the authority for developers, with the access document of the playground:

- the playground's address, interface version and signer name (the access document);
- the three shared test taxpayer certificates with their private keys and their password (published beside it);
- the public certificates of the commercial CA that signs the authority's answers: its root and its issuing certificate (the access document names them and their serial numbers; the CA publishes them).

The playground's own CA certificates are not the trust for answers: the answers are signed by a certificate from the commercial CA, so `FiscalCz:Authority:Playground:Roots` and `Intermediates` hold the commercial CA's certificates, and `SignerCommonName` the name from the access document. The taxpayer certificate (a PKCS#12 file and its password) is set with `PUT /api/v1/fiscal-cz/taxpayers/{id}/certificate`.

## How to run it

1. Put the values into the deployment configuration (`FiscalCz:Authority:Playground`), never into a file of this repository.
2. Create a taxpayer in the `playground` environment with the EIC of a test certificate, set its certificate, call `POST /taxpayers/{id}/test`: the result must be `works`.
3. Enable the taxpayer, register a sale (`POST /sales`) and read it until it is `acknowledged`.

The first run was made with a throwaway program over the Core library (no database), configured from environment variables that named local files. It is not part of the repository.

## What it showed (run of 18 December 2026)

| Assumption | Result |
| --- | --- |
| The signed message (WS-Security envelope, body-only signature, Exclusive C14N, SHA-256 and RSA-SHA256) | Accepted by the authority. A body changed after signing gets error 4; a body that fails the schema gets error 3. |
| The verification mode (`overeni=true`) | Answered with error 0, `test="true"`, `dat_odmit`, and no signature. `AnswerClassifier.Verification` reads it as `ConnectionWorks`. |
| The signature and the chain of an acknowledgement | Verified against the commercial CA's root and issuing certificate and the signer name from the access document. No change to `AuthoritySignatureCheck` was needed. |
| The date of an acknowledgement | `dat_prij` on the acknowledgement and `dat_odmit` on an error answer (as decided earlier). |
| The environment marks | A playground acknowledgement has `test="true"` and a POK that is not valid for production; our classifier accepts it only for the playground environment. |
| `prvni_zaslani` | A second message with the same six values and `prvni_zaslani=false` (or even `true`) is acknowledged again: the playground does not reject a repeated sale. A retry is therefore safe, but the playground cannot show what the production does with a duplicate. |
| Warnings | A unit number that breaks the soft rule gives warning 6 (the unit is still accepted), a time in the future gives 4, a time before the earliest accepted gives 5. Warnings come with an acknowledgement and are kept on the attempt. |
| Amounts | Zero and negative amounts were acknowledged. |
| The EIC of the sale and the certificate | A sale whose EIC differs from the certificate's common name was acknowledged. The local check (`TaxpayerCertificateCheck`) is therefore the only guard, and it stays. |

## The whole module against the playground

The first run used the Core library only. A second run put the module in a real pipeline (tenancy, authentication, permissions, PostgreSQL in Docker, the real transport and the sending sweep) and made every call over HTTP: create a taxpayer, `PUT` its certificate, `POST .../test`, `PATCH enabled`, add a unit, `POST /sales`, read the sale until it settled. It was run with each of the three shared test certificates and every sale was `acknowledged`; the connection test said `works` each time and the answer to the sale never contained the certificate or its password.

It found one defect that no earlier test could: the sender made each attempt's `uuid_zpravy` with the platform's id generator, which makes version 7 uuids, and the authority's schema takes versions 1 to 5 only (the answer was error 3 and the sale `rejected`). Attempts now use a version 4 uuid, and `LocalChecks.Uuid` refuses any other before a call. The run is the test `PlaygroundEndToEndTests` (trait `Category=Playground`, PostgreSQL in Docker). It reads the playground's values from the environment, as the names of local files and the service address (`EET_PLAYGROUND_ENDPOINT`, `_ROOT`, `_INTERMEDIATE`, `_SIGNER`, `_P12`, `_P12_PASSWORD_FILE`, `_EIC`; the list is at the top of the test file), and is skipped when they are not set, so CI skips it. It also checks the replay of a registration (same key and body, another body) and that no response holds the certificate, its password or its protected form. It needs a host that has the kernel's Data Protection key ring configured (`Eolent:DataProtection:KeysPath`), as the kernel demands of a host that stores secrets, and a Jobs module (or a stand-in that runs `FiscalCz.Sales.SendPending`) for the sweep to start the send job.

## Not shown by the playground

- Rejections of a sale for data reasons (the playground acknowledged everything that was well-formed and signed). The mapping of error codes 2, 6, 7 and 8 to `rejected` rests on the interface description and the hub scenarios.
- The limits of the production environment (rate, size, availability): they are deployment configuration and the playground's are not the production's.
- Behaviour of a certificate that is revoked or expired at the authority: the playground issues no revocation list.
- What happens after the maintenance window or an outage: the retry rules are checked only against the fake authority.

The production gate (a run with a real taxpayer certificate, with the taxpayer's agreement) is a separate step and is not part of this file.
