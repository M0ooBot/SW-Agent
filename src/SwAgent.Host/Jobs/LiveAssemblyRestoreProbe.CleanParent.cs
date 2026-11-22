#if HOLD_OFF_PROBE
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal sealed partial class LiveAssemblyRestoreProbe
{
    [ThreadStatic] private static (PublicBatchFixture Fixture, WriteRecoveryRequest Inverse)? _cleanParentRehearsal;

    internal static JsonObject RehearseCleanParent(AttachedInstance instance, DataRoot data,
        JsonElement payload, HiddenDoc<ModelDoc2> hidden, CancellationToken cancel)
    {
        var args = new Payload(payload, "rehearseCleanParent");
        _ = args.RequiredString("action");
        var mode = args.OptionalChoice("mode", "success", "success", "compensate", "put-back");
        var prior = args.OptionalString("changeId");
        args.RejectUnknown();
        var app = (ISldWorks)instance.App;
        var generation = FixtureGeneration.Read(app);
        if (_preparedPublicBatch is not { MatedNativeParent: true } fixture || fixture.Generation != generation ||
            _nativeParentLease is not { Saved: { } saved, SavedSource: { } savedSource } lease)
            throw new IOException("The exact active mated 20 mm / 25 mm test pair is required.");

        var attached = new InstanceRef(generation.Pid, generation.Started);
        using var folder = OutputDirectory.Pin(Path.GetDirectoryName(fixture.Parent)!, fixture.Directory);
        using var livePin = folder.OpenForBackup(Path.GetFileName(lease.Original.Path));
        using var diskPin = folder.OpenForBackup(Path.GetFileName(saved.Path));
        using var verification = ClosedStepAct.NewBackupDirectory(data, $"clean-parent-rehearsal-{Guid.NewGuid():N}");
        var source = new LiveAssemblyWriteScope(fixture.Parent, fixture.First, fixture.Second, instance);
        RequireParentArchives();
        var before = source.WithOwnedAssembly((parent, _, _) => ReadParent(parent), cancel);
        Require(before["liveMetres"]?.GetValue<double>() is { } live && Near(live, .020) &&
            before["saveFlag"]?.GetValue<bool>() == false && before["matchesArchivedLive"]?.GetValue<bool>() == true &&
            Near(saved.Metres, .025), "The exact protected clear divergent parent baseline is no longer present.");

        WriteRecoveryRequest previous;
        if (mode == "put-back")
        {
            if (_cleanParentRehearsal is not { } step || step.Fixture != fixture || prior is not null)
                throw new IOException("No successful same-worker disposable rehearsal can be put back.");
            previous = step.Inverse;
        }
        else
        {
            Require(prior is { Length: 28 } && prior.StartsWith("c_", StringComparison.Ordinal) &&
                JobId.TryParse("j_" + prior[2..], out _) && _cleanParentRehearsal is null,
                "The completed durable closed child batch is required for the disposable rehearsal.");
            using var record = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(data.ChangesDir, prior + ".json")));
            var approved = WriteActRequest.Parse(record.RootElement.GetProperty("approval"));
            if (record.RootElement.GetProperty("outcome").GetString() != "ok" || approved.ChangeId != prior ||
                approved.Plan.Instance != attached || approved.Plan.NativeBatch is not [var first, var second] ||
                !Paths.Equals(first.Source, fixture.First) || !Paths.Equals(second.Source, fixture.Second))
                throw new IOException("The closed batch does not bind both exact children on this generation.");
            previous = new(prior!, attached, first.OutputFolder, first.OutputIdentity, first.FileName, NativePart: true,
                NativeBatch: new(approved.PlanHash,
                    [new(first.OutputFolder, first.OutputIdentity, first.FileName), new(second.OutputFolder, second.OutputIdentity, second.FileName)]));
        }

        var preview = ClosedFileSetRestore.Inspect(previous, instance, data, cancel,
            new(fixture.Parent, verification, hidden, Guid.NewGuid(), CleanParentProbe: true));
        var plan = StepRestoreInputs.Read(preview["stepRestoreInputs"]!).Plan;
        RequireParentArchives();
        var proposed = "c_" + JobId.New().Value[2..];
        var request = WriteRestoreRequest.Parse(new WriteRestoreRequest(proposed, "clean-parent-rehearsal",
            Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan).ToPayload());
        var archives = (preview["nativeRestoreItems"] as JsonArray)!.Select(item =>
            item?["archive"]?.GetValue<string>() ?? throw new IOException("A verified child native archive is absent.")).ToArray();
        LoadedAssemblyRestoreEvidence.Remember(plan, instance, cancel);
        using var approval = LoadedAssemblyRestoreEvidence.Take(plan);
        var result = LoadedAssemblyRestoreAct.Run(request, instance, data, archives, hidden,
            _ => RequireParentArchives(), _ => RequireParentArchives(), point =>
            {
                RequireParentArchives();
                if (mode == "compensate" && point == "first-replacement")
                    throw new IOException("Synthetic disposable failure after the first exact child replacement.");
            }, approval, cancel, RequireParentArchives);
        var after = source.WithOwnedAssembly((parent, _, _) => ReadParent(parent), cancel, allowReleased: true);
        RequireParentArchives();
        result["beforeParent"] = before;
        result["afterParent"] = after;
        result["parentLiveArchive"] = lease.Original.Path;
        result["parentSavedArchive"] = saved.Path;
        var stage = result["stage"]?.GetValue<string>();
        if (stage == "verified" && mode == "success")
        {
            var batch = plan.NativeBatch!;
            _cleanParentRehearsal = (fixture, new(request.ChangeId, attached, plan.OutputFolder, plan.OutputIdentity,
                plan.FileName, NativePart: true, NativeBatch: new(request.PlanHash, batch.Files.Select(file => file.Scope).ToArray()),
                LoadedPrior: new(fixture.Parent, batch.Files[0], batch.Files[1], ParentDisk: plan.LoadedAssembly!.Disk,
                    ParentContentSha256: plan.LoadedAssembly.LiveContentSha256)));
        }
        else if (stage == "compensated" || stage == "verified" && mode == "put-back")
        {
            source.WithOwnedAssembly((_, first, second) =>
            {
                var left = ReadPart(first);
                var right = ReadPart(second);
                Require(Near(left.Depth, .030) && Near(right.Depth, .030) && !left.Dirty && !right.Dirty &&
                    FileFingerprint.Read(fixture.First) == lease.First && FileFingerprint.Read(fixture.Second) == lease.Second,
                    "The rehearsal did not return both children to their exact pre-restore states.");
                _nativeParentLease = lease with { FirstLive = left, SecondLive = right };
                _cleanParentRehearsal = null;
                return 0;
            }, cancel);
        }
        else if (stage == "partial" && result["failureStage"]?.GetValue<string>() == "release" &&
            after["matchesArchivedLive"]?.GetValue<bool>() == true && after["liveMetres"]?.GetValue<double>() is { } retainedOffset &&
            Near(retainedOffset, .020) && FileFingerprint.Read(fixture.First) == lease.First &&
            FileFingerprint.Read(fixture.Second) == lease.Second)
        {
            // Native read-only release can dirty the parent. Teardown is provable only while the
            // original bytes, both clean solids, the exact window and archived live parent agree.
            result["retainedCleanupEligible"] = source.WithOwnedAssembly((_, first, second) =>
            {
                var left = ReadPart(first);
                var right = ReadPart(second);
                if (left.Dirty || right.Dirty || left.Diagnostics != 0 || right.Diagnostics != 0 ||
                    !Near(left.Depth, .030) || !Near(right.Depth, .030) ||
                    !first.IsOpenedReadOnly() || second.IsOpenedReadOnly())
                    return false;
                _nativeParentLease = lease with { FirstLive = left, SecondLive = right, FirstReadOnly = true };
                return true;
            }, cancel, allowReleased: true);
        }
        return result;

        void RequireParentArchives()
        {
            folder.RequireCurrent();
            Require(MatchesPin(livePin.State, lease.Original.Disk) && MatchesPin(diskPin.State, saved.Disk) &&
                FileFingerprint.Read(lease.Original.Path) == lease.Original.Disk && FileFingerprint.Read(saved.Path) == saved.Disk &&
                FileFingerprint.Read(fixture.Parent) == savedSource,
                "The independently archived 20 mm live or exact 25 mm saved parent changed.");
        }

        JsonObject ReadParent(ModelDoc2 parent)
        {
            Require(lease.Scope.Identify(parent) == lease.Identity && lease.Scope.Active(app) == lease.Identity &&
                lease.Scope.Inventory(app).ToHashSet().SetEquals(lease.Documents), "The known parent or children changed identity.");
            var state = ReadModelState.Capture(parent, full: true, cancel);
            return new JsonObject
            {
                ["liveMetres"] = Offset(parent), ["saveFlag"] = state.Dirty, ["stamp"] = state.Stamp,
                ["matchesArchivedLive"] = SameParentOffsetContent(state, lease.Original.Observed),
                ["diskMetres"] = saved.Metres, ["diskSha256"] = savedSource.Sha256,
            };
        }
    }
}
#endif
