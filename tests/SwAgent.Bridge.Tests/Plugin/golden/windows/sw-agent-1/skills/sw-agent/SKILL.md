---
name: sw-agent
description: How to work with SolidWorks through the SW-Agent tools (sw_*, db_*, api_status, gotchas_for, kit_help). Use whenever a task involves SolidWorks models, drawings, the SolidWorks API, or SW-Macro-Database.
---

# SW-Agent

SW-Agent's bridge owns the connection to SolidWorks. Its tools read models and look things up in
SW-Macro-Database; none of them changes a model. In Claude Code, use
`mcp__plugin_sw-agent_swagent__<tool>`. In Codex, use the tools listed for the SW-Agent plugin.
Knowledge package: SW-Macro-Database 2.0.0.

- **Start with `sw_status`.** It answers at once: whether SolidWorks is attached, its version, the
  active and open documents, and whether a call is running.
- **Never touch SolidWorks files or COM yourself.** `.sldprt`, `.sldasm` and `.slddrw` are binary:
  file tools on them are denied. Do not drive SolidWorks COM from a shell or script; go through the
  bridge.

## Always-list

The SW-Macro-Database gotchas to keep in mind in any SolidWorks code. `gotchas_for` finds the
others, by API member or by topic.

- **G1** [The unversioned ProgID can point at the wrong SolidWorks](../sw-macro-database/gotchas/001-the-unversioned-progid-can-point-at-the-wrong-solidworks.md)
- **G2** [The API is in metres, always](../sw-macro-database/gotchas/002-the-api-is-in-metres-always.md)

## Working

- **Look things up before writing SolidWorks code.** `db_search` first, then `db_entry` for the
  entry's C# recipe (or the whole entry), `api_status` for whether a member is known to work,
  `gotchas_for` for its pitfalls. Trust an entry no further than its status: `verified` was seen
  working on the listed majors (32 = SolidWorks 2024, 34 = 2026); the C# recipe has its own status;
  an entry with no recipe needs translating, and the translation is unverified until it runs.
- **Prefer a dedicated tool**, `sw_feature_tree` or `sw_references`, then `sw_query` for every
  other read. `scripts_list` lists the database's prebuilt scripts and their status; no SW-Agent tool
  runs them.
- **`sw_query` code reads through `Kit.Read`:** `OpenDocuments()`, `References(path)`,
  `FeatureTree(path, filter)`, `Properties(path, configuration)`, `Configurations(path)`. `kit_help`
  documents them and their result types.
- **Keep every call self-contained.** Name the document in each call; do not rely on what an
  earlier call left active or selected.
- **Pass paths to `Kit.Read` as you have them:** Windows paths, or POSIX paths from WSL; Kit
  converts them.
- **With sub-agents,** run lookups and planning in parallel, but keep SolidWorks calls to one agent.
- **On `{pending: true, id}`, poll with `sw_change(id)`** until the result arrives; `sw_cancel(id)`
  stops a call you started.
