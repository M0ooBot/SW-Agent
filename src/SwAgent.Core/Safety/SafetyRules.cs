using System.Collections.Frozen;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace SwAgent.Core.Safety;

/// <summary>What a rule protects, which decides how each safety mode treats it (SPEC/11 §1).</summary>
public enum SafetyRuleClass
{
    /// <summary>SW-Agent working at all: the queue, the write slot, generation and plan binding. Refuses in every mode.</summary>
    Plumbing,

    /// <summary>User data that cannot be recovered, and identity correctness (SPEC/11 §3). Refuses in every mode.</summary>
    Floor,

    /// <summary>Unsaved user work a job would discard. Asks in every mode.</summary>
    FloorAsk,

    /// <summary>Something the agent itself asked for. Refuses in every mode.</summary>
    Contract,

    /// <summary>A verified-only route not verified on the attached revision. Refuses in every mode.</summary>
    Revision,

    /// <summary>Evidence SW-Agent could not establish. Refuses in Guarded, asks in Ask, warns in Auto, where a relaxed path exists.</summary>
    Proof,

    /// <summary>A target kind or content the route does not cover. Refuses in Guarded, asks in Ask, warns in Auto, where a relaxed path exists.</summary>
    Scope,

    /// <summary>A backup or checkpoint precondition that cannot be met. Refuses in Guarded, asks in Ask, warns in Auto, where a relaxed path exists.</summary>
    Backup,

    /// <summary>A tray confirmation. Asks in Guarded and Ask; skipped in Auto once the skip path exists.</summary>
    Approval,

    /// <summary>
    /// A capability only the user's mode turns on, such as the unrestricted snippet (SPEC/11 §7). Refuses in Guarded; runs, recorded,
    /// in Auto; asks in Ask once the override review exists (SPEC/11 §8).
    /// </summary>
    Mode,
}

/// <summary>When a rule is found (SPEC/11 §2.3).</summary>
public enum RuleDiscovery
{
    /// <summary>Found by the preflight, before any approval.</summary>
    Preflight,

    /// <summary>Found only in the act, after approval.</summary>
    Act,
}

/// <summary>One classified rule of the registry (SPEC/11 §2.1).</summary>
/// <param name="Id">The stable kebab-case id, grouped by class.</param>
/// <param name="Class">The class.</param>
/// <param name="Summary">One sentence for the tray and the result: the protection and what can go wrong without it. At most 240 characters.</param>
/// <param name="RelaxedPath">For proof, scope, backup and approval rules, the SPEC/11 §6 path that runs when the rule is waived (for the read
/// rules of §4.1, <see cref="SafetyRules.ObservedReadPath"/>); null until that path exists, and always null for plumbing, floor, floor-ask,
/// contract and revision rules.</param>
/// <param name="DiscoveredAt">Whether the preflight or only the act finds it.</param>
/// <param name="Issues">GitHub issues, for traceability.</param>
public sealed record SafetyRule(string Id, SafetyRuleClass Class, string Summary, string? RelaxedPath, RuleDiscovery DiscoveredAt,
    IReadOnlyList<int> Issues);

/// <summary>
/// The registry of classified safety rules (SPEC/11 §2) and the way a refusal carries one: the rule's id travels in
/// <see cref="Exception.Data"/> under <see cref="DataKey"/>, so every existing exception type, catch and error code stays as it is.
/// </summary>
public static partial class SafetyRules
{
    /// <summary>The <see cref="Exception.Data"/> key that holds a refusal's rule id.</summary>
    public const string DataKey = "swagent.rule";

    /// <summary>What a refusal without a classified rule reports. It refuses in every mode.</summary>
    public const string Unclassified = "unclassified";

    /// <summary>The longest summary the tray and results show.</summary>
    public const int MaxSummaryLength = 240;

    /// <summary>The longest rule id.</summary>
    public const int MaxIdLength = 96;

    // Plumbing (SPEC/11 §4.4): classified where S1 needs them; the rest stay unclassified, which also refuses in every mode.
    /// <summary>The attached worker or SolidWorks does not provide an executor or protection the route needs.</summary>
    public const string PlumbingWorkerCapability = "plumbing.worker-capability";
    /// <summary>The worker's plan does not bind to the submitted request, revision or approval.</summary>
    public const string PlumbingPlanBinding = "plumbing.plan-binding";
    /// <summary>The scope changed between preflight and act.</summary>
    public const string PlumbingScopeDrift = "plumbing.scope-drift";
    /// <summary>The attached SolidWorks generation or worker changed after preflight.</summary>
    public const string PlumbingAttachmentChanged = "plumbing.attachment-changed";
    /// <summary>The attached worker has not reported the SolidWorks revision, so no route can be qualified.</summary>
    public const string PlumbingRevisionUnreported = "plumbing.revision-unreported";

    // The hard floor (SPEC/11 §3).
    /// <summary>A target, output or destination inside SW-Agent's data root or backups.</summary>
    public const string FloorPrivateDataRoot = "floor.private-data-root";
    /// <summary>Replacing an existing file without an explicit overwrite and the original's hash.</summary>
    public const string FloorOverwriteUndeclared = "floor.overwrite-undeclared";
    /// <summary>A document held or referenced by another SolidWorks instance.</summary>
    public const string FloorForeignInstance = "floor.foreign-instance";
    /// <summary>An invisible document SW-Agent did not open and no visible document references.</summary>
    public const string FloorForeignHiddenDocument = "floor.foreign-hidden-document";
    /// <summary>A path identity that cannot be proven: aliases, an identity that changed, a cross-volume publish.</summary>
    public const string FloorPathIdentity = "floor.path-identity";
    /// <summary>A model path on the WSL file system.</summary>
    public const string FloorWslFileSystem = "floor.wsl-filesystem";
    /// <summary>A same-named open document SolidWorks would have to replace.</summary>
    public const string FloorSameNameDocument = "floor.same-name-document";
    /// <summary>Closing a document SW-Agent did not open or create.</summary>
    public const string FloorCloseUnowned = "floor.close-unowned";
    /// <summary>A save that would also write unsaved changes in documents outside the declared targets.</summary>
    public const string FloorSaveWritesBystanders = "floor.save-writes-bystanders";
    /// <summary>A cleanup close that could only make SolidWorks activate and rebuild another open document (#66).</summary>
    public const string FloorCleanupRebuildsBystander = "floor.cleanup-rebuilds-bystander";
    /// <summary>SolidWorks saved a document during a read.</summary>
    public const string FloorReadSaved = "floor.read-saved";
    /// <summary>A job that would discard unsaved user work.</summary>
    public const string FloorAskDiscardUnsaved = "floor-ask.discard-unsaved";

    // Contract (SPEC/11 §1).
    /// <summary>recoveryPolicy "verified-only" on a route without a verified restore.</summary>
    public const string ContractVerifiedOnly = "contract.verified-only";
    /// <summary>The declared expectedState does not match the target.</summary>
    public const string ContractExpectedState = "contract.expected-state";
    /// <summary>The declared activeConfiguration is not active.</summary>
    public const string ContractActiveConfiguration = "contract.active-configuration";
    /// <summary>The declared output folder is not an existing ordinary directory.</summary>
    public const string ContractOutputFolder = "contract.output-folder";

    // Revision (SPEC/11 §1).
    /// <summary>A verified-only route not verified on the attached revision.</summary>
    public const string RevisionUnverified = "revision.unverified";

    // Read path (SPEC/11 §4.1).
    /// <summary>An embedded component whose ownership evidence is unavailable.</summary>
    public const string ProofReadEmbeddedOwnership = "proof.read-embedded-ownership";
    /// <summary>An occurrence with incomplete reference evidence.</summary>
    public const string ProofReadOccurrenceEvidence = "proof.read-occurrence-evidence";
    /// <summary>An occurrence whose loaded model is unavailable (lightweight).</summary>
    public const string ProofReadLightweightOccurrence = "proof.read-lightweight-occurrence";
    /// <summary>An embedded dependency that cannot be independently identified.</summary>
    public const string ProofReadEmbeddedDependency = "proof.read-embedded-dependency";
    /// <summary>A dependency inventory SolidWorks could not validate.</summary>
    public const string ProofReadDependencyInventory = "proof.read-dependency-inventory";
    /// <summary>A dependency that cannot be resolved to a file.</summary>
    public const string ProofReadDependencyUnresolved = "proof.read-dependency-unresolved";
    /// <summary>An occurrence configuration that cannot be proven.</summary>
    public const string ProofReadDependencyConfiguration = "proof.read-dependency-configuration";
    /// <summary>A dependency inventory with a malformed shape.</summary>
    public const string ProofReadDependencyMalformed = "proof.read-dependency-malformed";
    /// <summary>The baseline or inventory changed while the read was arming.</summary>
    public const string ProofReadBaselineChanged = "proof.read-baseline-changed";
    /// <summary>A read-only script that names the active document, or a member that opens, creates or activates a document.</summary>
    public const string ProofReadUncheckedDocument = "proof.read-unchecked-document";
    /// <summary>Disk observation is unavailable for a read.</summary>
    public const string ProofReadDiskObservation = "proof.read-disk-observation";
    /// <summary>Post-run hard findings other than a save or a lost connection.</summary>
    public const string ProofReadVerifyFindings = "proof.read-verify-findings";
    /// <summary>A closed target that a verified read cannot observe continuously.</summary>
    public const string ScopeReadClosedTarget = "scope.read-closed-target";
    /// <summary>A drawing whose view configurations are unavailable.</summary>
    public const string ScopeReadDrawing = "scope.read-drawing";
    /// <summary>An extension read whose code can open a file, where an opened file cannot be watched (SolidWorks 2024).</summary>
    public const string ScopeReadExtensionOpen = "scope.read-extension-open";
    /// <summary>A lightweight component a query cannot read in place.</summary>
    public const string ScopeReadLightweight = "scope.read-lightweight";
    /// <summary>A target or dependency already loaded invisibly.</summary>
    public const string ScopeReadLoadedInvisibly = "scope.read-loaded-invisibly";

    // Write path (SPEC/11 §4.2).
    /// <summary>A demonstrated limit of the attached revision for this route.</summary>
    public const string ScopeRevisionKnownLimit = "scope.revision-known-limit";
    /// <summary>A live target that is not visible (a hidden loaded reference).</summary>
    public const string ScopeLiveTargetHidden = "scope.live-target-hidden";
    /// <summary>A read-only live target.</summary>
    public const string ScopeLiveTargetReadOnly = "scope.live-target-readonly";
    /// <summary>A live part referenced by an open assembly.</summary>
    public const string ProofLiveTargetReferenced = "proof.live-target-referenced";
    /// <summary>A live assembly edit that changed a part the assembly loads (issue #64): the route restores it and refuses.</summary>
    public const string ScopeAssemblyEditLoadedPart = "scope.assembly-edit-loaded-part";
    /// <summary>The live copy a live assembly edit keeps of a reachable loaded part with unsaved changes could not be taken.</summary>
    public const string BackupAssemblyComponentCopy = "backup.assembly-component-copy";
    /// <summary>Equations or design tables outside the tested STEP scope.</summary>
    public const string ScopeStepEquations = "scope.step-equations";
    /// <summary>External references on a STEP export.</summary>
    public const string ScopeStepExternalReferences = "scope.step-external-references";
    /// <summary>A dependency with unsaved changes during an export.</summary>
    public const string ScopeExportDirtyDependency = "scope.export-dirty-dependency";
    /// <summary>A live part with external references needs closure checkpoint support.</summary>
    public const string BackupCheckpointExternalReferences = "backup.checkpoint-external-references";
    /// <summary>Checkpoint preconditions: one configuration, a full rebuild, no What's Wrong entries.</summary>
    public const string BackupCheckpointPreconditions = "backup.checkpoint-preconditions";
    /// <summary>Live geometry the checkpoint comparison cannot verify (splines, blocks, text).</summary>
    public const string BackupCheckpointUnverifiableGeometry = "backup.checkpoint-unverifiable-geometry";
    /// <summary>Assembly checkpoint blockers.</summary>
    public const string BackupAssemblyCheckpoint = "backup.assembly-checkpoint";
    /// <summary>Disk observation is unavailable for a write.</summary>
    public const string ProofWriteDiskObservation = "proof.write-disk-observation";
    /// <summary>A reparse point in a model or output path.</summary>
    public const string ProofPathReparse = "proof.path-reparse";
    /// <summary>Cleanup without uninterrupted proof of unchanged originating content.</summary>
    public const string ProofCleanupUnproven = "proof.cleanup-unproven";
    /// <summary>Live-assembly-edit cleanup of more than one artifact.</summary>
    public const string ScopeCleanupSingleArtifact = "scope.cleanup-single-artifact";
    /// <summary>A STEP export of more than one target in one change.</summary>
    public const string ScopeExportBatch = "scope.export-batch";
    /// <summary>A disk backup restore whose part is open or loaded in a SolidWorks session.</summary>
    public const string ScopeRestoreTargetOpen = "scope.restore-target-open";
    /// <summary>Open documents whose indirect references an export could not inspect.</summary>
    public const string ProofExportOwnership = "proof.export-ownership";

    // Approvals (SPEC/11 §4.3).
    /// <summary>A tray confirmation the gate shows (DESIGN §12.4).</summary>
    public const string ApprovalWriteConfirmation = "approval.write-confirmation";

    // Mode-gated routes (SPEC/11 §6.1, §7.1). A mode.* id names a whole route that only a relaxed mode runs, rather than one
    // check; its class says how each mode treats it, and it always has the relaxed path it gates.
    /// <summary>An observed read: a read-only snippet that runs without SW-Agent's verification (SPEC/11 §6.1).</summary>
    public const string ModeObservedRead = "mode.observed-read";

    /// <summary>The relaxed path of the read rules the observed read covers (SPEC/11 §4.1, §6.1).</summary>
    public const string ObservedReadPath = "SPEC/11 §6.1 observed read";

    // Mode capabilities (SPEC/11 §7).
    /// <summary>An unrestricted snippet: agent C# with full SolidWorks access and best-effort copies only.</summary>
    public const string ModeUnrestricted = "mode.unrestricted";

    /// <summary>The relaxed path of <see cref="ApprovalWriteConfirmation"/>: Auto binds the plan without showing the dialog.</summary>
    public const string ApprovalSkipPath = "SPEC/11 §6.2 approval skip";

    /// <summary>The relaxed path of <see cref="ModeUnrestricted"/>.</summary>
    public const string UnrestrictedSnippetPath = "SPEC/11 §7 unrestricted snippet";

    private static readonly SafetyRule[] Rows =
    [
        Rule(PlumbingWorkerCapability, SafetyRuleClass.Plumbing,
            "SW-Agent only runs a route whose executor and protections the attached worker and SolidWorks provide."),
        Rule(PlumbingPlanBinding, SafetyRuleClass.Plumbing,
            "The act runs exactly the plan the preflight produced and the approval covered. A plan that does not match is never run."),
        Rule(PlumbingScopeDrift, SafetyRuleClass.Plumbing,
            "The act re-checks the approved scope before it writes. A scope that changed after preflight is never written."),
        Rule(PlumbingAttachmentChanged, SafetyRuleClass.Plumbing,
            "A change runs only on the SolidWorks process and worker it was planned on. A different attachment needs a fresh preflight."),
        Rule(PlumbingRevisionUnreported, SafetyRuleClass.Plumbing,
            "A route runs only once the attached worker has reported the SolidWorks revision it qualifies against."),

        Rule(FloorPrivateDataRoot, SafetyRuleClass.Floor,
            "SW-Agent never writes into its own data folder or backups. Doing so could destroy the backups that undo other changes."),
        Rule(FloorOverwriteUndeclared, SafetyRuleClass.Floor,
            "An existing file is only replaced when the request says overwrite and the original is archived first. Otherwise the original would be lost."),
        Rule(FloorForeignInstance, SafetyRuleClass.Floor,
            "SW-Agent never writes a document another SolidWorks session holds or references. That session could overwrite the change or lose its work."),
        Rule(FloorForeignHiddenDocument, SafetyRuleClass.Floor,
            "SW-Agent never writes an invisible document it did not open and no visible document references, such as one SW File Manager holds."),
        Rule(FloorPathIdentity, SafetyRuleClass.Floor,
            "Every path must identify one proven file. An alias, an identity that changed during the job or a cross-volume publish could write the wrong file."),
        Rule(FloorWslFileSystem, SafetyRuleClass.Floor,
            "SolidWorks models are never opened from the WSL file system, where SolidWorks cannot lock or save them reliably."),
        Rule(FloorSameNameDocument, SafetyRuleClass.Floor,
            "SolidWorks holds one document per file name. A same-named open document is never replaced, because its unsaved work would be lost."),
        Rule(FloorCloseUnowned, SafetyRuleClass.Floor,
            "Cleanup and restores never close a document SW-Agent did not open or create, so the user's own documents stay open."),
        Rule(FloorSaveWritesBystanders, SafetyRuleClass.Floor,
            "A save never also writes unsaved changes in documents outside the declared targets, which the user may not want saved."),
        Rule(FloorCleanupRebuildsBystander, SafetyRuleClass.Floor,
            "A cleanup never closes a document when SolidWorks would then activate and rebuild another open document that waits for a rebuild.",
            issues: [66]),
        Rule(FloorReadSaved, SafetyRuleClass.Floor,
            "A read that coincided with a SolidWorks save withholds its value, because the saved state may not be what the read observed.",
            discoveredAt: RuleDiscovery.Act),
        Rule(FloorAskDiscardUnsaved, SafetyRuleClass.FloorAsk,
            "This job would discard unsaved changes in an open document. The user is always asked, in every mode, because the work cannot be recovered."),

        Rule(ContractVerifiedOnly, SafetyRuleClass.Contract,
            "The request asked for verified automatic reversal, and this route has none. Recovery would rely on a checked copy instead."),
        Rule(ContractExpectedState, SafetyRuleClass.Contract,
            "The request named the target state it expected, and the live state differs. The write would act on geometry the agent did not measure."),
        Rule(ContractActiveConfiguration, SafetyRuleClass.Contract,
            "The request named the configuration that must be active, and another one is. The write would change the wrong configuration."),
        Rule(ContractOutputFolder, SafetyRuleClass.Contract,
            "The request named an output folder that is not an existing ordinary folder. SW-Agent writes only into the folder that was declared."),

        Rule(RevisionUnverified, SafetyRuleClass.Revision,
            "This route is only allowed on SolidWorks revisions it was verified on. An agent-v1 request does the same job on any revision.", issues: [5]),

        Rule(ProofReadEmbeddedOwnership, SafetyRuleClass.Proof,
            "SW-Agent could not prove who owns an embedded (virtual) component, so it cannot show the read left the assembly unchanged.", ObservedReadPath,
            issues: [23, 26]),
        Rule(ProofReadOccurrenceEvidence, SafetyRuleClass.Proof,
            "An assembly occurrence has incomplete reference evidence, so SW-Agent cannot show the read left the assembly unchanged.", ObservedReadPath,
            issues: [7]),
        Rule(ProofReadLightweightOccurrence, SafetyRuleClass.Proof,
            "A lightweight occurrence has no loaded model to observe, so SW-Agent cannot show the read left it unchanged.", ObservedReadPath, issues: [7]),
        Rule(ProofReadEmbeddedDependency, SafetyRuleClass.Proof,
            "An embedded dependency could not be identified on its own, so SW-Agent cannot show the read left it unchanged.", ObservedReadPath, issues: [26]),
        Rule(ProofReadDependencyInventory, SafetyRuleClass.Proof,
            "SolidWorks could not validate the dependency list, so SW-Agent cannot show the read left every dependency unchanged.", ObservedReadPath,
            issues: [26]),
        Rule(ProofReadDependencyUnresolved, SafetyRuleClass.Proof,
            "A dependency could not be resolved to a file, so SW-Agent cannot observe it during the read.", ObservedReadPath),
        Rule(ProofReadDependencyConfiguration, SafetyRuleClass.Proof,
            "An occurrence's configuration could not be proven, so SW-Agent cannot show the read left it unchanged.", ObservedReadPath),
        Rule(ProofReadDependencyMalformed, SafetyRuleClass.Proof,
            "SolidWorks returned a malformed dependency list, so SW-Agent cannot tell which files the read must observe.", ObservedReadPath),
        Rule(ProofReadBaselineChanged, SafetyRuleClass.Proof,
            "The open documents or their dependencies changed while the read was preparing, so its baseline is not reliable.", ObservedReadPath),
        Rule(ProofReadUncheckedDocument, SafetyRuleClass.Proof,
            "The script names the active document or a call that opens, creates or activates one, so it could read a document SW-Agent did not check.",
            ObservedReadPath),
        Rule(ProofReadDiskObservation, SafetyRuleClass.Proof,
            "Disk observation is unavailable for a file the read depends on (OS version, volume type or reparse point), so a write to it would go unseen.",
            ObservedReadPath),
        Rule(ProofReadVerifyFindings, SafetyRuleClass.Proof,
            "The read's after-check found a change it could not attribute, so its value is withheld rather than returned with the findings.",
            discoveredAt: RuleDiscovery.Act),
        Rule(ScopeReadClosedTarget, SafetyRuleClass.Scope,
            "A verified read cannot observe a closed file across the hidden open it would need, so it cannot show the read changed nothing.", ObservedReadPath),
        Rule(ScopeReadDrawing, SafetyRuleClass.Scope,
            "A drawing's view configurations are unavailable, so a verified read cannot show the drawing was left unchanged.", ObservedReadPath),
        Rule(ScopeReadExtensionOpen, SafetyRuleClass.Scope,
            "The extension's code can open a file, and on SolidWorks 2024 SW-Agent cannot watch a file opened and closed during a read."),
        Rule(ScopeReadLightweight, SafetyRuleClass.Scope,
            "Reading a lightweight component's file would resolve the component, which changes the user's assembly; SW-Agent never opens it.",
            issues: [7]),
        Rule(ScopeReadLoadedInvisibly, SafetyRuleClass.Scope,
            "A target or dependency is already loaded invisibly by something else, so a hidden open could disturb its owner.", ObservedReadPath),

        Rule(ScopeRevisionKnownLimit, SafetyRuleClass.Scope,
            "This SolidWorks release has a demonstrated limit for this route, so SW-Agent cannot provide the protection the route relies on."),
        Rule(ScopeLiveTargetHidden, SafetyRuleClass.Scope,
            "The live target is loaded hidden by an open assembly, not open in its own window. Writing it could disturb the assembly that holds it.",
            relaxedPath: RelaxedLoadedPart, issues: [12, 43]),
        Rule(ScopeLiveTargetReadOnly, SafetyRuleClass.Scope,
            "The live target is open read-only, so SolidWorks would refuse to save it."),
        Rule(ProofLiveTargetReferenced, SafetyRuleClass.Proof,
            "The part is referenced by an open assembly, so SW-Agent cannot prove an edit leaves the assembly unchanged; it could end up in rollback state.",
            relaxedPath: RelaxedLoadedPart, issues: [8, 12, 43]),
        Rule(ScopeAssemblyEditLoadedPart, SafetyRuleClass.Scope,
            "The assembly edit changed a part the assembly loads, which only the part's own live edit may change, with its backup and checks. SW-Agent restores the part and keeps nothing.",
            relaxedPath: RelaxedAssemblyLoadedPart, discoveredAt: RuleDiscovery.Act, issues: [64]),
        // SPEC/11 §6.4 item 6: the copy is a backup the route takes in every mode, not a waiver, so no mode skips it.
        Rule(BackupAssemblyComponentCopy, SafetyRuleClass.Backup,
            "A snippet that can reach the assembly's parts needs a live copy of each loaded part with unsaved changes first, and one could not be taken. Nothing was changed.",
            issues: [64]),
        Rule(ScopeStepEquations, SafetyRuleClass.Scope,
            "The part has equations or design tables, which are outside the tested STEP export scope. The export may not match the rebuilt part.",
            relaxedPath: "SPEC/11 §6.3 item 2: the export runs from the part as it rebuilds, and the result names the equation count.", issues: [43]),
        Rule(ScopeStepExternalReferences, SafetyRuleClass.Scope,
            "The part has external references, so its exported geometry depends on other files and may not match what is open.",
            relaxedPath: "SPEC/11 §6.3 item 3: the export runs from the part as it opens, and the result names the referenced files.", issues: [43]),
        Rule(ScopeExportDirtyDependency, SafetyRuleClass.Scope,
            "A file the export depends on has unsaved changes, so the exported geometry may not match the saved files.",
            relaxedPath: "SPEC/11 §6.3 item 3: the export runs from the saved part as it opens in this SolidWorks, which takes a dependency open here with its unsaved changes; the result names those dependencies.",
            issues: [43]),
        Rule(ScopeExportBatch, SafetyRuleClass.Scope,
            "This export writes several STEP files in one change. A target that fails is reported on its own and does not undo the files already written.",
            relaxedPath: "SPEC/11 §6.3 item 5: up to 32 targets in one change, new files only, with a result per target.", issues: [43]),
        Rule(ProofExportOwnership, SafetyRuleClass.Proof,
            "SW-Agent could not inspect every indirect reference of an open document, so it cannot prove that no open model holds a file the export reads or replaces.",
            relaxedPath: "SPEC/11 §6.3: the export runs, the destination is still checked, and the result names the documents it could not inspect.", issues: [43]),
        Rule(BackupCheckpointExternalReferences, SafetyRuleClass.Backup,
            "The part has external references, and the live checkpoint cannot capture them. A restore could lose the in-context state.",
            relaxedPath: RelaxedLoadedExport + " " + RelaxedWeakerBackup),
        Rule(BackupCheckpointPreconditions, SafetyRuleClass.Backup,
            "The live checkpoint needs one visible part with one configuration, a full rebuild and no rebuild errors. Without it, unsaved work could not be restored exactly.",
            relaxedPath: RelaxedWeakerBackup),
        Rule(BackupCheckpointUnverifiableGeometry, SafetyRuleClass.Backup,
            "The checkpoint cannot verify some sketch geometry (splines, blocks or text), so its copy of the unsaved work could not be checked.",
            relaxedPath: RelaxedWeakerBackup + " The preflight finds it with a read-only content probe; a first-save set member saves with an " +
                "unverified copy and reduced verification instead of stopping the set.",
            discoveredAt: RuleDiscovery.Act, issues: [22]),
        Rule(BackupAssemblyCheckpoint, SafetyRuleClass.Backup,
            "The assembly checkpoint cannot cover this assembly (several configurations, nested or lightweight occurrences), so it could not be restored exactly."),
        Rule(ProofWriteDiskObservation, SafetyRuleClass.Proof,
            "Disk observation is unavailable for an open document or output (OS version, volume type or reparse point), so a stray write would go unseen.",
            relaxedPath: "SPEC/11 §6.7 item 1: the unobservable files are compared by size, modified time and hash before and after instead."),
        Rule(ProofPathReparse, SafetyRuleClass.Proof,
            "A model or output path goes through a reparse point (OneDrive or a junction), so SW-Agent cannot prove which file it writes.",
            relaxedPath: "SPEC/11 §6.7 item 2: the path is resolved to its final path and the file is identified by volume serial and file ID before and after."),
        Rule(ProofCleanupUnproven, SafetyRuleClass.Proof,
            "SW-Agent cannot prove the artifact still holds only its own work, so closing it without saving could discard the user's edits.",
            relaxedPath: "SPEC/11 §6.6 item 1: the agent-owned artifact is closed without saving after a checked copy, or an unverified copy " +
                "when the comparison cannot cover it. The user is asked instead (floor-ask.discard-unsaved) when it is dirty and SW-Agent " +
                "cannot attribute its changes, has no change notices, or could save no copy.",
            discoveredAt: RuleDiscovery.Act, issues: [20]),
        Rule(ScopeCleanupSingleArtifact, SafetyRuleClass.Scope,
            "Cleanup after a live assembly edit handles one artifact per change, so each can be checked on its own.", issues: [20]),
        Rule(ScopeRestoreTargetOpen, SafetyRuleClass.Scope,
            "A disk backup is restored only while the part is closed in every SolidWorks session, so the restored file is what opens next and no live state is discarded."),

        Rule(ApprovalWriteConfirmation, SafetyRuleClass.Approval,
            "The user confirms this change in the SW-Agent tray before it runs, seeing its targets, effect and backup.",
            relaxedPath: ApprovalSkipPath),

        Rule(ModeObservedRead, SafetyRuleClass.Proof,
            "The read runs without SW-Agent's verification: it compares the open documents before and after instead, so a change between the snapshots could go unseen.",
            ObservedReadPath, issues: [7, 23, 26]),

        Rule(ModeUnrestricted, SafetyRuleClass.Mode,
            "The snippet runs with full SolidWorks access. Only best-effort copies of open documents are kept, and nothing is restored automatically.",
            relaxedPath: UnrestrictedSnippetPath, issues: [8, 12, 20]),
    ];

    // The relaxed path of the three rules RequireStandaloneLive applies to a live export (SPEC/11 §6.3 item 4). On the live edit
    // route a hidden or referenced part is edited in place (§6.4) and external references weaken the backup (§6.5); a live save
    // refuses them with MarkNoRelaxedPath.
    private const string RelaxedLoadedExport =
        "SPEC/11 §6.3 item 4, on the STEP export route: the loaded model is exported by a SaveAs3 copy, without making it visible and " +
        "without a checkpoint, and the STEP body count is checked.";

    // Issue #64: the live assembly edit never keeps a change to a part it loads, in any mode. Where the mode waives the loaded-part
    // checks, the part's own live edit route (SPEC/11 §6.4) makes that change instead: the assembly route refuses with that next step
    // and marks the refusal as having no relaxed path at its own site.
    private const string RelaxedAssemblyLoadedPart = "SPEC/11 §6.4, on the part's own live edit route: the part is edited in place with its " +
        "disk backup, each referencing document is rebuilt once and reported as dirtied, and its health is compared. The assembly route " +
        "itself never keeps the change.";

    private const string RelaxedLoadedPart = RelaxedLoadedExport + " SPEC/11 §6.4, on the live edit route: the part's loaded model is " +
        "edited in place, each referencing assembly is rebuilt once with EditRebuild3 and reported as dirtied, and a sketch left in edit, " +
        "a moved rollback bar or a new rebuild error fails the change.";

    private const string RelaxedWeakerBackup = "SPEC/11 §6.5: the change runs with the strongest recovery it can still establish (an " +
        "unverified live copy or the disk backup) and states its recovery level and verification level.";

    private static readonly FrozenDictionary<string, SafetyRule> ById =
        Rows.ToFrozenDictionary(rule => rule.Id, StringComparer.Ordinal);

    /// <summary>Every classified rule, in registry order.</summary>
    public static IReadOnlyList<SafetyRule> All { get; } = Array.AsReadOnly(Rows);

    /// <summary>The rule with this id, or null when it is not classified.</summary>
    /// <param name="id">The id.</param>
    /// <returns>The rule, or null.</returns>
    public static SafetyRule? Find(string? id) => id is not null && ById.TryGetValue(id, out var rule) ? rule : null;

    /// <summary>Whether text has the shape of a rule id: lower-case kebab segments joined by dots, at most <see cref="MaxIdLength"/> characters.</summary>
    /// <param name="id">The text.</param>
    /// <returns>Whether it is well formed.</returns>
    public static bool IsWellFormedId(string? id) => id is { Length: > 0 and <= MaxIdLength } && IdShape().IsMatch(id);

    /// <summary>Marks a refusal with its rule, keeping the exception's type, so existing catches and error codes are unchanged.</summary>
    /// <typeparam name="T">The exception type.</typeparam>
    /// <param name="exception">The refusal.</param>
    /// <param name="ruleId">A registered rule id.</param>
    /// <returns>The same exception, for <c>throw SafetyRules.Attach(new IOException(...), id)</c>.</returns>
    public static T Attach<T>(T exception, string ruleId) where T : Exception
    {
        ArgumentNullException.ThrowIfNull(exception);
        Debug.Assert(ById.ContainsKey(ruleId), $"'{ruleId}' is not a registered safety rule.");
        exception.Data[DataKey] = ruleId;
        return exception;
    }

    /// <summary>The <see cref="Exception.Data"/> key that marks a refusal whose rule has no relaxed path at this site.</summary>
    public const string NoRelaxedPathKey = "swagent.rule.no-relaxed-path";

    /// <summary>The <see cref="Exception.Data"/> key of the waiver candidates a refusal carries (SPEC/11 §2.3 item 4).</summary>
    public const string WaiversKey = "swagent.waivers";

    /// <summary>
    /// Marks a refusal whose rule has a relaxed path on other routes but none at this site: a live edit of a hidden part, say,
    /// whose relaxed path exists only on the export route. The refusal then reports <c>overridable: false</c> with
    /// <c>reason: "no-relaxed-path"</c>, so the agent knows a mode change would not help.
    /// </summary>
    /// <typeparam name="T">The exception type.</typeparam>
    /// <param name="exception">A refusal that carries a rule.</param>
    /// <returns>The same exception.</returns>
    public static T MarkNoRelaxedPath<T>(T exception) where T : Exception
    {
        ArgumentNullException.ThrowIfNull(exception);
        exception.Data[NoRelaxedPathKey] = true;
        return exception;
    }

    /// <summary>Whether a refusal, or the nearest one it wraps that carries a rule, was marked by <see cref="MarkNoRelaxedPath"/>.</summary>
    /// <param name="exception">The refusal.</param>
    /// <returns>Whether its rule has no relaxed path at its site.</returns>
    public static bool HasNoRelaxedPath(Exception? exception)
    {
        for (var depth = 0; exception is not null && depth < 16; depth++)
        {
            if (exception.Data[DataKey] is string)
                return exception.Data[NoRelaxedPathKey] is true;
            exception = exception is AggregateException { InnerExceptions.Count: 1 } aggregate
                ? aggregate.InnerExceptions[0]
                : exception.InnerException;
        }
        return false;
    }

    /// <summary>
    /// The rule a refusal carries: its own, or else the nearest one of the exceptions it wraps (inner exceptions, and a single
    /// aggregated exception). Null when none carries a rule.
    /// </summary>
    /// <param name="exception">The refusal.</param>
    /// <returns>The rule id, or null.</returns>
    public static string? RuleOf(Exception? exception)
    {
        for (var depth = 0; exception is not null && depth < 16; depth++)
        {
            if (exception.Data[DataKey] is string id)
                return id;
            exception = exception is AggregateException { InnerExceptions.Count: 1 } aggregate
                ? aggregate.InnerExceptions[0]
                : exception.InnerException;
        }
        return null;
    }

    private static SafetyRule Rule(string id, SafetyRuleClass @class, string summary, string? relaxedPath = null,
        RuleDiscovery discoveredAt = RuleDiscovery.Preflight, int[]? issues = null) =>
        new(id, @class, summary, relaxedPath, discoveredAt, Array.AsReadOnly(issues ?? []));

    [GeneratedRegex("^[a-z][a-z0-9]*(-[a-z0-9]+)*(\\.[a-z0-9]+(-[a-z0-9]+)*)+$", RegexOptions.CultureInvariant)]
    private static partial Regex IdShape();
}
