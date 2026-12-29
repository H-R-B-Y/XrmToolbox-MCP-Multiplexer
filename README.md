# Dataverse MCP Multiplexer

An XrmToolBox plugin that runs a local MCP gateway (Streamable HTTP, `127.0.0.1` only) so any MCP client (Claude Code, Claude Desktop, VS Code, Cursor and others) can query and, if you allow it, update any Dataverse environment using the connections already saved in XrmToolBox. One server, many connections: the agent picks the connection per call.

## Layout

| Path | What |
| --- | --- |
| `src/DataverseMcpMultiplexer/` | The plugin (.NET Framework 4.8, x64). `Mcp/` HTTP + JSON-RPC, `Guardrails/`, `Dataverse/`, `Tools/`, `Plugin/` (WinForms UI, MEF entry) |
| `tests/DataverseMcpMultiplexer.Tests/` | xUnit tests (net8.0) that compile the SDK-free core (`Mcp`, `Settings`, `Guardrails`, name resolution) and run on any OS |
| `src/DataverseMcpMultiplexer/DataverseMcpMultiplexer.nuspec` | XrmToolBox Plugin Store package spec |

## Build (Windows, or Linux with the .NET SDK for compile-checking)

```
dotnet build src/DataverseMcpMultiplexer -c Release
dotnet test tests/DataverseMcpMultiplexer.Tests
```

## Install for testing

XrmToolBox loads plugins from `%APPDATA%\MscrmTools\XrmToolBox\Plugins\`. Settings and audit logs live in `%APPDATA%\MscrmTools\XrmToolBox\Settings\` (`DataverseMcpMultiplexer.settings.json`, `DataverseMcpMultiplexer.logs\`).

Copy `src/DataverseMcpMultiplexer/bin/Release/net48/DataverseMcpMultiplexer.dll` (only that file; the build does not copy XrmToolBox/SDK/Newtonsoft assemblies) into
`%APPDATA%\MscrmTools\XrmToolBox\Plugins\`, then restart XrmToolBox and open **Dataverse MCP Multiplexer** (no connection needed).

## Use

1. In the plugin tab click **Start**. If Windows refuses the bind, run once elevated: `netsh http add urlacl url=http://127.0.0.1:7890/ user=<DOMAIN\user>`.
2. Copy a setup snippet from the plugin (they include your token):
   - Any client that speaks Streamable HTTP: URL `http://127.0.0.1:7890/mcp` with header `Authorization: Bearer <token>`.
   - Claude Code: `claude mcp add --transport http xrm http://127.0.0.1:7890/mcp --header "Authorization: Bearer <token>"`
   - Clients that only launch stdio servers (e.g. Claude Desktop): the `mcp-remote` JSON shown in the plugin.
3. In the plugin's **Connections** tab tick **Enabled for MCP** on each connection the agent may use (none are enabled by default; unticked connections are hidden and refused). Then ask the agent to `list_connections`. Everything is **read-only** until you set a connection's write mode in the plugin's Connections tab. Every connection is treated as **production**, so each write asks for your approval in a dialog. To let the agent write to a dev/sandbox connection without asking, untick **Prod** in the grid; you must type the connection name and acknowledge the risk.

## Tools

`list_connections`, `whoami`, `start_impersonation`, `end_impersonation`, `fetchxml_query`, `odata_query`, `retrieve`, `get_metadata`, `create`, `update`, `delete`, `undo_last`, `execute_request`, `webapi_call`, `execute_multiple`, plus diagnostics: `get_user_access`, `check_record_access`, `get_plugin_traces`, `get_audit_history`, `get_async_jobs`, `compare_metadata`, `compare_records`, `list_solutions`, `export_solution`, `toggle_plugin_step`, plus `import_solution` (dry-run by default, async, exact full local path only), `get_import_job`, `publish_customizations`, `check_dependencies`, `where_is_field_used`, `bulk_upsert` (CSV/JSON, dry-run by default) and `find_duplicates`. Parked ideas (e.g. sandboxed `run_script`) are in `docs/FUTURE.md`.

## Guardrails

Per-connection MCP allowlist (off by default), loopback bind, Host/Origin checks, bearer token (DPAPI-protected at rest), read-only default, every connection treated as production (per-write confirm dialog unless a human acknowledges it is not prod) (60 s, default Deny), dry-run + undo (last 2000 writes, per session, refused if the record changed since), `execute_multiple` dry-run default and 1000 cap, impersonation via cloned client with TTL and red banner, audit grid + daily JSONL (30 days, secrets redacted), Stop = kill switch.

## Windows test checklist (nothing below has been run against a real XrmToolBox yet)

- [x] Plugin appears in the tool list and opens without a connection.
- [x] Start works without admin on `127.0.0.1:7890` (else use the urlacl command above).
- [x] `list_connections` is empty until you tick **Enabled for MCP**; then it shows only ticked connections (including ones from other connection files); unticking hides it immediately and a direct call by name is refused.
- [x] `whoami` / `fetchxml_query` work on a password/OAuth connection that is NOT the tab's current connection; interactive/MFA connection prompts sign-in.
- [ ] Two tenants in one session.
- [x] Write on a ReadOnly connection is refused; flip to Write, `create` + `undo_last`; any connection shows the confirm dialog (Allow, Deny, timeout); unticking Prod requires typing the exact name + ticking the acknowledgement, and Cancel keeps it prod.
- [ ] Undo safety: edit a record in the browser after the agent updates it, then `undo_last` is refused and lists the changed fields; `force=true` still shows the approval dialog. Undo while impersonating someone other than who made the change is refused.
- [ ] `start_impersonation` shows a "Confirm impersonation" dialog listing the user's security roles; Deny/timeout refuses.
- [ ] While a write-approval dialog is open, a read on the same connection (e.g. `whoami`) still answers; ending impersonation or disabling the connection before clicking Allow means nothing is written.
- [ ] `webapi_call` GET to a custom API function asks for approval; `odata_query` against it is refused.
- [ ] `start_impersonation` (needs Delegate role): banner appears, `whoami` shows both identities, end/TTL clears it.
- [x] A stdio-only client (e.g. Claude Desktop) via `mcp-remote`.
- [x] Stop / closing the tab kills the listener; wrong token gives 401.
