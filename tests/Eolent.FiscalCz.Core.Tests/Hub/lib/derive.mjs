// A reference reading of PRD F1 to F7 and I2: from an event (or a listed record) to the sale it creates, or to none, or to a rejection.
// It exists so that the fixtures' expected values are checked here; a sidecar has its own domain code and must give the same results.

const MASK = /^[0-9a-zA-Z.,:;/#\-_ ]+$/;

// The offset of Europe/Prague at an instant, written +hh:mm.
function pragueTime(iso) {
  const ms = Math.floor(new Date(iso).getTime() / 1000) * 1000; // whole seconds, never rounded up
  const parts = Object.fromEntries(new Intl.DateTimeFormat("en-GB", {
    timeZone: "Europe/Prague", year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", second: "2-digit", hourCycle: "h23"
  }).formatToParts(new Date(ms)).map((p) => [p.type, p.value]));
  const local = Date.UTC(+parts.year, +parts.month - 1, +parts.day, +parts.hour, +parts.minute, +parts.second);
  const offsetMin = Math.round((local - ms) / 60000);
  const sign = offsetMin < 0 ? "-" : "+";
  const hh = String(Math.floor(Math.abs(offsetMin) / 60)).padStart(2, "0");
  const mm = String(Math.abs(offsetMin) % 60).padStart(2, "0");
  return `${parts.year}-${parts.month}-${parts.day}T${parts.hour}:${parts.minute}:${parts.second}${sign}${hh}:${mm}`;
}

function money(x) {
  const cents = Math.round(Math.abs(x) * 100);
  if (cents >= 100_000_000 * 100) return undefined;
  const text = `${Math.floor(cents / 100)}.${String(cents % 100).padStart(2, "0")}`;
  return x < 0 && cents !== 0 ? `-${text}` : text;
}

// ctx: { taxpayers: [{ sellerId, eic, enabled, defaultUnit, defaultPointOfSale }], sales: [{ paymentId, invoiceId, six }] }
export function deriveSale(eventType, data, ctx) {
  const tp = ctx.taxpayers.find((t) => t.sellerId === data.sellerId && t.enabled);
  if (!tp) return { action: "none", reason: "noEnabledTaxpayer" };
  if (data.channel !== "inPerson") return { action: "none", reason: "channel" };
  if (eventType === "payments.payment.received" && data.method === "offset") return { action: "none", reason: "offset" };
  if (eventType !== "payments.payment.received" && !ctx.sales.some((s) => s.paymentId === data.originalPaymentId)) return { action: "none", reason: "originalNotRegistered" };
  let amount = data.amount;
  if (data.currency !== "CZK") {
    if (data.accountingCurrency !== "CZK") return { action: "rejected", reason: "foreignCurrencyWithoutCzkAccounting" };
    amount = data.accountingAmount;
  }
  const celk = money(amount);
  if (celk === undefined) return { action: "rejected", reason: "amountTooBig" };
  let porad;
  if (data.invoiceNumber) {
    const n = ctx.sales.filter((s) => s.invoiceId === data.invoiceId).length + 1;
    if (n > 999) return { action: "rejected", reason: "counterOverflow" };
    porad = `${data.invoiceNumber}/${n}`;
  } else porad = data.receiptNumber;
  if (!porad || porad.length > 25 || !MASK.test(porad)) return { action: "rejected", reason: "number" };
  return {
    action: "sale",
    six: { eic_popl: tp.eic, id_jednotky: data.locationCode ?? tp.defaultUnit, id_pokl: data.registerCode ?? tp.defaultPointOfSale, porad_cis: porad, dat_trzby: pragueTime(data.paidAt), celk_trzba: celk }
  };
}

// I2: the records listed for the window, applied as events. An original is handled before the refunds and reversals that point at it.
export function reconcile(records, ctx, original = (id) => undefined) {
  const byId = new Map(records.map((r) => [r.paymentId, r]));
  const created = [];
  const state = { taxpayers: ctx.taxpayers, sales: [...ctx.sales] };
  const done = new Set();
  const handle = (r) => {
    if (done.has(r.paymentId) || state.sales.some((s) => s.paymentId === r.paymentId)) return;
    done.add(r.paymentId);
    if (r.originalPaymentId) {
      const o = byId.get(r.originalPaymentId) ?? original(r.originalPaymentId);
      if (o) handle(o);
    }
    const out = deriveSale(`payments.payment.${r.kind === "payment" ? "received" : r.kind === "refund" ? "refunded" : "reversed"}`, r, state);
    if (out.action === "sale") {
      state.sales.push({ paymentId: r.paymentId, invoiceId: r.invoiceId, six: out.six });
      created.push({ paymentId: r.paymentId, porad_cis: out.six.porad_cis, six: out.six });
    }
  };
  for (const r of [...records].sort((a, b) => a.paidAt.localeCompare(b.paidAt))) handle(r);
  return created;
}
