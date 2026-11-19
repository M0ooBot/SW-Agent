using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Journal;
using SwAgent.Internal;

namespace SwAgent.Host.Journal;

/// <summary>
/// The SolidWorks-side settings the journal's newer entries cover (SPEC/02 §7.2), behind an interface so
/// their replay and the Debug test jobs are tested without SolidWorks: <c>CommandInProgress</c>, user
/// preferences, a document's graphics and FeatureManager updates; and the two calls only the test jobs
/// make (a message box, a rebuild). The real one is <see cref="SldWorksSettings"/>. STA thread only.
/// </summary>
internal interface ISolidWorksSettings
{
    /// <summary><c>ISldWorks.CommandInProgress</c>.</summary>
    bool CommandInProgress { get; set; }

    /// <summary>A user preference's value, as JSON (a boolean, whole number, number or string, as <paramref name="type"/> says).</summary>
    JsonElement GetPreference(PreferenceType type, int preference);

    /// <summary>Sets a user preference.</summary>
    void SetPreference(PreferenceType type, int preference, JsonElement value);

    /// <summary>The key an open document is journaled by (its path, or its title when never saved), found by path or title; null when it is not open.</summary>
    string? FindDocument(string pathOrTitle);

    /// <summary>A graphics or FeatureManager setting of an open document (one value per model view for <see cref="GraphicsTarget.View"/>); null when the document is not open.</summary>
    IReadOnlyList<bool>? GetGraphics(string doc, GraphicsTarget target);

    /// <summary>Sets a graphics or FeatureManager setting (for views, value i on view i, and on a view beyond the list the last value); false when the document is not open.</summary>
    bool SetGraphics(string doc, GraphicsTarget target, IReadOnlyList<bool> values);

    /// <summary><c>ISldWorks.SendMsgToUser2</c>, an information box with OK: waits for the user's answer.</summary>
    int ShowMessage(string text);

    /// <summary><c>IModelDoc2.ForceRebuild3(false)</c> on an open document; false when it is not open.</summary>
    bool Rebuild(string doc);
}

/// <summary>
/// <see cref="ISolidWorksSettings"/> over the attached SolidWorks. Every document or view wrapper a call
/// obtains is released before it returns. STA thread only.
/// </summary>
/// <param name="app">The attached SolidWorks.</param>
internal sealed class SldWorksSettings(ISldWorks app) : ISolidWorksSettings
{
    /// <inheritdoc/>
    public bool CommandInProgress
    {
        get => app.CommandInProgress;
        set => app.CommandInProgress = value;
    }

    /// <inheritdoc/>
    public JsonElement GetPreference(PreferenceType type, int preference) => PreferenceEntry.ToJson(type switch
    {
        PreferenceType.Toggle => (object)app.GetUserPreferenceToggle(preference),
        PreferenceType.IntegerValue => app.GetUserPreferenceIntegerValue(preference),
        PreferenceType.DoubleValue => app.GetUserPreferenceDoubleValue(preference),
        PreferenceType.StringValue => app.GetUserPreferenceStringValue(preference) ?? string.Empty,
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    });

    /// <inheritdoc/>
    public void SetPreference(PreferenceType type, int preference, JsonElement value)
    {
        // The set calls' own answers are not trusted: the caller reads the value back.
        switch (type)
        {
            case PreferenceType.Toggle:
                app.SetUserPreferenceToggle(preference, value.GetBoolean());
                break;
            case PreferenceType.IntegerValue:
                _ = app.SetUserPreferenceIntegerValue(preference, value.GetInt32());
                break;
            case PreferenceType.DoubleValue:
                _ = app.SetUserPreferenceDoubleValue(preference, value.GetDouble());
                break;
            case PreferenceType.StringValue:
                _ = app.SetUserPreferenceStringValue(preference, value.GetString());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(type));
        }
    }

    /// <inheritdoc/>
    public string? FindDocument(string pathOrTitle) => With(pathOrTitle, model => model.GetPathName() is { Length: > 0 } path ? path : model.GetTitle());

    /// <inheritdoc/>
    public IReadOnlyList<bool>? GetGraphics(string doc, GraphicsTarget target) => With<IReadOnlyList<bool>>(doc, model => target switch
    {
        GraphicsTarget.View => Views(model, view => view.EnableGraphicsUpdate),
        GraphicsTarget.FeatureTree => [WithFeatureManager(model, manager => manager.EnableFeatureTree)],
        GraphicsTarget.FeatureTreeWindow => [WithFeatureManager(model, manager => manager.EnableFeatureTreeWindow)],
        _ => throw new ArgumentOutOfRangeException(nameof(target)),
    });

    /// <inheritdoc/>
    public bool SetGraphics(string doc, GraphicsTarget target, IReadOnlyList<bool> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
            throw new ArgumentException("No value to set.", nameof(values));
        return With(doc, model =>
        {
            switch (target)
            {
                case GraphicsTarget.View:
                    var i = 0;
                    Views(model, view =>
                    {
                        view.EnableGraphicsUpdate = values[Math.Min(i++, values.Count - 1)];
                        return true;
                    });
                    break;
                case GraphicsTarget.FeatureTree:
                    WithFeatureManager(model, manager => manager.EnableFeatureTree = values[0]);
                    break;
                case GraphicsTarget.FeatureTreeWindow:
                    WithFeatureManager(model, manager => manager.EnableFeatureTreeWindow = values[0]);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(target));
            }
            return (object)true;
        }) is not null;
    }

    /// <inheritdoc/>
    public int ShowMessage(string text) =>
        app.SendMsgToUser2(text, (int)swMessageBoxIcon_e.swMbInformation, (int)swMessageBoxBtn_e.swMbOk);

    /// <inheritdoc/>
    public bool Rebuild(string doc) => With(doc, model => (object)model.ForceRebuild3(false)) is not null;

    // Runs read on the open document named by path or title, the wrapper released after; null when it is not open.
    private T? With<T>(string pathOrTitle, Func<ModelDoc2, T> read)
        where T : class
    {
        ArgumentException.ThrowIfNullOrEmpty(pathOrTitle);
        var found = app.GetOpenDocumentByName(pathOrTitle);
        try
        {
            return found is ModelDoc2 model ? read(model) : null;
        }
        finally
        {
            ComObjects.Release(found);
        }
    }

    // Every model view of the document, in SolidWorks' order (GetFirstModelView, then GetNext), each released after use.
    private static List<bool> Views(ModelDoc2 model, Func<ModelView, bool> each)
    {
        var values = new List<bool>();
        var view = model.GetFirstModelView() as ModelView;
        while (view is not null)
        {
            ModelView? next;
            try
            {
                values.Add(each(view));
                next = view.GetNext() as ModelView;
            }
            finally
            {
                ComObjects.Release(view);
            }
            view = next;
        }
        return values;
    }

    private static bool WithFeatureManager(ModelDoc2 model, Func<FeatureManager, bool> use)
    {
        var manager = model.FeatureManager;
        try
        {
            return use(manager);
        }
        finally
        {
            ComObjects.Release(manager);
        }
    }
}
