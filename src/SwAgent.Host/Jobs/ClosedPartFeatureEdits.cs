using System.Runtime.ExceptionServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>Checked feature-tree operations for a private, owned part in a native edit job.</summary>
internal static class ClosedPartFeatureEdits
{
    private const string FolderType = "FtrFolder";
    private const string FolderSentinel = "___EndTag___";

    internal static void Rename(ModelDoc2 part, string currentName, string newName, Action requireOwned, CancellationToken cancel)
    {
        RequireNames(currentName, newName);
        cancel.ThrowIfCancellationRequested();
        requireOwned();
        RequireFreeName(part, newName, cancel);
        var feature = FindTopLevelFeature(part, currentName, cancel);
        try
        {
            if (feature.GetTypeName2() == FolderType)
                throw new IOException($"'{currentName}' is a feature folder or its closing marker.");
            requireOwned();
            SetExactName(feature, newName);
        }
        finally { ComObjects.Release(feature); }
        requireOwned();
        RequireRenamed(part, currentName, newName, cancel);
    }

    internal static void RequireRenamed(ModelDoc2 part, string currentName, string newName, CancellationToken cancel)
    {
        var renamed = FindTopLevelFeature(part, newName, cancel);
        ComObjects.Release(renamed);
        RequireFreeName(part, currentName, cancel);
    }

    internal static void GroupInFolder(ModelDoc2 part, string featureName, string folderName, Action requireOwned, CancellationToken cancel)
    {
        RequireNames(featureName, folderName);
        cancel.ThrowIfCancellationRequested();
        requireOwned();
        RequireFreeName(part, folderName, cancel);
        var feature = FindTopLevelFeature(part, featureName, cancel, requireNoFolders: true);
        object? selection = null;
        FeatureManager? manager = null;
        Feature? folder = null;
        var picking = false;
        Exception? failed = null;
        try
        {
            selection = part.SelectionManager;
            if (selection is not SelectionMgr selected || selected.GetSelectedObjectCount2(-1) != 0)
                throw new IOException("Grouping requires an empty, identifiable selection on the private part.");
            requireOwned();
            picking = true;
            if (!feature.Select2(false, 0) || selected.GetSelectedObjectCount2(-1) != 1)
                throw new IOException($"SolidWorks did not select feature '{featureName}' for the folder.");
            var picked = selected.GetSelectedObject6(1, -1);
            try
            {
                if (picked is not Feature chosen || !string.Equals(chosen.Name, featureName, StringComparison.Ordinal))
                    throw new IOException($"The selection does not identify feature '{featureName}'.");
            }
            finally { ComObjects.Release(picked); }
            requireOwned();
            manager = part.FeatureManager;
            folder = manager.InsertFeatureTreeFolder2((int)swFeatureTreeFolderType_e.swFeatureTreeFolder_Containing);
            if (folder is null || folder.GetTypeName2() != FolderType)
                throw new IOException($"SolidWorks did not create feature folder '{folderName}'.");
            requireOwned();
            SetExactName(folder, folderName);
            RequireMembers(folder, featureName);
        }
#pragma warning disable CA1031 // Always attempt safe selection restoration after a failed grouping.
        catch (Exception error) { failed = error; }
#pragma warning restore CA1031

        Exception? cleanup = null;
        try
        {
            if (picking)
            {
                requireOwned();
                part.ClearSelection2(true);
                if (selection is SelectionMgr selected && selected.GetSelectedObjectCount2(-1) != 0)
                    throw new IOException("The private part selection did not return to its original empty state.");
            }
        }
#pragma warning disable CA1031 // Report cleanup failure alongside any grouping failure.
        catch (Exception error) { cleanup = error; }
#pragma warning restore CA1031
        finally
        {
            ComObjects.Release(folder);
            ComObjects.Release(manager);
            ComObjects.Release(selection);
            ComObjects.Release(feature);
        }
        if (failed is not null && cleanup is not null)
            throw new AggregateException("Feature grouping and private selection restoration both failed.", failed, cleanup);
        if ((failed ?? cleanup) is { } exception)
            ExceptionDispatchInfo.Capture(exception).Throw();
        requireOwned();
        RequireFolder(part, featureName, folderName, cancel);
    }

    internal static void RequireFolder(ModelDoc2 part, string featureName, string folderName, CancellationToken cancel)
    {
        var folder = FindTopLevelFeature(part, folderName, cancel);
        try { RequireMembers(folder, featureName); }
        finally { ComObjects.Release(folder); }
    }

    private static Feature FindTopLevelFeature(ModelDoc2 part, string name, CancellationToken cancel, bool requireNoFolders = false)
    {
        var current = part.FirstFeature();
        Feature? found = null;
        var visited = 0;
        try
        {
            while (current is Feature feature)
            {
                cancel.ThrowIfCancellationRequested();
                if (++visited > 5000)
                    throw new IOException("The top-level feature inventory did not finish.");
                if (requireNoFolders && feature.GetTypeName2() == FolderType)
                    throw new IOException("This grouping operation requires a part with no existing feature-tree folders.");
                var matches = feature.Name == name;
                if (matches && found is not null)
                    throw new IOException($"Top-level feature name '{name}' is ambiguous.");
                var next = feature.GetNextFeature();
                if (matches)
                    found = feature;
                else
                    ComObjects.Release(feature);
                current = next;
            }
            var match = found ?? throw new IOException($"Top-level feature '{name}' was not found.");
            found = null;
            return match;
        }
        finally
        {
            ComObjects.Release(found);
            ComObjects.Release(current);
        }
    }

    private static void RequireMembers(Feature folder, string expected)
    {
        if (folder.GetTypeName2() != FolderType || folder.Name.Contains(FolderSentinel, StringComparison.Ordinal))
            throw new IOException($"'{folder.Name}' does not identify an ordinary feature folder.");
        var specific = folder.GetSpecificFeature2();
        object?[] members = [];
        try
        {
            if (specific is not FeatureFolder tree || tree.GetFeatureCount() != 1)
                throw new IOException($"Folder '{folder.Name}' does not hold exactly one feature.");
            members = ComObjects.AsArray(tree.GetFeatures());
            if (members is not [Feature member] || !string.Equals(member.Name, expected, StringComparison.Ordinal))
                throw new IOException($"Folder '{folder.Name}' does not hold the expected feature '{expected}'.");
        }
        finally
        {
            foreach (var member in members)
                ComObjects.Release(member);
            ComObjects.Release(specific);
        }
    }

    private static void RequireFreeName(ModelDoc2 part, string name, CancellationToken cancel)
    {
        var collision = FeatureLookup.Walk(part, name, cancel, comparison: StringComparison.OrdinalIgnoreCase);
        if (collision is null)
            return;
        try { throw new IOException($"Feature name '{name}' is occupied by '{collision.Name}' (type '{collision.GetTypeName2()}')."); }
        finally { ComObjects.Release(collision); }
    }

    private static void SetExactName(Feature feature, string requested)
    {
        feature.Name = requested;
        var actual = feature.Name;
        if (!string.Equals(actual, requested, StringComparison.Ordinal))
            throw new IOException($"SolidWorks kept '{actual}' (type '{feature.GetTypeName2()}') instead of '{requested}'.");
    }

    private static void RequireNames(string source, string destination)
    {
        if (!SafeName(source) || !SafeName(destination) || string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Feature names must be distinct ordinary names.");
    }

    private static bool SafeName(string name) => name is { Length: > 0 and <= 255 } &&
        name == name.Trim() && !name.Contains('@') && !name.Contains(FolderSentinel, StringComparison.OrdinalIgnoreCase) &&
        !name.Any(char.IsControl);
}
