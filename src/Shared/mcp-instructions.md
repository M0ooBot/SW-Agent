SW-Agent connects you to the SolidWorks running on your Windows desktop. Start with sw_status. Use sw_query with Kit.Read, sw_feature_tree, or sw_references for reads. See kit_help for the C# wrapper. Consult db_search, db_entry, api_status and gotchas_for for API evidence. Access native models through SolidWorks.

When sw_status.writeCapabilities advertises agent-v1 for the intended route, use sw_run_snippet with synchronous C#, explicit targets and effects, writeContract "agent-v1", and recoveryPolicy "agent-managed" where authorized or "verified-only" when verified reversal is required. Use checked Kit boundaries for persistent saves and exports. Use sw_describe_document for a scoped documentRef and sw_checkpoint_document for a supported checked live copy. Check approval and recovery conditions for the attached worker. First native save requires tray approval and an explicit overwrite request for an occupied destination.

For isolated new-part creation, check sw_status.writeCapabilities.isolatedPartCreation. Send sw_run_snippet with effects "edits-open-document", newDocument "part", writeContract "agent-v1", and recoveryPolicy "agent-managed". Use ctx.Document to edit the worker-created part. Creation needs no tray approval. A study part retained after a failure is named in the result and can be removed through sw_cleanup_change.

Omitting negotiation keeps installed verified behavior. Use scripts_list for installed shortcuts. For a closed-part STEP export, supply one saved standalone part, an existing outputFolder and params.fileName. The supported body is:

    Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));

The legacy 2026 SP0 open STEP route requires the sole open, active, rebuilt, writable, dirty standalone part with one visible solid, no sheet bodies or references, and one Default configuration. For legacy modifies-models, supply closed parts on the backup volume with params.dimension and params.metres, or params.feature and params.newName/params.folder.

Poll pending writes with sw_change(id). A matching requestKey recovers an agent-v1 change after acknowledgement loss. Inspect the existing outcome and live state before retrying. Use sw_undo_change to review an eligible backup restore and sw_cleanup_change to review selected owned artifacts.
