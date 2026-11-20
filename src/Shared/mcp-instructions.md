SW-Agent connects you to the SolidWorks running on your Windows desktop. Start with sw_status. Use sw_query with Kit.Read for reads, or sw_feature_tree and sw_references. See kit_help for the C# wrapper. Before writing SolidWorks API code, use db_search, db_entry, api_status and gotchas_for. Never read or edit native model files directly.

Use scripts_list for installed scripts and parameters. Compatible workers run read-only scripts, convert-step dry runs, and reviewed closed-file writes.

For a writes-new-files STEP snippet, supply one independent closed part in targets, an existing outputFolder and one STEP filename in params.fileName. This body exports it.

    Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));

To request AP214, set params.stepProtocol to 214 and wrap the export in Kit.Prefs.With(swUserPreferenceIntegerValue_e.swStepAP, 214, () => { ... });.

For modifies-models, omit outputFolder. Supply closed parts on the backup volume, params.dimension and params.metres. For rename or grouping of one feature use params.feature with params.newName or params.folder. This body sets a dimension in each target.

    foreach (var target in ctx.Params.GetFiles("targets")) { Kit.Docs.EditClosedPart(target, part => { using (Kit.Batch(part)) { Kit.Features.SetDrivingDimension(part, ctx.Params.GetString("dimension"), ctx.Params.GetNumber("metres")); } Kit.Docs.Save(part); }); }

Snippets require approval and run trusted C#. Verification covers the approved files. Poll with sw_change(id), cancel with sw_cancel(id), or review a backup restore with sw_undo_change.
