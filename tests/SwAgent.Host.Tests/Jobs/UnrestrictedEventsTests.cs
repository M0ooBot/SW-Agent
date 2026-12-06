using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Host.Interop;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// SPEC/11 §7.3 item 4 and §7.4 without SolidWorks: every handler of the unrestricted snippet binds to the part, assembly and
/// drawing event interfaces through the shared sink's signature check (#51), the save veto answers only for vetoed documents,
/// and the record keeps one row per notification.
/// </summary>
public sealed class UnrestrictedEventsTests
{
    private static readonly AgentDocumentState Bystander = new("document:" + new string('b', 32), @"C:\Work\bystander.SLDPRT",
        "bystander.SLDPRT", "Default", Dirty: true, Stamp: 7, Type: 1, Visible: false);

    [Theory]
    [InlineData(typeof(DPartDocEvents))]
    [InlineData(typeof(DAssemblyDocEvents))]
    [InlineData(typeof(DDrawingDocEvents))]
    public void Every_handler_binds_to_each_document_event_interface(Type events)
    {
        using var record = new UnrestrictedEvents(TimeProvider.System);
        var handlers = record.Handlers(events, Bystander, vetoSaves: true);
        Assert.Contains(handlers, handler => handler.Event == "FileSaveNotify");
        Assert.Contains(handlers, handler => handler.Event == "FileSaveAsNotify");
        Assert.Contains(handlers, handler => handler.Event == "DestroyNotify2");
        foreach (var (name, handler) in handlers)
            Assert.NotNull(SolidWorksEventBinding.Create(events, name, handler));
    }

    [Fact]
    public void A_vetoed_document_refuses_its_saves_and_says_so()
    {
        using var record = new UnrestrictedEvents(TimeProvider.System);
        var handlers = record.Handlers(typeof(DPartDocEvents), Bystander, vetoSaves: true).ToDictionary(item => item.Event, item => item.Handler);
        Assert.Equal(1, ((Func<string, int>)handlers["FileSaveNotify"])(Bystander.Path));
        Assert.Equal(1, ((Func<string, int>)handlers["FileSaveAsNotify"])(@"C:\Work\copy.STEP"));
        // FileSaveAsNotify2 can follow FileSaveAsNotify for the same save: one row.
        Assert.Equal(1, ((Func<string, int>)handlers["FileSaveAsNotify2"])(@"C:\Work\copy.STEP"));
        Assert.Equal(0, ((Func<int, int>)handlers["DestroyNotify2"])(0));
        Assert.Equal(0, ((Func<int>)handlers["ModifyNotify"])());
        Assert.Equal(0, ((Func<int>)handlers["ModifyNotify"])());
        Assert.Equal([UnrestrictedEvents.SaveVetoed, UnrestrictedEvents.SaveAsVetoed, UnrestrictedEvents.Closed, UnrestrictedEvents.Modified],
            record.Notices.Select(notice => notice.Kind));
        Assert.All(record.Notices, notice => Assert.Equal(Bystander.DocumentRef, notice.DocumentRef));
    }

    [Fact]
    public void Another_document_saves_freely_and_a_hidden_component_is_not_a_close()
    {
        using var record = new UnrestrictedEvents(TimeProvider.System);
        var handlers = record.Handlers(typeof(DAssemblyDocEvents), Bystander with { Dirty = false }, vetoSaves: false)
            .ToDictionary(item => item.Event, item => item.Handler);
        Assert.Equal(0, ((Func<string, int>)handlers["FileSaveNotify"])(Bystander.Path));
        Assert.Equal(0, ((Func<int, string, int>)handlers["FileSavePostNotify"])(1, Bystander.Path));
        Assert.Equal(0, ((Func<int, int>)handlers["DestroyNotify2"])(1));
        Assert.Equal([UnrestrictedEvents.Saved, UnrestrictedEvents.Hidden], record.Notices.Select(notice => notice.Kind));
    }
}
