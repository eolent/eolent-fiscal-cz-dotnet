import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { X509Certificate } from "node:crypto";

const dir = join(dirname(fileURLToPath(import.meta.url)), "..", "pki");
export const pem = (name) => readFileSync(join(dir, `${name}.pem`), "utf8");
export const cert = (name) => new X509Certificate(pem(`${name}.cert`));
