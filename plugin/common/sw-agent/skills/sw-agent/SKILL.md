---
name: sw-agent
description: How to work with SolidWorks through the SW-Agent tools (sw_*, db_*, kit_help). Use whenever a task involves SolidWorks models, drawings, the SolidWorks API, or SW-Macro-Database.
---

# SW-Agent

SW-Agent's bridge owns the connection to SolidWorks. Its tools are `mcp__plugin_sw-agent_swagent__<tool>`.

1. **Start with `sw_status`.** It answers at once: whether SolidWorks is attached, its version, the
   active and open documents, and whether a call is running.
2. **Look things up before writing SolidWorks code.** `db_search` first, then `db_entry` for the
   whole entry, `api_status` for whether a member is known to work, `gotchas_for` for its pitfalls.
3. **Read with the dedicated tools** (`sw_feature_tree`, `sw_references`), and with `sw_query` for
   everything else. `kit_help` is the reference for `Kit.Read`, the API `sw_query` code calls.
4. **Keep every call self-contained.** Name the document in each call; do not rely on what an
   earlier call left active or selected.
5. **On `{pending: true, id}`, poll with `sw_change(id)`** until the result arrives; `sw_cancel(id)`
   stops a call you started.
6. **Never touch SolidWorks files or COM yourself.** `.sldprt`, `.sldasm` and `.slddrw` are
   binary: file tools on them are denied. Do not drive SolidWorks COM from a shell or script; go
   through the bridge.
