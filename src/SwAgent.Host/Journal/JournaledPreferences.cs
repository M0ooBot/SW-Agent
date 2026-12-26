using System.Text.Json;
using SwAgent.Core.Journal;

namespace SwAgent.Host.Journal;

/// <summary>Applies and verifies temporary values on the owning worker's STA, keeping backups for replay.</summary>
internal sealed class JournaledPreferences(ISolidWorksSettings settings, WorkerJournal journal)
{
    private readonly HashSet<(PreferenceType Type, int Id)> _active = [];

    internal void With(PreferenceType type, int id, JsonElement value, Action action, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (!PreferenceEntry.IsValueOf(type, value))
            throw new ArgumentException("The temporary preference value does not match the setting type.", nameof(value));
        if (!_active.Add((type, id)))
            throw new InvalidOperationException($"Preference {id} already has an active scope.");

        try
        {
            var original = settings.GetPreference(type, id);
            var entry = journal.BeforePreference(type, id, original, value);
            PreferenceRestore.Hold(journal, [entry.Id]);
            try
            {
                SetAndVerify(value, "apply");
                cancel.ThrowIfCancellationRequested();
                action();
            }
            finally
            {
                // The durable original remains available if either COM or readback fails, and is retried from then on.
                var restored = false;
                try
                {
                    SetAndVerify(original, "restore");
                    restored = true;
                    journal.Restored(entry);
                }
                finally
                {
                    PreferenceRestore.Release(journal, [entry.Id]);
                    if (!restored)
                        PreferenceRestore.Owe(journal, [entry.Id]);
                }
            }
        }
        finally
        {
            _active.Remove((type, id));
        }

        void SetAndVerify(JsonElement expected, string operation)
        {
            settings.SetPreference(type, id, expected);
            if (!PreferenceEntry.SameValue(type, settings.GetPreference(type, id), expected))
                throw new InvalidOperationException($"SolidWorks did not {operation} {type} preference {id}.");
        }
    }
}
