// Native-route self-heal (ticket 587152ca).
//
// 2026-11-30: an MT pane (Vela-2) ran all day with no native messaging credentials in MT, so every
// message to it went to the inbox file. register_terminal re-posted them and fixed it. ensureNativeRoute
// does that by itself: as the agent uses tools, at most every 2 minutes, it asks MT whether it holds this
// session's native ingress (channel-identity's nativeRoute) and re-posts the credentials when it does not.
//
// House pattern (selfRegister.test.mjs): read mcp/index.js as TEXT, execute the real claimed-identity
// block with injected dependencies, and trip on any real fetch.
//
// FALSIFIED 2026-11-30, one mutation at a time, each named test green before and red after:
//   - `if (live.nativeRoute !== false) return "ok";` -> `return "ok";`
//                                                    -> "re-posts the credentials when MT holds none" red
//   - the interval check removed                     -> "checks at most once per interval" red
//   - `!== false` -> `!live.nativeRoute`             -> "an older MT that does not report nativeRoute ..." red
//   - the handler call removed                       -> "every tool call starts the check, unawaited" red
import { test, afterEach } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import path from "node:path";
import { createHash } from "node:crypto";

const indexPath = path.join(path.dirname(fileURLToPath(import.meta.url)), "..", "index.js");
const src = readFileSync(indexPath, "utf8").replace(/\r\n/g, "\n");

const BLOCK_START = "// ── Claimed-identity duties (ticket 0ff1b520 item 13)";
const BLOCK_END = "// ── end claimed-identity duties ──";
const blockStart = src.indexOf(BLOCK_START);
assert.ok(blockStart >= 0, "claimed-identity block missing");
const BLOCK = src.slice(blockStart, src.indexOf(BLOCK_END, blockStart));
assert.ok(BLOCK.includes("async function ensureNativeRoute("), "ensureNativeRoute must live in the claimed-identity block");

const SENTINEL_TOKEN = "SENTINEL-TOKEN-587152ca-5e1f0b77c4d2";
const GOOD_SOCKET = "\\\\.\\pipe\\LOCAL\\cc-msg-0123456789abcdef0123456789abcdef";
const ENV = {
  CLAUDE_CODE_MESSAGING_SOCKET: GOOD_SOCKET,
  CLAUDE_CODE_MESSAGING_TOKEN: SENTINEL_TOKEN,
  CLAUDE_CODE_SESSION_ID: "8a8114ac-998f-41b2-9d62-7d1cc80032fe",
  MULTITERMINAL_LAUNCH_NONCE: "nonce-1",
};

let tripped = [];
afterEach(() => {
  const hits = tripped;
  tripped = [];
  assert.deepEqual(hits, [], `code under test reached a real transport: ${JSON.stringify(hits)}`);
});

function load() {
  const logged = [];
  const fakeConsole = { log: (...a) => logged.push(a.join(" ")), error: (...a) => logged.push(a.join(" ")), warn: () => {} };
  const tripFetch = (url) => { tripped.push(`fetch ${url}`); throw new Error(`TRIPWIRE: real fetch to ${url}`); };
  const mod = new Function("API_BASE", "console", "fetch", "execFile", "createHash",
    `${BLOCK}\nreturn { ensureNativeRoute, NATIVE_ROUTE_CHECK_INTERVAL_MS };`)(
    "http://localhost:5050", fakeConsole, tripFetch, () => { throw new Error("no execFile"); }, createHash);
  return { ...mod, logged };
}

function recorder(identity) {
  const gets = [];
  const posts = [];
  return {
    gets,
    posts,
    get: async (endpoint) => { gets.push(endpoint); if (identity instanceof Error) throw identity; return identity; },
    fetchImpl: async (url, init) => { posts.push({ url, body: JSON.parse(init.body) }); return { ok: true }; },
  };
}

test("re-posts the credentials when MT holds none, under the name MT binds to this process", async () => {
  const { ensureNativeRoute, logged } = load();
  const r = recorder({ name: "Vela-2", nativeRoute: false });
  const out = await ensureNativeRoute({ env: ENV, ppid: 4242, state: { lastCheckMs: 0, inFlight: false }, now: () => 1e12, get: r.get, fetchImpl: r.fetchImpl });
  assert.equal(out, "reposted:sent");
  // Ticket 6f0eb09f: the check carries a SHA-256 of this session's socket path, so MT can tell a stale or
  // foreign credential from this session's own. The token never goes in the query.
  const expectedHash = createHash("sha256").update(GOOD_SOCKET, "utf8").digest("hex");
  assert.deepEqual(r.gets, [`/api/messaging/channel-identity?ppid=4242&socketHash=${expectedHash}`]);
  assert.ok(!r.gets[0].includes(SENTINEL_TOKEN) && !r.gets[0].includes("cc-msg-"), "no token or raw socket in the query");
  assert.equal(r.posts.length, 1);
  assert.match(r.posts[0].url, /\/api\/messaging\/credentials$/);
  assert.equal(r.posts[0].body.name, "Vela-2");
  assert.equal(r.posts[0].body.ownerPid, 4242, "owner proof goes with it");
  assert.equal(r.posts[0].body.nonce, "nonce-1");
  assert.ok(logged.some((l) => l.includes("re-posted")), "the heal is logged");
  assert.ok(!logged.some((l) => l.includes(SENTINEL_TOKEN)), "the token never reaches a log line");
});

test("does nothing when MT already holds the route", async () => {
  const { ensureNativeRoute } = load();
  const r = recorder({ name: "Vela-2", nativeRoute: true });
  assert.equal(await ensureNativeRoute({ env: ENV, ppid: 4242, state: { lastCheckMs: 0, inFlight: false }, now: () => 1e12, get: r.get, fetchImpl: r.fetchImpl }), "ok");
  assert.equal(r.posts.length, 0);
});

test("an older MT that does not report nativeRoute is left alone", async () => {
  const { ensureNativeRoute } = load();
  const r = recorder({ name: "Vela-2" });
  assert.equal(await ensureNativeRoute({ env: ENV, ppid: 4242, state: { lastCheckMs: 0, inFlight: false }, now: () => 1e12, get: r.get, fetchImpl: r.fetchImpl }), "ok");
  assert.equal(r.posts.length, 0);
});

test("checks at most once per interval", async () => {
  const { ensureNativeRoute, NATIVE_ROUTE_CHECK_INTERVAL_MS } = load();
  const r = recorder({ name: "Vela-2", nativeRoute: true });
  const state = { lastCheckMs: 0, inFlight: false };
  let now = 1e12;
  const call = () => ensureNativeRoute({ env: ENV, ppid: 4242, state, now: () => now, get: r.get, fetchImpl: r.fetchImpl });
  assert.equal(await call(), "ok");
  now += NATIVE_ROUTE_CHECK_INTERVAL_MS - 1;
  assert.equal(await call(), "not-due");
  now += 1;
  assert.equal(await call(), "ok");
  assert.equal(r.gets.length, 2);
});

test("no credentials in this session, no bound row, or MT unreachable: no post", async () => {
  const { ensureNativeRoute } = load();
  const fresh = () => ({ lastCheckMs: 0, inFlight: false });
  const r1 = recorder({ name: "Vela-2", nativeRoute: false });
  assert.equal(await ensureNativeRoute({ env: {}, ppid: 4242, state: fresh(), now: () => 1e12, get: r1.get, fetchImpl: r1.fetchImpl }), "no-credentials");
  assert.equal(r1.gets.length, 0);
  const r2 = recorder(Object.assign(new Error("404"), { status: 404 }));
  assert.equal(await ensureNativeRoute({ env: ENV, ppid: 4242, state: fresh(), now: () => 1e12, get: r2.get, fetchImpl: r2.fetchImpl }), "no-row");
  const r3 = recorder({});
  assert.equal(await ensureNativeRoute({ env: ENV, ppid: 4242, state: fresh(), now: () => 1e12, get: r3.get, fetchImpl: r3.fetchImpl }), "no-row");
  for (const r of [r1, r2, r3]) assert.equal(r.posts.length, 0);
});

test("every tool call starts the check, unawaited, before dispatching the tool", () => {
  const start = src.indexOf("server.setRequestHandler(CallToolRequestSchema");
  const sw = src.indexOf("switch (name)", start);
  const head = src.slice(start, sw).split("\n").filter((l) => !/^\s*\/\//.test(l)).join("\n");
  assert.match(head, /ensureNativeRoute\(/, "the handler must call ensureNativeRoute");
  assert.doesNotMatch(head, /await\s+ensureNativeRoute/, "it must not hold up the tool call");
  assert.match(head, /ensureNativeRoute\([^;]*\)\.catch\(/, "a rejection must not go unhandled");
});
