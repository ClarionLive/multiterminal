// Contract pins for the brief-block tools and spawn_helper's block support (task 744d5641).
//
// consistency.test.mjs proves every def has a handler; it cannot see a handler that calls the wrong route,
// drops notifyHelpers, or a spawn_helper that stops sending briefProjectId (without which every
// {{block:...}} reference is refused for want of a project). Same extract-from-source approach as
// spawnHelper.test.mjs: no server boot, just index.js text.
import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import path from "node:path";

const indexPath = path.join(path.dirname(fileURLToPath(import.meta.url)), "..", "index.js");
const src = readFileSync(indexPath, "utf8");

function defBlock(name) {
  const marker = `name: "${name}"`;
  const start = src.indexOf(marker);
  assert.ok(start >= 0, `tool def ${marker} missing from index.js`);
  const next = src.indexOf('name: "', start + marker.length);
  return src.slice(start, next < 0 ? undefined : next);
}

function handlerBlock(name) {
  const marker = `      case "${name}": {`;
  const start = src.indexOf(marker);
  assert.ok(start >= 0, `dispatch handler for ${name} missing from index.js`);
  const next = src.indexOf("\n      case ", start + marker.length);
  return src.slice(start, next < 0 ? undefined : next);
}

test("save_brief_block POSTs the block with notifyHelpers and defaults the project to the caller's", () => {
  const h = handlerBlock("save_brief_block");
  assert.ok(h.includes('apiCall("/api/brief-blocks", "POST"'), "must POST /api/brief-blocks");
  for (const field of ["projectId", "name:", "content:", "updatedBy:", "notifyHelpers:"]) {
    assert.ok(h.includes(field), `must send ${field}`);
  }
  assert.ok(/await briefBlockProject\(args\)/.test(h), "project must come from the shared resolver (caller's own by default)");
  // The nonce is what lets the server record the real author and limit notices to the caller's own helpers.
  assert.ok(/"X-MultiTerminal-Launch-Nonce": saverNonce/.test(h), "must send the pane's launch nonce");
  // The result must name who was NOT told, or a failed notice looks like a sent one.
  assert.ok(/NOT told/.test(h), "must report helpers that were not told");
});

test("list_brief_blocks and get_brief_block read the matching routes", () => {
  assert.ok(/apiCall\(`\/api\/brief-blocks\?projectId=\$\{encodeURIComponent\(projectId\)\}`\)/.test(handlerBlock("list_brief_blocks")));
  const g = handlerBlock("get_brief_block");
  assert.ok(/`\/api\/brief-blocks\/\$\{seg\(projectId\)\}\/\$\{seg\(args\.name\)\}`/.test(g), "must GET /api/brief-blocks/{projectId}/{name} with both segments encoded");
  assert.ok(/\?version=/.test(g), "must pass a requested version");
});

test("save_brief_block requires name, content and updatedBy", () => {
  const m = defBlock("save_brief_block").match(/required:\s*\[([^\]]*)\]/);
  assert.ok(m, "def has no required[]");
  assert.deepEqual([...m[1].matchAll(/"([^"]+)"/g)].map((x) => x[1]).sort(), ["content", "name", "updatedBy"]);
});

test("spawn_helper sends briefProjectId and documents the block syntax and the expanded cap", () => {
  const h = handlerBlock("spawn_helper");
  assert.ok(/briefProjectId: args\.briefProjectId/.test(h), "handler must forward briefProjectId");
  // The caller's own project is filled in only when projectId is absent: the server lets briefProjectId win,
  // so filling it unconditionally would override an explicit projectId.
  assert.ok(/if \(!args\.briefProjectId && !args\.projectId && args\.initialPrompt/.test(h), "fallback must be skipped when projectId is given");
  assert.ok(/await briefBlockProject\(\{\}\)/.test(h), "fallback must use the resolver that keeps the failure reason");
  assert.ok(/briefProjectId: args\.briefProjectId \|\| autoBriefProjectId/.test(h), "the resolved fallback must be what is sent");
  const d = defBlock("spawn_helper");
  assert.ok(d.includes("{{block:name}}"), "initialPrompt must document the reference syntax");
  assert.ok(/64,000/.test(d), "must state the expanded cap");
  assert.ok(/briefProjectId: \{/.test(d), "schema must declare briefProjectId");
});
