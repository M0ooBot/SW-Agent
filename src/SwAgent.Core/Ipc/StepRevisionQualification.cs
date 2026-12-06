using System.Collections.ObjectModel;
using System.Globalization;
using SwAgent.Core.Safety;

namespace SwAgent.Core.Ipc;

/// <summary>Recorded evidence for a route on a specific SolidWorks revision.</summary>
public sealed record RevisionEvidence(string Revision, string Evidence, IReadOnlyList<string> ChangeIds);

/// <summary>A failure of a route demonstrated on one exact revision.</summary>
/// <param name="Revision">The exact revision on which the failure was observed.</param>
/// <param name="Reason">What failed.</param>
/// <param name="Evidence">A link to the recorded failure. A limit without such a record must not exist.</param>
public sealed record RevisionLimit(string Revision, string Reason, string Evidence);

/// <summary>The revision policy and evidence for one write capability.</summary>
/// <remarks>
/// Evidence on one service pack counts for every service pack of the same SolidWorks major version (2024 is 32.x,
/// 2026 is 34.x). An open row runs on any attached revision. A verified-only row runs on any revision whose major has
/// recorded evidence. A known limit refuses only its exact revision, and only with a recorded failure.
/// </remarks>
public sealed record RevisionPolicy(bool Open, IReadOnlyList<RevisionEvidence> Verified, IReadOnlyList<RevisionLimit> KnownLimits,
    bool RequiresAttachment = true)
{
    /// <summary>The demonstrated failure that refuses this route on the exact revision, or null.</summary>
    /// <remarks>Revisions compare as versions, so "34.1.1" and "34.01.1" name the same revision.</remarks>
    public RevisionLimit? LimitOn(string? revision) => KnownLimits.FirstOrDefault(limit =>
        Version.TryParse(limit.Revision, out var limited) && Version.TryParse(revision, out var attached)
            ? limited == attached : string.Equals(limit.Revision, revision, StringComparison.Ordinal));

    /// <summary>Whether recorded evidence covers the revision's major version.</summary>
    public bool IsVerifiedOn(string? revision) =>
        Verified.Any(item => StepRevisionQualification.SameMajor(item.Revision, revision));

    /// <summary>Explain why the route cannot run on this attachment, or return null when it may.</summary>
    public string? Refusal(string? revision, string capability)
    {
        if (LimitOn(revision) is { } limit)
            return StepRevisionQualification.DescribeRefusal(revision, capability, $"{limit.Reason} Evidence: {limit.Evidence}.");
        if (RequiresAttachment && string.IsNullOrWhiteSpace(revision))
            return StepRevisionQualification.DescribeRefusal(revision, capability, "The attached worker has not reported its revision.");
        if (Open || IsVerifiedOn(revision))
            return null;
        var year = StepRevisionQualification.Year(revision);
        return StepRevisionQualification.DescribeRefusal(revision, capability, year is null
            ? "This revision is not yet verified for this capability."
            : $"This capability is not yet verified on any SolidWorks {year} release.");
    }

    /// <summary>
    /// The safety rule of <see cref="Refusal"/> (SPEC/11 §4.2), decided in the same order, or null when the route may run: a
    /// demonstrated limit is <see cref="SafetyRules.ScopeRevisionKnownLimit"/>, an unreported revision is
    /// <see cref="SafetyRules.PlumbingRevisionUnreported"/>, and any other refusal is <see cref="SafetyRules.RevisionUnverified"/>.
    /// </summary>
    public string? RefusalRule(string? revision) =>
        LimitOn(revision) is not null ? SafetyRules.ScopeRevisionKnownLimit :
        RequiresAttachment && string.IsNullOrWhiteSpace(revision) ? SafetyRules.PlumbingRevisionUnreported :
        Open || IsVerifiedOn(revision) ? null : SafetyRules.RevisionUnverified;

    /// <summary>The public qualification state: unavailable, revision-independent, verified or unverified-revision.</summary>
    public string State(string? revision, string capability) =>
        Refusal(revision, capability) is not null ? "unavailable" :
        !RequiresAttachment ? "revision-independent" :
        IsVerifiedOn(revision) ? "verified" : "unverified-revision";
}

/// <summary>The revision qualification disclosed to callers.</summary>
public sealed record RevisionDisclosure(string? Revision, string? Release, IReadOnlyList<string> VerifiedOn, string State);

/// <summary>The shared attached-revision policy for guarded write routes.</summary>
public static class StepRevisionQualification
{
    /// <summary>Guarded service export of an eligible open part and its linked inverse.</summary>
    public const string ServiceOpenStep = "service-open-step-v1";
    /// <summary>Backup restore for the agent-v1 file routes.</summary>
    public const string AgentFileRestore = "agent-v1-file-restore";
    /// <summary>Interrupted-change reconciliation for the agent-v1 file routes.</summary>
    public const string AgentFileRecovery = "agent-v1-file-recovery";

    private const string Sp0 = "34.0.0";
    private const string Sp11 = "34.1.1";
    private const string Sp5 = "32.5.0";

#if DEBUG
    /// <summary>The exact attached revision of SolidWorks 2024 SP5 for development fixtures.</summary>
    public const string SolidWorks2024Sp5 = Sp5;

    /// <summary>The exact attached revision of SolidWorks 2026 SP0 for development fixtures.</summary>
    public const string SolidWorks2026Sp0 = Sp0;
#endif

    private const string EvidenceRoot = "https://github.com/M0ooBot/SW-Agent/blob/main/";
    private const string AgentEvidence = "SPEC/06-agent-directed-writes.md#windows-qualification-results";
    private const string StepEvidence = "docs/spikes/phaseE-closed-step.md";
    private const string ServiceEvidence = "docs/spikes/phaseE-service-step.md";
    private const string LiveEvidence = "docs/spikes/phaseE-live-part-write.md";
    private const string FirstSaveEvidence = "docs/spikes/phaseE-untitled-first-save.md";
    private const string CreatedEvidence = "docs/spikes/phaseE-created-part.md";
    private const string X34CreationEvidence = "SPEC/09-extensions.md#windows-evidence-for-x34-isolated-part-creation";
    private const string X34DeadlineEvidence = "docs/spikes/phaseE-created-part-preferences.md";
    private const string SaveSetEvidence = "docs/spikes/09-assembly-edits.md#installed-multi-file-first-save";
    private const string AssemblyCreationEvidence = "docs/spikes/09-assembly-edits.md#installed-x31-assembly-creation-and-cleanup";
    private const string AssemblyEditEvidence = "docs/spikes/09-assembly-edits.md#installed-x32-qualification";
    private const string IntegratedPartEvidence = "docs/spikes/10-extension-integration.md#part-creation-and-live-part-edits";
    private const string IntegratedAssemblyEvidence = "docs/spikes/10-extension-integration.md#assembly-editing-and-first-saves";
    private const string EquationCurveEvidence = "docs/spikes/10-equation-curve-qualification.md";
    private const string CaptureEvidence = "docs/spikes/phaseE-study-capture.md";
    private const string PackageEvidence = "docs/spikes/phaseE-packaged-writes.md";
    private const string PackagePortsEvidence = "docs/spikes/phaseE-package-ports.md";
    private const string Sp11StandardEvidence = "docs/spikes/sp11-standard-routes.md#installed-3411-qualification";
    private const string Sp5RegressionEvidence = "docs/spikes/sp11-standard-routes.md#3250-regression";

    /// <summary>Named route policies, their evidence and their demonstrated limits.</summary>
    /// <remarks>
    /// No row has a known limit: no failure specific to one service pack has been recorded. The 2026 SP1.1 restriction on
    /// the standard backup restore had no recorded failure. It was removed, and the standard closed routes were then
    /// qualified on 34.1.1 and repeated on 32.5.0 (docs/spikes/sp11-standard-routes.md).
    /// </remarks>
    public static IReadOnlyDictionary<string, RevisionPolicy> Rows { get; } =
        new ReadOnlyDictionary<string, RevisionPolicy>(new Dictionary<string, RevisionPolicy>(StringComparer.Ordinal)
        {
            [WriteCapabilities.DocumentWriteInspection] = Verified(StepEvidence, "c_01M7XA748BKSGCJMBQWNDV7R7Q"),
            [WriteCapabilities.NativeClosedPart] = Verified(StepEvidence, "c_01M7XFHA0TTE4W74HKQPBDDGCR"),
            [WriteCapabilities.NativeClosedPartBatch] = Verified(StepEvidence, "c_01M7XFHA0TTE4W74HKQPBDDGCR"),
            [WriteCapabilities.LoadedAssemblyRestore] = Verified(LiveEvidence, "c_01M7ZBQ7SQ1ZVY8TG5HWPV5R84"),
            [WriteCapabilities.NativePartClosure] = Verified(StepEvidence, "c_01M7XKB45XHZFKR0YRHGVAG9VQ"),
            [WriteCapabilities.ScopedFileScripts] = Verified(StepEvidence, "c_01M7XMXZQRAV9VM6JJDTVFQKM4"),
            [WriteCapabilities.PackagedNativeClosedPart] = Verified(PackageEvidence, "c_01M7XCE71CXXVPB3HV3494FVGF"),
            [WriteCapabilities.PackagedNativeUpgrade] = Verified(PackagePortsEvidence, "c_01M7ZA96DPHE9PRBSAH80JB4FF"),
            [WriteCapabilities.PackagedNativeFeature] = Verified(PackageEvidence, "c_01M7X91056B448GF66X067ZEHN", "c_01M7X9130HEFQ7H91E4H3S2KEB"),
            [WriteCapabilities.ClosedStep] = OpenStep(StepEvidence, "c_01M7X2S6DCKR6FKXK6J2F0Z6XM",
                Evidence(Sp11, Sp11StandardEvidence, "c_01M94EX49DVWSBZZ6TYVNNDTZJ", "c_01M94EXXEMCMMW5PKGB22SYBZB",
                    "c_01M94EY5YWTBAS5V5WK91HZ0AR", "c_01M94F3YBWWN1NCZP1W9DYPTSF"),
                Evidence(Sp5, Sp5RegressionEvidence, "c_01M94FDCRB4MANX8KQWQAHRM3X", "c_01M94FDRZBTF00C3GEXRQ8AQBQ",
                    "c_01M94FDXS65K0Z67GWB3ZDMP7F", "c_01M94FFEG9WE3M2Y1G7BCVNYKQ")),
            [WriteCapabilities.OpenStepSource] = Verified(LiveEvidence),
            [WriteCapabilities.ClosedStepRestore] = OpenStep(StepEvidence, "c_01M7X2W1ZAYDTQW5YCZC6XNM4B",
                Evidence(Sp11, Sp11StandardEvidence, "c_01M94EXM6RXGNFVF967KAWT9R5", "c_01M94EYCPMD9GQ0G75ZRHBXRKQ",
                    "c_01M94EYFM3ACBZ1PZ7TJFP2T5A", "c_01M94F4GBETHY39ZQ1TJWKBJQV"),
                Evidence(Sp5, Sp5RegressionEvidence, "c_01M94FDHNY6MJ84J0JJ8KEF0P9", "c_01M94FE1RRTQ7W1JCQ2B4YKBPC",
                    "c_01M94FE3ZRHQJQGR4NSN1N2ECY", "c_01M94FFRP0F700NWEH2WS52XZX")),
            [WriteCapabilities.ClosedStepRecovery] = OpenStep(StepEvidence, "c_01M7X7WBM8NDHFVZ2TRK6SGFN9"),
            [WriteCapabilities.PackageStepDryRun] = Verified(PackageEvidence, "c_01M7X53WKRQEJ9J2JD9GRVZQPB"),
            [WriteCapabilities.PackagedStepExport] = Verified(PackageEvidence, "c_01M7X6Q0H55J2XP4ZJ89MXK2AD"),
            [WriteCapabilities.PackagedStepImport] = Verified("docs/spikes/phaseE-neutral-import-ownership.md", "c_01M7XMCSCXP9RVH5H27EH0A3Q3"),
            [WriteCapabilities.ClosedStepPreferences] = OpenFile(Evidence(Sp0, PackageEvidence, "c_01M7X95D67HW96XFMDZPZSWDHS"),
                Evidence(Sp11, Sp11StandardEvidence, "c_01M94EYVP58RM56TD9BFER558N", "c_01M94EZ5V9G58BNHQX2DCQBTER"),
                Evidence(Sp5, Sp5RegressionEvidence, "c_01M94FEC0AWDC1GK2C8B6J6B78", "c_01M94FEGRW8MYW7914PGBQNXAP")),
            [ServiceOpenStep] = new(false, [Evidence(Sp11, ServiceEvidence, "c_01M80MVPC25Z4TJWRHGS7FT6T3",
                "c_01M80MXTZVP8FG9MH0D0BK55YM", "c_01M80N1ZK6NJ89J7K65T87BH50")], []),
            [LivePartWriteScope.Capability] = Verified(LiveEvidence, "c_01M7YE0HYFVTAJRBZ4FST7AESM"),
            [LivePartWriteScope.SaveCapability] = Verified(LiveEvidence, "c_01M7YGFVGDBQTH3J14K6KZNMQ2"),
            [LivePartWriteScope.LoadedChildCapability] = Verified(LiveEvidence, "c_01M7Z5RFTG977QVHJ9QXX1EPGV"),
            [OpenPartVersionUpgrade.Capability] = Verified(PackagePortsEvidence, "c_01M7YZQA97HZR47TYM4YY2032S"),
            [PairedStandaloneScope.Capability] = Verified(LiveEvidence, "c_01M7ZCAWHAQE09NC24DS41SVND"),
            [FirstSaveWriteScope.Capability] = Verified(FirstSaveEvidence, "c_01M7YVEYCYEQQA0TJ3N6DM7V1X"),
            [FirstSaveWriteScope.OverwriteCapability] = Verified(FirstSaveEvidence, "c_01M7YWJF8KBD6G2Y26F6A5SRJQ"),
            [FirstSaveWriteScope.ResumeCapability] = Verified(FirstSaveEvidence),
            [CreatedPartWriteScope.Capability] = Verified(CreatedEvidence, "c_01M7YF3TTYWQR58C5F8DXPCVVR"),
            [CreatedPartWriteScope.OtherTypesCapability] = Verified(CreatedEvidence, "c_01M7YKZP8EBAJQYFCX8WCBTR4E", "c_01M7YM0A3X5Q5WCJDTKDVDHP99"),
            [CreatedPartWriteScope.QualifiedAssemblyCapability] = Verified(CreatedEvidence, "c_01M7YT4NYSFPE6NFJSQCPYZP5H"),
            [CreatedPartWriteScope.QualifiedPartCapability] = Verified(CreatedEvidence, "c_01M7Z1R612FV2MN1VXAKMS0FSP"),
            [CreatedPartWriteScope.QualifiedDrawingCapability] = Verified(CreatedEvidence, "c_01M7Z3ZBPHH4JW54B4XGAFA3VE"),
            [ConfigurationSplitInspection.WriteCapability] = Verified(PackagePortsEvidence, "c_01M7ZA3PS2VQH2Q84V6JJ8V5FP"),
            [ConfigurationSplitInspection.OpenWriteCapability] = Verified(PackagePortsEvidence, "c_01M7ZA68NZ6Z6J7VJACSKEY22C"),
            [StudyCaptureActRequest.Capability] = Study(CaptureEvidence, "c_01M80GZJNSQF0QQBK73AD71JAN"),
            // Recovery verifies the persisted publication authority, manifest and file identities on disk.
            // The worker can reconcile these artifacts without any SolidWorks session.
            [StudyCaptureRecoveryRequest.Capability] = new(true, [Evidence(Sp11, CaptureEvidence + "#recovery-after-native-publication")], [],
                RequiresAttachment: false),
            [StudyVariantRequest.Capability] = Study("docs/spikes/phaseE-step-region-handoff.md"),
            [StudyVariantRequest.RecoveryCapability] = Study("docs/spikes/phaseE-study-slot.md"),
            [AgentWritePlan.ClosedEdit] = OpenFile(Evidence(Sp0, AgentEvidence),
                Evidence(Sp11, Sp11StandardEvidence, "c_01M94F1MG1GF24JQR6WHN0FTA8", "c_01M94F2E7Z9B3YS1BQ63G2N80R"),
                Evidence(Sp5, Sp5RegressionEvidence, "c_01M94FJX8X0F8VPRZ3H0T171MY", "c_01M94FK6FE18S8FG0P9VX38RG6")),
            [AgentWritePlan.Export] = OpenFile(Evidence(Sp0, AgentEvidence, "c_01M85SHAAECVA3ZR1YAEA4NY4Q"),
                Evidence(Sp11, Sp11StandardEvidence, "c_01M94EZJ4M9RMENCMW4E8P656S", "c_01M94F0V8YH3DBNGXZ6XBH00C4"),
                Evidence(Sp5, Sp5RegressionEvidence, "c_01M94FEQG84MW4NCX9TYAQYTJ6", "c_01M94FEYJ99BR498G4XEFR0869")),
            [AgentWritePlan.LiveEdit] = AgentOpen(),
            [AgentWritePlan.LiveAssemblyEdit] = new(true,
                [Evidence(Sp5, AssemblyEditEvidence, "c_01M8R98HQ0V0NZ5JMZV80DV6FV",
                    "c_01M8R9AKTK33DAXPR6MR4BDHTE", "c_01M8R9HB5SKKR18M87X032NP20",
                    "c_01M8RBVE1K6AREGBXH95E46X8D", "c_01M8RAHDT7B149HK5A2M29KQ90"),
                 Evidence(Sp11, AssemblyEditEvidence, "c_01M8R9REXZCYYXDB039A9JGQJ7",
                    "c_01M8R9TK8BGXHHYVHKYVE108YF", "c_01M8RA09148QKZ6CXW8DSGDEDH",
                    "c_01M8RF0B6E5SW5SSJKQ9N22ERT", "c_01M8RD3VW7S08ZDMKWYDB37J6Y"),
                 Evidence(Sp0, IntegratedAssemblyEvidence, "c_01M8V2RA6AJFJAB6T11KGSXCBZ",
                    "c_01M8V2MVQ5F2KM5VKADDRY7ESH", "c_01M8V2RRJ8X3DNNH648SSV557B")], []),
            [AgentWritePlan.LiveSave] = AgentOpen(),
            [AgentWritePlan.FirstSave] = AgentOpen("c_01M85SGDJDK27VVWA3MBKJHA7Z"),
            [AgentWritePlan.FirstSaveSet] = new(true,
                [Evidence(Sp5, SaveSetEvidence, "c_01M8R5YM3B5S4HKDJDXV8F8KTW", "c_01M8R5ZJMDWMN2PQ8JQK218MFR",
                    "c_01M8R609B6YQ3NPCVZYAKMTVRH", "c_01M8R60MG564Q06860PW8ZN0GV"),
                 Evidence(Sp11, SaveSetEvidence, "c_01M8R6CNHHTV1EEZP82CT9F26Y", "c_01M8R6DJB27KE2R1GW537M9F7S",
                    "c_01M8R6E49WW1CKAWBPKFZFDBS7", "c_01M8R6EECDDSK8XFQYTMFEQD9D"),
                 Evidence(Sp0, IntegratedAssemblyEvidence, "c_01M8V4F85MJ3RV6TASHVNPXZ7X",
                    "c_01M8V4G6YA4JWEKYW0834HC6AA", "c_01M8V4GRRXAPRWVQ605WTM3ZTG", "c_01M8V4H2Q384G6RHS3YB1MG82X")], []),
            // U4 records evidence independently for each equation-curve capability.
            [AgentWritePlan.FirstSaveSetEquationCurves] = new(false,
                [Evidence(Sp5, EquationCurveEvidence + "#verified-2024-sp5-rerun", "c_01M9038QS6GS15G228HAMH4HCX"),
                 Evidence(Sp0, EquationCurveEvidence + "#verified-2026-sp0-run", "c_01M9045KAJ4HSD4EGTVCJBCG3F")], []),
            [AgentWritePlan.LiveAssemblyEditEquationCurves] = new(false,
                [Evidence(Sp5, EquationCurveEvidence + "#fresh-3250-public-qualification-and-turn-retry",
                    "c_01M91ZG9VYZ2QHNGPBYBJN4WMD", "c_01M91ZJNEXPEN9DD1BA0PBEVM3"),
                 Evidence(Sp0, EquationCurveEvidence + "#fresh-3400-public-qualification",
                    "c_01M91XQX46Z7KK2KP6QQQWZZBQ", "c_01M91XS4YNWNY54HVQEMJTQ08S")], []),
            [AgentWritePlan.CreatePart] = new(true,
                [Evidence(Sp0, AgentEvidence),
                 Evidence(Sp0, IntegratedPartEvidence, "c_01M8V0XB9QNFZYV68XMPF6M0JP", "c_01M8V0XX4RHZWCKRGFZQF4PQAB",
                    "c_01M8V1MTKA96Z819JR1AXX4B8E", "c_01M8V1NHXK3WZ7KQG86PHSW4HS", "c_01M8V1SNRH72EWJ25M94G7Q0XS"),
                 Evidence(Sp0, "docs/spikes/10-extension-integration.md#m1-involute-spur", "c_01M8V23V2SBM3BVA6D81Y5TTBF",
                    "c_01M8V2588GDBY2E978FFFWPTEZ"),
                 Evidence(Sp0, X34DeadlineEvidence),
                 Evidence(Sp5, X34DeadlineEvidence),
                 Evidence(Sp5, X34CreationEvidence, "c_01M8QV228GM3817EYH8Y6FB39S", "c_01M8QV2V62R3C68CQEETYFHR0D",
                    "c_01M8RV650B37DKN4SDT6NDB6TP", "c_01M8RV6HMAMADAF1BTGA28AB7W"),
                 Evidence(Sp11, X34CreationEvidence, "c_01M8QV66DQZFTZXKSW1EY7SKB7", "c_01M8QV6RSMXVQW5FXEDCY942R6",
                    "c_01M8RV2RH0WD595EX7EP2E1ES5", "c_01M8RV330V4J7J7E6PYANJBQEF")], []),
            [AgentWritePlan.CreateAssembly] = new(true,
                [Evidence(Sp5, AssemblyCreationEvidence, "c_01M8R4HMVQ2Y9GD6RS0RKE50KM",
                    "c_01M8R4J7F852GRA4ET0BQ9KHWJ", "c_01M8R4JPXZHVAG86FF6ST5M9NP"),
                 Evidence(Sp11, AssemblyCreationEvidence, "c_01M8R4SRQ4ZFS9Q70H4K1Q743T",
                    "c_01M8R4T6ZWV8T2F66ZNFT3JXKN", "c_01M8R4VS90V6KKWYBSJ8SHST9P"),
                 Evidence(Sp0, IntegratedAssemblyEvidence, "c_01M8V6EA0G22FZG283T9KGCSCY", "c_01M8V6EPJ46SDX0KD40E2AF1CF")], []),
            [AgentFileRestore] = OpenFile(Evidence(Sp0, StepEvidence, "c_01M7X2W1ZAYDTQW5YCZC6XNM4B"),
                Evidence(Sp11, Sp11StandardEvidence, "c_01M94F0V8YH3DBNGXZ6XBH00C4", "c_01M94F2E7Z9B3YS1BQ63G2N80R"),
                Evidence(Sp5, Sp5RegressionEvidence, "c_01M94FEYJ99BR498G4XEFR0869", "c_01M94FK6FE18S8FG0P9VX38RG6")),
            [AgentFileRecovery] = OpenFile(Evidence(Sp0, StepEvidence, "c_01M7X7WBM8NDHFVZ2TRK6SGFN9")),
        });

    private static readonly AsyncLocal<IReadOnlyDictionary<string, RevisionPolicy>?> TestTable = new();

    /// <summary>The table every decision consults: <see cref="Rows"/>, or a test table set for the current async flow.</summary>
    internal static IReadOnlyDictionary<string, RevisionPolicy> Table => TestTable.Value ?? Rows;

    /// <summary>
    /// Test hook: decide the current async flow, and everything it starts, from another table until the result is disposed.
    /// A bridge under test inherits it from the test that starts it; a fake worker process sets it once at startup.
    /// Public because the fake worker builds as SwAgent.Host, which must not see Core's internals. Product code never calls it.
    /// </summary>
    public static IDisposable UseTableForTests(IReadOnlyDictionary<string, RevisionPolicy> table)
    {
        var prior = TestTable.Value;
        TestTable.Value = table;
        return new TableScope(prior);
    }

    /// <summary>Test hook: the shipped rows with additional known limits, each as capability and revision.</summary>
    public static IReadOnlyDictionary<string, RevisionPolicy> WithKnownLimitsForTests(IEnumerable<(string Capability, RevisionLimit Limit)> limits)
    {
        var table = new Dictionary<string, RevisionPolicy>(Rows, StringComparer.Ordinal);
        foreach (var (capability, limit) in limits)
            table[capability] = table[capability] with { KnownLimits = [.. table[capability].KnownLimits, limit] };
        return new ReadOnlyDictionary<string, RevisionPolicy>(table);
    }

    private sealed class TableScope(IReadOnlyDictionary<string, RevisionPolicy>? prior) : IDisposable
    {
        public void Dispose() => TestTable.Value = prior;
    }

    private static RevisionEvidence Evidence(string revision, string path, params string[] ids) => new(revision, EvidenceRoot + path, ids);
    private static RevisionPolicy Verified(string path, params string[] ids) => new(false, [Evidence(Sp0, path, ids)], []);
    private static RevisionPolicy Study(string path, params string[] ids) => new(false, [Evidence(Sp11, path, ids)], []);
    private static RevisionPolicy AgentOpen(params string[] ids) => new(true, [Evidence(Sp0, AgentEvidence, ids)], []);
    private static RevisionPolicy OpenFile(params RevisionEvidence[] evidence) => new(true, evidence, []);
    // The SP5 qualification record documents a completed export and backup undo. The existing
    // recovery allowance covers the shared backup actor; it has no recorded SP5 interruption ID.
    private static RevisionPolicy OpenStep(string path, string id, params RevisionEvidence[] more) => OpenFile([Evidence(Sp0, path, id),
        Evidence(Sp5, AgentEvidence, "c_01M85SDRWZP0Y383YSK96CY8MY", "c_01M85T0MJ4HHJC36JJ3FM082DJ"), .. more]);

    private static string EffectiveCapability(string capability, bool serviceOpenStep) =>
        serviceOpenStep && capability is (WriteCapabilities.ClosedStep or WriteCapabilities.OpenStepSource or
            WriteCapabilities.ClosedStepRestore or WriteCapabilities.ClosedStepRecovery) ? ServiceOpenStep : capability;

    /// <summary>Whether the revision policy permits the route on this attachment.</summary>
    public static bool AllowsCapability(string? revision, string capability, bool serviceOpenStep = false) =>
        Refusal(revision, capability, serviceOpenStep) is null;

    /// <summary>The demonstrated failure that refuses the route on this exact revision, or null.</summary>
    public static RevisionLimit? KnownLimit(string? revision, string capability, bool serviceOpenStep = false) =>
        Table.TryGetValue(EffectiveCapability(capability, serviceOpenStep), out var policy) ? policy.LimitOn(revision) : null;

    /// <summary>Explain an attached-revision refusal, or return null when permitted.</summary>
    public static string? Refusal(string? revision, string capability, bool serviceOpenStep = false)
    {
        capability = EffectiveCapability(capability, serviceOpenStep);
        return Table.TryGetValue(capability, out var policy) ? policy.Refusal(revision, capability)
            : DescribeRefusal(revision, capability, "The route has no revision policy.");
    }

    /// <summary>
    /// The safety rule of an attached-revision refusal (SPEC/11 §4.2), or null exactly when <see cref="Refusal"/> permits the
    /// route: a route without a policy is <see cref="SafetyRules.PlumbingWorkerCapability"/>; otherwise the policy's
    /// <see cref="RevisionPolicy.RefusalRule"/> decides.
    /// </summary>
    public static string? RefusalRule(string? revision, string capability, bool serviceOpenStep = false) =>
        Table.TryGetValue(EffectiveCapability(capability, serviceOpenStep), out var policy) ? policy.RefusalRule(revision)
            : SafetyRules.PlumbingWorkerCapability;

    /// <summary>Check the revision policy for restoring or recovering a published output, with its recorded service provenance.</summary>
    public static string? RestoreRefusal(string? revision, string capability, ServiceOpenStepProvenance? recorded)
    {
        // A service approval binds the exact process generation, so its recorded revision is the attached one.
        if (recorded is not null && !string.Equals(revision, recorded.Revision, StringComparison.Ordinal))
            return DescribeRefusal(revision, capability, "The recorded service STEP provenance belongs to a different revision.");
        return Refusal(revision, capability, recorded is not null);
    }

    /// <summary>
    /// The safety rule of a <see cref="RestoreRefusal"/>, or null exactly when it permits the restore. A service provenance
    /// recorded on another revision is unverified on this one.
    /// </summary>
    public static string? RestoreRule(string? revision, string capability, ServiceOpenStepProvenance? recorded) =>
        recorded is not null && !string.Equals(revision, recorded.Revision, StringComparison.Ordinal) ? SafetyRules.RevisionUnverified
            : RefusalRule(revision, capability, recorded is not null);

    /// <summary>The SolidWorks major version of an API revision (34 for 2026), or null when the revision cannot be read.</summary>
    public static int? Major(string? revision) =>
        Version.TryParse(revision, out var version) && version.Major is >= 30 and <= 99 && version.Build >= 0 && version.Revision < 0
            ? version.Major : null;

    /// <summary>Whether two revisions belong to the same SolidWorks major version, so evidence on one counts for the other.</summary>
    public static bool SameMajor(string? first, string? second) => Major(first) is { } major && major == Major(second);

    /// <summary>The release year of an API revision (2026 for 34.x), or null.</summary>
    public static int? Year(string? revision) => Major(revision) + 1992;

    /// <summary>Describe an unmet protection consistently with revision-policy refusals.</summary>
    public static string DescribeRefusal(string? revision, string capability, string reason) =>
        $"SolidWorks {Release(revision) ?? "unknown release"} (revision {revision ?? "unknown"}), capability {capability}. " +
        $"{reason} Approval cannot make this route available. Check sw_status for a supported attachment or route.";

    /// <summary>Return the public revision information for a named route. Same-major evidence counts as verified.</summary>
    public static RevisionDisclosure Describe(string? revision, string capability, bool serviceOpenStep = false)
    {
        capability = EffectiveCapability(capability, serviceOpenStep);
        var policy = Table[capability];
        var verified = policy.Verified.Select(item => item.Revision).Distinct(StringComparer.Ordinal).ToArray();
        return new(revision, Release(revision), verified, policy.State(revision, capability));
    }

    /// <summary>Translate the API revision to a year and service pack label.</summary>
    public static string? Release(string? revision) =>
        Major(revision) is not null && Version.Parse(revision!) is var version
            ? string.Create(CultureInfo.InvariantCulture,
                $"{version.Major + 1992} SP{version.Minor}{(version.Build == 0 ? "" : "." + version.Build.ToString(CultureInfo.InvariantCulture))}")
            : null;

    /// <summary>Identify the capability required by the reviewed package.</summary>
    public static string PackagedCapability(PackagedFileProvenance package) => package.Id switch
    {
        PackagedFileProvenance.ImportPartScriptId => WriteCapabilities.PackagedStepImport,
        PackagedFileProvenance.NativeDimensionScriptId => WriteCapabilities.PackagedNativeClosedPart,
        PackagedFileProvenance.UpgradePartScriptId => WriteCapabilities.PackagedNativeUpgrade,
        PackagedFileProvenance.LinkedDimensionScriptId => WriteCapabilities.NativePartClosure,
        PackagedFileProvenance.RenameScriptId or PackagedFileProvenance.GroupScriptId => WriteCapabilities.PackagedNativeFeature,
        PackagedFileProvenance.ScriptId or PackagedFileProvenance.PreferenceScriptId => WriteCapabilities.PackagedStepExport,
        _ => WriteCapabilities.ScopedFileScripts,
    };

    /// <summary>Derive every revision-policy row required by the concrete file plan.</summary>
    public static IEnumerable<string> ExportCapabilities(ClosedStepPlan plan)
    {
        if (plan.ServiceOpenStep is not null)
        {
            yield return ServiceOpenStep;
            yield break;
        }
        yield return plan.ImportsPart ? WriteCapabilities.PackagedStepImport :
            plan.NativeBatch is not null ? WriteCapabilities.NativeClosedPartBatch :
            plan.NativeEdit is not null ? WriteCapabilities.NativeClosedPart : WriteCapabilities.ClosedStep;
        if (plan.LiveSourceToken is not null)
            yield return WriteCapabilities.OpenStepSource;
        if (plan.ScriptRoles is not null)
            yield return WriteCapabilities.ScopedFileScripts;
        if (plan.ScriptRoles?.StepProtocol is not null || plan.Code.Trim() == ClosedStepPlan.PreferenceCode ||
            plan.Package?.Id == PackagedFileProvenance.PreferenceScriptId)
            yield return WriteCapabilities.ClosedStepPreferences;
        yield return WriteCapabilities.ClosedStepRestore;
        yield return WriteCapabilities.ClosedStepRecovery;
        if (plan.NativeClosure is not null)
            yield return WriteCapabilities.NativePartClosure;
        if (plan.Package is { } package)
            yield return PackagedCapability(package);
    }

    /// <summary>Apply the shared revision policy to the exact approved plan.</summary>
    public static bool AllowsExport(string? revision, ClosedStepPlan plan) =>
        ExportCapabilities(plan).All(capability => AllowsCapability(revision, capability));

    /// <summary>Whether this build may recover legacy, untyped SP1.1 experiment approvals.</summary>
    public static bool AllowsLegacyProbe
    {
        get
        {
#if OPEN_STEP_SP11_PROBE
            return true;
#else
            return false;
#endif
        }
    }
}
