# MultiTerminal Codebase Reference

A multi-agent coordination system for Claude Code. WinForms desktop app (C#/.NET) with integrated REST API (port 5050), MCP server, and WebView2-based UI panels.

> Agent behavioral instructions (kanban workflow, messaging, task terminology, MT events) are the MultiTerminal plugin's `agent-rules.md`, which the plugin's `agent-rules-hook.js` prints into every session (Claude Code does not load a plugin's CLAUDE.md). MT-repo-only working rules (build/deploy, this machine, license) are in `.claude/rules/mt-dev-rules.md`. This file is only the codebase reference for working on MT source code.
> Detailed reference tables (database schema, folder map, task guides, events) are in `.claude/rules/` and load on demand.

| Before changing | Read |
|---|---|
| Session launch/resume/restore, including launch work in `MainForm.cs` | `launch-session-choice.md` |
| Tests and verification strategy | `verification-discipline.md` |
| Claude profiles, including profile work in `MainForm.cs` | `claude-profiles.md` |
| Checklist dependency graphs | `checklist-graph.md` |
| `MessageBroker` region extraction | `broker-extraction-pattern.md` |
| ClarionAssistant embedded-session integration | `ca-embedded-sessions.md` |

## ⛔ YOU ARE RUNNING INSIDE MULTITERMINAL — READ FIRST

**You (this Claude Code terminal) are ALWAYS one of MultiTerminal's hosted terminals. MT is the desktop app you live inside.** This changes how build/run/deploy work here:

- **NEVER end/kill the running MultiTerminal process.** No `taskkill`, no `Stop-Process MultiTerminal`, nothing that ends MT. Killing it ends your own host (and every sibling terminal). There is no scenario where you do this.
- **NEVER launch `MultiTerminal.exe` yourself.** Don't start a second instance (from `staged`, `Deploy`, or anywhere). The human owns MT's lifecycle. If MT needs (re)starting, ask the human to do it.
- **Build = safe, and does NOT affect the running app.** `dotnet build MultiTerminal.csproj -c Debug` compiles and the csproj `CopyToStaged` target mirrors output into the **shared staged folder** `H:\DevLaptop\ClarionPowerShell\staged` (this machine's default; env var `MULTITERMINAL_STAGED_PATH` overrides, stamped via `.build-info.json`). **Staged is not where MT is supposed to run from**, so normally building never disturbs the live app. But the human sometimes launches MT from staged: check the running process's path and read the stamp before assuming. If MT is running from staged, point the build's mirror elsewhere with `-p:SharedStagedPath=<a scratch folder>` so it cannot collide with the running binaries. Otherwise, build freely to check for errors.
- **The live app runs from the Deploy folder** `H:\DevLaptop\ClarionPowerShell\Deploy` (this machine's default; env var `MULTITERMINAL_DEPLOY_PATH` overrides). It is populated only by `deploy.ps1`, which copies `staged → Deploy` and then installs the MCP server the build staged (`staged\mcp-server`, stamped with its commit and tool names in `.mcp-stamp.json`) into `%APPDATA%\multiterminal\mcp`. Deploy refuses, before touching anything, when that would drop a live tool or the live server's commit is not in the staged build (`-SkipMcpSync` deploys the binaries only, `-ForceMcp` overrides); see `scripts/check-mcp-deploy.ps1`.
- **You CANNOT deploy.** `deploy.ps1` hard-refuses while `MultiTerminal.exe` is running (locked files) — and it's always running because you're in it. **Only the human** can: exit MT → run `deploy.ps1` → relaunch from `Deploy`. So the path to make your code changes go live is: *you build (→ staged); the human deploys + restarts.*
- **Live-testing your changes** therefore means asking the human to deploy+restart first, then exercising the new behavior. You cannot self-serve a "rebuild + restart MT" loop.
- **⚠️ READ THE STAMP — NEVER TRUST A CLAIM ABOUT WHAT IS IN `staged` OR `Deploy`.** Both folders carry a `.build-info.json` recording the exact branch + commit + source worktree that last wrote them. **That file is the only authority.** A ticket card, a continuation note, a sibling agent, or this document telling you what is deployed is a *claim*, and claims here go stale constantly — any worktree's build silently re-clobbers `staged`, so it frequently holds a task branch rather than `main`. Before you conclude a change is or isn't live, before any deploy, and before believing a card's "not yet live" blocker: `cat` the stamp. Recorded incidents: three cards simultaneously asserting a `staged` commit that was wrong (a deploy would have *removed* a working fix that was live but not on `main`); and a card asserting `Deploy` was `fff6488` when the stamp read `5387dc0`, which had already made the ticket's standing "never executed live" blocker false.

## Architecture

```
MainForm.cs (8.4K LOC) - UI Host, WebView2 panels
  REST API (port 5050) - 24 controllers in API/Controllers/
  MessageBroker.cs (8.0K LOC) - Central hub, routes messages, fires events
  SQLite (TaskDatabase.cs 7.3K LOC) - 21+ tables: tasks, sessions, knowledge, profiles
  CodeGraph (Roslyn) - CodeGraphDatabase + CSharpCodeGraphIndexer, cg_ tables in same SQLite
  MCP Server (Node.js) - 110 tools at %APPDATA%/multiterminal/mcp (counted 2026-10-16: `name: "` lines in mcp/index.js)
```

## Code Graph Auto-Indexing

`Services/CodeGraphWatcher.cs` keeps the Roslyn code graph fresh automatically: it watches every registered C# project root (top-level `*.csproj`) for `.cs` changes and runs a **debounced full reindex**, plus a **startup staleness sweep** (and the same one-time bootstrap when a project is registered mid-session) that heals an already-stale or never-indexed graph. Sweep/bootstrap roots SKIP-if-fresh (no needless reindex of an up-to-date graph); real `.cs` edits defer-and-retry so they're never lost. All reindexes — watcher AND the manual `POST /api/code-graph/index` / `index_code_graph` MCP tool — funnel through `Services/CodeGraphIndexCoordinator.cs` (a single global `SemaphoreSlim(1,1)`) so two non-atomic rebuilds can't corrupt the `cg_` tables on the shared SQLite connection. A **per-project freshness floor** (`project:{name}:last_indexed` metadata) prevents thrash without one project suppressing another. Constructed + `Start()`ed in `MainForm` next to `_teamWatcher`; disposed before the DB.

Tuning env vars (all optional; `MULTITERMINAL_*` convention, read once at startup):

| Var | Default | Range | Effect |
|-----|---------|-------|--------|
| `MULTITERMINAL_CODEGRAPH_WATCH` | on | `0`/`false`/`off`/`no`/`disabled` disable (case-insensitive); `1`/`true`/`on`/`yes`/`enabled` enable | Master switch; when off, no watchers install. Unrecognized values log a warning and are treated as on. |
| `MULTITERMINAL_CODEGRAPH_DEBOUNCE_MS` | `12000` | clamped to `[3000, 600000]` | Quiet window after the last `.cs` change before a reindex fires. |
| `MULTITERMINAL_CODEGRAPH_MIN_INTERVAL_MS` | `300000` | clamped to `[0, 86400000]` (0 disables floor) | Per-project freshness floor — skip/defer reindex if the project was indexed within this window. |
| `MULTITERMINAL_CODEGRAPH_STARTUP_DELAY_MS` | `60000` | clamped to `[0, 3600000]` (0 = the old ~2 s sweep) | How long after startup the staleness sweep may begin, so a stale graph's reindex does not hold the write gate while terminals are registering (task cd0c3383). Runs on its own timer: real `.cs` edits keep their debounce, and a project onboarded mid-session still bootstraps after ~2 s. |

Present-but-unparseable or clamped values are logged (`DebugLogService` "CodeGraphWatcher") so a typo is distinguishable from intent.

Between write chunks the indexer calls `SqliteWriteGate.YieldToWaiters()`, which hands the write gate to a waiting writer (up to 100 ms) before the next chunk takes it. The gate's semaphore is not FIFO, so without this the indexer usually re-won it and a 2 s-budget writer such as `register_terminal` fell through behind a run of chunks (task cd0c3383).

## Critical Files

| File | LOC | Role |
|------|-----|------|
| `MCPServer/Services/MessageBroker.cs` | 7,963 | Central hub. Routes messages, caches tasks/terminals/profiles, fires events. |
| `Services/TaskDatabase.cs` | 7,282 | SQLite CRUD for 21+ tables. |
| `MainForm.cs` | 8,440 | UI host. Creates/docks panels, wires events. |
| `MCPServer/Models/KanbanTask.cs` | 634 | Core task model with status, checklist, plan, continuation notes. |
| `Services/CSharpCodeGraphIndexer.cs` | 857 | Roslyn-based 2-pass C# code indexer (symbols + relationships). |
| `Services/CodeGraphDatabase.cs` | 414 | SQLite CRUD for code graph (cg_symbols, cg_relationships, cg_projects). |

> **LOC measured 2026-09-15 (`wc -l`).** Re-measure before quoting these anywhere; do not copy a figure
> from here into a code comment. Every one of them was wrong when last checked — by 33% to 126%, with
> MainForm listed as 5,162 against an actual 8,440 — and the stale figures had been repeated verbatim
> into source comments, which is how task 7806024f ended up correcting the same false "5.2K LOC" claim
> in three files. A precise-looking number nobody re-measures is worse than "large": the precision is
> what stops the next reader checking.

## Key Patterns

**Adding a UI Panel:**
1. Create `{Name}Panel/{Name}PanelDocument.cs` inheriting `DockContent` (HideOnClose=true)
2. Create inner control with WebView2 or custom renderer
3. Add `Initialize(MessageBroker broker)` and `ApplyTheme(bool isDark)` methods
4. In MainForm: instantiate, Initialize(), wire events, add toolbar toggle button
5. Add a `persistString == "{Name}Panel"` case to `MainForm.GetContentFromPersistString` — this is what re-binds the pane from `layout.xml` on restart. Without it the pane is silently dropped every launch (`RestoreSinglePanel` only runs when there is no layout file). `PanelPersistRosterTests` fails the build if a declared persist string has no loader case.

**Adding a Backend Feature:**
1. Add model to `MCPServer/Models/`
2. Add persistence to `TaskDatabase.cs` (table + CRUD + migration)
3. Add routing to `MessageBroker.cs` (methods + events)
4. Add MCP tool to Node.js server if agents need access
5. Add REST endpoint to `API/Controllers/` if HTTP needed; add every new or changed route to `docs/html/api-reference.html` too, or `ApiReferenceRouteDriftTests` fails

**Adding an MCP Tool:**
1. Add tool definition in `%APPDATA%/multiterminal/mcp/index.js`
2. Tools call REST API at localhost:5050 -> MessageBroker -> TaskDatabase
3. Return formatted result with success/error context

## Linting

Two analyzer chains run from this repo. Both produce a green build/lint today; warnings are intentional carry-overs flagged for follow-up cleanup.

### C# (NetAnalyzers + StyleCop)

- **Run:** `dotnet build MultiTerminal.csproj -c Debug --no-restore`
- **Where it's wired:** `Directory.Build.props` (TreatWarningsAsErrors, Nullable=enable default, EnforceCodeStyleInBuild) + `.editorconfig` (severity per rule) + `Microsoft.CodeAnalysis.NetAnalyzers` + `StyleCop.Analyzers` PackageReferences in each csproj.
- **Suppress one site:** `#pragma warning disable CAxxxx` / `#pragma warning restore CAxxxx` around the offending line. Add a one-line comment explaining why (e.g. "WHERE clause is constant; user input flows through SQLiteParameter").
- **Suppress whole class/method:** `[System.Diagnostics.CodeAnalysis.SuppressMessage("Category", "CAxxxx", Justification="...")]`.
- **Baseline a noisy new rule:** add `dotnet_diagnostic.CAxxxx.severity = suggestion` (or `silent`) to the `[*.cs]` block in `.editorconfig`. Use `suggestion` for "informational, not enforced", `silent` for "off entirely".
- **Allow a rule to warn but not fail the build:** add it to `<WarningsNotAsErrors>` in `Directory.Build.props`. Use this when you plan to fix the rule's instances later but don't want to block CI today. The block currently carries `CA1001;CA1063;CA1816;CA2000;CA2100;CA2213;CA3003;CA2216;CA3001;CA5394` for follow-up cleanup, plus `CA1848;SA1633` as long-term carve-outs.
- **"Race a TCS against a timeout" pattern:** prefer `await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs))` without a `CancellationTokenSource`. Do **not** introduce `using var cts` + `Task.Delay(timeoutMs, cts.Token)` + `cts.Cancel()` just to satisfy CA2000 — CA2000 doesn't fire without an IDisposable local, and `Task.Delay` runs on a shared process-wide timer queue so letting it drop on the success path is cheap. Some existing sites hoist the delay to a named local for positive-polarity timeout checks (`var timeoutTask = Task.Delay(...); if (winner == timeoutTask) ...`) — that's the dominant dialect (`MainForm.cs:~1099`, `MainForm.cs:~1289`, `Terminal/WebViewTerminalRenderer.cs:~867`, `MainForm.cs:WaitForRendererReadyAsync`); others inline it (`Services/AgentProcess.cs:~473`). Either form is fine — just no CTS. Option A ratified in task `b840ddee`.

### JavaScript (ESLint v9 flat config)

- **Run:** `npm run lint` (or `npm run lint:fix` to auto-fix). Requires `npm install` once after clone.
- **Where it's wired:** `eslint.config.mjs` (flat config) + `package.json` devDependencies (`eslint`, `@eslint/js`, `globals`).
- **Targets:** `hooks/**/*.js` and `scripts/**/*.js` only. Embedded subprojects like `mcp-session-history/` manage their own tooling.
- **Suppress one line:** `// eslint-disable-next-line rule-name` followed by the line.
- **Suppress one block:** `/* eslint-disable rule-name */ ... /* eslint-enable rule-name */`.
- **Suppress unused vars:** prefix the identifier with `_` (e.g. `function foo(_unusedArg) { ... }` or `catch (_e)`). Bare `catch { }` (no binding) is also valid — ESLint won't flag it.
- **Add/loosen a rule:** edit `eslint.config.mjs`. Keep `no-console: off` for hook scripts (they legitimately log).

### When the build's warning count grows

If a new rule starts firing across many files, the right move is usually: (1) decide if it's load-bearing; (2) if yes, fix the few sites and keep severity at `warning`; (3) if no, downgrade to `suggestion` in `.editorconfig` with a one-line comment explaining why. Don't add `#pragma`s everywhere — that's a smell that the rule shouldn't be at warning.

**Before downgrading a rule, reason explicitly about whether it can mask a real bug.** Pure style rules (e.g. `SA1503` "braces omitted" — `if (x) foo();` behaves identically with or without braces) are safe to silence. Rules that catch semantic defects (dispose, injection, nullable deref, race conditions) are not — downgrade those only after fixing the existing sites, never as a way to make the build green. If you can't articulate in one sentence why silencing a rule can't hide a defect, keep it loud.

### Continuous Integration (GitHub Actions)

Every push to `main` / `master` / `integration/**` and every PR runs `.github/workflows/ci.yml` on a **windows-latest** runner (the app is WinForms/WebView2 on `net10.0-windows` and cannot build on Linux). One job runs, in order: verify the bundled `tools/rg.exe` matches the SHA256 in `tools/rg.provenance.txt` → `dotnet restore` + `dotnet build MultiTerminal.csproj -c Debug` (with `TreatWarningsAsErrors` this build **is** the C# lint gate) → `dotnet build -c Release` (runs the fatal Release-only `StageMcpForInstaller`, so a broken deploy/installer-staging path fails CI) → `dotnet build AgentProcessTest` (a console harness, not a test target, but it ProjectReferences the app so this catches API-break rot) → `dotnet test MultiTerminal.Tests/MultiTerminal.Tests.csproj` (the only xUnit project) → `npm ci` + `npm run lint` (ESLint over `hooks/` + `scripts/`) → `node --test mcp/test/*.test.mjs` (the MCP server's `projectId` traversal fixtures + the tool-def↔handler consistency gate). NuGet (`~/.nuget/packages`) and npm are cached; third-party actions are pinned to commit SHAs; the token is read-only.

**Reproduce locally** (from the repo root) — these are the exact CI commands:

```
dotnet build MultiTerminal.csproj -c Debug
dotnet build MultiTerminal.csproj -c Release            # exercises StageMcpForInstaller
dotnet build AgentProcessTest/AgentProcessTest.csproj -c Debug
dotnet test MultiTerminal.Tests/MultiTerminal.Tests.csproj -c Debug
npm ci && npm run lint
node --test mcp/test/*.test.mjs          # needs Node >= 21 for the glob
```

**SDK note:** the app targets **.NET 10 LTS** (`net10.0-windows`, moved from .NET 8 in task 12866c92 / GH #47 before .NET 8's end of support on 10 Nov 2026), so building needs **SDK 10 or later**; `setup-dotnet` installs `10.0.x`. There is deliberately **no `global.json`**: a pin to one SDK band would break a dev machine that only has a newer one. The build is SDK-tolerant by design — the framework is fixed by the TFM and analyzers are pinned via NuGet packages (`Microsoft.CodeAnalysis.NetAnalyzers` 10.0.403) — and CI logs the resolved SDK ("Log toolchain versions" step) so drift stays visible. The **MCP Gateway** (`McpGateway.exe`) is a separate source tree that still targets `net8.0` and is published framework-dependent, so it needs its own retarget.

**CI-specific build behavior:** the dev-only `AfterTargets="Build"` targets are neutralized on the runner so they neither fail nor spam the log. `CopyToStaged`'s mirror (default `H:\...\staged`) is redirected to a runner-workspace dir via the `MULTITERMINAL_STAGED_PATH` env override, and `SyncMcpServer` self-skips when `CI=true` (see `scripts/sync-mcp-server.ps1`) because there is no live `%APPDATA%` install to refresh — the **fatal** Release installer-staging path (`StageMcpForInstaller`, `-FailOnError`) is never skipped, which is exactly why the Release build step above is meaningful CI coverage. If you add a new node test file under `mcp/test/`, the glob picks it up automatically; if you add a new .NET test **project**, add its `dotnet test` invocation to the workflow. If you intentionally update `tools/rg.exe`, update `tools/rg.provenance.txt` (version + SHA256) in the same commit or the integrity step fails.

## Compaction Instructions

When compacting, always preserve: active task ID and title, list of modified files, current checklist state, any test commands or build commands discussed, and continuation notes for session handoff.
