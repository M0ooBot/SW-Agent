using System.Reflection;
using System.Runtime.InteropServices;
using SwAgent.Core.Errors;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>What a failing job tells the agent (DESIGN.md §10.5, SPEC/01 §7.2).</summary>
public sealed class JobErrorsTests
{
    [Fact]
    public void Cancellation_the_job_asked_for_is_cancelled() =>
        Assert.Equal(ErrorCode.Cancelled, Code(new OperationCanceledException(), cancelRequested: true));

    [Fact]
    public void Cancellation_nobody_asked_for_is_a_failure() =>
        Assert.Equal(ErrorCode.QueryFailed, Code(new OperationCanceledException()));

    [Theory]
    [InlineData(unchecked((int)0x80010108))] // RPC_E_DISCONNECTED
    [InlineData(unchecked((int)0x800706BA))] // RPC_S_SERVER_UNAVAILABLE
    [InlineData(unchecked((int)0x80010007))] // RPC_E_SERVERDIED
    public void A_disconnect_is_sw_lost(int hr) =>
        Assert.Equal(ErrorCode.SwLost, Code(ComError(hr)));

    [Fact]
    public void Any_failure_while_the_connection_was_lost_is_sw_lost() =>
        Assert.Equal(ErrorCode.SwLost, Code(new InvalidOperationException(), connectionLost: true));

    [Theory]
    [InlineData(unchecked((int)0x80010001))] // RPC_E_CALL_REJECTED
    [InlineData(unchecked((int)0x8001010A))] // RPC_E_SERVERCALL_RETRYLATER
    public void A_call_solidworks_kept_refusing_is_sw_rejected(int hr) =>
        Assert.Equal(ErrorCode.SwRejected, Code(ComError(hr)));

    [Fact]
    public void Bad_arguments_and_missing_files_are_invalid_argument()
    {
        Assert.Equal(ErrorCode.InvalidArgument, Code(new ArgumentException("relative path")));
        Assert.Equal(ErrorCode.InvalidArgument, Code(new FileNotFoundException("'C:\\x.sldprt' does not exist.")));
    }

    [Fact]
    public void No_solidworks_is_sw_not_running() =>
        Assert.Equal(ErrorCode.SwNotRunning, Code(new SolidWorksNotAttachedException("none")));

    [Fact]
    public void Anything_else_is_query_failed_with_the_type_and_message()
    {
        var error = JobErrors.Classify(new FormatException("bad number"), false, false);
        Assert.Equal(ErrorCode.QueryFailed, error.Code);
        Assert.Equal("FormatException: bad number", error.Message);
        Assert.Contains("0x80004005", JobErrors.Classify(ComError(unchecked((int)0x80004005)), false, false).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Wrappers_are_looked_through()
    {
        Assert.Equal(ErrorCode.InvalidArgument, Code(new AggregateException(new ArgumentException("x"))));
        Assert.Equal(ErrorCode.InvalidArgument, Code(new TargetInvocationException(new ArgumentException("x"))));
    }

    private static COMException ComError(int hr) => Assert.IsType<COMException>(Marshal.GetExceptionForHR(hr));

    private static ErrorCode Code(Exception ex, bool cancelRequested = false, bool connectionLost = false) =>
        JobErrors.Classify(ex, cancelRequested, connectionLost).Code;
}
