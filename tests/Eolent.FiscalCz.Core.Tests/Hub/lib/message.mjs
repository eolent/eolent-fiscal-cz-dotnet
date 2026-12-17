// Builds, signs and checks the SOAP messages of the vectors: the request (OdeslaniTrzby) and the answer.
// It follows the public interface description as far as the hub's plan records it: SOAP 1.1, WS-Security 1.1, an XML Signature
// over soap:Body only, Exclusive C14N, SHA-256 and RSA-SHA256, the certificate in a BinarySecurityToken.
// The names in PROFILE are the vectors' profile of the message and were checked against the public XSD and WSDL; changing one means regenerating the vectors with tools/generate-vectors.mjs.

import { createHash, createSign, createVerify, X509Certificate } from "node:crypto";
import { parseXml, canonicalize, findByLocal, attr } from "./c14n.mjs";

export const PROFILE = {
  soap: "http://schemas.xmlsoap.org/soap/envelope/",
  wsse: "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd",
  wsu: "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd",
  ds: "http://www.w3.org/2000/09/xmldsig#",
  excC14n: "http://www.w3.org/2001/10/xml-exc-c14n#",
  rsaSha256: "http://www.w3.org/2001/04/xmldsig-more#rsa-sha256",
  sha256: "http://www.w3.org/2001/04/xmlenc#sha256",
  x509Token: "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-x509-token-profile-1.0#X509v3",
  base64: "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-soap-message-security-1.0#Base64Binary",
  // The targetNamespace of the public XSD (version 4.1 of the schema); like the SOAPAction it is a name, not an address to call.
  eet: "http://fs.gov.cz/eet/schema/v4",
  soapAction: "http://fs.gov.cz/eet/OdeslaniTrzby",
  bodyId: "id-body",
  tokenId: "id-token"
};

const esc = (s) => String(s).replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/"/g, "&quot;");
const b64 = (buf) => Buffer.from(buf).toString("base64");
const pemBody = (pem) => pem.replace(/-----[A-Z ]+-----|\s/g, "");
export const sha256b64 = (text) => createHash("sha256").update(text, "utf8").digest("base64");

// The six values that identify a sale and the header values of one attempt.
export function bodyXml({ header, data }, { standalone = false } = {}) {
  const attrs = (o, order) => order.filter((k) => o[k] !== undefined).map((k) => ` ${k}="${esc(o[k])}"`).join("");
  const h = attrs(header, ["uuid_zpravy", "dat_odesl", "prvni_zaslani", "overeni"]);
  const d = attrs(data, ["eic_popl", "eic_poverujiciho", "povereni_vice_popl", "id_jednotky", "id_pokl", "porad_cis", "dat_trzby", "celk_trzba"]);
  return `<soap:Body xmlns:soap="${PROFILE.soap}" xmlns:wsu="${PROFILE.wsu}" wsu:Id="${PROFILE.bodyId}">` +
    `<eet:Trzba xmlns:eet="${PROFILE.eet}"><eet:Hlavicka${h}/><eet:Data${d}/></eet:Trzba></soap:Body>`;
}

export function signEnvelope(sale, { keyPem, certPem }, { body = bodyXml(sale) } = {}) {
  const el = parseXmlWithEnvelope(`<soap:Envelope xmlns:soap="${PROFILE.soap}" xmlns:wsu="${PROFILE.wsu}">${body}</soap:Envelope>`);
  const canonicalBody = canonicalize(findByLocal(el, "Body"));
  const digest = sha256b64(canonicalBody);
  const signedInfo = `<ds:SignedInfo xmlns:ds="${PROFILE.ds}"><ds:CanonicalizationMethod Algorithm="${PROFILE.excC14n}"></ds:CanonicalizationMethod>` +
    `<ds:SignatureMethod Algorithm="${PROFILE.rsaSha256}"></ds:SignatureMethod><ds:Reference URI="#${PROFILE.bodyId}">` +
    `<ds:Transforms><ds:Transform Algorithm="${PROFILE.excC14n}"></ds:Transform></ds:Transforms>` +
    `<ds:DigestMethod Algorithm="${PROFILE.sha256}"></ds:DigestMethod><ds:DigestValue>${digest}</ds:DigestValue></ds:Reference></ds:SignedInfo>`;
  const canonicalSignedInfo = canonicalize(parseXml(signedInfo));
  const signatureValue = createSign("RSA-SHA256").update(canonicalSignedInfo, "utf8").sign(keyPem, "base64");
  const certB64 = pemBody(certPem);
  const envelope = `<?xml version="1.0" encoding="UTF-8"?>` +
    `<soap:Envelope xmlns:soap="${PROFILE.soap}" xmlns:wsu="${PROFILE.wsu}"><soap:Header>` +
    `<wsse:Security xmlns:wsse="${PROFILE.wsse}" soap:mustUnderstand="1">` +
    `<wsse:BinarySecurityToken EncodingType="${PROFILE.base64}" ValueType="${PROFILE.x509Token}" wsu:Id="${PROFILE.tokenId}">${certB64}</wsse:BinarySecurityToken>` +
    `<ds:Signature xmlns:ds="${PROFILE.ds}">${signedInfo.replace(` xmlns:ds="${PROFILE.ds}"`, "")}<ds:SignatureValue>${signatureValue}</ds:SignatureValue>` +
    `<ds:KeyInfo><wsse:SecurityTokenReference><wsse:Reference URI="#${PROFILE.tokenId}" ValueType="${PROFILE.x509Token}"></wsse:Reference></wsse:SecurityTokenReference></ds:KeyInfo></ds:Signature>` +
    `</wsse:Security></soap:Header>${body}</soap:Envelope>`;
  return { envelope, canonicalBody, digest, canonicalSignedInfo, signatureValue, certB64 };
}
const parseXmlWithEnvelope = parseXml;

// Checks the signature of an envelope (request or answer). Returns { ok, reason, certificate, body }.
export function verifyEnvelope(envelope) {
  let root;
  try { root = parseXml(envelope); } catch (e) { return { ok: false, reason: `not XML: ${e.message}` }; }
  const body = findByLocal(root, "Body");
  const sig = findByLocal(root, "Signature");
  const token = findByLocal(root, "BinarySecurityToken");
  if (!body || !sig || !token) return { ok: false, reason: "no body, signature or token" };
  const text = (el) => el.children.map((c) => c.text ?? "").join("");
  const signedInfo = findByLocal(sig, "SignedInfo");
  const reference = findByLocal(signedInfo, "Reference");
  if (attr(reference, "URI") !== `#${attr(body, "wsu:Id")}`) return { ok: false, reason: "the reference is not the body" };
  const digest = text(findByLocal(reference, "DigestValue")).trim();
  if (sha256b64(canonicalize(body)) !== digest) return { ok: false, reason: "digest mismatch" };
  const certificate = new X509Certificate(Buffer.from(text(token).trim(), "base64"));
  const sigValue = text(findByLocal(sig, "SignatureValue")).trim();
  const ok = createVerify("RSA-SHA256").update(canonicalize(signedInfo), "utf8").verify(certificate.publicKey, sigValue, "base64");
  return ok ? { ok: true, certificate, body } : { ok: false, reason: "signature mismatch", certificate, body };
}

// Local checks of the signer's certificate (PRD T5), against a clock.
export function checkTaxpayerCertificate(certPem, eic, now) {
  const c = new X509Certificate(certPem);
  if (now < new Date(c.validFrom) || now > new Date(c.validTo)) return { ok: false, reason: "expired" };
  const cn = /CN=([^\n,/]+)/.exec(c.subject)?.[1];
  if (cn !== eic) return { ok: false, reason: "commonName" };
  return { ok: true };
}

// The check of an acknowledgement's signature (PRD T8): the envelope verifies, the signer chains to a trusted root through the
// given intermediates, is valid at `now` and has the expected subject common name.
export function checkAuthoritySignature(envelope, { roots, intermediates = [], subjectCommonName, now }) {
  const v = verifyEnvelope(envelope);
  if (!v.ok) return { ok: false, reason: v.reason === "digest mismatch" || v.reason === "signature mismatch" ? "signature" : v.reason };
  const signer = v.certificate;
  if (now < new Date(signer.validFrom) || now > new Date(signer.validTo)) return { ok: false, reason: "signerExpired" };
  const cn = /CN=([^\n,/]+)/.exec(signer.subject)?.[1];
  if (cn !== subjectCommonName) return { ok: false, reason: "subject" };
  const all = [...intermediates, ...roots];
  let current = signer;
  for (let depth = 0; depth < 5; depth++) {
    if (roots.some((r) => current.fingerprint256 === r.fingerprint256)) return { ok: true };
    const issuer = all.find((c) => current.checkIssued(c) && current.verify(c.publicKey));
    if (!issuer) return { ok: false, reason: "chain" };
    if (now < new Date(issuer.validFrom) || now > new Date(issuer.validTo)) return { ok: false, reason: "chain" };
    if (roots.some((r) => issuer.fingerprint256 === r.fingerprint256)) return { ok: true };
    current = issuer;
  }
  return { ok: false, reason: "chain" };
}

// The answer (Odpoved): a header, one of an acknowledgement or an error, and up to 10 warnings. Signed like a request when an acknowledgement.
// The header carries dat_prij (received) in an acknowledgement and dat_odmit (rejected) in an error, as the public XSD's answer header allows.
// `kind` ("ack" or "error") says which; when it is left out an answer with a pok is an acknowledgement.
export function answerBodyXml({ kind: given, uuid, datPrij, pok, test, errorCode, errorText, warnings = [] }) {
  const kind = given ?? (pok !== undefined ? "ack" : "error");
  const stamp = kind === "ack" ? "dat_prij" : "dat_odmit";
  const hlav = `<eet:Hlavicka${uuid ? ` uuid_zpravy="${esc(uuid)}"` : ""} ${stamp}="${esc(datPrij)}"/>`;
  const core = kind === "ack"
    ? `<eet:Potvrzeni pok="${esc(pok)}"${test ? ' test="true"' : ""}/>`
    : `<eet:Chyba kod="${esc(errorCode)}"${test ? ' test="true"' : ""}>${esc(errorText ?? "")}</eet:Chyba>`;
  const warn = warnings.map((w) => `<eet:Varovani kod_varov="${w}">warning ${w}</eet:Varovani>`).join("");
  return `<soap:Body xmlns:soap="${PROFILE.soap}" xmlns:wsu="${PROFILE.wsu}" wsu:Id="${PROFILE.bodyId}"><eet:Odpoved xmlns:eet="${PROFILE.eet}">${hlav}${core}${warn}</eet:Odpoved></soap:Body>`;
}

// What a client reads from an answer: { kind: "ack"|"error", pok, test, errorCode, warnings, uuid } or { kind: "invalid" }.
export function readAnswer(xml) {
  try {
    const root = parseXml(xml);
    const o = findByLocal(root, "Odpoved");
    if (!o) return { kind: "invalid" };
    const h = findByLocal(o, "Hlavicka");
    const warnings = [];
    let core;
    for (const c of o.children) {
      if (!c.name) continue;
      const l = c.name.split(":").pop();
      if (l === "Varovani") warnings.push(Number(attr(c, "kod_varov")));
      else if (l === "Potvrzeni") core = { kind: "ack", pok: attr(c, "pok"), test: attr(c, "test") === "true" };
      else if (l === "Chyba") core = { kind: "error", errorCode: Number(attr(c, "kod")), test: attr(c, "test") === "true" };
    }
    if (!core) return { kind: "invalid" };
    return { ...core, uuid: h ? attr(h, "uuid_zpravy") : undefined, warnings };
  } catch { return { kind: "invalid" }; }
}
