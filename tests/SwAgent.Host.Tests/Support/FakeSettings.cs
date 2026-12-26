using System.Text.Json;
using SwAgent.Core.Journal;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Tests.Support;

/// <summary>
/// A stand-in for SolidWorks' settings calls (SPEC/02 §7.2, §7.3): it keeps the values, records every
/// set into a shared event list (with what <see cref="Snapshot"/> says at that moment, so a test sees
/// whether the journal entry was on disk before the change), and can be told that a preference does not
/// take or that the next call fails.
/// </summary>
internal sealed class FakeSettings(List<string> events) : ISolidWorksSettings
{
    /// <summary>How many `true` sets have not had their `false`: SolidWorks counts the flag, and reads true while any is left.</summary>
    public int Holds { get; private set; }

    /// <summary>How many of the next <c>CommandInProgress</c> sets are refused, as a rejected call is; the value stays.</summary>
    public int RejectSets { get; set; }

    /// <summary>Run as a set is refused: what another holder does meanwhile.</summary>
    public Action? OnReject { get; set; }

    public Dictionary<(PreferenceType Type, int Id), JsonElement> Preferences { get; } = [];

    /// <summary>Open documents (by the key they are journaled by) with each setting's values.</summary>
    public Dictionary<string, Dictionary<GraphicsTarget, List<bool>>> Documents { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Preferences whose set is ignored (a value that does not take).</summary>
    public HashSet<int> Sticky { get; } = [];

    public bool StickyCommand { get; set; }

    /// <summary>Thrown by the next settings call, once (or by the next <see cref="FailCalls"/> calls).</summary>
    public Exception? ThrowNext { get; set; }

    /// <summary>How many consecutive calls throw <see cref="ThrowNext"/>; 0 or 1 is one.</summary>
    public int FailCalls { get; set; }

    /// <summary>Read at each set and added to its event (the journal on disk, for example).</summary>
    public Func<string>? Snapshot { get; set; }

    /// <summary>Another holder's <c>true</c>, taken without a call of SW-Agent's.</summary>
    public void AddForeignHold() => Holds++;

    public bool CommandInProgress
    {
        get
        {
            Fail();
            return Holds > 0;
        }
        set
        {
            Fail();
            if (RejectSets > 0)
            {
                RejectSets--;
                OnReject?.Invoke();
                throw System.Runtime.InteropServices.Marshal.GetExceptionForHR(unchecked((int)0x80010001))!;
            }
            if (!StickyCommand)
                Holds = value ? Holds + 1 : Math.Max(0, Holds - 1);
            Record($"commandInProgress {value}");
        }
    }

    public void OpenDocument(string doc, int views = 2)
    {
        Documents[doc] = new()
        {
            [GraphicsTarget.View] = [.. Enumerable.Repeat(true, views)],
            [GraphicsTarget.FeatureTree] = [true],
            [GraphicsTarget.FeatureTreeWindow] = [true],
        };
    }

    public JsonElement GetPreference(PreferenceType type, int preference)
    {
        Fail();
        return Preferences.TryGetValue((type, preference), out var value) ? value : PreferenceEntry.ToJson(type switch
        {
            PreferenceType.Toggle => (object)true,
            PreferenceType.IntegerValue => 0,
            PreferenceType.DoubleValue => 0.0,
            _ => string.Empty,
        });
    }

    public void SetPreference(PreferenceType type, int preference, JsonElement value)
    {
        Fail();
        if (!Sticky.Contains(preference))
            Preferences[(type, preference)] = value.Clone();
        Record($"preference {preference} {value.GetRawText()}");
    }

    public string? FindDocument(string pathOrTitle)
    {
        Fail();
        return Documents.Keys.FirstOrDefault(k => string.Equals(k, pathOrTitle, StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<bool>? GetGraphics(string doc, GraphicsTarget target)
    {
        Fail();
        return Documents.TryGetValue(doc, out var settings) ? [.. settings[target]] : null;
    }

    public bool SetGraphics(string doc, GraphicsTarget target, IReadOnlyList<bool> values)
    {
        Fail();
        if (!Documents.TryGetValue(doc, out var settings))
            return false;
        var current = settings[target];
        for (var i = 0; i < current.Count; i++)
            current[i] = values[Math.Min(i, values.Count - 1)];
        Record($"graphics {Path.GetFileName(doc)} {target} [{string.Join(",", current)}]");
        return true;
    }

    public int ShowMessage(string text)
    {
        Fail();
        Record($"message {text}");
        return 1;
    }

    public bool Rebuild(string doc)
    {
        Fail();
        Record($"rebuild {Path.GetFileName(doc)}");
        return Documents.ContainsKey(doc);
    }

    private void Record(string what) => events.Add(Snapshot is { } snapshot ? $"{what} | {snapshot()}" : what);

    /// <summary>Run at every settings call, for a call that takes long or fails each time.</summary>
    public Action? OnCall { get; set; }

    private void Fail()
    {
        OnCall?.Invoke();
        if (ThrowNext is { } failure)
        {
            if (--FailCalls <= 0)
                ThrowNext = null;
            throw failure;
        }
    }
}
