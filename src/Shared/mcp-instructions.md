SW-Agent connects you to the SolidWorks on your desktop. Start with sw_status. Read with sw_query (Kit.Read), sw_feature_tree or sw_references. kit_help lists C# calls, such as Kit.Read.Faces. API evidence: db_search, db_entry, api_status, gotchas_for.

Check sw_status.writeCapabilities (contracts, approval, recovery) and sw_status.safetyMode. sw_run_snippet runs synchronous C# with explicit targets and effects. Where supported, use writeContract "agent-v1" and recoveryPolicy "agent-managed" if authorized or "verified-only" for verified reversal. Use checked Kit saves and exports. sw_describe_document gives a documentRef, sw_checkpoint_document a checked copy. An occupied first-save path needs explicit overwrite.

A refusal with error.overridable true can pass in Ask or Auto: report its ruleId and ask the user. A declined confirmation stands in every mode: never suggest a mode change to get past it. In Auto, a read SW-Agent cannot verify runs as an observed read (read-only, verification "observed"); when no route fits, use effects "unrestricted" (Kit saves and exports work on its declared targets), never raw COM.

To create a part (writeCapabilities.isolatedPartCreation), use agent-v1, edits-open-document, newDocument "part" and agent-managed, and edit ctx.Document. Kit.Batch(ctx.Document!) rebuilds once. For AddDimension2, declare swInputDimValOnCreate in params.preferences and use Kit.Prefs.With. On failure, clean up the retained part.

Omit negotiation for verified routes. Find scripts with scripts_list. Closed STEP export needs one saved standalone part, an existing outputFolder and params.fileName.

    Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));

Legacy routes (open STEP on 2026, closed modifies-models): see their writeCapabilities entries.

Poll writes with sw_change(id). On lost acknowledgement, reuse requestKey and inputs. sw_undo_change restores backups; sw_cleanup_change closes owned artifacts.
