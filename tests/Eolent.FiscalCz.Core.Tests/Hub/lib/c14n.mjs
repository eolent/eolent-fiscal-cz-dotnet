// A small Exclusive XML Canonicalization (xml-exc-c14n, without comments) for the subset of XML the fiscal-cz messages use:
// elements, attributes, namespace declarations, character data, the five predefined entities and numeric character references.
// No DTD, no processing instructions, no comments, no CDATA. It exists so that the vectors can be recomputed in this repository
// without a dependency; an implementation uses its own library and must produce the same bytes.

const ESC_TEXT = (s) => s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/\r/g, "&#xD;");
const ESC_ATTR = (s) => s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/"/g, "&quot;").replace(/\t/g, "&#x9;").replace(/\n/g, "&#xA;").replace(/\r/g, "&#xD;");
const unescape = (s) => s.replace(/&(#x[0-9a-fA-F]+|#[0-9]+|lt|gt|amp|quot|apos);/g, (_, e) =>
  e === "lt" ? "<" : e === "gt" ? ">" : e === "amp" ? "&" : e === "quot" ? '"' : e === "apos" ? "'" :
  String.fromCodePoint(e[1] === "x" ? parseInt(e.slice(2), 16) : parseInt(e.slice(1), 10)));

export function parseXml(xml) {
  const root = { children: [] };
  const stack = [root];
  const re = /<\?xml[^>]*\?>|<!--[\s\S]*?-->|<\/([^\s>]+)\s*>|<([^\s/>]+)((?:\s+[^\s=/>]+\s*=\s*(?:"[^"]*"|'[^']*'))*)\s*(\/?)>|([^<]+)/g;
  let m;
  while ((m = re.exec(xml))) {
    const [all, close, open, attrText, selfClose, text] = m;
    if (all.startsWith("<?xml") || all.startsWith("<!--")) continue;
    const top = stack[stack.length - 1];
    if (text !== undefined) { top.children.push({ text: unescape(text) }); continue; }
    if (close !== undefined) {
      if (top.name !== close) throw new Error(`mismatched </${close}>`);
      stack.pop();
      continue;
    }
    const attrs = [];
    for (const a of attrText.matchAll(/([^\s=]+)\s*=\s*(?:"([^"]*)"|'([^']*)')/g)) attrs.push([a[1], unescape(a[2] ?? a[3])]);
    const el = { name: open, attrs, children: [], parent: top.name ? top : undefined };
    top.children.push(el);
    if (!selfClose) stack.push(el);
  }
  if (stack.length !== 1) throw new Error("unclosed element");
  return root.children.find((c) => c.name);
}

const prefixOf = (qname) => (qname.includes(":") ? qname.split(":")[0] : "");
const localOf = (qname) => qname.split(":").pop();

function inScope(el) {
  const map = new Map([["xml", "http://www.w3.org/XML/1998/namespace"]]);
  const chain = [];
  for (let e = el; e; e = e.parent) chain.unshift(e);
  for (const e of chain) for (const [n, v] of e.attrs) {
    if (n === "xmlns") map.set("", v);
    else if (n.startsWith("xmlns:")) map.set(n.slice(6), v);
  }
  return map;
}

// Canonical form of the subtree of `el`, as a string (UTF-8 bytes are the string encoded as UTF-8).
export function canonicalize(el) {
  const out = [];
  const render = (e, renderedAbove) => {
    const scope = inScope(e);
    const plain = e.attrs.filter(([n]) => n !== "xmlns" && !n.startsWith("xmlns:"));
    const used = new Set([prefixOf(e.name)]);
    for (const [n] of plain) if (n.includes(":")) used.add(prefixOf(n));
    const ns = [];
    for (const p of [...used].sort()) {
      const uri = scope.get(p) ?? "";
      if (p === "xml") continue;
      if ((renderedAbove.get(p) ?? "") === uri && (renderedAbove.has(p) || uri === "")) continue;
      ns.push([p, uri]);
    }
    const below = new Map(renderedAbove);
    for (const [p, uri] of ns) below.set(p, uri);
    const sortedAttrs = plain
      .map(([n, v]) => ({ n, v, uri: n.includes(":") ? scope.get(prefixOf(n)) : "", l: localOf(n) }))
      .sort((a, b) => (a.uri === b.uri ? (a.l < b.l ? -1 : a.l > b.l ? 1 : 0) : a.uri < b.uri ? -1 : 1));
    out.push(`<${e.name}`);
    for (const [p, uri] of ns) out.push(p ? ` xmlns:${p}="${ESC_ATTR(uri)}"` : ` xmlns="${ESC_ATTR(uri)}"`);
    for (const a of sortedAttrs) out.push(` ${a.n}="${ESC_ATTR(a.v)}"`);
    out.push(">");
    for (const c of e.children) c.text !== undefined ? out.push(ESC_TEXT(c.text)) : render(c, below);
    out.push(`</${e.name}>`);
  };
  render(el, new Map());
  return out.join("");
}

export const findByLocal = (el, local) => {
  if (localOf(el.name) === local) return el;
  for (const c of el.children) if (c.name) { const r = findByLocal(c, local); if (r) return r; }
  return undefined;
};
export const attr = (el, name) => el.attrs.find(([n]) => n === name)?.[1];
export { localOf };
