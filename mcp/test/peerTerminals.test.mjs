// list_terminals rendering of paired machines (GH #108)
//
// GET /api/messaging/terminals?includeRemote=true returns { terminals, remote, unreachable } while
// the bare route keeps returning the array it always has. formatTerminals must render both shapes:
// an older MT ignores the query string and answers with the array. Remote rows print as
// "• X@Machine (remote)" and a paired machine that did not answer as "• Machine: unreachable".
//
// House pattern (see pushRatio.test.mjs): read mcp/index.js as TEXT, slice the real function out
// and execute it, so the test exercises the shipping code without importing the MCP server.

import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import path from "node:path";

const indexPath = path.join(path.dirname(fileURLToPath(import.meta.url)), "..", "index.js");
const src = readFileSync(indexPath, "utf8");

function extractFormatTerminals(source) {
  const start = source.indexOf("function formatTerminals(");
  assert.ok(start >= 0, "formatTerminals not found in mcp/index.js");
  // The file may use CRLF; the function ends at the first column-0 closing brace.
  const close = /\r?\n\}\r?\n/g;
  close.lastIndex = start;
  const m = close.exec(source);
  assert.ok(m, "end of formatTerminals not found");
  const body = source.slice(start, m.index + m[0].length);
  return new Function(`${body}\nreturn formatTerminals;`)();
}

const formatTerminals = extractFormatTerminals(src);

const local = {
  id: "0123456789abcdef",
  name: "Alice",
  lastActiveAt: new Date().toISOString(),
  channelPort: 8801,
};

test("bare array still renders as before (older MT, or no paired machines)", () => {
  const out = formatTerminals([local]);
  assert.match(out, /^Active Terminals:/);
  assert.match(out, /• Alice \(01234567\)/);
  assert.doesNotMatch(out, /remote|unreachable|Paired machines/);
});

test("empty array and empty object both say no terminals", () => {
  assert.equal(formatTerminals([]), "No active terminals found.");
  assert.equal(formatTerminals({ terminals: [], remote: [], unreachable: [] }), "No active terminals found.");
});

test("remote rows render as Name@Machine (remote)", () => {
  const out = formatTerminals({
    terminals: [local],
    remote: [{ name: "Bob@LAPTOP", terminal: "Bob", machine: "LAPTOP", remote: true }],
    unreachable: [],
  });
  assert.match(out, /• Alice \(01234567\)/);
  assert.match(out, /^• Bob@LAPTOP \(remote\)$/m);
  assert.doesNotMatch(out, /unreachable/);
});

test("an unreachable paired machine is one line", () => {
  const out = formatTerminals({ terminals: [local], remote: [], unreachable: ["DESKTOP-2"] });
  assert.match(out, /^• DESKTOP-2: unreachable$/m);
  assert.equal(out.split("\n").filter(l => l.includes("DESKTOP-2")).length, 1);
});

test("remote rows show even when no local terminal is listed", () => {
  const out = formatTerminals({
    terminals: [],
    remote: [{ name: "Bob@LAPTOP", terminal: "Bob", machine: "LAPTOP", remote: true }],
    unreachable: ["OTHER"],
  });
  assert.notEqual(out, "No active terminals found.");
  assert.match(out, /• Bob@LAPTOP \(remote\)/);
  assert.match(out, /• OTHER: unreachable/);
});
