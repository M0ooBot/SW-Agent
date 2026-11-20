SW-Agent connects you to the SolidWorks running on the user's Windows desktop. Start with sw_status. Use sw_query for reads (C# over Kit.Read; kit_help documents it), or sw_feature_tree and sw_references for those two. Use scripts_list for the installed scripts and their parameters. On a compatible worker, sw_run_script handles read-only scripts with explicit targets, reviewed convert-step dry runs and guarded export-closed-step, export-closed-step-ap214, set-closed-part-dimension, rename-closed-part-feature and group-closed-part-feature scripts when installed. For a guarded STEP snippet, use Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName"))); with the declared target and output. To request AP214 explicitly, wrap that statement in Kit.Prefs.With(swUserPreferenceIntegerValue_e.swStepAP, 214, () => { ... }); on a compatible worker. Before writing SolidWorks API code, look it up with db_search, db_entry, api_status and gotchas_for. Every call is self-contained. If a call returns {pending: true, id}, poll sw_change(id) or use sw_cancel(id). Never read or edit SolidWorks model files directly.

The supported closed STEP snippet supplies one closed standalone part in targets, one existing outputFolder and params.fileName as a single STEP filename. Use the following exact body.

    Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));

The approval lists existing output entries that the worker inventories and backs up. The export publishes only the selected STEP. Use sw_undo_change with the backup route to request a separate confirmed restore for an eligible STEP change.

On a compatible worker, a modifies-models snippet can set the same driving length in multiple independent closed parts on the backup volume. Supply the ordered paths in targets, the full dimension name in params.dimension and its positive length in metres in params.metres. Omit outputFolder. Use this exact body for two or more parts.

    foreach (var target in ctx.Params.GetFiles("targets")) { Kit.Docs.EditClosedPart(target, part => { using (Kit.Batch(part)) { Kit.Features.SetDrivingDimension(part, ctx.Params.GetString("dimension"), ctx.Params.GetNumber("metres")); } Kit.Docs.Save(part); }); }

One approval covers every part. The result lists each file and its retained backup. Use sw_undo_change to review and confirm restoration of the file set.
