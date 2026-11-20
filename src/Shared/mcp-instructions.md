SW-Agent connects you to the SolidWorks running on the user's Windows desktop. Start with sw_status. Use sw_query for reads (C# over Kit.Read; kit_help documents it), or sw_feature_tree and sw_references for those two. Use sw_run_script for installed read-only scripts with explicit targets, a reviewed convert-step dry run, or a reviewed export-closed-step script on a compatible worker. Use scripts_list for parameters. A compatible worker can also request user confirmation for a guarded closed-part STEP export through sw_run_snippet. Before writing SolidWorks API code, look it up with db_search, db_entry, api_status and gotchas_for. Every call is self-contained. If a call returns {pending: true, id}, poll sw_change(id) or use sw_cancel(id). Never read or edit SolidWorks model files directly.

The supported closed STEP snippet supplies one closed standalone part in targets, one existing outputFolder and params.fileName as a single STEP filename. Use the following exact body.

    Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));

The approval lists existing output entries that the worker inventories and backs up. The export publishes only the selected STEP. Use sw_undo_change with the backup route to request a separate confirmed restore for an eligible STEP change.
