namespace SwAgent;

/// <summary>
/// The SW-Agent helper library (DESIGN.md §11.3). Queries (<c>sw_query</c>) see <see cref="Read"/>
/// as <c>Kit.Read.X()</c>, <c>Read.X()</c> or plain <c>X()</c>.
/// </summary>
public static class Kit
{
    /// <summary>
    /// The read-only query surface: open documents, references, feature tree, custom properties,
    /// configurations. Returns plain data with <see cref="SwPath"/> paths. An open document is read
    /// in place; a closed one is opened hidden for the call and closed again. Every call checks
    /// the job's cancellation.
    /// </summary>
    public static class Read
    {
        /// <summary>The documents open in SolidWorks, the active one marked.</summary>
        /// <returns>One row per open document.</returns>
        public static IReadOnlyList<DocInfo> OpenDocuments() => throw NotYetImplemented();

        /// <summary>The documents a file references, without opening it.</summary>
        /// <param name="path">The part, assembly or drawing.</param>
        /// <param name="traverse"><see cref="Traverse.Direct"/> for its own references, <see cref="Traverse.All"/> for all levels.</param>
        /// <param name="search">Whether to resolve missing references with SolidWorks' search rules instead of the recorded paths.</param>
        /// <returns>One row per referenced document.</returns>
        public static IReadOnlyList<RefInfo> References(SwPath path, Traverse traverse = Traverse.Direct, bool search = false) =>
            throw NotYetImplemented();

        /// <summary>The FeatureManager tree of a document, depth first.</summary>
        /// <param name="path">The part, assembly or drawing.</param>
        /// <param name="filter">Keeps only features whose name or type contains this text (ignoring case); null keeps all.</param>
        /// <returns>One row per feature.</returns>
        public static IReadOnlyList<FeatureInfo> FeatureTree(SwPath path, string? filter = null) => throw NotYetImplemented();

        /// <summary>The custom properties of a document: file-level, or of one configuration.</summary>
        /// <param name="path">The part, assembly or drawing.</param>
        /// <param name="configuration">A configuration name for its configuration-specific properties; null for the file-level ones.</param>
        /// <returns>One row per property.</returns>
        public static IReadOnlyList<PropInfo> Properties(SwPath path, string? configuration = null) => throw NotYetImplemented();

        /// <summary>The configurations of a part or assembly.</summary>
        /// <param name="path">The part or assembly.</param>
        /// <returns>One row per configuration.</returns>
        public static IReadOnlyList<ConfigInfo> Configurations(SwPath path) => throw NotYetImplemented();

        // Build step 3 implements these on the worker; until then each call still requires a job
        // and honours cancellation, so the contract callers see does not change.
        private static NotImplementedException NotYetImplemented()
        {
            KitRuntime.Required.Cancel.ThrowIfCancellationRequested();
            return new NotImplementedException("Kit.Read arrives in Phase A build step 3.");
        }
    }
}
