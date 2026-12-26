using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Internal;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Verification;

/// <summary>The live comparison for a model. All reads use the current configuration.</summary>
internal sealed record ReadModelState(int Stamp, bool Dirty, string? Configuration, ReadModelContent? Content)
{
    // content: false reads the stamp, save flag and configuration only, for a document whose content nothing compares.
    internal static ReadModelState Capture(ModelDoc2 model, bool full, CancellationToken cancel, bool content = true)
    {
        using var reads = JobCommandScope.Reads();
        cancel.ThrowIfCancellationRequested();
        var type = DocTypes.FromSolidWorks(model.GetType());
        var stamp = model.GetUpdateStamp();
        var dirty = model.GetSaveFlag();
        var configuration = KitReader.ActiveConfigurationOf(model, type);
        if (type != DocType.Drawing && string.IsNullOrEmpty(configuration))
            throw new InvalidOperationException("The model did not report its active configuration.");

        var read = content && (full || dirty)
            ? ReadModelContent.Capture(model, configuration, cancel,
                CheaperReads.Uses(CheaperRead.FeatureList) && ReadModelContent.ListsTopLevel(type))
            : null;
        if (stamp != model.GetUpdateStamp() || dirty != model.GetSaveFlag() ||
            configuration != KitReader.ActiveConfigurationOf(model, type))
            throw new InvalidOperationException("The model changed while its comparison was captured.");
        return new(stamp, dirty, configuration, read);
    }

    internal bool SameAs(ReadModelState other) =>
        Stamp == other.Stamp && Dirty == other.Dirty && Configuration == other.Configuration &&
        (Content is null || other.Content is not null && Content.SameAs(other.Content));
}

internal sealed record ReadModelContent(string[] Features, ReadModelContent.ReadDimension[] Dimensions, ReadModelContent.ReadProperty[] Properties)
{
    internal readonly record struct ReadDimension(string Name, double Value);
    internal readonly record struct ReadProperty(string Configuration, string Name, string Value, int Type, bool Linked);

    internal bool SameAs(ReadModelContent other) =>
        Features.SequenceEqual(other.Features, StringComparer.Ordinal) &&
        Dimensions.SequenceEqual(other.Dimensions) && Properties.SequenceEqual(other.Properties);

#if DEBUG
    /// <summary>
    /// Debug only, and nothing in SW-Agent sets it: read the tree from <c>IFeatureManager.GetFeatures(false)</c> instead of walking it.
    /// Only the <c>treeRead</c> test job turns it on, to compare the two (SPEC/12). It can become the reading in use only after that
    /// comparison shows identical content on parts, assemblies and drawings.
    /// </summary>
    [ThreadStatic] internal static bool FromFeatureList;

    /// <summary>Debug only: how many feature visits of the last capture on this thread took an earlier visit's read.</summary>
    [ThreadStatic] internal static int LastReused;

    /// <summary>Debug only, for the comparison job: how often a listed read on this thread got no list and walked instead.</summary>
    [ThreadStatic] internal static int ListFallbacks;
#endif

    /// <remarks>With <c>topLevelList</c> the top level of the tree comes from <c>IFeatureManager.GetFeatures(true)</c>, one call,
    /// instead of one <c>GetNextFeature</c> per feature. The sub-features are walked as before, and the content is the same.</remarks>
    /// <summary>Whether a document of this type may have its top level listed. Not a drawing: its sheets' sketches are reached
    /// only under other features by the walk, and the listed reading counted each of them a second time (live, 2026-12-25).</summary>
    internal static bool ListsTopLevel(DocType type) => type is DocType.Part or DocType.Assembly;

    internal static ReadModelContent Capture(ModelDoc2 model, string? configuration, CancellationToken cancel, bool topLevelList = false)
    {
        using var collected = new Collector(cancel);
        var features = collected.Features;
        var dimensions = collected.Dimensions;
#if DEBUG
        if (FromFeatureList)
            ReadFeatureList();
        else
#endif
        if (topLevelList)
            ReadListedTree();
        else
            WalkFeatures(model.FirstFeature(), subfeatures: false);
#if DEBUG
        LastReused = collected.Reused;
#endif
        return collected.Finish(model, configuration);

        void Visit(Feature feature) => collected.Visit(feature);

#if DEBUG
        void ReadFeatureList()
        {
            var manager = model.FeatureManager;
            object?[] listed = [];
            try
            {
                listed = ComObjects.AsArray(manager.GetFeatures(false));
                foreach (var item in listed)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (item is not Feature feature || features.Count >= 1_000_000)
                        throw new InvalidOperationException("SolidWorks did not return a complete feature inventory.");
                    Visit(feature);
                }
            }
            finally
            {
                foreach (var item in listed)
                    ComObjects.Release(item);
                ComObjects.Release(manager);
            }
        }
#endif

        // The walk's visits, from the listed top level: each listed feature, then what is under it. The listed top level is the
        // walk's own: an absorbed sketch is in both, and so met twice, and a sketch the walk reaches only under another feature,
        // as a drawing's sheet sketches are, is in neither (compared live on 25 documents, 2024, 2026-12-25).
        void ReadListedTree()
        {
            var manager = model.FeatureManager;
            object?[] listed = [];
            try
            {
                listed = ComObjects.AsArray(manager.GetFeatures(true));
                // No answer is not an empty tree: every document has its default folders and planes.
                if (listed.Length == 0)
                {
#if DEBUG
                    ListFallbacks++;
#endif
                    WalkFeatures(model.FirstFeature(), subfeatures: false);
                    return;
                }

                foreach (var item in listed)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (item is not Feature feature || features.Count >= 1_000_000)
                        throw new InvalidOperationException("SolidWorks did not return a complete feature inventory.");
                    Visit(feature);
                    WalkFeatures(feature.GetFirstSubFeature(), subfeatures: true, depth: 1);
                }
            }
            finally
            {
                foreach (var item in listed)
                    ComObjects.Release(item);
                ComObjects.Release(manager);
            }
        }

        void WalkFeatures(object? first, bool subfeatures, int depth = 0)
        {
            var current = first;
            while (current is not null)
            {
                object? next;
                try
                {
                    cancel.ThrowIfCancellationRequested();
                    if (current is not Feature feature || depth >= 64 || features.Count >= 1_000_000)
                        throw new InvalidOperationException("SolidWorks did not return a complete feature inventory.");

                    Visit(feature);
                    WalkFeatures(feature.GetFirstSubFeature(), subfeatures: true, depth + 1);
                    next = subfeatures ? feature.GetNextSubFeature() : feature.GetNextFeature();
                }
                finally { ComObjects.Release(current); }
                current = next;
            }
        }
    }

    /// <summary>The content of the feature visits of one walk, whoever walks: <see cref="Capture"/>, or the one walk that
    /// also reads a part's structure.</summary>
    internal sealed class Collector(CancellationToken cancel) : IDisposable
    {
        private readonly FeatureVisits<ReadDimension[]> _visits = new();

        internal List<string> Features { get; } = [];
        internal List<ReadDimension> Dimensions { get; } = [];
        internal int Reused => _visits.Reused;

        /// <summary>Records one visit and returns the feature's name.</summary>
        internal string Visit(Feature feature)
        {
            var name = feature.Name ?? throw new InvalidOperationException("A feature has no name.");
            Features.Add(name);
            if (_visits.TryGet(feature, out var earlier))
                Dimensions.AddRange(earlier);
            else
            {
                var start = Dimensions.Count;
                ReadDimensions(feature, Dimensions, cancel);
                _visits.Add(feature, Dimensions.GetRange(start, Dimensions.Count - start).ToArray());
            }

            return name;
        }

        /// <summary>The visits so far, sorted, with the custom properties read now.</summary>
        internal ReadModelContent Finish(ModelDoc2 model, string? configuration) => new(
            Features.Order(StringComparer.Ordinal).ToArray(),
            Dimensions.OrderBy(row => row.Name, StringComparer.Ordinal).ThenBy(row => row.Value).ToArray(),
            ReadProperties(model, configuration, cancel));

        public void Dispose() => _visits.Dispose();
    }

    private static void ReadDimensions(Feature feature, List<ReadDimension> dimensions, CancellationToken cancel)
    {
        var current = feature.GetFirstDisplayDimension();
        while (current is not null)
        {
            object? next;
            object? parameter = null;
            try
            {
                cancel.ThrowIfCancellationRequested();
                if (current is not DisplayDimension display || dimensions.Count >= 1_000_000)
                    throw new InvalidOperationException("SolidWorks did not return a complete dimension inventory.");
                parameter = display.GetDimension();
                var dimension = parameter as Dimension;
                var name = dimension?.FullName;
                if (dimension is null || string.IsNullOrEmpty(name) ||
                    dimension.GetSystemValue3((int)swInConfigurationOpts_e.swThisConfiguration, null)
                        is not double[] { Length: 1 } values || !double.IsFinite(values[0]))
                    throw new InvalidOperationException($"A dimension of '{feature.Name}' could not be read.");
                dimensions.Add(new(name, values[0]));
                next = feature.GetNextDisplayDimension(display);
            }
            finally
            {
                ComObjects.Release(parameter);
                ComObjects.Release(current);
            }
            current = next;
        }
    }

    internal static ReadProperty[] ReadProperties(ModelDoc2 model, string? configuration, CancellationToken cancel)
    {
        var extension = model.Extension;
        try
        {
            var rows = new List<ReadProperty>();
            AddScope(string.Empty);
            if (configuration is not null)
                AddScope(configuration);
            return rows.OrderBy(row => row.Configuration, StringComparer.Ordinal)
                .ThenBy(row => row.Name, StringComparer.Ordinal).ToArray();

            void AddScope(string scope)
            {
                var manager = extension.get_CustomPropertyManager(scope);
                if (manager is null)
                    throw new InvalidOperationException("SolidWorks did not return a custom property manager.");
                try
                {
                    var names = ComObjects.AsStrings(manager.GetNames());
                    if (names.Length != manager.Count)
                        throw new InvalidOperationException("SolidWorks did not return a complete custom property inventory.");
                    foreach (var name in names)
                    {
                        cancel.ThrowIfCancellationRequested();
                        var status = manager.Get6(name, true, out var value, out _, out _, out var linked);
                        if (status == (int)swCustomInfoGetResult_e.swCustomInfoGetResult_NotPresent)
                            throw new InvalidOperationException($"Custom property '{name}' disappeared during the comparison.");
                        rows.Add(new(scope, name, value ?? string.Empty, manager.GetType2(name), linked));
                    }
                }
                finally { ComObjects.Release(manager); }
            }
        }
        finally { ComObjects.Release(extension); }
    }
}
