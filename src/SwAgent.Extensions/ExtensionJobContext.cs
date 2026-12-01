using System.Text.Json;
using SolidWorks.Interop.sldworks;

namespace SwAgent.Extensions;

/// <summary>A synchronous job implemented by an installed worker library.</summary>
public interface IExtensionJob
{
    /// <summary>Runs the job on the worker's SolidWorks STA.</summary>
    void Run(ExtensionJobContext ctx);
}

/// <summary>The job's JSON and the same SolidWorks scope and reporting as a script.</summary>
public sealed class ExtensionJobContext
{
    private readonly ScriptContext _script;

    internal ExtensionJobContext(ScriptContext script, JsonElement job)
    {
        _script = script;
        Job = job;
    }

    /// <summary>The JSON supplied by the service.</summary>
    public JsonElement Job { get; }
    /// <inheritdoc cref="ScriptContext.Sw"/>
    public ISldWorks Sw => _script.Sw;
    /// <inheritdoc cref="ScriptContext.Params"/>
    public ScriptParams Params => _script.Params;
    /// <inheritdoc cref="ScriptContext.DryRun"/>
    public bool DryRun => _script.DryRun;
    /// <inheritdoc cref="ScriptContext.Document"/>
    public ModelDoc2? Document => _script.Document;
    /// <inheritdoc cref="ScriptContext.Cancel"/>
    public CancellationToken Cancel => _script.Cancel;
    /// <inheritdoc cref="ScriptContext.Log"/>
    public void Log(string line) => _script.Log(line);
    /// <inheritdoc cref="ScriptContext.Wrote"/>
    public void Wrote(string path) => _script.Wrote(path);
    /// <inheritdoc cref="ScriptContext.Modified"/>
    public void Modified(string path) => _script.Modified(path);
    /// <inheritdoc cref="ScriptContext.Skipped"/>
    public void Skipped(string path, string why) => _script.Skipped(path, why);
    /// <inheritdoc cref="ScriptContext.Failed"/>
    public void Failed(string path, string error) => _script.Failed(path, error);
    /// <inheritdoc cref="ScriptContext.SetResult"/>
    public void SetResult(object? value) => _script.SetResult(value);
}

/// <summary>Fails the job while preserving a structured result for its report.</summary>
public sealed class ExtensionJobFailedException : Exception
{
    /// <summary>Constructs a failure with an optional JSON result.</summary>
    public ExtensionJobFailedException(string message, JsonElement result) : base(message) =>
        Result = result.ValueKind == JsonValueKind.Undefined ? default : result.Clone();

    /// <summary>The entry's structured failure report.</summary>
    public JsonElement Result { get; }
}
