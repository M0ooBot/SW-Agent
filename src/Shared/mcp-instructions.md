SW-Agent connects you to the SolidWorks on your desktop. Start with sw_status. Read models with sw_query (Kit.Read), sw_feature_tree or sw_references. See kit_help for C# calls, including Kit.Read.Faces. For API evidence use db_search, db_entry, api_status and gotchas_for.

Check sw_status.writeCapabilities for contracts, approval and recovery. sw_run_snippet runs synchronous C# with explicit targets and effects. Where supported, use writeContract "agent-v1" and recoveryPolicy "agent-managed" if authorized or "verified-only" for verified reversal. Use checked Kit saves and exports. Get documentRef with sw_describe_document and a checked copy with sw_checkpoint_document. First native save needs tray approval and explicit overwrite for an occupied path.

To create a part, check writeCapabilities.isolatedPartCreation. Use agent-v1 with edits-open-document, newDocument "part", and agent-managed. Edit ctx.Document. Kit.Batch(ctx.Document!) rebuilds once and journals CommandInProgress. For AddDimension2, declare swInputDimValOnCreate in params.preferences and use Kit.Prefs.With. No tray prompt. On failure, use sw_cleanup_change on the retained part.

Omit negotiation for verified routes in writeCapabilities. Discover scripts with scripts_list. Closed STEP export needs one saved standalone part, an existing outputFolder and params.fileName.

    Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));

Legacy open STEP on SolidWorks 2026 needs the sole open, active, rebuilt, writable, dirty standalone part, one visible solid, no sheets or references, and one Default configuration. Legacy modifies-models needs closed parts on the backup volume with params.dimension and params.metres, or params.feature and params.newName/params.folder.

Poll writes with sw_change(id). On lost acknowledgement, reuse requestKey and inputs. Check outcome and live state before retrying. Use sw_undo_change for backup restore and sw_cleanup_change for owned artifacts.
