using System.Reflection;
using System.Text.Json;
using System.Runtime.InteropServices;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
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
    public void A_fault_inside_solidworks_is_sw_faulted_not_a_lost_solidworks()
    {
        // RPC_E_SERVERFAULT: SolidWorks raised inside the call and COM absorbed it (issue #12). It keeps running, damaged.
        var error = JobErrors.Classify(Marshal.GetExceptionForHR(unchecked((int)0x80010105))!, false, false);
        Assert.Equal(ErrorCode.SwFaulted, error.Code);
        Assert.Contains("0x80010105", error.Message, StringComparison.Ordinal);
        Assert.Contains("restart SolidWorks", error.Message, StringComparison.Ordinal);
        Assert.Contains("do not retry", error.Message, StringComparison.Ordinal);
        Assert.Equal(ErrorCode.SwFaulted, Code(ComError(unchecked((int)0x80010105))));
        Assert.False(ComErrors.IsDisconnect(unchecked((int)0x80010105)));
        Assert.False(ComErrors.IsDisconnect(ComError(unchecked((int)0x80010105))));
    }

    [Fact]
    public void A_fault_is_found_inside_whatever_wrapped_it_and_wins_over_a_cancellation()
    {
        var fault = ComError(unchecked((int)0x80010105));
        Assert.Equal(ErrorCode.SwFaulted, Code(new InvalidOperationException("Kit could not read the part.", fault)));
        Assert.Equal(ErrorCode.SwFaulted, Code(new TargetInvocationException(new AggregateException(fault))));
        Assert.Equal(ErrorCode.SwFaulted, Code(new OperationCanceledException("cancelled", fault), cancelRequested: true));
        Assert.True(ComErrors.IsServerFault(new InvalidOperationException("outer", new IOException("middle", fault))));
        Assert.False(ComErrors.IsServerFault(new InvalidOperationException("outer", ComError(unchecked((int)0x80010001)))));
    }

    [Fact]
    public void A_lost_solidworks_stays_sw_lost_even_when_the_call_faulted_first() =>
        Assert.Equal(ErrorCode.SwLost, Code(ComError(unchecked((int)0x80010105)), connectionLost: true));

    [Fact]
    public void Arguments_kit_or_the_worker_refused_and_missing_files_are_invalid_argument()
    {
        // Kit's own refusals are internal to Kit; they are reached through its public surface. A
        // missing file is covered end to end in JobRunnerTests.
        Assert.Equal(ErrorCode.InvalidArgument, Code(KitRefusal()));
        Assert.Equal(ErrorCode.InvalidArgument, Code(new DocumentNameConflictException(@"C:\B\bolt.SLDPRT", @"C:\A\bolt.SLDPRT", false)));
        Assert.Equal(ErrorCode.InvalidArgument, Code(Assert.ThrowsAny<ArgumentException>(() => new Payload(JsonDocument.Parse("[]").RootElement, "t"))));
    }

    [Fact]
    public void An_argument_or_file_error_from_solidworks_itself_is_not_the_callers_argument()
    {
        // The interop raises E_INVALIDARG as an ArgumentException and ERROR_FILE_NOT_FOUND as a
        // FileNotFoundException: SolidWorks failing, not the agent's argument.
        Assert.Equal(ErrorCode.QueryFailed, Code(Assert.IsType<ArgumentException>(Marshal.GetExceptionForHR(unchecked((int)0x80070057)))));
        Assert.Equal(ErrorCode.QueryFailed, Code(new FileNotFoundException("x")));
    }

    [Theory]
    [InlineData(8192, ErrorCode.InvalidArgument)] // swFutureVersion
    [InlineData(2, ErrorCode.InvalidArgument)] // swFileNotFoundError
    [InlineData(1024, ErrorCode.InvalidArgument)] // swInvalidFileTypeError
    [InlineData(1, ErrorCode.QueryFailed)] // swGenericError
    [InlineData(65536, ErrorCode.QueryFailed)] // swFileWithSameTitleAlreadyOpen
    public void A_failed_open_is_the_callers_file_only_when_solidworks_says_so(int loadError, ErrorCode code) =>
        Assert.Equal(code, Code(new DocumentOpenException(@"C:\x.sldprt", loadError, "test")));

    [Fact]
    public void Documents_left_open_after_a_read_fail_it_with_what_is_left()
    {
        var error = JobErrors.Classify(new HiddenDocumentsLeftOpenException(@"C:\a.SLDASM", [@"C:\p.SLDPRT"]), false, false);
        Assert.Equal(ErrorCode.QueryFailed, error.Code);
        Assert.Contains("p.SLDPRT", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void No_solidworks_is_sw_not_running() =>
        Assert.Equal(ErrorCode.SwNotRunning, Code(new SolidWorksNotAttachedException("none")));

    [Fact]
    public void Write_preflight_busy_preserves_the_user_activity_as_a_user_busy_error()
    {
        var error = JobErrors.Classify(new WritePreflight.BusyException("SolidWorks cannot be inspected right now: active sketch"),
            cancelRequested: false, connectionLost: false);

        Assert.Equal(ErrorCode.UserBusy, error.Code);
        Assert.Contains("active sketch", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Save_set_gate_preserves_transient_native_busy(bool wrapped)
    {
        var native = ComError(ComErrors.ServerCallRetryLater);
        var error = wrapped ? (Exception)new IOException("Native inspection failed.", native) : native;
        var known = JobErrors.ClassifyKnown(error, cancelRequested: false, connectionLost: false);

        Assert.Equal(ErrorCode.SwRejected, known?.Code);
        Assert.False(AgentWriteAct.IsSaveSetGateRefusal(error, known, cancelled: false, holding: true));
    }

    [Fact]
    public void Save_set_gate_refuses_evidence_mismatch_and_preserves_input_release()
    {
        var mismatch = new IOException("The approved content changed.");
        var released = CleanupStageInterrupted.InputReleased();
        var known = JobErrors.ClassifyKnown(released, cancelRequested: false, connectionLost: false);

        Assert.True(AgentWriteAct.IsSaveSetGateRefusal(mismatch,
            JobErrors.ClassifyKnown(mismatch, cancelRequested: false, connectionLost: false), cancelled: false, holding: true));
        Assert.Equal(ErrorCode.UserBusy, known?.Code);
        Assert.False(AgentWriteAct.IsSaveSetGateRefusal(released, known, cancelled: false, holding: false));
    }

    [Theory]
    [InlineData(false, false, ErrorCode.SetRefused)]
    [InlineData(true, false, ErrorCode.Cancelled)]
    [InlineData(false, true, ErrorCode.SwLost)]
    public void Controlled_write_maps_set_refusal_and_preserves_cancellation_or_loss(bool cancelled, bool lost, ErrorCode expected)
    {
        Exception failure = cancelled ? new OperationCanceledException() : new SaveSetRefusedException("The approved curve changed.");
        var error = JobRunner.ClassifyControlledWriteFailure(failure, cancelled, lost, entered: null,
            AgentWriteActRequest.Tool, classifySaveSetFailure: true);

        Assert.Equal(expected, error.Code);
        if (expected == ErrorCode.SetRefused)
            Assert.Equal(failure.Message, error.Message);
    }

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
        Assert.Equal(ErrorCode.InvalidArgument, Code(new AggregateException(KitRefusal())));
        Assert.Equal(ErrorCode.InvalidArgument, Code(new TargetInvocationException(KitRefusal())));
    }

    private static ArgumentException KitRefusal() =>
        Assert.ThrowsAny<ArgumentException>(() => SwPath.From(@"relative\a.sldprt", CallerContext.Windows));

    private static COMException ComError(int hr) => Assert.IsType<COMException>(Marshal.GetExceptionForHR(hr));

    private static ErrorCode Code(Exception ex, bool cancelRequested = false, bool connectionLost = false) =>
        JobErrors.Classify(ex, cancelRequested, connectionLost).Code;

    // A closed document disconnects only its own objects: where the caller asked and SolidWorks answered, it is not lost.
    [Fact]
    public void A_disconnect_the_application_survived_is_not_a_lost_solidworks()
    {
        var closed = ComError(unchecked((int)0x80010108));
        ComErrors.MarkDocumentClosed(closed);

        Assert.Equal(ErrorCode.QueryFailed, Code(closed));
        Assert.Equal(ErrorCode.QueryFailed, Code(new InvalidOperationException("wrapped", closed)));
        Assert.Equal(ErrorCode.SwLost, Code(closed, connectionLost: true));
    }

    [Theory]
    [InlineData(unchecked((int)0x80010108), true)]
    [InlineData(unchecked((int)0x800706BA), false)]
    [InlineData(unchecked((int)0x80010007), false)]
    [InlineData(unchecked((int)0x80004005), false)]
    public void Only_the_disconnected_object_code_can_be_a_closed_document(int hr, bool can)
    {
        Assert.Equal(can, ComErrors.IsObjectDisconnect(ComError(hr)));
        Assert.Equal(can, ComErrors.IsObjectDisconnect(new InvalidOperationException("wrapped", ComError(hr))));
    }

    [Fact]
    public void A_chain_holding_another_disconnect_is_not_only_a_disconnected_object()
    {
#pragma warning disable CA2201 // Only a COMException carries the chain under test, and none can be made with one from an HRESULT.
        var chain = new COMException("outer", ComError(unchecked((int)0x800706BA))) { HResult = unchecked((int)0x80010108) };
#pragma warning restore CA2201
        Assert.False(ComErrors.IsObjectDisconnect(chain));
    }
}
