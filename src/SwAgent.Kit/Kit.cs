using SolidWorks.Interop.sldworks;
using SwAgent.Internal;

namespace SwAgent;

/// <summary>
/// The SW-Agent helper library (DESIGN.md §11.3). Queries (<c>sw_query</c>) see <see cref="Read"/>
/// as <c>Kit.Read.X()</c>, <c>Read.X()</c> or plain <c>X()</c>.
/// </summary>
public static partial class Kit
{
    /// <summary>
    /// The read-only query surface: open documents and their health, references, feature tree, custom properties,
    /// configurations and whole-part measurements. Returns plain data with <see cref="SwPath"/> paths. An open document is read
    /// in place; a closed one is opened hidden for the call and closed again. Every call checks
    /// the job's cancellation.
    /// </summary>
    public static class Read
    {
        /// <summary>The documents open in SolidWorks, the active one marked.</summary>
        /// <returns>One row per open document, in SolidWorks' order, including documents open only as references.</returns>
        /// <exception cref="OperationCanceledException">The job was cancelled (<c>sw_cancel</c>).</exception>
        public static IReadOnlyList<DocInfo> OpenDocuments() => KitReader.OpenDocuments();

        /// <summary>
        /// The state every open document is left in, hidden ones included: in sketch edit, rolled back, needing a rebuild,
        /// with rebuild errors. Run it before reporting that a change is finished, and when SolidWorks behaves oddly: a
        /// document an assembly references can be left in sketch edit or rolled back while the assembly itself reads normal
        /// (issue #12). Reads only; opens nothing.
        /// <para>
        /// Its SolidWorks calls are recorded as working in SW-Macro-Database's API ledger (What's Wrong and NeedsRebuild2 on
        /// SolidWorks 2024 SP5 and 2026; FeatureByPositionReverse and IsRolledBack on 2026), but this method as a whole has not
        /// yet been run against a live SolidWorks, and GetActiveSketch2 on a hidden document is not yet observed.
        /// </para>
        /// </summary>
        /// <returns>One row per open document, in SolidWorks' order; <see cref="DocHealthInfo.Problems"/> says in words what is wrong.</returns>
        /// <exception cref="InvalidOperationException">The call is scoped to verified targets (<c>observeDocument</c>, a full-API job).</exception>
        /// <exception cref="OperationCanceledException">The job was cancelled (<c>sw_cancel</c>).</exception>
        /// <example>
        /// The documents something is wrong with:
        /// <code>
        /// Health().Where(d =&gt; d.Problems.Count &gt; 0).Select(d =&gt; new { d.Title, d.Visible, d.Problems })
        /// </code>
        /// </example>
        public static IReadOnlyList<DocHealthInfo> Health() => KitReader.Health();

        /// <summary>The documents a file references, without opening it.</summary>
        /// <param name="path">The part, assembly or drawing.</param>
        /// <param name="traverse"><see cref="Traverse.Direct"/> for its own references, <see cref="Traverse.All"/> for all levels.</param>
        /// <param name="search">Whether to resolve missing references with SolidWorks' search rules instead of the recorded paths.</param>
        /// <returns>One row per referenced document, each file once; virtual components are left out (they live inside their assembly).</returns>
        /// <exception cref="ArgumentException">The path is relative, malformed, or not a part, assembly or drawing.</exception>
        /// <exception cref="FileNotFoundException">The document is not open and its file does not exist.</exception>
        /// <exception cref="OperationCanceledException">The job was cancelled (<c>sw_cancel</c>).</exception>
        /// <exception cref="InvalidOperationException">SolidWorks cannot read the file.</exception>
        public static IReadOnlyList<RefInfo> References(SwPath path, Traverse traverse = Traverse.Direct, bool search = false) =>
            KitReader.References(path, traverse, search);

        /// <summary>
        /// The FeatureManager tree of a document, in tree order: the top-level features, a sketch a
        /// feature consumed just before that feature, and a folder's contents after the folder with
        /// <see cref="FeatureInfo.Depth"/> one more.
        /// </summary>
        /// <param name="path">The part, assembly or drawing.</param>
        /// <param name="filter">Keeps only features whose name or type contains this text (ignoring case); null keeps all.</param>
        /// <returns>One row per feature.</returns>
        /// <exception cref="ArgumentException">The path is relative, malformed, or not a part, assembly or drawing.</exception>
        /// <exception cref="FileNotFoundException">The document is not open and its file does not exist.</exception>
        /// <exception cref="OperationCanceledException">The job was cancelled (<c>sw_cancel</c>).</exception>
        public static IReadOnlyList<FeatureInfo> FeatureTree(SwPath path, string? filter = null) => KitReader.FeatureTree(path, filter);

        /// <summary>
        /// Features, dimensions, bodies and components of a document in one pass, with bounded output. Use it instead of walking
        /// them one call at a time, and read once, not before and after each step. Ask only for the <paramref name="parts"/> needed. For <c>ctx.Document</c> or another model
        /// already in hand, such as an untitled one, use <see cref="Docs.ReadModel"/>.
        /// </summary>
        /// <param name="path">The part, assembly or drawing.</param>
        /// <param name="parts">What to read; ask only for what is needed.</param>
        /// <param name="filter">
        /// Keeps only rows whose name contains this text (ignoring case; a dimension's name without its <c>@document</c> suffix),
        /// features by type and components by path too; null keeps all.
        /// </param>
        /// <returns>A <see cref="ModelInfo"/>; a list that was not asked for is empty.</returns>
        /// <exception cref="ArgumentException">The path is relative, malformed, or not a part, assembly or drawing.</exception>
        /// <exception cref="FileNotFoundException">The document is not open and its file does not exist.</exception>
        /// <exception cref="OperationCanceledException">The job was cancelled (<c>sw_cancel</c>).</exception>
        /// <example>
        /// <code>
        /// var model = Read.Model(@"C:\Models\Gear.sldprt", ModelParts.Dimensions, "Boss");
        /// return model.Dimensions;
        /// </code>
        /// </example>
        public static ModelInfo Model(SwPath path, ModelParts parts = ModelParts.All, string? filter = null) =>
            KitReader.Model(path, parts, filter);

        /// <summary>The custom properties of a document: file-level, or of one configuration.</summary>
        /// <param name="path">The part, assembly or drawing.</param>
        /// <param name="configuration">A configuration name for its configuration-specific properties; null for the file-level ones.</param>
        /// <returns>One row per property, with its value as written and as evaluated.</returns>
        /// <exception cref="ArgumentException">The path is relative, malformed, or not a part, assembly or drawing, or the configuration does not exist (or the document is a drawing).</exception>
        /// <exception cref="FileNotFoundException">The document is not open and its file does not exist.</exception>
        /// <exception cref="OperationCanceledException">The job was cancelled (<c>sw_cancel</c>).</exception>
        public static IReadOnlyList<PropInfo> Properties(SwPath path, string? configuration = null) => KitReader.Properties(path, configuration);

        /// <summary>The configurations of a part or assembly; a drawing has none.</summary>
        /// <param name="path">The part or assembly.</param>
        /// <returns>One row per configuration; empty for a drawing.</returns>
        /// <exception cref="ArgumentException">The path is relative, malformed, or not a part, assembly or drawing.</exception>
        /// <exception cref="FileNotFoundException">The document is not open and its file does not exist.</exception>
        /// <exception cref="OperationCanceledException">The job was cancelled (<c>sw_cancel</c>).</exception>
        public static IReadOnlyList<ConfigInfo> Configurations(SwPath path) => KitReader.Configurations(path);

        /// <summary>Measures mass, volume and center of mass for all solid bodies in the part's active configuration. Includes hidden bodies and ignores the user's selection.</summary>
        /// <param name="path">The part to measure.</param>
        /// <returns>A <see cref="MassPropertiesInfo"/> with kilograms, cubic metres and metres.</returns>
        /// <exception cref="ArgumentException">The path is invalid or the document is unsupported for part measurements.</exception>
        /// <exception cref="FileNotFoundException">The part is closed and its file does not exist.</exception>
        /// <exception cref="InvalidOperationException">The active configuration has no solid bodies or SolidWorks could not measure the part.</exception>
        /// <exception cref="OperationCanceledException">The job was cancelled (<c>sw_cancel</c>).</exception>
        /// <entry id="reading-10-mass-properties-as-an-oracle" />
        [Entry("reading-10-mass-properties-as-an-oracle")]
        public static MassPropertiesInfo MassProperties(SwPath path) => KitReader.MassProperties(path);

        /// <summary>Measures the approximate model-axis-aligned bounds of all solid bodies in the part's active configuration. Includes hidden bodies and ignores the user's selection.</summary>
        /// <param name="path">The part to measure.</param>
        /// <returns>A <see cref="BoundingBoxInfo"/> with minimum and maximum XYZ coordinates in metres.</returns>
        /// <exception cref="ArgumentException">The path is invalid or the document is unsupported for part measurements.</exception>
        /// <exception cref="FileNotFoundException">The part is closed and its file does not exist.</exception>
        /// <exception cref="InvalidOperationException">The active configuration has no solid bodies or SolidWorks could not measure the part.</exception>
        /// <exception cref="OperationCanceledException">The job was cancelled (<c>sw_cancel</c>).</exception>
        /// <entry id="reading-09-bounding-box" />
        [Entry("reading-09-bounding-box")]
        public static BoundingBoxInfo BoundingBox(SwPath path) => KitReader.BoundingBox(path);

        /// <summary>Reads cylindrical and planar geometry and other surface counts in the part's active configuration. Includes hidden solid bodies. Coordinates and lengths are in metres in part space.</summary>
        /// <param name="part">The part to read.</param>
        /// <param name="query">Optional surface and axis filters. Omit to include every surface category.</param>
        /// <returns>Up to 500 matching faces, grouped by body, and the total number of matches. Return selected fields from large results.</returns>
        /// <exception cref="ArgumentException">The part or query is invalid.</exception>
        /// <exception cref="FileNotFoundException">The part is closed and its file does not exist.</exception>
        /// <exception cref="InvalidOperationException">The active configuration has no solid bodies or SolidWorks could not measure a face.</exception>
        /// <exception cref="OperationCanceledException">The job was cancelled.</exception>
        /// <example>
        /// This query checks a known bore centered on the Z axis. Set the origin to a point
        /// midway through the bore and use the drawing's nominal radius to select the intended
        /// cylinder. A shorter arc with a matching planar flat is a D-bore.
        /// <code>
        /// var axis = new FaceAxis(new PointMetres(0, 0, 0.005), new Direction3(0, 0, 1));
        /// var q = new FaceQuery(FaceSurfaceTypes.Cylindrical | FaceSurfaceTypes.Planar, axis,
        ///     MaxAxisAngleDegrees: 0.01);
        /// var geometry = Faces(@"C:\Models\Gear.sldprt", q);
        /// if (geometry.Truncated) return new { geometry.Truncated, geometry.TotalFaceCount };
        /// const double tolerance = 0.000001;
        /// foreach (var body in geometry.Bodies)
        /// {
        ///     var bore = body.Cylinders.FirstOrDefault(c =&gt; c.Concave
        ///         &amp;&amp; c.AxisOffsetMetres &lt;= tolerance
        ///         &amp;&amp; Math.Abs(c.RadiusMetres - 0.005) &lt;= tolerance);
        ///     if (bore == null) continue;
        ///     var diameterMetres = 2 * bore.RadiusMetres;
        ///     if (bore.AngularExtentDegrees &gt;= 359.9999)
        ///         return new { shape = "round", diameterMetres, flatDistanceMetres = (double?)null };
        ///     foreach (var plane in body.Planes)
        ///     {
        ///         if (plane.AxisDistanceMetres is not double distance || distance &gt;= bore.RadiusMetres) continue;
        ///         var n = plane.Normal;
        ///         var o = axis.OriginMetres;
        ///         var travel = plane.SignedDistanceMetres - (n.X * o.X + n.Y * o.Y + n.Z * o.Z);
        ///         var x = o.X + travel * n.X;
        ///         var y = o.Y + travel * n.Y;
        ///         var z = o.Z + travel * n.Z;
        ///         if (x &gt;= plane.MinMetres.X - tolerance &amp;&amp; x &lt;= plane.MaxMetres.X + tolerance
        ///             &amp;&amp; y &gt;= plane.MinMetres.Y - tolerance &amp;&amp; y &lt;= plane.MaxMetres.Y + tolerance
        ///             &amp;&amp; z &gt;= plane.MinMetres.Z - tolerance &amp;&amp; z &lt;= plane.MaxMetres.Z + tolerance)
        ///             return new { shape = "D", diameterMetres, flatDistanceMetres = distance };
        ///     }
        ///     return new { shape = "partial cylinder; no matching flat found", diameterMetres };
        /// }
        /// return new { shape = "bore not found" };
        /// </code>
        /// </example>
        public static FaceGeometryInfo Faces(SwPath part, FaceQuery? query = null) => KitReader.Faces(part, query);
    }

    /// <summary>Open document lookups and approved export operations for scripts and snippets.</summary>
    public static class Docs
    {
        /// <summary>Stage the approved closed edit of <c>ctx.Document</c> for verified native publication.</summary>
        public static void SaveNativePart(ModelDoc2 document)
        {
            ArgumentNullException.ThrowIfNull(document);
            var runtime = KitRuntime.Required;
            runtime.Cancel.ThrowIfCancellationRequested();
            if (runtime is not IAgentNativeSaveRuntime save)
                throw new InvalidOperationException("The current job does not grant a negotiated closed native save.");
            save.Save(document);
        }

        /// <summary>Runs a synchronous edit of the approved closed standalone part on the worker's private copy.</summary>
        /// <param name="source">The approved disk path.</param>
        /// <param name="edit">The callback that borrows the editor until it returns.</param>
        /// <entry id="curves-08-rebuild-once" />
        [Entry("curves-08-rebuild-once")]
        public static void EditClosedPart(SwPath source, Action<ClosedPartEditor> edit)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(edit);
            EditRuntime().EditClosedPart(source, edit);
        }

        /// <summary>
        /// Edits the approved open part in memory, on the negotiated live routes that grant it (the legacy live-part write without
        /// <c>writeContract</c>, and the paired standalone route). An agent-v1 <c>sw_run_snippet</c> with effects
        /// <c>"edits-open-document"</c> has no such grant: it edits <c>ctx.Document</c>, the approved part, inside
        /// <c>Kit.Batch(ctx.Document!)</c>.
        /// </summary>
        public static void EditOpenPart(SwPath source, Action<LivePartEditor> edit)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(edit);
            LiveEditRuntime().EditOpenPart(source, edit);
        }

        /// <summary>Saves an explicitly approved open part to its established path.</summary>
        public static void SaveOpenPart(SwPath source)
        {
            ArgumentNullException.ThrowIfNull(source);
            var runtime = KitRuntime.Required;
            runtime.Cancel.ThrowIfCancellationRequested();
            if (runtime is not ILivePartSaveRuntime save)
                throw new InvalidOperationException("This job has no explicit open-part save grant.");
            save.SaveOpenPart(source);
        }

        /// <summary>Gives the exact approved untitled part its first native file path.</summary>
        public static void FirstSaveOpenPart(string untitledTitle, SwPath destination)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(untitledTitle);
            ArgumentNullException.ThrowIfNull(destination);
            var runtime = KitRuntime.Required;
            runtime.Cancel.ThrowIfCancellationRequested();
            if (runtime is not IFirstSavePartRuntime firstSave)
                throw new InvalidOperationException("This job has no untitled first-save grant.");
            firstSave.FirstSaveOpenPart(untitledTitle, destination);
        }

        /// <summary>Gives the next approved owned document in a first-save set its native file path.</summary>
        public static void FirstSaveOwned(string documentRef, SwPath destination)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(documentRef);
            ArgumentNullException.ThrowIfNull(destination);
            var runtime = KitRuntime.Required;
            runtime.Cancel.ThrowIfCancellationRequested();
            if (runtime is not IFirstSaveOwnedRuntime save)
                throw new InvalidOperationException("This job has no owned first-save grant.");
            save.FirstSaveOwned(documentRef, destination);
        }

        /// <summary>Stages a copy of the approved closed part in this SolidWorks writer's native version.</summary>
        public static void UpgradeClosedPart(SwPath source)
        {
            ArgumentNullException.ThrowIfNull(source);
            var runtime = KitRuntime.Required;
            runtime.Cancel.ThrowIfCancellationRequested();
            if (runtime is not IClosedPartUpgradeRuntime upgrade)
                throw new InvalidOperationException("This job has no closed-part version upgrade grant.");
            upgrade.UpgradeClosedPart(source);
        }

        /// <summary>Upgrades one approved standalone part in the assigned closed or open write route.</summary>
        public static void UpgradePartVersion(SwPath source)
        {
            ArgumentNullException.ThrowIfNull(source);
            var runtime = KitRuntime.Required;
            runtime.Cancel.ThrowIfCancellationRequested();
            if (runtime is IOpenPartUpgradeRuntime open)
                open.UpgradeOpenPartVersion(source);
            else if (runtime is IClosedPartUpgradeRuntime closed)
                closed.UpgradeClosedPart(source);
            else
                throw new InvalidOperationException("This job has no native part version upgrade grant.");
        }

        /// <summary>Stages one new native part for each configuration of the approved closed master.</summary>
        public static void SplitClosedPartConfigurations(SwPath master, SwPath outputFolder, string nameFormat)
        {
            ArgumentNullException.ThrowIfNull(master);
            ArgumentNullException.ThrowIfNull(outputFolder);
            ArgumentException.ThrowIfNullOrWhiteSpace(nameFormat);
            var runtime = KitRuntime.Required;
            runtime.Cancel.ThrowIfCancellationRequested();
            if (runtime is not IClosedPartSplitRuntime split)
                throw new InvalidOperationException("This job has no closed-part configuration split grant.");
            split.SplitClosedPartConfigurations(master, outputFolder, nameFormat);
        }

        /// <summary>Stages the configurations of the approved closed or already-open standalone master.</summary>
        public static void SplitPartConfigurations(SwPath master, SwPath outputFolder, string nameFormat) =>
            SplitClosedPartConfigurations(master, outputFolder, nameFormat);

        /// <summary>Stages the approved native part after its batch has verified the rebuild.</summary>
        /// <param name="document">The editor borrowed by the active closed-part callback.</param>
        /// <exception cref="InvalidOperationException">The write grant does not own the editor, or its batch is incomplete.</exception>
        /// <entry id="curves-08-rebuild-once" />
        [Entry("curves-08-rebuild-once")]
        public static void Save(ClosedPartEditor document)
        {
            ArgumentNullException.ThrowIfNull(document);
            EditRuntime().Save(document);
        }

        /// <summary>Exports one approved closed standalone part to its approved STEP destination.</summary>
        /// <param name="source">The approved native part path.</param>
        /// <param name="destination">The approved STEP file path.</param>
        /// <exception cref="InvalidOperationException">The current job does not have an export grant.</exception>
        /// <entry id="files-04-export-a-body-to-step" />
        [Entry("files-04-export-a-body-to-step")]
        public static void Export(SwPath source, SwPath destination)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(destination);
            var runtime = KitRuntime.Required;
            runtime.Cancel.ThrowIfCancellationRequested();
            if (runtime is not IDocumentExportRuntime export)
                throw new InvalidOperationException("This job has no document export grant.");
            export.Export(source, destination);
        }

        /// <summary>Stages a native part from an approved standalone STEP input.</summary>
        /// <param name="source">The approved STEP input.</param>
        /// <param name="destination">The approved new native part path.</param>
        /// <entry id="files-01-batch-convert-step" />
        /// <packaged-script id="convert-step-part" entry="files-06-import-standalone-step-part" />
        [Entry("files-01-batch-convert-step")]
        public static void ImportStepPart(SwPath source, SwPath destination)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(destination);
            var runtime = KitRuntime.Required;
            runtime.Cancel.ThrowIfCancellationRequested();
            if (runtime is not IDocumentImportRuntime import)
                throw new InvalidOperationException("This job has no STEP import grant.");
            import.ImportStepPart(source, destination);
        }

        /// <summary>
        /// <see cref="Read.Model"/> for a model already in hand, such as <c>ctx.Document</c>: one pass over its features,
        /// dimensions, bodies and components, with bounded output. Opens, activates and changes nothing.
        /// </summary>
        /// <param name="document">An open model. In a job with verified targets it must have a path, inside that scope.</param>
        /// <param name="parts">What to read; ask only for what is needed.</param>
        /// <param name="filter">As for <see cref="Read.Model"/>.</param>
        /// <returns>A <see cref="ModelInfo"/>.</returns>
        /// <exception cref="OperationCanceledException">The job was cancelled.</exception>
        public static ModelInfo ReadModel(ModelDoc2 document, ModelParts parts = ModelParts.All, string? filter = null)
        {
            ArgumentNullException.ThrowIfNull(document);
            return KitReader.Model(document, parts, filter);
        }

        /// <summary>
        /// Finds an open document by a case-insensitive title substring. A verified read searches its verified scope: a single exact
        /// title (with or without the file extension) wins, else a single substring match, and several matches are refused. An
        /// observed read searches every open document, the active one first.
        /// </summary>
        /// <param name="titleSubstring">A nonempty substring of the document's SolidWorks title.</param>
        /// <returns>The matching model, or null. Borrow the handle on the job's STA for this call only. The worker releases it.</returns>
        /// <entry id="connect-07-find-open-document" />
        [Entry("connect-07-find-open-document")]
        public static ModelDoc2? FindOpenDocument(string titleSubstring)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(titleSubstring);
            return ScopedRuntime().FindOpenDocument(titleSubstring);
        }

        /// <summary>Runs a synchronous read with a verified, visible part active on the job STA. A switch requires one identifiable model window per affected part. Returns to the previous part while Kit can verify that it still owns the temporary activation.</summary>
        /// <param name="document">A currently open part in the verified scope.</param>
        /// <param name="read">The synchronous read. Leave the active window and selections to SolidWorks and Kit.</param>
        /// <exception cref="InvalidOperationException">A required switch is unsafe, or a temporary UI scope is already active.</exception>
        public static void WithActiveDocument(ModelDoc2 document, Action read)
        {
            ArgumentNullException.ThrowIfNull(document);
            ArgumentNullException.ThrowIfNull(read);
            ScopedRuntime().WithTemporaryUi(document, null, 0, read);
        }
    }

    /// <summary>Feature lookups for full-API scripts and snippets.</summary>
    public static class Features
    {
        /// <summary>Renames the unique approved top-level feature and verifies the exact name SolidWorks kept.</summary>
        /// <param name="document">The borrowed editor of the privately owned closed part.</param>
        /// <param name="currentName">The exact existing feature name.</param>
        /// <param name="newName">The approved unoccupied name.</param>
        /// <entry id="curves-07-rename-a-feature" />
        [Entry("curves-07-rename-a-feature")]
        public static void Rename(ClosedPartEditor document, string currentName, string newName)
        {
            ArgumentNullException.ThrowIfNull(document);
            ArgumentException.ThrowIfNullOrWhiteSpace(currentName);
            ArgumentException.ThrowIfNullOrWhiteSpace(newName);
            FeatureEditRuntime().Rename(document, currentName, newName);
        }

        /// <summary>Wraps the approved top-level feature in a new folder and verifies the exact name and membership.</summary>
        /// <param name="document">The borrowed editor of the privately owned closed part.</param>
        /// <param name="featureName">The exact feature name.</param>
        /// <param name="folderName">The approved unoccupied folder name.</param>
        /// <entry id="curves-11-feature-tree-folders" />
        [Entry("curves-11-feature-tree-folders")]
        public static void GroupInFolder(ClosedPartEditor document, string featureName, string folderName)
        {
            ArgumentNullException.ThrowIfNull(document);
            ArgumentException.ThrowIfNullOrWhiteSpace(featureName);
            ArgumentException.ThrowIfNullOrWhiteSpace(folderName);
            FeatureEditRuntime().GroupInFolder(document, featureName, folderName);
        }

        /// <summary>Sets an approved driving dimension in the current configuration during a closed-part batch.</summary>
        /// <param name="document">The editor borrowed by the active closed-part callback.</param>
        /// <param name="name">The fully qualified SolidWorks dimension name.</param>
        /// <param name="metres">The finite dimension value in metres.</param>
        /// <entry id="features-04-read-a-features-dimensions" />
        [Entry("features-04-read-a-features-dimensions")]
        public static void SetDrivingDimension(ClosedPartEditor document, string name, double metres)
        {
            ArgumentNullException.ThrowIfNull(document);
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            if (!double.IsFinite(metres))
                throw new ArgumentOutOfRangeException(nameof(metres), "A driving dimension value must be finite.");
            EditRuntime().SetDrivingDimension(document, name, metres);
        }

        /// <summary>
        /// Sets an approved driving length during an in-memory part batch, inside <see cref="Docs.EditOpenPart"/> on the routes that
        /// grant it. An agent-v1 edits-open-document snippet has no <see cref="LivePartEditor"/>: it sets the dimension on
        /// <c>ctx.Document</c> (<c>Dimension.SetSystemValue3</c>) inside <c>Kit.Batch(ctx.Document!)</c>.
        /// </summary>
        public static void SetDrivingDimension(LivePartEditor document, string name, double metres)
        {
            ArgumentNullException.ThrowIfNull(document);
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            if (!double.IsFinite(metres))
                throw new ArgumentOutOfRangeException(nameof(metres), "A driving dimension value must be finite.");
            LiveEditRuntime().SetDrivingDimension(document, name, metres);
        }

        /// <summary>Finds a feature by exact, case-sensitive name, including sub-features in the bounded tree walk.</summary>
        /// <param name="document">A currently open model in the verified scope.</param>
        /// <param name="name">The feature's name as displayed by SolidWorks.</param>
        /// <returns>The matching feature, or null. Borrow the handle on the job's STA for this call only. The worker releases it.</returns>
        /// <exception cref="InvalidOperationException">The document is outside the verified scope, or the feature walk exceeded its entry limit.</exception>
        /// <entry id="connect-08-find-feature-by-name" />
        [Entry("connect-08-find-feature-by-name")]
        public static Feature? FindByName(ModelDoc2 document, string name)
        {
            ArgumentNullException.ThrowIfNull(document);
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            return ScopedRuntime().FindFeature(document, name);
        }
    }

    /// <summary>Defers redraw during approved edits and verifies rebuild issues when the scope is disposed. Never set CommandInProgress yourself; use using (Kit.Batch(...)): SolidWorks counts that flag.</summary>
    /// <param name="document">The editor borrowed by the active closed-part callback.</param>
    /// <returns>A synchronous scope that rebuilds the part once when disposed. Complete this scope before saving.</returns>
    /// <entry id="curves-08-rebuild-once" />
    [Entry("curves-08-rebuild-once")]
    public static IDisposable Batch(ClosedPartEditor document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return EditRuntime().BeginBatch(document);
    }

    /// <summary>Starts an in-memory part batch whose disposal rebuilds the part once. Never set CommandInProgress yourself; use using (Kit.Batch(...)): SolidWorks counts that flag.</summary>
    public static IDisposable Batch(LivePartEditor document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return LiveEditRuntime().BeginBatch(document);
    }

    /// <summary>Sets CommandInProgress temporarily and rebuilds the part supplied by an in-memory edit when the scope is disposed. Never set CommandInProgress yourself; use using (Kit.Batch(...)): SolidWorks counts that flag.</summary>
    public static IDisposable Batch(ModelDoc2 document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var runtime = KitRuntime.Required;
        runtime.Cancel.ThrowIfCancellationRequested();
        if (runtime is not IModelBatchRuntime batch)
            throw new InvalidOperationException("This job has no model batch grant.");
        return batch.BeginBatch(document);
    }

    private static ILivePartEditRuntime LiveEditRuntime()
    {
        var runtime = KitRuntime.Required;
        runtime.Cancel.ThrowIfCancellationRequested();
        return runtime as ILivePartEditRuntime ?? throw new InvalidOperationException(
            "This job has no live-part edit grant. An agent-v1 edits-open-document snippet edits ctx.Document, inside Kit.Batch(ctx.Document!).");
    }

    private static IClosedPartEditRuntime EditRuntime()
    {
        var runtime = KitRuntime.Required;
        runtime.Cancel.ThrowIfCancellationRequested();
        return runtime as IClosedPartEditRuntime ?? throw new InvalidOperationException("This job has no closed-part edit grant.");
    }

    private static IClosedPartFeatureEditRuntime FeatureEditRuntime()
    {
        var runtime = KitRuntime.Required;
        runtime.Cancel.ThrowIfCancellationRequested();
        return runtime as IClosedPartFeatureEditRuntime ?? throw new InvalidOperationException("This job has no closed-part feature edit grant.");
    }

    /// <summary>Temporary reference-plane selection for full-API scripts and snippets.</summary>
#pragma warning disable CA1716 // The published script language and Kit.Select API are C#.
    public static class Select
#pragma warning restore CA1716
    {
        /// <summary>Runs a synchronous read with a single marked reference plane selected, temporarily activating its visible part if needed. A selection change requires one identifiable model window per affected part. The original list must be empty or contain restorable reference-plane picks. Kit preserves an observed user takeover and withholds results when restoration cannot be verified.</summary>
        /// <param name="document">A currently open part in the verified scope.</param>
        /// <param name="feature">A reference plane borrowed from this part through Kit.Features.FindByName.</param>
        /// <param name="mark">The nonnegative selection mark.</param>
        /// <param name="read">The synchronous read. Leave the active window and selections to SolidWorks and Kit.</param>
        /// <exception cref="InvalidOperationException">Activation or selection cannot be safely performed, or a temporary UI scope is already active.</exception>
        /// <entry id="reading-04-read-the-selection" />
        [Entry("reading-04-read-the-selection")]
        public static void WithFeature(ModelDoc2 document, Feature feature, int mark, Action read)
        {
            ArgumentNullException.ThrowIfNull(document);
            ArgumentNullException.ThrowIfNull(feature);
            ArgumentOutOfRangeException.ThrowIfNegative(mark);
            ArgumentNullException.ThrowIfNull(read);
            ScopedRuntime().WithTemporaryUi(document, feature, mark, read);
        }
    }

    private static IScopedKitRuntime ScopedRuntime() => KitRuntime.Required as IScopedKitRuntime
        ?? throw new InvalidOperationException("This Kit method requires a full-API job with verified targets.");
}
