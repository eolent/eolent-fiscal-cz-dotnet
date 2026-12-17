// A reference model of the sale outbox rules of docs/prd/fiscal-cz.md (T1 to T3, T7, T9 to T11), driven by a fake clock.
// It is not an implementation to copy: it is the executable reading of vectors/retry-scenarios.json, which the self-check runs.
// A sidecar's own tests run the same scenarios against the sidecar's scheduler and compare what the vectors' `expect` says.
// Time is whole seconds from the moment the sale is stored (second 0). One tick is one second.

import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const vdir = join(dirname(fileURLToPath(import.meta.url)), "..", "vectors");
const load = (n) => JSON.parse(readFileSync(join(vdir, n), "utf8"));
export const ANSWERS = new Map(load("authority-answers.json").answers.map((a) => [a.id, a]));

export const BACKOFF_SECONDS = [30, 120, 600, 1800]; // the last one repeats, without a fixed end
export const HOUR = 3600;
export const OVERDUE_HOURS = [12, 40];
export const LATE_AFTER_HOURS = 48;
export const JITTER_BAND = 0.2; // a wait is its nominal length times a factor in [1 - 0.2, 1 + 0.2]
const JITTER_FACTOR = { none: 1, min: 1 - JITTER_BAND, max: 1 + JITTER_BAND };

// PRD T9 for an operational answer. `answer` is the `answer` object of an entry of authority-answers.json (kind ack).
export function operationalOutcome(environment, answer) {
  const ff = answer.pok.endsWith("-ff");
  if (environment === "production") return answer.test || ff ? { state: "rejected", wrongAddress: true } : { state: "acknowledged", playground: false };
  return answer.test && ff ? { state: "acknowledged", playground: true } : { state: "rejected", wrongAddress: true };
}

export function verificationOutcome(answer) {
  return answer.kind === "error" && answer.code === 0 ? { becomes: "connectionWorks", warnings: answer.warnings } : { becomes: "reportsError", code: answer.code };
}

export function simulate(scenario) {
  const cfg = { claimTtlSeconds: 300, timeoutSeconds: 5, drainPerSecond: Infinity, jitter: "none", environment: "production", ...scenario.config };
  const sales = new Map();
  const log = { attempts: [], events: [], states: [] };
  let uuidCounter = 0;
  const add = (spec, at) => {
    sales.set(spec.id, {
      id: spec.id, six: spec.six ?? { eic_popl: "CZ99999990", id_jednotky: "211", id_pokl: "K1", porad_cis: `T/${spec.id}`, dat_trzby: "x", celk_trzba: "1.00" },
      soldAt: at - (spec.soldSecondsBeforeStored ?? 0), state: "pending", nextAt: at, claimExpiresAt: undefined, pending: undefined,
      script: [...(spec.authority ?? [])], tries: 0, failures: 0, overdue: new Set(), pok: undefined, late: false, lastAttemptEnd: undefined
    });
  };
  const specs = [...(scenario.sales ?? [])];
  const g = scenario.salesGenerated;
  if (g) for (let i = 1; i <= g.count; i++) specs.push({ id: `${g.prefix}${i}`, authority: g.authority });
  for (const s of specs) add(s, 0);
  const setState = (s, state, t) => { if (s.state !== state) { s.state = state; log.states.push({ at: t, sale: s.id, state }); } };
  const publish = (t, type, s, data = {}) => log.events.push({ at: t, type, sale: s.id, ...data });

  const result = (s, outcomeId, t) => {
    const a = ANSWERS.get(outcomeId);
    s.pending = undefined; s.claimExpiresAt = undefined;
    let cls = a.class;
    if (cls === "ack") {
      const o = operationalOutcome(cfg.environment, a.answer);
      if (o.state === "acknowledged") {
        s.pok = a.answer.pok; s.late = t - s.soldAt > LATE_AFTER_HOURS * HOUR; s.warnings = a.answer.warnings; s.playground = o.playground;
        setState(s, "acknowledged", t);
        publish(t, "fiscal-cz.sale.acknowledged", s, { late: s.late });
        return;
      }
      setState(s, "rejected", t);
      publish(t, "fiscal-cz.sale.rejected", s, { wrongAddress: true });
      return;
    }
    if (cls === "final") {
      setState(s, "rejected", t);
      publish(t, "fiscal-cz.sale.rejected", s, { code: a.answer.code });
      return;
    }
    // transient; also a verification answer (class `verified`) to a sale, which is no answer to it; or an answer that is not an acknowledgement of this attempt (wrong uuid, signature, subject): no answer at all
    const wait = BACKOFF_SECONDS[Math.min(s.failures, BACKOFF_SECONDS.length - 1)] * JITTER_FACTOR[cfg.jitter];
    s.failures++;
    s.nextAt = t + Math.round(wait);
    setState(s, "retryWait", t);
  };

  const events = [...(scenario.events ?? [])];
  for (let t = 0; t <= scenario.untilSeconds; t++) {
    for (const e of events.filter((e) => e.at === t)) {
      const s = sales.get(e.sale);
      if (e.do === "crash" && s.pending) s.pending = { ...s.pending, crashed: true };
      if (e.do === "resend" && s.state === "rejected") { s.nextAt = t; setState(s, "pending", t); }
      if (e.do === "addSales") for (const spec of e.sales) add(spec, t);
    }
    // answers that arrive now
    for (const s of sales.values()) if (s.pending && !s.pending.crashed && s.pending.endsAt <= t) result(s, s.pending.outcome, t);
    // a claim that expired (a crashed sender): the sale is claimable again
    for (const s of sales.values()) if (s.state === "sending" && s.claimExpiresAt <= t) { s.pending = undefined; s.nextAt = t; s.claimExpiresAt = undefined; setState(s, "retryWait", t); }
    // overdue marks, for a sale that is not acknowledged
    for (const s of sales.values()) if (s.state !== "acknowledged") for (const h of OVERDUE_HOURS) {
      if (!s.overdue.has(h) && t - s.soldAt >= h * HOUR) { s.overdue.add(h); publish(t, "fiscal-cz.sale.overdue", s, { hours: h }); }
    }
    // the send job: claim what is due, as many as the rate allows
    let budget = cfg.drainPerSecond;
    for (const s of sales.values()) {
      if (budget <= 0) break;
      if (!(s.state === "pending" || s.state === "retryWait") || s.nextAt > t) continue;
      budget--;
      const outcome = s.script.length ? s.script.shift() : "no-answer";
      const slow = ["timeout", "no-answer"].includes(outcome);
      const first = s.tries === 0;
      s.tries++;
      log.attempts.push({
        at: t, sale: s.id, uuid: `uuid-${++uuidCounter}`, prvni_zaslani: first, six: s.six, outcome,
        afterPreviousResultSeconds: s.lastAttemptEnd === undefined ? null : t - s.lastAttemptEnd
      });
      const end = slow ? t + cfg.timeoutSeconds : t;
      s.lastAttemptEnd = end;
      setState(s, "sending", t);
      s.claimExpiresAt = t + cfg.claimTtlSeconds;
      s.pending = { outcome: outcome === "crash" ? "no-answer" : outcome, endsAt: end, crashed: outcome === "crash" };
      if (!slow && outcome !== "crash") result(s, outcome, t);
    }
  }
  const final = {};
  for (const s of sales.values()) final[s.id] = { state: s.state, pok: s.pok, late: s.late, playground: s.playground, warnings: s.warnings };
  return { ...log, final };
}

// Compares a run with the `expect` of a scenario. Returns a list of problems, empty when it conforms.
export function compare(scenario, run) {
  const problems = [];
  const ex = scenario.expect;
  const bySale = (id) => run.attempts.filter((a) => a.sale === id);
  for (const [id, want] of Object.entries(ex.attemptsBySale ?? {})) {
    const got = bySale(id);
    if (want.length !== got.length) { problems.push(`${id}: ${got.length} attempts, expected ${want.length}`); continue; }
    want.forEach((w, i) => {
      const g = got[i];
      if (g.prvni_zaslani !== w.prvni_zaslani) problems.push(`${id} attempt ${i + 1}: prvni_zaslani ${g.prvni_zaslani}`);
      if (g.outcome !== w.outcome) problems.push(`${id} attempt ${i + 1}: outcome ${g.outcome}`);
      if (w.afterPreviousResultSeconds !== undefined) {
        const n = w.afterPreviousResultSeconds, d = g.afterPreviousResultSeconds;
        if (d === null || d < Math.floor(n * (1 - JITTER_BAND)) || d > Math.ceil(n * (1 + JITTER_BAND))) problems.push(`${id} attempt ${i + 1}: waited ${d} s, expected ${n} s within ${JITTER_BAND * 100}%`);
      }
    });
    const uuids = new Set(got.map((a) => a.uuid));
    if (uuids.size !== got.length) problems.push(`${id}: a uuid_zpravy was reused`);
    if (got.some((a) => JSON.stringify(a.six) !== JSON.stringify(got[0].six))) problems.push(`${id}: the six values changed between attempts`);
    if (got.slice(1).some((a) => a.prvni_zaslani)) problems.push(`${id}: prvni_zaslani true after the first attempt`);
  }
  for (const [id, n] of Object.entries(ex.minAttempts ?? {})) if (bySale(id).length < n) problems.push(`${id}: fewer than ${n} attempts`);
  for (const [id, want] of Object.entries(ex.final ?? {})) {
    for (const [k, v] of Object.entries(want)) if (JSON.stringify(run.final[id][k]) !== JSON.stringify(v)) problems.push(`${id}: final ${k} is ${JSON.stringify(run.final[id][k])}, expected ${JSON.stringify(v)}`);
  }
  for (const w of ex.stateAt ?? []) {
    const changes = run.states.filter((s) => s.sale === w.sale && s.at <= w.at);
    const state = changes.length ? changes[changes.length - 1].state : "pending";
    if (state !== w.state) problems.push(`${w.sale}: at ${w.at} s the state is ${state}, expected ${w.state}`);
  }
  if (ex.events) {
    const got = run.events.map((e) => ({ type: e.type, sale: e.sale, ...(e.hours ? { hours: e.hours } : {}), ...(e.late !== undefined ? { late: e.late } : {}), ...(e.code !== undefined ? { code: e.code } : {}), ...(e.wrongAddress ? { wrongAddress: true } : {}), at: e.at }));
    for (const w of ex.events) {
      const tol = w.toleranceSeconds ?? 0;
      const idx = got.findIndex((g) => g.type === w.type && g.sale === w.sale && (w.hours === undefined || g.hours === w.hours) && (w.late === undefined || g.late === w.late) && (w.code === undefined || g.code === w.code) && (w.wrongAddress === undefined || g.wrongAddress === w.wrongAddress) && Math.abs(g.at - w.at) <= tol);
      if (idx === -1) problems.push(`missing event ${JSON.stringify(w)}`);
      else got.splice(idx, 1);
    }
    if (ex.noOtherEvents) for (const g of got) problems.push(`unexpected event ${JSON.stringify(g)}`);
  }
  if (ex.maxAttemptsPerSecond !== undefined) {
    const per = new Map();
    for (const a of run.attempts) per.set(a.at, (per.get(a.at) ?? 0) + 1);
    if (Math.max(0, ...per.values()) > ex.maxAttemptsPerSecond) problems.push(`more than ${ex.maxAttemptsPerSecond} attempts in one second`);
  }
  return problems;
}
