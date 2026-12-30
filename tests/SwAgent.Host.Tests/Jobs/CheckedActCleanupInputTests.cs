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
    [InlineData("loaded-until-rebuild", null)]
    [InlineData("shown", "window")]
    [InlineData("dirty", "unsaved")]
    [InlineData("writable", "writing")]
    [InlineData("file-changed", "file")]
    [InlineData("held", "may hold it")]
    [InlineData("reopened", "opened again")]
    [InlineData("worker-changed", "worker")]
    public Task Cleanup_closes_the_input_the_worker_opened_only_while_nothing_uses_it_and_it_is_unchanged(string state, string? why) => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", withInput: true);
        var path = Path.Combine(Path.GetDirectoryName(act.Source)!, "input.sldprt");
        var (part, input) = OpenedByTheWorker(act, path);
        switch (state)
        {
            case "loaded-until-rebuild": act.InputStaysLoaded = true; break;
            case "shown": part.Visible = true; break;
            case "dirty": part.Drift("dirty"); break;
            case "writable": part.ReadOnly = false; break;
            case "file-changed": File.WriteAllText(path, "saved component, saved again"); break;
            case "held": act.Assembly!.Components.Add(new AssemblyComponent(part)); break;
            case "reopened": input = input with { DocumentRef = "doc:another" }; break;
        }
        var findings = new List<JobFinding>();
        using var ui = new UiDocumentScope();
        var rebuilds = 0;

        var retained = AgentAssemblyEditCleanup.CloseInputs(act.App, ui, [input], sameWorker: state != "worker-changed",
            () =>
            {
                rebuilds++;
                act.InputStaysLoaded = false;
            }, static () => { }, findings.Add, CancellationToken.None);

        Assert.Equal(state == "loaded-until-rebuild" ? 1 : 0, rebuilds);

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

        Assert.Empty(AgentAssemblyEditCleanup.CloseInputs(act.App, ui, [input], sameWorker: true, static () => { }, static () => { },
            findings.Add, CancellationToken.None));

        Assert.Empty(findings);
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
