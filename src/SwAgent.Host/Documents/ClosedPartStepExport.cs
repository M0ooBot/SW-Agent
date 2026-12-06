using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Safety;
using SwAgent.Internal;

namespace SwAgent.Host.Documents;

/// <summary>Exports the supplied owned hidden model directly, without changing the active document.</summary>
internal static class ClosedPartStepExport
{
    internal static void Write(ModelDoc2 model, string snapshot, string output, string configuration)
    {
        RequireOwnedPart(model, snapshot);
        WriteOwned(model, output, configuration);
        RequireOwnedPart(model, snapshot);
    }

    /// <summary>Exports an already identity-checked private part.</summary>
    /// <param name="model">The private part.</param>
    /// <param name="output">The new STEP file.</param>
    /// <param name="configuration">The configuration that must be active.</param>
    /// <param name="allowEquations">Whether the approved plan waived scope.step-equations (SPEC/11 §6.3 item 2).</param>
    internal static void WriteOwned(ModelDoc2 model, string output, string configuration, bool allowEquations = false)
    {
        var extension = model.Extension;
        try
        {
            RequireConfiguration(model, extension, configuration, allowEquations);
            if (Path.Exists(output))
                throw new IOException("The private STEP output must be new.");
            model.ClearSelection2(true);
            int errors = 0, warnings = 0;
            var saved = extension.SaveAs3(output, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref errors, ref warnings);
            if (!saved || errors != 0 || warnings != 0 || new FileInfo(output).Length == 0)
                throw new IOException($"STEP export failed (errors {errors}, warnings {warnings}).");
        }
        finally { ComObjects.Release(extension); }
    }

    internal static void RequireConfiguration(ModelDoc2 model, ModelDocExtension extension, string configuration, bool allowEquations = false)
    {
        if (KitReader.ActiveConfigurationOf(model, DocType.Part) != configuration)
            throw new IOException("The private part did not open in the approved configuration.");
        if (allowEquations)
            return;
        if (extension.HasDesignTable())
            throw SafetyRules.Attach(new IOException("Parts with design tables are outside the tested STEP scope."), SafetyRules.ScopeStepEquations);
        var equations = model.GetEquationMgr();
        try
        {
            if (equations is null || equations.GetCount() != 0)
                throw SafetyRules.Attach(new IOException("Parts with equations or an unavailable equation count are outside the tested STEP scope."),
                    SafetyRules.ScopeStepEquations);
        }
        finally { ComObjects.Release(equations); }
    }

    internal static void RequireOwnedPart(ModelDoc2 model, string snapshot)
    {
        RequireHiddenPart(model, snapshot);
        var extension = model.Extension;
        try
        {
            if (extension.ListExternalFileReferencesCount() != 0)
                throw SafetyRules.Attach(new InvalidOperationException("The part snapshot contains external references."),
                    SafetyRules.ScopeStepExternalReferences);
        }
        finally { ComObjects.Release(extension); }
    }

    internal static void RequireHiddenPart(ModelDoc2 model, string snapshot)
    {
        if (model is not PartDoc || !string.Equals(model.GetPathName(), snapshot, StringComparison.OrdinalIgnoreCase) ||
            !model.IsOpenedReadOnly() || model.Visible)
            throw new InvalidOperationException("The owned part snapshot was remapped, writable, or made visible.");
    }
}
