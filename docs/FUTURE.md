# Parked ideas (not in the current build)

## `run_script`: sandboxed JS with an Xrm.WebApi-style API

**Idea.** A tool that takes a connection and a small JavaScript snippet and runs it in an embedded engine, so the agent can loop, join across queries and transform data in one call instead of round-tripping every step through the model (e.g. "for each of these 400 accounts, fix the country lookup").

**Why not the real Xrm API.** `Xrm.Page` / `formContext` / UI APIs need a browser DOM. Only the data side is worth mirroring.

**Sketch**
- Engine: Jint (pure managed .NET, runs on net48; V8 engines need native binaries, which complicates deployment inside XrmToolBox). Bundle as a file, not a NuGet dependency (Plugin Store rule for non-host open-source assemblies).
- Exposed object (subset of `Xrm.WebApi`): `retrieveMultipleRecords`, `retrieveRecord`, `createRecord`, `updateRecord`, `deleteRecord`, `execute`; plus `console.log` captured into the result.
- Sandbox: no file/network access, limits on wall time, memory and statement count.
- Guardrails: every write goes through `WriteGuard` and `UndoStore`; `dryRun` is the default and returns the plan of writes the script would perform (record-and-replay: run once collecting writes, then apply on confirm).
- Output: the script's return value plus captured logs, subject to the normal 200 KB truncation.

**Open questions**
- Dry-run fidelity when a script reads back data it just wrote (the plan pass cannot see its own writes).
- Whether to allow scripts to call other multiplexer tools.
- Per-script write cap (suggest 1,000, matching `execute_multiple`).

**Other parked items**
- Schema authoring tools (create/alter attributes, tables, option sets), confirm-gated on every connection.
- Flow run history / failures, email and queue health, API limit/throttling diagnostics.
- Role/user access comparison and "who has this privilege" audit.
- Persisting undo history across plugin restarts.
- Publishing to the XrmToolBox Plugin Store (currently internal).
