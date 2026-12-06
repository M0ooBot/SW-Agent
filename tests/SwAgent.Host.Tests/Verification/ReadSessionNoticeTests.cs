using SolidWorks.Interop.sldworks;
using SwAgent.Host.Documents;
using SwAgent.Host.Tests.Support;
using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests.Verification;

public sealed class ReadSessionNoticeTests
{
    // A part as SolidWorks raises its events: a model that is also its event source.
    public interface IPartEvents : ModelDoc2, PartDoc, DPartDocEvents_Event;

    [Fact]
    public void The_first_notice_of_a_tracked_model_is_kept_while_later_ones_only_advance_its_epoch()
    {
        var handlers = new Dictionary<string, Delegate>(StringComparer.Ordinal);
        var answers = typeof(DPartDocEvents_Event).GetEvents().SelectMany(item => new (string, Func<object?[], object?>)[]
        {
            ("add_" + item.Name, args => handlers[item.Name] = (Delegate)args[0]!),
            ("remove_" + item.Name, _ => handlers.Remove(item.Name)),
        }).ToArray();
        var part = StandIn.Create<IPartEvents>(answers);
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
}
