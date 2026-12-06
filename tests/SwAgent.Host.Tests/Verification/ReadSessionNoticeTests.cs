using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Documents;
using SwAgent.Host.Tests.Support;
using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests.Verification;

public sealed class ReadSessionNoticeTests
{
    // A part as SolidWorks raises its events: a model that is also its event source.
    public interface IPartEvents : ModelDoc2, PartDoc, DPartDocEvents_Event;
    public interface IAssemblyWithPartEvents : ModelDoc2, AssemblyDoc, DPartDocEvents_Event, DAssemblyDocEvents_Event;

    [Fact]
    public void The_first_notice_of_a_tracked_model_is_kept_while_later_ones_only_advance_its_epoch()
    {
        var handlers = new Dictionary<string, Delegate>(StringComparer.Ordinal);
        var answers = typeof(DPartDocEvents_Event).GetEvents().SelectMany(item => new (string, Func<object?[], object?>)[]
        {
            ("add_" + item.Name, args => handlers[item.Name] = (Delegate)args[0]!),
            ("remove_" + item.Name, _ => handlers.Remove(item.Name)),
        }).ToArray();
        var part = StandIn.Create<IPartEvents>([("GetType", _ => (int)swDocumentTypes_e.swDocPART), .. answers]);
        var identity = Guid.NewGuid();
        using var notices = new ReadSessionNotices(StandIn.Create<ISldWorks>(), trackSession: false);
        notices.Track(StandIn.Create<ISldWorks>(), part, new UiDocument("", "Part1", identity), allModelItems: true,
            trackPartUi: false);

        Assert.Null(notices.FirstModelNotice(identity));
        handlers["FileSavePostNotify"].DynamicInvoke(2, @"C:\Users\Someone\Secret.sldprt");
        handlers["DimensionChangeNotify"].DynamicInvoke(new object());
        handlers["ModifyNotify"].DynamicInvoke();

        var first = Assert.IsType<ReadNotice>(notices.FirstModelNotice(identity));
        Assert.Equal(ReadNoticeKind.Save, first.Kind);
        Assert.Equal(2, first.SaveKind);
        Assert.Equal(3, notices.ModelEpoch(identity));
        Assert.Null(notices.FirstModelNotice(Guid.NewGuid()));
    }

    [Fact]
    public void An_assembly_uses_its_native_event_interface_even_when_it_also_exposes_part_events()
    {
        var handlers = new Dictionary<string, Delegate>(StringComparer.Ordinal);
        var answers = typeof(DAssemblyDocEvents_Event).GetEvents().SelectMany(item => new (string, Func<object?[], object?>)[]
        {
            ("add_" + item.Name, args => handlers[item.Name] = (Delegate)args[0]!),
            ("remove_" + item.Name, _ => handlers.Remove(item.Name)),
        }).ToArray();
        var model = StandIn.Create<IAssemblyWithPartEvents>(
            [("GetType", _ => (int)swDocumentTypes_e.swDocASSEMBLY), .. answers]);
        var app = StandIn.Create<ISldWorks>();
        var identity = Guid.NewGuid();
        using (var notices = new ReadSessionNotices(app, trackSession: false))
        {
            notices.Track(app, model, new UiDocument("", "Assembly1", identity), allModelItems: true);
            // Assemblies subscribe to the common model events and their component-specific configuration event.
            Assert.Equal(15, handlers.Count);
            handlers["ComponentConfigurationChangeNotify"].DynamicInvoke("Component-1", "Before", "After");
            var first = Assert.IsType<ReadNotice>(notices.FirstModelNotice(identity));
            Assert.Equal(ReadNoticeKind.Configuration, first.Kind);
            Assert.Equal(1, notices.ModelEpoch(identity));
        }
        Assert.Empty(handlers);
    }
}
