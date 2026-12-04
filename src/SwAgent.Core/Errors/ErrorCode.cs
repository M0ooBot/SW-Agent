using System.Text.Json.Serialization;
using SwAgent.Core.Ipc;

namespace SwAgent.Core.Errors;

/// <summary>
/// The error codes tool results carry in <c>error.code</c> (DESIGN.md §10.5). The wire form is the
/// snake_case name (<see cref="ErrorCodes.ToWire"/>). Phase A uses <see cref="BridgeUnavailable"/>,
/// <see cref="SwNotRunning"/>, <see cref="SwLost"/>, <see cref="SwBusy"/>, <see cref="SwRejected"/>,
/// <see cref="Timeout"/>, <see cref="Cancelled"/>, <see cref="CompileError"/>,
/// <see cref="RejectedSymbol"/>, <see cref="QueryFailed"/>, <see cref="InvalidArgument"/>,
/// <see cref="NotFound"/> and <see cref="NotOwner"/> (SPEC/01 §7.2).
/// </summary>
[JsonConverter(typeof(StrictStringEnumConverter<ErrorCode>))]
public enum ErrorCode
{
    /// <summary>The shim cannot reach a compatible bridge.</summary>
    [JsonStringEnumMemberName("bridge_unavailable")]
    BridgeUnavailable,

    /// <summary>The bridge went away while this request was in flight.</summary>
    [JsonStringEnumMemberName("bridge_restarted")]
    BridgeRestarted,

    /// <summary>No usable SolidWorks.</summary>
    [JsonStringEnumMemberName("sw_not_running")]
    SwNotRunning,

    /// <summary>SolidWorks exited during the call.</summary>
    [JsonStringEnumMemberName("sw_lost")]
    SwLost,

    /// <summary>The worker is occupied or SolidWorks is not responding; carries <c>what</c>, <c>since</c>.</summary>
    [JsonStringEnumMemberName("sw_busy")]
    SwBusy,

    /// <summary>SolidWorks kept refusing the call (retry later).</summary>
    [JsonStringEnumMemberName("sw_rejected")]
    SwRejected,

    /// <summary>SolidWorks is showing a dialog.</summary>
    [JsonStringEnumMemberName("sw_modal_dialog")]
    SwModalDialog,

    /// <summary>The user is in a sketch, a command or a PropertyManager page.</summary>
    [JsonStringEnumMemberName("user_busy")]
    UserBusy,

    /// <summary>Another change holds the write slot.</summary>
    [JsonStringEnumMemberName("write_busy")]
    WriteBusy,

    /// <summary>A preflight check failed.</summary>
    [JsonStringEnumMemberName("preflight_failed")]
    PreflightFailed,

    /// <summary>A first-save set failed its gate before executing the snippet.</summary>
    [JsonStringEnumMemberName("set_refused")]
    SetRefused,

    /// <summary>The user cancelled or did not answer.</summary>
    [JsonStringEnumMemberName("not_confirmed")]
    NotConfirmed,

    /// <summary>Cancelled by its owner or from the tray.</summary>
    [JsonStringEnumMemberName("cancelled")]
    Cancelled,

    /// <summary>The hard deadline passed; the worker was restarted.</summary>
    [JsonStringEnumMemberName("timeout")]
    Timeout,

    /// <summary>Verification found a problem.</summary>
    [JsonStringEnumMemberName("verify_failed")]
    VerifyFailed,

    /// <summary>The act finished but verification was interrupted.</summary>
    [JsonStringEnumMemberName("verify_incomplete")]
    VerifyIncomplete,

    /// <summary>The document or files changed since the change; undo refused.</summary>
    [JsonStringEnumMemberName("stale_change")]
    StaleChange,

    /// <summary>The code did not compile.</summary>
    [JsonStringEnumMemberName("compile_error")]
    CompileError,

    /// <summary>A query used something outside the allowlist.</summary>
    [JsonStringEnumMemberName("rejected_symbol")]
    RejectedSymbol,

    /// <summary>A query threw at run time; the message carries the exception type and message, and no stack frames beyond the query's own.</summary>
    [JsonStringEnumMemberName("query_failed")]
    QueryFailed,

    /// <summary>An argument was refused, such as a relative path (DESIGN.md §9); the message names it and says why.</summary>
    [JsonStringEnumMemberName("invalid_argument")]
    InvalidArgument,

    /// <summary>Cancel or undo of another session's job or change.</summary>
    [JsonStringEnumMemberName("not_owner")]
    NotOwner,

    /// <summary>Unknown id, entry, script or member.</summary>
    [JsonStringEnumMemberName("not_found")]
    NotFound,

    /// <summary>
    /// Appended last: the compile server's protocol carries codes as numbers (CompileProtocol). SolidWorks failed inside the call (RPC_E_SERVERFAULT, 0x80010105) and keeps running, possibly damaged: not a lost
    /// SolidWorks. The bridge marks that SolidWorks as needing a restart (<c>sw_status.health</c>).
    /// </summary>
    [JsonStringEnumMemberName("sw_faulted")]
    SwFaulted,

    /// <summary>An extension library or its entry failed.</summary>
    [JsonStringEnumMemberName("extension_failed")]
    ExtensionFailed,

    /// <summary>The installed or development extension is currently disabled.</summary>
    [JsonStringEnumMemberName("extension_disabled")]
    ExtensionDisabled,

    /// <summary>The front end could not start, exited, or stopped responding.</summary>
    [JsonStringEnumMemberName("extension_unavailable")]
    ExtensionUnavailable,

    /// <summary>The installed front end's contract did not match the reviewed package.</summary>
    [JsonStringEnumMemberName("extension_invalid")]
    ExtensionInvalid,

    /// <summary>The routed extension tool exceeded its deadline.</summary>
    [JsonStringEnumMemberName("extension_timeout")]
    ExtensionTimeout,
}

/// <summary>Wire names of <see cref="ErrorCode"/>.</summary>
public static class ErrorCodes
{
    /// <summary>The snake_case wire name of a code (as serialised in JSON).</summary>
    /// <param name="code">The code.</param>
    /// <returns>Its wire name, for example <c>sw_not_running</c>.</returns>
    public static string ToWire(this ErrorCode code) => code switch
    {
        ErrorCode.BridgeUnavailable => "bridge_unavailable",
        ErrorCode.BridgeRestarted => "bridge_restarted",
        ErrorCode.SwNotRunning => "sw_not_running",
        ErrorCode.SwLost => "sw_lost",
        ErrorCode.SwBusy => "sw_busy",
        ErrorCode.SwRejected => "sw_rejected",
        ErrorCode.SwModalDialog => "sw_modal_dialog",
        ErrorCode.UserBusy => "user_busy",
        ErrorCode.WriteBusy => "write_busy",
        ErrorCode.PreflightFailed => "preflight_failed",
        ErrorCode.SetRefused => "set_refused",
        ErrorCode.NotConfirmed => "not_confirmed",
        ErrorCode.Cancelled => "cancelled",
        ErrorCode.Timeout => "timeout",
        ErrorCode.VerifyFailed => "verify_failed",
        ErrorCode.VerifyIncomplete => "verify_incomplete",
        ErrorCode.StaleChange => "stale_change",
        ErrorCode.CompileError => "compile_error",
        ErrorCode.RejectedSymbol => "rejected_symbol",
        ErrorCode.QueryFailed => "query_failed",
        ErrorCode.InvalidArgument => "invalid_argument",
        ErrorCode.NotOwner => "not_owner",
        ErrorCode.NotFound => "not_found",
        ErrorCode.SwFaulted => "sw_faulted",
        ErrorCode.ExtensionFailed => "extension_failed",
        ErrorCode.ExtensionDisabled => "extension_disabled",
        ErrorCode.ExtensionUnavailable => "extension_unavailable",
        ErrorCode.ExtensionInvalid => "extension_invalid",
        ErrorCode.ExtensionTimeout => "extension_timeout",
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "Unknown error code."),
    };

    /// <summary>Parses a wire name.</summary>
    /// <param name="wire">A snake_case code name.</param>
    /// <param name="code">The code, when known.</param>
    /// <returns>Whether the name is a known code.</returns>
    public static bool TryParse(string? wire, out ErrorCode code)
    {
        foreach (var candidate in Enum.GetValues<ErrorCode>())
        {
            if (string.Equals(candidate.ToWire(), wire, StringComparison.Ordinal))
            {
                code = candidate;
                return true;
            }
        }
        code = default;
        return false;
    }
}
