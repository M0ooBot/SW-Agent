Start with sw_status. Before a CAD snippet, call extension_tools() if available to find extensions. Use extension_open(name) with a matching ID for its skill and tools. With a fixed tool list, use extension_tools(name) and extension_call(name, tool, args).

Read with sw_query, sw_feature_tree or sw_references; kit_help lists C# calls. API: db_search, db_entry, api_status, gotchas_for.

Snippets: read each model once (Kit.Read.Model), needed parts only. EditRebuild3 by default; some cases need ForceRebuild3, never ForceRebuild3(false) on an assembly: see sw_run_snippet. In agent-v1, snippets read only ctx.Document (Kit.Docs.ReadModel) or a visible open target (others: sw_query first).

Check sw_status.writeCapabilities and sw_status.safetyMode. sw_run_snippet runs C# with targets and effects. Where supported, use writeContract "agent-v1" and recoveryPolicy "agent-managed" if authorized or "verified-only" for verified reversal. Use checked Kit saves and exports. sw_describe_document gives a documentRef, sw_checkpoint_document a checked copy. First-save collisions need overwrite.

Ask and Auto can allow error.overridable refusals. Report ruleId, ask the user (Ask needs tray approval). Never suggest changing modes after a decline. Auto runs unverifiable reads as "observed". If no route fits, use effects "unrestricted", never raw COM.

To create a part (writeCapabilities.isolatedPartCreation), use agent-v1, edits-open-document, newDocument "part" and agent-managed, edit ctx.Document. Kit.Batch(ctx.Document!) rebuilds once. Clean up a retained part after a failure.

Omit negotiation for verified routes. Use scripts_list. Closed STEP export needs a saved standalone part, existing outputFolder and params.fileName.

    Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));

Poll pending ids with sw_change(id). If acknowledgement is lost, reuse requestKey and inputs. sw_undo_change restores backups; sw_cleanup_change closes owned artifacts.
