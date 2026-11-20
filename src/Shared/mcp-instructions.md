SW-Agent connects you to the SolidWorks running on your Windows desktop. Start with sw_status. Use sw_query with Kit.Read for reads, or sw_feature_tree and sw_references. See kit_help for the C# wrapper. Before writing SolidWorks API code, use db_search, db_entry, api_status and gotchas_for. Never read or edit native model files directly.

Use scripts_list for installed scripts and parameters. Compatible workers support read-only scripts with explicit targets, convert-step dry runs, and the reviewed export-closed-step, export-closed-step-ap214, set-closed-part-dimension, set-linked-part-dimension, rename-closed-part-feature and group-closed-part-feature writes when installed.

For a writes-new-files STEP snippet, supply one independent closed part in targets, an existing outputFolder and params.fileName as one STEP filename. Use this exact body.

    Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));

To request AP214 explicitly, wrap that body in Kit.Prefs.With(swUserPreferenceIntegerValue_e.swStepAP, 214, () => { ... }); on a compatible worker. The approval lists the output tree that is backed up. The export publishes the selected STEP.

A native modifies-models snippet can set one driving length in multiple independent closed parts on the backup volume. Supply their ordered paths in targets, the full dimension name in params.dimension and a positive length in metres in params.metres. Omit outputFolder. For two or more parts use this exact body.

    foreach (var target in ctx.Params.GetFiles("targets")) { Kit.Docs.EditClosedPart(target, part => { using (Kit.Batch(part)) { Kit.Features.SetDrivingDimension(part, ctx.Params.GetString("dimension"), ctx.Params.GetNumber("metres")); } Kit.Docs.Save(part); }); }

One approval lists every part. Poll a pending change with sw_change(id) or cancel with sw_cancel(id). Use sw_undo_change to review and confirm an eligible backup restore.
