using System.Runtime.InteropServices;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

// What an assembly edit leaves open: the component input this worker opened itself, which the cleanup of the created
// objects closes again.
public sealed partial class CheckedActRecheckTests
{
    [Theory]
    [InlineData("unchanged", null)]
    // As SolidWorks does after a removal: the close does nothing until the assembly is rebuilt.
    [InlineData("stays-loaded", "after that rebuild")]
    [InlineData("shown", "window")]
    [InlineData("dirty", "unsaved")]
    [InlineData("writable", "writing")]
    [InlineData("file-changed", "file")]
    [InlineData("held", "may hold it")]
    [InlineData("worker-changed", "may have opened it")]
    public Task Cleanup_closes_the_input_the_worker_opened_only_while_nothing_uses_it_and_it_is_unchanged(string state, string? why) => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", withInput: true);
        var path = Path.Combine(Path.GetDirectoryName(act.Source)!, "input.sldprt");
        var (part, input) = OpenedByTheWorker(act, path);
        switch (state)
        {
            case "stays-loaded": act.InputStaysLoaded = true; break;
            case "shown": part.Visible = true; break;
            case "dirty": part.Drift("dirty"); break;
            case "writable": part.ReadOnly = false; break;
            case "file-changed": File.WriteAllText(path, "saved component, saved again"); break;
            case "held": act.Assembly!.Components.Add(new AssemblyComponent(part)); break;
        }
        var findings = new List<JobFinding>();
        using var ui = new UiDocumentScope();

        var retained = AgentAssemblyEditCleanup.CloseInputs(act.App, ui, [input], sameWorker: state != "worker-changed",
            static () => { }, findings.Add, CancellationToken.None);

        var finding = Assert.Single(findings);
        Assert.Equal(path, finding.Path);
        if (why is null)
        {
            Assert.Empty(retained);
            Assert.Equal("componentInputClosed", finding.Kind);
            Assert.DoesNotContain(part, act.Open);
        }
        else
        {
            Assert.Equal(path, Assert.Single(retained));
            Assert.Equal("componentInputRetained", finding.Kind);
            Assert.Contains(why, finding.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(part, act.Open);
        }
    });

    [Fact]
    public Task An_input_that_is_no_longer_open_is_not_reported() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", withInput: true);
        var path = Path.Combine(Path.GetDirectoryName(act.Source)!, "input.sldprt");
        var (part, input) = OpenedByTheWorker(act, path);
        act.Open.Remove(part);
        var findings = new List<JobFinding>();
        using var ui = new UiDocumentScope();

        Assert.Empty(AgentAssemblyEditCleanup.CloseInputs(act.App, ui, [input], sameWorker: true, static () => { },
            findings.Add, CancellationToken.None));

        Assert.Empty(findings);
    });

    // The user closed the worker's window and opened the file themselves: that window is not SW-Agent's to close or name.
    [Fact]
    public Task An_input_opened_again_since_is_not_reported() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", withInput: true);
        var path = Path.Combine(Path.GetDirectoryName(act.Source)!, "input.sldprt");
        var (part, input) = OpenedByTheWorker(act, path);
        var findings = new List<JobFinding>();
        using var ui = new UiDocumentScope();

        Assert.Empty(AgentAssemblyEditCleanup.CloseInputs(act.App, ui, [input with { DocumentRef = "document:another" }],
            sameWorker: true, static () => { }, findings.Add, CancellationToken.None));

        Assert.Empty(findings);
        Assert.Contains(part, act.Open);
    });

    [Theory]
    [InlineData("disconnect", typeof(COMException))]
    [InlineData("cancelled", typeof(OperationCanceledException))]
    [InlineData("another-closed", typeof(IOException))]
    public Task A_close_that_lost_SolidWorks_was_cancelled_or_took_another_document_is_not_a_part_left_open(string state, Type thrown) =>
        OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", withInput: true);
        var path = Path.Combine(Path.GetDirectoryName(act.Source)!, "input.sldprt");
        var (_, input) = OpenedByTheWorker(act, path);
        var bystander = new Part { Path = Path.Combine(Path.GetDirectoryName(path)!, "other.sldprt"), Title = "other.sldprt" };
        act.Open.Add(bystander);
        act.Closing = () =>
        {
            if (state == "disconnect")
                throw Marshal.GetExceptionForHR(unchecked((int)0x80010108))!;
            if (state == "another-closed")
                act.Open.Remove(bystander);
        };
        using var cancel = new CancellationTokenSource();
        var holds = 0;
        using var ui = new UiDocumentScope();

        var error = Record.Exception(() => AgentAssemblyEditCleanup.CloseInputs(act.App, ui, [input], sameWorker: true,
            () =>
            {
                if (state == "cancelled" && ++holds == 2)
                {
                    cancel.Cancel();
                    cancel.Token.ThrowIfCancellationRequested();
                }
            }, static _ => { }, cancel.Token));

        Assert.IsType(thrown, error);
    });

    [Fact]
    public Task Each_input_is_judged_on_its_own() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", withInput: true);
        var folder = Path.GetDirectoryName(act.Source)!;
        var shownPath = Path.Combine(folder, "shown.sldprt");
        File.WriteAllText(shownPath, "another saved component");
        var shown = new Part { Path = shownPath, Title = "shown.sldprt", ReadOnly = true };
        act.Open.Add(shown);
        AgentAssemblyEditCleanup.OpenedInput second;
        using (var live = AgentDocuments.Resolve(act.App, shownPath))
            second = new(live.State.DocumentRef, shownPath, LivePartWritePreflight.ReadFile(shownPath));
        var (part, input) = OpenedByTheWorker(act, Path.Combine(folder, "input.sldprt"));
        var findings = new List<JobFinding>();
        using var ui = new UiDocumentScope();

        var retained = AgentAssemblyEditCleanup.CloseInputs(act.App, ui, [second, input], sameWorker: true, static () => { },
            findings.Add, CancellationToken.None);

        Assert.Equal(shownPath, Assert.Single(retained));
        Assert.Equal(["componentInputRetained", "componentInputClosed"], findings.Select(finding => finding.Kind));
        Assert.DoesNotContain(part, act.Open);
        Assert.Contains(shown, act.Open);
    });

    // The watch over the worker's own opens covers only the listed files, so an input outside them is never opened.
    [Fact]
    public Task An_input_outside_the_protected_files_is_not_opened() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", withInput: true, unlistedInput: true);

        var refused = Assert.IsAssignableFrom<IOException>(act.RunThrough());

        Assert.Contains("protected files", refused.Message, StringComparison.Ordinal);
        Assert.Null(act.Input);
    });

    private static (Part Part, AgentAssemblyEditCleanup.OpenedInput Input) OpenedByTheWorker(ActHarness act, string path)
    {
        var errors = 0;
        var warnings = 0;
        act.App.OpenDoc6(path, 1, 0, "", ref errors, ref warnings);
        var part = act.Input!;
        part.Visible = false;
        using var live = AgentDocuments.Resolve(act.App, path);
        return (part, new(live.State.DocumentRef, path, LivePartWritePreflight.ReadFile(path)));
    }
}
