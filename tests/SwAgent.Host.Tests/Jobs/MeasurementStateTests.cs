using System.Text.Json;
using SwAgent.Core.Ipc;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class MeasurementStateTests
{
    [Fact]
    public void A_token_is_bound_to_the_worker_and_every_observed_state_component()
    {
        var state = new AgentDocumentState("document:one", @"C:\Parts\one", "one", "Default", false, 5, 1, true);
        var lease = Guid.NewGuid();
        var token = AgentDocuments.MeasurementToken(state, 0, lease, "worker");
        Assert.Equal(token, AgentDocuments.MeasurementToken(state, 0, lease, "worker"));
        Assert.NotEqual(token, AgentDocuments.MeasurementToken(state with { DocumentRef = "document:two" }, 0, lease, "worker"));
        Assert.NotEqual(token, AgentDocuments.MeasurementToken(state with { Configuration = "Alternate" }, 0, lease, "worker"));
        Assert.NotEqual(token, AgentDocuments.MeasurementToken(state with { Stamp = 6 }, 0, lease, "worker"));
        Assert.NotEqual(token, AgentDocuments.MeasurementToken(state with { Dirty = true }, 0, lease, "worker"));
        Assert.NotEqual(token, AgentDocuments.MeasurementToken(state with { Path = @"C:\Parts\two" }, 0, lease, "worker"));
        Assert.NotEqual(token, AgentDocuments.MeasurementToken(state, 0, Guid.NewGuid(), "worker"));
        Assert.NotEqual(token, AgentDocuments.MeasurementToken(state, 0, lease, "another-worker"));
    }

    [Fact]
    public void An_edit_to_an_already_dirty_document_invalidates_the_token_even_at_the_same_stamp()
    {
        var state = new AgentDocumentState("document:one", "", "Part1", "Default", true, 5, 1, true);
        var lease = Guid.NewGuid();
        Assert.NotEqual(AgentDocuments.MeasurementToken(state, 1, lease, "worker"),
            AgentDocuments.MeasurementToken(state, 2, lease, "worker"));
    }

    [Fact]
    public void Stale_evidence_shows_observed_state_without_issuing_a_new_token()
    {
        var state = new AgentDocumentState("document:one", "", "Part1", "Alternate", true, 6, 1, true);
        var stale = new StaleMeasurementException("state:expected", new MeasurementState(state, 2, "state:unused"),
            "The configuration changed.");
        var finding = stale.Finding("doc:Part1");
        using var details = JsonDocument.Parse(finding.Detail);
        var root = details.RootElement;
        Assert.Equal("staleState", finding.Kind);
        Assert.Equal("state:expected", root.GetProperty("expectedState").GetString());
        var observed = root.GetProperty("observed");
        Assert.Equal("Alternate", observed.GetProperty("configuration").GetString());
        Assert.Equal(6, observed.GetProperty("stamp").GetInt32());
        Assert.True(observed.GetProperty("dirty").GetBoolean());
        Assert.Equal(JsonValueKind.Null, observed.GetProperty("stateToken").ValueKind);
    }
}
