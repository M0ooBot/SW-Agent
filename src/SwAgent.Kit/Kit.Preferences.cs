using SolidWorks.Interop.swconst;
using SwAgent.Core.Journal;

namespace SwAgent;

public static partial class Kit
{
    /// <summary>Temporarily applies an application preference within an approved synchronous write.</summary>
    public static class Prefs
    {
        /// <summary>Runs the action under the approved toggle value and restores the original setting.</summary>
        public static void With(swUserPreferenceToggle_e preference, bool value, Action action) =>
            WithPreference(PreferenceType.Toggle, (int)preference, value, action);

        /// <summary>Runs the action under the approved integer value and restores the original setting. The linked recipe uses the STEP protocol preference.</summary>
        /// <entry id="files-04-export-a-body-to-step" />
        [Entry("files-04-export-a-body-to-step")]
        public static void With(swUserPreferenceIntegerValue_e preference, int value, Action action) =>
            WithPreference(PreferenceType.IntegerValue, (int)preference, value, action);

        /// <summary>Runs the action under the approved finite value and restores the original setting.</summary>
        public static void With(swUserPreferenceDoubleValue_e preference, double value, Action action)
        {
            if (!double.IsFinite(value))
                throw new ArgumentOutOfRangeException(nameof(value), "A preference value must be finite.");
            WithPreference(PreferenceType.DoubleValue, (int)preference, value, action);
        }

        /// <summary>Runs the action under the approved string value and restores the original setting.</summary>
        public static void With(swUserPreferenceStringValue_e preference, string value, Action action)
        {
            ArgumentNullException.ThrowIfNull(value);
            WithPreference(PreferenceType.StringValue, (int)preference, value, action);
        }

        private static void WithPreference(PreferenceType type, int preference, object value, Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            var runtime = KitRuntime.Required;
            runtime.Cancel.ThrowIfCancellationRequested();
            if (runtime is not IPreferenceRuntime preferences)
                throw new InvalidOperationException("This job has no application preference grant.");
            preferences.WithPreference(type, preference, PreferenceEntry.ToJson(value), action);
        }
    }
}
