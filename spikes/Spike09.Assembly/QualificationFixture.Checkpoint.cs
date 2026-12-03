using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes.Spike09;

internal static partial class QualificationFixture
{
    internal sealed record CheckpointReplay(string Case, int PriorPid, string ChangeId, string Copy, string[] Parts,
        IReadOnlyDictionary<string, string> Hashes, JsonElement Baseline);

    internal static CheckpointReplay ReadCheckpointReplay(string receiptPath, string receiptHash, SwVersion version, string revision)
    {
        var caseMatch = MatrixReceiptPath().Match(receiptPath);
        Check(caseMatch.Success && caseMatch.Groups[1].Value == ((int)version).ToString(CultureInfo.InvariantCulture) &&
            IsDigest(receiptHash), "Use the exact guarded clean or dirty installed matrix receipt and its SHA-256.");
        string matrixCase = caseMatch.Groups[2].Value.ToLowerInvariant();
        var bytes = File.ReadAllBytes(OrdinaryPath(receiptPath));
        Check(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).Equals(receiptHash, StringComparison.OrdinalIgnoreCase),
            "The installed matrix receipt does not match its pinned SHA-256.");
        using var parsed = JsonDocument.Parse(bytes);
        var root = parsed.RootElement;
        var ready = root.GetProperty("fixtureReady");
        int priorPid = ready.GetProperty("pid").GetInt32();
        long priorTicks = ready.GetProperty("utcStartTicks").GetInt64();
        string target = Text(ready, "target");
        var familyMatch = FixturePath().Match(target);
        Check(familyMatch.Success && familyMatch.Groups[1].Value == ((int)version).ToString(CultureInfo.InvariantCulture) &&
            root.GetProperty("passed").GetBoolean() && Text(root, "matrixCase") == matrixCase &&
            root.GetProperty("pid").GetInt32() == priorPid && Text(root, "expectedRevision") == revision &&
            Text(ready, "revision") == revision && Text(ready, "fixtureState") == "clean",
            "The installed matrix and native fixture do not identify the requested case and revision.");
        _ = OrdinaryPath(target);
        string folder = Path.GetDirectoryName(target)!;
        string[] parts = PartNames.Select(name => OrdinaryPath(Path.Combine(folder, name))).ToArray();
        var family = parts.Append(target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var locks = family.Select(path => Path.Combine(folder, "~$" + Path.GetFileName(path))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Check(family.SetEquals(Directory.EnumerateFileSystemEntries(folder).Where(path => !locks.Contains(path))) &&
            family.SetEquals(ready.GetProperty("hashes").EnumerateObject().Select(item => item.Name)),
            "The saved fixture inventory must be the exact Drive family and its optional native lock entries.");
        foreach (var path in locks.Where(Path.Exists))
            Check(File.Exists(OrdinaryPath(path)) && File.GetAttributes(path).HasFlag(FileAttributes.Hidden),
                "An optional expected native lock entry does not match the disposable family.");
        var hashes = ready.GetProperty("hashes").EnumerateObject()
            .ToDictionary(item => item.Name, item => item.Value.GetString()!, StringComparer.OrdinalIgnoreCase);

        var release = Text(ready, "release");
        Check(NativeReleasePath().IsMatch(release), "The original native fixture release receipt has an invalid path.");
        _ = OrdinaryPath(release);
        using var lifecycle = ReadNativeLifecycle(Path.Combine(Path.GetDirectoryName(release)!, "spike09.jsonl"));
        var entries = lifecycle.RootElement.EnumerateArray().ToArray();
        JsonElement Event(string name) => entries.Single(item => Text(item, "ev") == name);
        var discarded = Event("qualificationFixture.discarded");
        var stopped = Event("stop.done");
        Check(JsonElement.DeepEquals(Event("qualificationFixture.ready"), ready) &&
            Event("qualificationFixture.finished").GetProperty("changedSavedFiles").GetArrayLength() == 0 &&
            discarded.GetProperty("pid").GetInt32() == priorPid && discarded.GetProperty("documentCount").GetInt32() == 0 &&
            stopped.GetProperty("pid").GetInt32() == priorPid && stopped.GetProperty("exited").GetBoolean(),
            "The original owned fixture must retire its unchanged family and exit before checkpoint reopen.");
        using (var prior = Process.GetProcessesByName("SLDWORKS").SingleOrDefault(process => process.Id == priorPid))
            Check(prior is null || prior.StartTime.ToUniversalTime().Ticks != priorTicks, "The original SolidWorks generation is still running.");

        string instance = Text(root, "instance");
        Check(Regex.IsMatch(instance, @"^e3assemblyedit[a-f0-9]{10}$", RegexOptions.CultureInvariant),
            "The receipt must identify an isolated installed X3.2 instance.");
        string data = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), $"SwAgentData-{instance}");
        var edit = root.GetProperty("insertSavedOccurrenceWithTwoMates");
        string changeId = Text(edit, "changeId");
        Check(Regex.IsMatch(changeId, @"^c_[0-9A-HJKMNP-TV-Z]{26}$", RegexOptions.CultureInvariant) &&
            edit.GetProperty("ok").GetBoolean() && Text(edit, "route") == "live-assembly-edit" && Text(edit, "revision") == revision,
            "The matrix did not report a successful installed live assembly insertion change.");
        using var durable = JsonDocument.Parse(File.ReadAllBytes(OrdinaryPath(Path.Combine(data, "changes", changeId + ".json"))));
        var change = durable.RootElement;
        var approval = change.GetProperty("approval");
        var plan = approval.GetProperty("plan");
        var generation = change.GetProperty("instance");
        Check(Text(change, "id") == changeId && Text(change, "tool") == "sw_run_snippet" &&
            generation.GetProperty("pid").GetInt32() == priorPid &&
            generation.GetProperty("started").GetDateTimeOffset().UtcTicks == priorTicks &&
            Text(approval, "planHash") == Text(edit, "planHash") &&
            Text(plan, "route") == "live-assembly-edit" && Text(plan, "revision") == revision &&
            SamePath(Text(plan, "source"), target) && Text(change.GetProperty("stages").EnumerateArray().Last(), "stage") == "done",
            "The durable installed change does not match the receipt's route, source, revision or process generation.");

        var checkpoint = edit.GetProperty("checkpoint");
        string checkpointId = Text(checkpoint, "checkpointId");
        Check(Regex.IsMatch(checkpointId, @"^checkpoint-[a-f0-9]{32}$", RegexOptions.CultureInvariant) &&
            checkpointId == Text(edit, "checkpointId") && Text(checkpoint, "recoveryGuarantee") == "manual-assembly-copy" &&
            IsDigest(Text(checkpoint, "sha256")) && IsDigest(Text(checkpoint, "liveContentSha256")),
            "The installed edit did not retain a valid assembly checkpoint.");
        string backup = Path.Combine(data, "backups", changeId, checkpointId);
        string copy = OrdinaryPath(Path.Combine(backup, checkpointId + ".sldasm"));
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(OrdinaryPath(Path.Combine(backup, "checkpoint.json"))));
        var baseline = root.GetProperty(matrixCase == "dirty" ? "dirtyAssemblyBeforeInsert" : "matrixInitial");
        Check(SamePath(copy, Text(checkpoint, "copyPath")) && JsonElement.DeepEquals(checkpoint, manifest.RootElement) &&
            JsonElement.DeepEquals(checkpoint, change.GetProperty("report").GetProperty("checkpoint")) &&
            JsonElement.DeepEquals(checkpoint, root.GetProperty("checkedCopies").GetProperty(changeId)) &&
            JsonElement.DeepEquals(checkpoint.GetProperty("document"), baseline.GetProperty("document")) &&
            SamePath(Text(checkpoint.GetProperty("document"), "path"), target) &&
            checkpoint.GetProperty("document").GetProperty("dirty").GetBoolean() == (matrixCase == "dirty") &&
            string.Equals(Text(checkpoint.GetProperty("sourceDisk"), "sha256"), hashes[target], StringComparison.OrdinalIgnoreCase),
            "The retained assembly checkpoint, prior native state, and durable manifest do not agree.");
        var before = baseline.GetProperty("result");
        var planes = before.GetProperty("planes").EnumerateArray().Select(item => item.GetString()!).ToHashSet(StringComparer.Ordinal);
        var mates = before.GetProperty("mates").EnumerateArray().Select(item => Text(item, "name")).ToHashSet(StringComparer.Ordinal);
        var occurrences = baseline.GetProperty("occurrences").EnumerateArray().ToArray();
        var created = edit.GetProperty("created");
        Check(planes.SetEquals(["Front Plane", "Top Plane", matrixCase == "dirty" ? "X3MatrixRenamedPlane" : "Right Plane"]) &&
            mates.Contains("X3MatrixUnsaved") == (matrixCase == "dirty") &&
            parts.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(occurrences.Select(item => Text(item, "path"))) &&
            created.GetProperty("components").GetArrayLength() == 1 && created.GetProperty("mates").GetArrayLength() == 2 &&
            !occurrences.Any(item => Text(item, "name") == Text(created.GetProperty("components")[0], "name")) &&
            !created.GetProperty("mates").EnumerateArray().Any(item => mates.Contains(Text(item, "name"))),
            "The native expectation is missing an original witness or includes an object inserted by the later change.");
        hashes.Add(copy, Text(checkpoint, "sha256"));
        VerifyHashes(hashes);
        return new(matrixCase, priorPid, changeId, copy, parts, hashes, baseline.Clone());
    }

    internal static async Task ReopenCheckpoint(SwSession session, JsonLog log, CheckpointReplay replay, bool preloadParts, CancellationToken cancel)
    {
        var family = replay.Parts.Append(replay.Copy).ToHashSet(StringComparer.OrdinalIgnoreCase);
        await session.Run(app =>
        {
            var before = Snap.Of(app);
            Check(before.Pid == session.Pid && before.Pid != replay.PriorPid && before.Readable && before.Documents.Count == 0,
                "The independently owned replay process must have an empty readable inventory.");
            log.Event("checkpointReplay.emptyBefore", new { session.Pid, session.Revision, replay.Case, replay.ChangeId });
            VerifyHashes(replay.Hashes);
            foreach (string part in replay.Parts)
                RequireDependencies(app, OrdinaryPath(part), []);
            RequireDependencies(app, OrdinaryPath(replay.Copy), replay.Parts);
            foreach (var path in family)
                OwnDocuments.ClaimFile(path);
            try
            {
                using var com = new ComScope();
                var preloaded = new Dictionary<string, ModelDoc2>(StringComparer.OrdinalIgnoreCase);
                if (preloadParts)
                {
                    foreach (string part in replay.Parts)
                    {
                        cancel.ThrowIfCancellationRequested();
                        var input = Docs.Open(app, part, swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly);
                        Check(input.Ok && input.Errors == 0 && input.Warnings == 0 && input.ReadOnly == true,
                            $"The exact standalone part '{part}' could not preload read-only ({input.Errors}/{input.Warnings}).");
                        var child = com.Add(Docs.Find(app, part));
                        Check(child is PartDoc && SamePath(child.GetPathName(), part) && child.IsOpenedReadOnly() && !child.GetSaveFlag(),
                            $"The preloaded model does not identify the exact clean standalone part '{part}'.");
                        preloaded.Add(part, child!);
                        var partial = Snap.Of(app);
                        Check(partial.Readable && preloaded.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase)
                            .SetEquals(partial.Documents.Select(item => item.Path)),
                            "The worker reopened a document outside the expected family during preload.");
                    }
                    VerifyHashes(replay.Hashes);
                    log.Event("checkpointReplay.preloaded", new { documents = Snap.Of(app).Documents, readOnly = true });
                }
                var opened = Docs.Open(app, replay.Copy, swOpenDocOptions_e.swOpenDocOptions_Silent |
                    swOpenDocOptions_e.swOpenDocOptions_ReadOnly | swOpenDocOptions_e.swOpenDocOptions_OverrideDefaultLoadLightweight);
                Check(opened.Ok && opened.Errors == 0 && opened.Warnings == 0 && opened.ReadOnly == true,
                    $"The retained checkpoint did not reopen cleanly and read-only ({opened.Errors}/{opened.Warnings}).");
                var now = Snap.Of(app);
                Check(now.Readable && family.SetEquals(now.Documents.Select(item => item.Path)) &&
                    now.Documents.All(item => item.Dirty == false),
                    "The checkpoint must load only the three exact saved child paths and start clean on disk.");
                var model = com.Add(Docs.Find(app, replay.Copy)) ?? throw new IOException("The exact retained checkpoint was not open.");
                Check(model is AssemblyDoc && model.IsOpenedReadOnly() && SamePath(model.GetPathName(), replay.Copy),
                    "The native assembly did not bind the exact retained checkpoint.");
                log.Event("checkpointReplay.opened", new { opened.Path, opened.ReadOnly, opened.Visible,
                    documents = now.Documents });
                CompareReplay(model, replay.Baseline, preloaded, log, com);
                VerifyHashes(replay.Hashes);
            }
            finally
            {
                CloseFamily(app, replay.Copy, replay.Parts, family);
            }
            VerifyHashes(replay.Hashes);
            log.Event("checkpointReplay.verified", new { session.Pid, session.Revision, replay.Case, replay.ChangeId,
                checkpoint = replay.Copy, preloadParts, hashes = replay.Hashes, documentCount = 0 });
            return true;
        }).WaitAsync(TimeSpan.FromMinutes(2), cancel);
    }

    private static void CompareReplay(ModelDoc2 model, JsonElement baseline, Dictionary<string, ModelDoc2> preloaded, JsonLog log, ComScope com)
    {
        const double tolerance = 1e-9;
        var occurrenceRows = baseline.GetProperty("occurrences").EnumerateArray()
            .ToDictionary(row => Text(row, "name"), StringComparer.Ordinal);
        var assembly = (AssemblyDoc)model;
        var native = assembly.GetComponents(false) as object[] ?? throw new IOException("The native occurrence inventory is unreadable.");
        Check(native.Length == occurrenceRows.Count && native.Length == assembly.GetComponentCount(false),
            "The reopened checkpoint has a different occurrence count.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var configuration = com.Add(com.Add(model.ConfigurationManager).ActiveConfiguration).Name;
        Check(configuration == Text(baseline.GetProperty("document"), "configuration"), "The reopened configuration changed.");
        double largest = 0;
        foreach (var item in native)
        {
            var component = com.Add((Component2)item);
            var name = component.Name2;
            Check(seen.Add(name) && occurrenceRows.ContainsKey(name), $"Unexpected occurrence '{name}' in the retained checkpoint.");
            var prior = occurrenceRows[name];
            var linked = com.Add(component.GetModelDoc2() as ModelDoc2);
            string path = Text(prior, "path");
            var actual = new
            {
                path = component.GetPathName(),
                linkedPath = linked?.GetPathName(),
                linkedReadOnly = linked?.IsOpenedReadOnly(),
                linkedDirty = linked?.GetSaveFlag(),
                configuration = component.ReferencedConfiguration,
                suppression = component.GetSuppression2(),
                fixedPosition = component.IsFixed(),
                virtualComponent = component.IsVirtual,
                preloadedIdentity = preloaded.Count == 0 ? (bool?)null :
                    linked is not null && preloaded.TryGetValue(path, out var child) && SameIdentity(linked, child),
            };
            var expectedState = new
            {
                path,
                linkedPath = path,
                linkedReadOnly = true,
                linkedDirty = false,
                configuration = Text(prior, "configuration"),
                suppression = prior.GetProperty("suppression").GetInt32(),
                fixedPosition = prior.GetProperty("fixed").GetBoolean(),
                virtualComponent = prior.GetProperty("virtual").GetBoolean(),
                preloadedIdentity = preloaded.Count == 0 ? (bool?)null : true,
            };
            var failed = new List<string>();
            if (!SamePath(actual.path, expectedState.path)) failed.Add("path");
            if (actual.linkedPath is null || !SamePath(actual.linkedPath, expectedState.linkedPath)) failed.Add("linkedPath");
            if (actual.linkedReadOnly != expectedState.linkedReadOnly) failed.Add("linkedReadOnly");
            if (actual.linkedDirty != expectedState.linkedDirty) failed.Add("linkedDirty");
            if (actual.configuration != expectedState.configuration) failed.Add("configuration");
            if (actual.suppression != expectedState.suppression) failed.Add("suppression");
            if (actual.fixedPosition != expectedState.fixedPosition) failed.Add("fixed");
            if (actual.virtualComponent != expectedState.virtualComponent) failed.Add("virtual");
            if (actual.preloadedIdentity != expectedState.preloadedIdentity) failed.Add("preloadedIdentity");
            log.Event("checkpointReplay.occurrence", new { name, expected = expectedState, actual, failedFields = failed });
            Check(failed.Count == 0, $"The reopened native occurrence '{name}' changed {string.Join(", ", failed)}.");
            var transform = com.Add(component.Transform2).ArrayData as double[] ??
                throw new IOException($"The reopened occurrence '{name}' has no transform.");
            var exact = prior.GetProperty("transform").EnumerateArray().Select(item => item.GetDouble()).ToArray();
            Check(transform.Length == 16 && exact.Length == 16, "An occurrence transform was malformed.");
            for (int i = 0; i < transform.Length; i++)
            {
                var delta = Math.Abs(transform[i] - exact[i]);
                Check(delta <= tolerance, $"The reopened occurrence '{name}' moved from the captured pose.");
                largest = Math.Max(largest, delta);
            }
        }
        var expected = baseline.GetProperty("result");
        var expectedMates = expected.GetProperty("mates").EnumerateArray().ToDictionary(row => Text(row, "name"), StringComparer.Ordinal);
        var mates = new HashSet<string>(StringComparer.Ordinal);
        var planes = new HashSet<string>(StringComparer.Ordinal);
        for (var feature = com.Add(model.FirstFeature() as Feature); feature is not null; feature = com.Add(feature.GetNextFeature() as Feature))
        {
            if (feature.GetTypeName2() == "RefPlane")
                Check(planes.Add(feature.Name), "The reopened assembly repeated a plane name.");
            if (feature.GetTypeName2() != "MateGroup")
                continue;
            for (var mate = com.Add(feature.GetFirstSubFeature() as Feature); mate is not null; mate = com.Add(mate.GetNextSubFeature() as Feature))
            {
                if (!mate.GetTypeName2().StartsWith("Mate", StringComparison.Ordinal))
                    continue;
                Check(mates.Add(mate.Name) && expectedMates.ContainsKey(mate.Name), $"Unexpected native mate '{mate.Name}'.");
                var prior = expectedMates[mate.Name];
                var error = mate.GetErrorCode2(out bool warning);
                Check(mate.GetTypeName2() == Text(prior, "type") && error == prior.GetProperty("error").GetInt32() &&
                    warning == prior.GetProperty("warning").GetBoolean() && mate.IsSuppressed() == prior.GetProperty("suppressed").GetBoolean(),
                    $"The reopened native mate '{mate.Name}' changed type, suppression or diagnostic state.");
                var expectedDimensions = prior.GetProperty("dimensions").EnumerateArray().Select(item => item.GetDouble()).ToArray();
                var dimensions = new List<double>();
                for (var dim = com.Add(mate.GetFirstDisplayDimension() as DisplayDimension); dim is not null;
                     dim = com.Add(mate.GetNextDisplayDimension(dim) as DisplayDimension))
                    dimensions.Add(com.Add(dim.GetDimension2(0) as Dimension)!.SystemValue);
                Check(dimensions.Count == expectedDimensions.Length &&
                    dimensions.Order().Zip(expectedDimensions.Order(), (left, right) => Math.Abs(left - right) <= tolerance).All(equal => equal),
                    $"The reopened native mate '{mate.Name}' changed dimensions.");
            }
        }
        Check(mates.SetEquals(expectedMates.Keys) &&
            planes.SetEquals(expected.GetProperty("planes").EnumerateArray().Select(item => item.GetString()!)),
            "The reopened assembly lost a prior plane or mate.");
        var equations = com.Add(model.GetEquationMgr());
        var rows = expected.GetProperty("equations").EnumerateArray().ToArray();
        Check(equations.GetCount() == rows.Length, "The reopened equation table changed length.");
        for (int index = 0; index < rows.Length; index++)
            Check(equations.get_Equation(index) == Text(rows[index], "text") &&
                equations.get_GlobalVariable(index) == rows[index].GetProperty("global").GetBoolean() &&
                Math.Abs(equations.get_Value(index) - rows[index].GetProperty("value").GetDouble()) <= tolerance,
                "The reopened native equation table changed.");
        log.Event("checkpointReplay.snapshot", new { configuration, planes, mates, occurrences = seen,
            equationCount = rows.Length, largestTransformDelta = largest, tolerance });
    }

    private static JsonDocument ReadNativeLifecycle(string path) =>
        JsonDocument.Parse("[" + string.Join(",", File.ReadLines(OrdinaryPath(path)).Where(line => line.Length != 0)) + "]");

    private static string OrdinaryPath(string path)
    {
        string full = Path.GetFullPath(path);
        Check(Path.IsPathFullyQualified(path) && SamePath(full, path), "The guarded checkpoint replay requires an exact canonical path.");
        for (string? item = full; item is not null; item = Path.GetDirectoryName(item))
            Check((File.GetAttributes(item) & FileAttributes.ReparsePoint) == 0, "The guarded replay path passes through a reparse point.");
        return full;
    }

    private static void VerifyHashes(IReadOnlyDictionary<string, string> hashes)
    {
        foreach (var pair in hashes)
            Check(IsDigest(pair.Value) && string.Equals(Hash(OrdinaryPath(pair.Key)), pair.Value, StringComparison.OrdinalIgnoreCase),
                $"The pinned saved file bytes changed for '{pair.Key}'.");
    }

    private static bool SameIdentity(ModelDoc2 first, ModelDoc2 second)
    {
        IntPtr a = Marshal.GetIUnknownForObject(first);
        try
        {
            IntPtr b = Marshal.GetIUnknownForObject(second);
            try { return a == b; }
            finally { Marshal.Release(b); }
        }
        finally { Marshal.Release(a); }
    }

    private static bool IsDigest(string digest) => digest.Length == 64 && digest.All(char.IsAsciiHexDigit);
    private static string Text(JsonElement parent, string key) => parent.GetProperty(key).GetString() ??
        throw new InvalidOperationException($"The guarded receipt is missing '{key}'.");
    private static bool SamePath(string a, string b) => StringComparer.OrdinalIgnoreCase.Equals(a, b);
    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new IOException(message);
    }

    [GeneratedRegex(@"^C:\\SwAgentBuild\\x3-assembly-prod\\matrix-(2024|2026)-[a-f0-9]{12}\\(clean|dirty)[.]json$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MatrixReceiptPath();

    [GeneratedRegex(@"^C:\\SwAgentBuild\\x3-assembly-runs\\(2024|2026)-[a-f0-9]{32}\\data\\runs\\[0-9]{8}-[0-9]{6}-spike09\\release-fixture$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NativeReleasePath();
}
