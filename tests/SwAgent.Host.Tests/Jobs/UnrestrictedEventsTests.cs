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

    // The first change of a job, and the first after each save: that one tells a close may have dropped changes.
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void A_change_after_a_save_is_noticed_again(int type)
    {
        using var record = new UnrestrictedEvents(TimeProvider.System);
        var handlers = record.Handlers(typeof(DPartDocEvents), Bystander with { Dirty = false }, vetoSaves: false)
            .ToDictionary(item => item.Event, item => item.Handler);
        var modify = (Func<int>)handlers["ModifyNotify"];
        modify();
        modify();
        ((Func<int, string, int>)handlers["FileSavePostNotify"])(type, Bystander.Path);
        modify();
        modify();

        Assert.Equal([UnrestrictedEvents.Modified, type == 1 ? UnrestrictedEvents.Saved : UnrestrictedEvents.WroteCopy, UnrestrictedEvents.Modified],
            record.Notices.Select(notice => notice.Kind));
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

    [Fact]
    public void A_save_as_onto_an_existing_undeclared_file_is_refused_for_any_document()
    {
        using var record = new UnrestrictedEvents(TimeProvider.System, file => file == @"C:\Work\existing.STEP");
        var handlers = record.Handlers(typeof(DPartDocEvents), Bystander with { Dirty = false }, vetoSaves: false)
            .ToDictionary(item => item.Event, item => item.Handler);
        Assert.Equal(1, ((Func<string, int>)handlers["FileSaveAsNotify"])(@"C:\Work\existing.STEP"));
        Assert.Equal(0, ((Func<string, int>)handlers["FileSaveAsNotify"])(@"C:\Work\new.STEP"));
        var notice = Assert.Single(record.Notices);
        Assert.Equal((UnrestrictedEvents.OverwriteVetoed, @"C:\Work\existing.STEP"), (notice.Kind, notice.FileName));
    }

    [Theory]
    [InlineData(1, @"C:\Work\bystander.SLDPRT", UnrestrictedEvents.Saved)]
    [InlineData(2, @"C:\Work\renamed.SLDPRT", UnrestrictedEvents.SavedAs)]
    [InlineData(2, @"C:\Work\export.STEP", UnrestrictedEvents.WroteCopy)]
    [InlineData(3, @"C:\Work\copy.SLDPRT", UnrestrictedEvents.WroteCopy)]
    public void A_copy_or_export_is_not_a_save_of_the_document(int type, string file, string kind)
    {
        using var record = new UnrestrictedEvents(TimeProvider.System);
        var handlers = record.Handlers(typeof(DPartDocEvents), Bystander, vetoSaves: false).ToDictionary(item => item.Event, item => item.Handler);
        Assert.Equal(0, ((Func<int, string, int>)handlers["FileSavePostNotify"])(type, file));
        Assert.Equal(kind, Assert.Single(record.Notices).Kind);
    }

    [Fact]
    public void Releasing_the_subscriptions_never_throws_and_records_what_failed()
    {
        var record = new UnrestrictedEvents(TimeProvider.System);
        var released = new Released();
        record.Keep(released);
        record.Keep(new Refused());
        record.Dispose();
        Assert.True(released.Done);
        Assert.Contains("SolidWorks events are subscribed and released on the worker's STA thread.", Assert.Single(record.ReleaseFailures), StringComparison.Ordinal);
    }

    private sealed class Released : IDisposable
    {
        internal bool Done { get; private set; }

        public void Dispose() => Done = true;
    }

    private sealed class Refused : IDisposable
    {
        public void Dispose() => throw new InvalidOperationException("SolidWorks events are subscribed and released on the worker's STA thread.");
    }
}
