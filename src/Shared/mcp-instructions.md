SW-Agent connects you to the SolidWorks running on your Windows desktop. Start with sw_status. Read models with sw_query (Kit.Read), sw_feature_tree or sw_references. See kit_help for Kit.Read.Faces (bore geometry) and other C# calls. For API evidence, use db_search, db_entry, api_status and gotchas_for.

Check sw_status.writeCapabilities for contracts, approval and recovery. Run synchronous C# with explicit targets and effects in sw_run_snippet. Where supported, use writeContract "agent-v1" and recoveryPolicy "agent-managed" if authorized or "verified-only" for verified reversal. Use checked Kit saves and exports. Use sw_describe_document for a documentRef and sw_checkpoint_document for a checked live copy. First native save needs tray approval and explicit overwrite for an occupied path.

For isolated part creation, check writeCapabilities.isolatedPartCreation. Send sw_run_snippet with effects "edits-open-document", newDocument "part", writeContract "agent-v1" and recoveryPolicy "agent-managed". Edit ctx.Document. Creation needs no tray approval. On failure, use sw_cleanup_change for the retained part named in the result.

Omit negotiation for verified routes in writeCapabilities. Discover scripts with scripts_list. Closed STEP export needs one saved standalone part, an existing outputFolder and params.fileName.

    Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));

Legacy open STEP on 2026 SP0 needs the sole open, active, rebuilt, writable, dirty standalone part, one visible solid, no sheets or references, and one Default configuration. Legacy modifies-models needs closed parts on the backup volume with params.dimension and params.metres, or params.feature and params.newName/params.folder.

Poll writes with sw_change(id). After acknowledgement loss, reuse requestKey with the same inputs. Check outcome and live state before retrying. Review backup restore with sw_undo_change and owned artifact cleanup with sw_cleanup_change.
