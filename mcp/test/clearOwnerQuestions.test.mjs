// clear_my_context refuses to clear while the Owner is still waiting on an answer (Owner decision 2026-12-09).
//
// A PM cleared on a 90% context nudge right after closing a ticket and lost the Owner's unanswered question:
// a clear keeps only what the agent wrote down. The tool now needs openOwnerQuestions with acknowledge:true
// and refuses unless it says "none"; context nudges point at compact_my_context instead.
//
// Same house pattern as clearContinue.test.mjs: index.js read as text, comments stripped, extraction asserted
// non-vacuous. Falsified by deleting either refusal (tests 1-2 red), by moving the check after the /clear POST
// (test 3 red), and by deleting the schema property (test 4 red).
import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import path from "node:path";

const indexPath = path.join(path.dirname(fileURLToPath(import.meta.url)), "..", "index.js");
const src = readFileSync(indexPath, "utf8");

function stripComments(text) {
  return text.split(/\r?\n/).filter((l) => !/^\s*\/\//.test(l)).join("\n");
}

function handler(name) {
  const start = src.indexOf(`      case "${name}": {`);
  assert.ok(start !== -1, `${name} handler not found`);
  const body = src.slice(start, src.indexOf("\n      case ", start + 10));
  assert.ok(body.length > 500, `${name} handler extraction looks vacuous (${body.length} chars)`);
  return stripComments(body);
}

function toolDef(name) {
  const start = src.indexOf(`        name: "${name}",`);
  assert.ok(start !== -1, `${name} tool definition not found`);
  const body = src.slice(start, src.indexOf(`\n        name: "`, start + 10));
  assert.ok(body.length > 300, `${name} tool definition extraction looks vacuous (${body.length} chars)`);
  return stripComments(body);
}

// The refusal rule, copied from the handler so the accepted spellings are pinned.
const NONE = /^(none|no|n\/a|nothing)\.?$/i;

test("a missing openOwnerQuestions refuses the clear", () => {
  const h = handler("clear_my_context");
  assert.match(h, /const clrOpen = typeof args\.openOwnerQuestions === "string" \? args\.openOwnerQuestions\.trim\(\) : "";/);
  assert.match(h, /if \(!clrOpen\) \{\s*return \{ content: \[\{ type: "text", text: `⚠️ Not cleared\./);
});

test("anything but 'none' refuses the clear and points at compact_my_context", () => {
  const h = handler("clear_my_context");
  assert.ok(h.includes(String.raw`if (!/^(none|no|n\/a|nothing)\.?$/i.test(clrOpen)) {`), "refusal regex changed");
  assert.match(h, /Not cleared: the Owner is still waiting on: \$\{clrOpen\}[\s\S]*compact_my_context instead/);
  for (const ok of ["none", "None.", "no", "n/a", "NOTHING"]) assert.ok(NONE.test(ok), ok);
  for (const bad of ["Mark asked whether to file the ticket", "none yet, Mark asked X", ""]) assert.ok(!NONE.test(bad), bad);
});

test("both refusals come before the /clear is submitted", () => {
  const h = handler("clear_my_context");
  const post = h.indexOf('{ text: "/clear"');
  assert.ok(post !== -1, "/clear submit not found");
  assert.ok(h.indexOf("if (!clrOpen)") !== -1 && h.indexOf("if (!clrOpen)") < post, "missing-field refusal after the POST");
  assert.ok(h.indexOf(".test(clrOpen)") !== -1 && h.indexOf(".test(clrOpen)") < post, "open-question refusal after the POST");
});

test("the schema declares openOwnerQuestions, and the description steers nudges to compact", () => {
  const def = toolDef("clear_my_context");
  assert.match(def, /openOwnerQuestions: \{\s*type: "string",/);
  assert.match(def, /NOT for context nudges: on a nudge use compact_my_context/);
});

test("check_my_context's over-threshold advice says compact, not clear", () => {
  const h = handler("check_my_context");
  assert.match(h, /nudge threshold — answer anything the Owner is waiting on[^`]*then call compact_my_context/);
  assert.doesNotMatch(h, /then call clear_my_context/);
});
