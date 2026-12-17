# Test keys and certificates (test only)

Everything in this folder is **test only**. The keys were generated for this repository by `generate.sh` and are committed on purpose, so that the vectors are reproducible; they protect nothing and must never be used for anything else. None of it is, or is derived from, a real certificate, a certificate of the authority's test system or a shared playground certificate. The names of the CAs and signers say `EOLENT TEST ONLY`.

| File | What it is for |
|---|---|
| `test-root`, `test-intermediate` | The test CA chain that stands in for the authority's CA chain (the acknowledgement-signature checks) and issues the taxpayer test certificates |
| `test-rogue-root` | Another root that the sidecar must not trust (a signer under it is refused) |
| `taxpayer` | The signer of the request vectors: common name `CZ99999990` (a made-up identification number), valid for 366 days like a real taxpayer certificate |
| `taxpayer-wrong-cn`, `taxpayer-expired` | Negative cases for the local checks of the taxpayer certificate (common name is not the taxpayer's; expired) |
| `authority-signer` | Stands in for the signer of the authority's acknowledgements; subject `EOLENT TEST ONLY Authority Signer` |
| `authority-signer-wrong-subject`, `authority-signer-rogue`, `authority-signer-expired` | Negative cases: a trusted chain with another subject, a chain that does not lead to the trusted root, an expired signer |

Regenerating (`./generate.sh`) replaces every key and certificate; run `node conformance/fiscal-cz/tools/generate-vectors.mjs` afterwards, because the vectors' signature values change.

The real chain, the real signer's subject and the real validity rules come from the authority's published CA material and are checked in the playground; see [../README.md](../README.md), "What is real-world".
