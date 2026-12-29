using System.Text.Json.Nodes;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using Xunit;

namespace SwAgent.Bridge.Tests;

/// <summary>Which failed study-capture recoveries are tried again.</summary>
public sealed class CaptureRecoveryRetryTests
{
    private static ToolResult Failure(ErrorCode code, string? finding = null)
    {
        var result = ToolResult.Failure(code, "x");
        return finding is null ? result : result.WithField("findings", new JsonArray(new JsonObject { ["kind"] = finding }));
    }

    // A document closed during the recovery was a lost SolidWorks before, and was retried as one.
    [Theory]
    [InlineData(ErrorCode.SwLost, null, true)]
    [InlineData(ErrorCode.QueryFailed, "documentClosed", true)]
    [InlineData(ErrorCode.VerifyFailed, "documentClosed", true)]
    [InlineData(ErrorCode.VerifyFailed, "backupRetained", false)]
    [InlineData(ErrorCode.VerifyFailed, null, false)]
    public void A_recovery_cut_short_by_a_closed_document_is_tried_again(ErrorCode code, string? finding, bool retried) =>
        Assert.Equal(retried, WriteAdmission.RetriesCaptureRecovery(Failure(code, finding)));
}
