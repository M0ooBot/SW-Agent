Start with sw_status. Read native models through SolidWorks using sw_query with Kit.Read, sw_feature_tree, or sw_references. See kit_help for C# calls, including Kit.Read.Faces for bore geometry. Use db_search, db_entry, api_status and gotchas_for for API evidence.

Check sw_status.writeCapabilities for contracts, approval and recovery. Run synchronous C# in sw_run_snippet with explicit targets and effects. Where supported, set writeContract "agent-v1" and recoveryPolicy "agent-managed" if authorized or "verified-only" for verified reversal. Use checked Kit saves and exports. Get a documentRef with sw_describe_document and a checked live copy with sw_checkpoint_document. First native save requires tray approval and explicit overwrite for an occupied destination.

For isolated part creation, check writeCapabilities.isolatedPartCreation. Send sw_run_snippet with effects "edits-open-document", newDocument "part", writeContract "agent-v1" and recoveryPolicy "agent-managed". Edit ctx.Document. Creation needs no tray approval. On failure, use sw_cleanup_change for the retained part named in the result.

Omit negotiation for installed verified routes. See scripts_list for installed scripts. Closed STEP export needs one saved standalone part, an existing outputFolder and params.fileName. Use this body.

    Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));

Legacy open STEP on 2026 SP0 needs the sole open, active, rebuilt, writable, dirty standalone part, one visible solid, no sheets or references, and one Default configuration. Legacy modifies-models needs closed parts on the backup volume with params.dimension and params.metres, or params.feature and params.newName/params.folder.

Poll writes with sw_change(id). After acknowledgement loss, reuse requestKey with the same inputs. Check the outcome and live state before retrying. Review backup restore with sw_undo_change and owned artifact cleanup with sw_cleanup_change.
