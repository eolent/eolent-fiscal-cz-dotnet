// A fake tax authority for the conformance material of the fiscal-cz add-on (docs/prd/fiscal-cz.md). It answers the SOAP requests
// of a sidecar with scripted answers and records every request, so that a sidecar's client can be tested without the real system.
// Answers come from vectors/authority-answers.json; acknowledgements are signed with the TEST authority key of pki/.
// It checks nothing about the request's content beyond reading it, keeps everything in memory and has no authentication:
// a test network only, never an address that is configured as a production one.
//
//   node conformance/fiscal-cz/fake-authority/server.mjs [--port 8099] [--host 127.0.0.1] [--timeout-delay-ms 6000]
//
// The authority's own endpoint is any POST outside /_control. The suite's control interface:
//   PUT    /_control/script    {"answers": ["err-1", "pok"], "repeatLast": false}  the answers for the next requests, in order
//   GET    /_control/requests  {"items": [{receivedAt, soapAction, header, data, signatureValid, answer, envelope}]}  oldest first
//   DELETE /_control/requests  forgets the requests
//   POST   /_control/reset     forgets the script and the requests
// A request with no script entry left (and repeatLast false) gets `err-1`.

import { createServer } from "node:http";
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { PROFILE, answerBodyXml, signEnvelope, verifyEnvelope } from "../lib/message.mjs";
import { parseXml, findByLocal, attr } from "../lib/c14n.mjs";
import { pem } from "../lib/pki.mjs";

const here = dirname(fileURLToPath(import.meta.url));
const ANSWERS = new Map(JSON.parse(readFileSync(join(here, "..", "vectors", "authority-answers.json"), "utf8")).answers.map((a) => [a.id, a]));

const plainEnvelope = (body) => `<?xml version="1.0" encoding="UTF-8"?><soap:Envelope xmlns:soap="${PROFILE.soap}">${body}</soap:Envelope>`;
const fmt = (d) => d.toISOString().replace(/\.\d{3}Z$/, "Z");

export function createFakeAuthority({ timeoutDelayMs = 6000, now = () => new Date() } = {}) {
  let script = []; let repeatLast = false;
  const requests = [];
  const sockets = new Set();

  const next = () => (script.length > 1 || (script.length === 1 && !repeatLast) ? script.shift() : script[0] ?? "err-1");

  const answerEnvelope = (scenario, requestUuid) => {
    const a = scenario.answer;
    const body = answerBodyXml({
      kind: a.kind, uuid: a.uuid ?? requestUuid, datPrij: fmt(now()), pok: a.kind === "ack" ? a.pok : undefined, test: a.test,
      errorCode: a.code, errorText: a.text, warnings: a.warnings
    });
    if (a.kind !== "ack") return plainEnvelope(body);
    const who = scenario.signer ?? "authority-signer";
    return signEnvelope(undefined, { keyPem: pem(`${who}.key`), certPem: pem(`${who}.cert`) }, { body }).envelope;
  };

  const server = createServer(async (req, res) => {
    const url = new URL(req.url, "http://x");
    const send = (status, body, type = "application/json") => { res.writeHead(status, { "content-type": type }); res.end(typeof body === "string" ? body : JSON.stringify(body)); };
    const read = () => new Promise((ok) => { const c = []; req.on("data", (d) => c.push(d)); req.on("end", () => ok(Buffer.concat(c).toString("utf8"))); });
    if (url.pathname.startsWith("/_control/")) {
      const op = `${req.method} ${url.pathname}`;
      if (op === "PUT /_control/script") {
        let body;
        try { body = JSON.parse(await read()); } catch { return send(400, { error: "body is not JSON" }); }
        if (!Array.isArray(body?.answers)) return send(400, { error: "answers must be an array" });
        const unknown = body.answers.filter((id) => !ANSWERS.has(id));
        if (unknown.length) return send(400, { error: `unknown answers: ${unknown.join(", ")}` });
        script = [...body.answers]; repeatLast = body.repeatLast === true;
        return send(204, "");
      }
      if (op === "GET /_control/requests") return send(200, { items: requests });
      if (op === "DELETE /_control/requests") { requests.length = 0; return send(204, ""); }
      if (op === "POST /_control/reset") { requests.length = 0; script = []; repeatLast = false; return send(204, ""); }
      return send(404, { error: "no such control operation" });
    }
    if (req.method !== "POST") return send(405, "method not allowed", "text/plain");
    const envelope = await read();
    const entry = { receivedAt: fmt(now()), soapAction: req.headers.soapaction, contentType: req.headers["content-type"], header: {}, data: {}, signatureValid: false, envelope };
    let requestUuid;
    try {
      const root = parseXml(envelope);
      const h = findByLocal(root, "Hlavicka"), d = findByLocal(root, "Data");
      entry.header = Object.fromEntries(h.attrs); entry.data = Object.fromEntries(d.attrs);
      requestUuid = entry.header.uuid_zpravy;
      entry.signatureValid = verifyEnvelope(envelope).ok;
    } catch { /* an unreadable request is recorded as it is */ }
    const id = next();
    entry.answer = id;
    requests.push(entry);
    const scenario = ANSWERS.get(id);
    switch (scenario.behaviour) {
      case "answer": return send(200, answerEnvelope(scenario, requestUuid), "text/xml; charset=utf-8");
      case "http": return send(scenario.http, scenario.http === 500 ? plainEnvelope(`<soap:Body><soap:Fault><faultcode>soap:Server</faultcode><faultstring>fault</faultstring></soap:Fault></soap:Body>`) : "service unavailable", scenario.http === 500 ? "text/xml" : "text/plain");
      case "timeout": return void setTimeout(() => { try { send(200, answerEnvelope(ANSWERS.get("pok"), requestUuid), "text/xml; charset=utf-8"); } catch { /* the client has gone */ } }, timeoutDelayMs);
      case "noAnswer": return void req.socket.destroy();
    }
  });
  server.on("connection", (s) => { sockets.add(s); s.on("close", () => sockets.delete(s)); });
  return {
    server, requests,
    listen: (port = 0, host = "127.0.0.1") => new Promise((ok) => server.listen(port, host, () => ok(server.address().port))),
    close: () => new Promise((ok) => { for (const s of sockets) s.destroy(); server.close(ok); })
  };
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const arg = (n, d) => { const i = process.argv.indexOf(n); return i === -1 ? d : process.argv[i + 1]; };
  const fa = createFakeAuthority({ timeoutDelayMs: Number(arg("--timeout-delay-ms", 6000)) });
  const port = await fa.listen(Number(arg("--port", 8099)), arg("--host", "127.0.0.1"));
  console.log(`fiscal-cz fake authority on http://${arg("--host", "127.0.0.1")}:${port}`);
}
