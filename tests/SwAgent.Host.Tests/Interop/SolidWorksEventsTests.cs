using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using SolidWorks.Interop.sldworks;
using SwAgent.Host.Documents;
using SwAgent.Host.Interop;
using SwAgent.Host.Tests.Support;
using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests.Interop;

/// <summary>
/// The worker's SolidWorks event subscriptions (#51): one connection-point Advise per source and interface, however
/// many handlers and subscribers, and the sink's decoding of what SolidWorks sends. Events are raised the way
/// SolidWorks raises them: through the sink's native IDispatch, obtained by QueryInterface for the event interface.
/// </summary>
public sealed class SolidWorksEventsTests
{
    // Documents as SolidWorks hands them out: models that are also connection-point containers.
    public interface IComPart : ModelDoc2, PartDoc, IConnectionPointContainer;
    public interface IComAssembly : ModelDoc2, AssemblyDoc, IConnectionPointContainer;
    public interface IComDrawing : ModelDoc2, DrawingDoc, IConnectionPointContainer;
    public interface IComApp : ISldWorks, IConnectionPointContainer;

    private delegate int ByRefDestroyed(ref int kind);

    // The events ReadSessionNotices.Track subscribed with one += each before #51; the sink must observe the same set.
    private static readonly string[] DocumentNotices =
    [
        "ModifyNotify", "DimensionChangeNotify", "ActiveConfigChangePostNotify", "UndoPostNotify", "RedoPostNotify",
        "ChangeCustomPropertyNotify", "AddCustomPropertyNotify", "DeleteCustomPropertyNotify", "RenameItemNotify",
        "AddItemNotify", "DeleteItemNotify", "FileSavePostNotify", "NewSelectionNotify", "DestroyNotify2",
    ];

    [Fact]
    public void Every_handler_of_every_subscriber_shares_one_advise_until_the_last_one_leaves() => OnSta(() =>
    {
        var (part, point) = Source<IComPart>(typeof(DPartDocEvents));
        var modified = 0;
        var selected = 0;
        var first = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents),
            [("ModifyNotify", (Func<int>)(() => ++modified)), ("NewSelectionNotify", (Func<int>)(() => 0))]);
        var second = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents),
            [("NewSelectionNotify", (Func<int>)(() => ++selected))]);

        Assert.Equal(1, point.Advised);
        Assert.Equal(1, point.Raise(DispId<DPartDocEvents>("ModifyNotify")).Result);
        point.Raise(DispId<DPartDocEvents>("NewSelectionNotify"));
        Assert.Equal((1, 1), (modified, selected));

        first.Dispose();
        first.Dispose();
        Assert.Equal(0, point.Unadvised);
        point.Raise(DispId<DPartDocEvents>("ModifyNotify"));
        point.Raise(DispId<DPartDocEvents>("NewSelectionNotify"));
        Assert.Equal((1, 2), (modified, selected));

        second.Dispose();
        Assert.Equal(1, point.Unadvised);
        Assert.Empty(point.Live);
    });

    [Fact]
    public void Arguments_arrive_in_declared_order_and_the_first_non_zero_answer_is_returned() => OnSta(() =>
    {
        var (part, point) = Source<IComPart>(typeof(DPartDocEvents));
        var seen = new List<(int, string)>();
        using var veto = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents),
        [
            ("FileSavePostNotify", (Func<int, string, int>)((kind, name) => { seen.Add((kind, name)); return 0; })),
            ("FileSavePostNotify", (Func<int, string, int>)((_, _) => 7)),
            ("FileSavePostNotify", (Func<int, string, int>)((_, _) => 9)),
        ]);

        var answer = point.Raise(DispId<DPartDocEvents>("FileSavePostNotify"), 2, @"C:\Work\a.sldprt");

        Assert.Equal((0, 7), (answer.HResult, answer.Result));
        Assert.Equal([(2, @"C:\Work\a.sldprt")], seen);
    });

    [Fact]
    public void Named_arguments_are_placed_by_their_positions() => OnSta(() =>
    {
        var (part, point) = Source<IComPart>(typeof(DPartDocEvents));
        var seen = new List<(int, string)>();
        using var subscription = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents),
            [("FileSavePostNotify", (Func<int, string, int>)((kind, name) => { seen.Add((kind, name)); return 0; }))]);

        // rgvarg: the named file name (position 1) first, then the positional save type.
        point.RaiseRaw(DispId<DPartDocEvents>("FileSavePostNotify"), [@"C:\Work\b.sldprt", 3], named: [1]);

        Assert.Equal([(3, @"C:\Work\b.sldprt")], seen);
    });

    [Fact]
    public void Numeric_arguments_are_converted_and_object_arguments_arrive_as_objects() => OnSta(() =>
    {
        var (part, point) = Source<IComPart>(typeof(DPartDocEvents));
        var destroyed = new List<int>();
        object? dimension = null;
        using var subscription = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents),
        [
            ("DestroyNotify2", (Func<int, int>)(kind => { destroyed.Add(kind); return 0; })),
            ("DimensionChangeNotify", (Func<object, int>)(value => { dimension = value; return 0; })),
        ]);
        var display = new DisplayDimensionStandIn();

        point.Raise(DispId<DPartDocEvents>("DestroyNotify2"), (short)3);
        point.Raise(DispId<DPartDocEvents>("DimensionChangeNotify"), display); // VT_DISPATCH
        var ignored = point.Raise(DispId<DPartDocEvents>("ModifyNotify"));

        Assert.Equal([3], destroyed);
        Assert.Same(display, dimension);
        Assert.Equal((0, 0), (ignored.HResult, ignored.Result));
    });

    [Fact]
    public void A_throwing_handler_neither_loses_a_veto_nor_stops_the_others_and_is_reported() => OnSta(() =>
    {
        var (part, point) = Source<IComPart>(typeof(DPartDocEvents));
        var after = 0;
        var failures = new List<Exception>();
        using var subscription = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents),
        [
            ("ModifyNotify", (Func<int>)(() => throw new InvalidOperationException("handler bug"))),
            ("ModifyNotify", (Func<int>)(() => 5)),
            ("ModifyNotify", (Func<int>)(() => ++after)),
        ], failures.Add);

        var answer = point.Raise(DispId<DPartDocEvents>("ModifyNotify"));

        Assert.Equal((0, 5), (answer.HResult, answer.Result));
        Assert.Equal(1, after);
        Assert.Equal("handler bug", Assert.Single(failures).Message);
    });

    [Fact]
    public void Undecodable_arguments_are_reported_to_every_subscriber_of_the_event() => OnSta(() =>
    {
        var (part, point) = Source<IComPart>(typeof(DPartDocEvents));
        var calls = 0;
        var first = new List<Exception>();
        var second = new List<Exception>();
        var unrelated = new List<Exception>();
        using var a = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents),
            [("DestroyNotify2", (Func<int, int>)(_ => ++calls))], first.Add);
        using var b = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents),
            [("DestroyNotify2", (Func<int, int>)(_ => ++calls)), ("DestroyNotify2", (Func<int, int>)(_ => ++calls))], second.Add);
        using var c = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents),
            [("ModifyNotify", (Func<int>)(() => 0))], unrelated.Add);

        var answer = point.RaiseRaw(DispId<DPartDocEvents>("DestroyNotify2"), [new UndecodableVariant()]);

        Assert.Equal((0, 0), (answer.HResult, answer.Result));
        Assert.Equal(0, calls);
        Assert.Single(first);
        Assert.Single(second);
        Assert.Empty(unrelated);
    });

    [Fact]
    public void Any_delegate_type_of_the_event_s_signature_is_accepted() => OnSta(() =>
    {
        var (part, point) = Source<IComPart>(typeof(DPartDocEvents));
        var calls = 0;
        DPartDocEvents_ModifyNotifyEventHandler interop = () => ++calls;
        System.Linq.Expressions.Expression<Func<int>> built = () => 5;
        using var subscription = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents),
            [("ModifyNotify", interop), ("ModifyNotify", built.Compile())]);

        Assert.Equal(1, point.Raise(DispId<DPartDocEvents>("ModifyNotify")).Result);
        Assert.Equal(1, calls);
    });

    [Fact]
    public void A_handler_of_the_wrong_signature_by_reference_or_for_an_unknown_event_is_refused_before_anything_is_advised() => OnSta(() =>
    {
        var (part, point) = Source<IComPart>(typeof(DPartDocEvents));

        Assert.Throws<ArgumentException>(() => SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents),
            [("ModifyNotify", (Func<int>)(() => 0)), ("FileSavePostNotify", (Func<string, int>)(_ => 0))]));
        Assert.Throws<ArgumentException>(() => SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents),
            [("DestroyNotify2", (ByRefDestroyed)((ref int _) => 0))]));
        Assert.Throws<ArgumentException>(() => SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents),
            [("NoSuchNotify", (Func<int>)(() => 0))]));
        Assert.Equal(0, point.Advised);
    });

    [Fact]
    public void A_failed_advise_leaves_no_connection_behind() => OnSta(() =>
    {
        var (part, point) = Source<IComPart>(typeof(DPartDocEvents));
        point.FailAdvise = true;

        Assert.Throws<COMException>(() => SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents), [("ModifyNotify", (Func<int>)(() => 0))]));

        // A connection left behind would be reused below without an advise. This looks at this source only: a count of all
        // connections would move with tests that subscribe in parallel.
        point.FailAdvise = false;
        using var retried = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents), [("ModifyNotify", (Func<int>)(() => 0))]);
        Assert.Equal(1, point.Advised);
    });

    [Fact]
    public void A_failed_unadvise_is_thrown_from_dispose_and_still_drops_the_connection() => OnSta(() =>
    {
        var (part, point) = Source<IComPart>(typeof(DPartDocEvents));
        var subscription = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents), [("ModifyNotify", (Func<int>)(() => 0))]);
        point.FailUnadvise = true;

        Assert.Throws<COMException>(subscription.Dispose);

        point.FailUnadvise = false;
        using var again = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents), [("ModifyNotify", (Func<int>)(() => 0))]);
        Assert.Equal(2, point.Advised);
    });

    [Fact]
    public void A_reentrant_subscribe_during_advise_ends_with_one_connection() => OnSta(() =>
    {
        var (part, point) = Source<IComPart>(typeof(DPartDocEvents));
        var inner = 0;
        var outer = 0;
        IDisposable? reentrant = null;
        point.OnAdvise = () =>
        {
            point.OnAdvise = null;
            reentrant = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents), [("ModifyNotify", (Func<int>)(() => ++inner))]);
        };

        using var subscription = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents), [("ModifyNotify", (Func<int>)(() => ++outer))]);
        point.Raise(DispId<DPartDocEvents>("ModifyNotify"));

        Assert.Equal((2, 1), (point.Advised, point.Unadvised));
        Assert.Single(point.Live);
        Assert.Equal((1, 1), (inner, outer));
        reentrant!.Dispose();
    });

    [Fact]
    public void Subscriptions_to_solidworks_objects_are_made_and_released_only_on_an_sta()
    {
        var (part, point) = Source<IComPart>(typeof(DPartDocEvents));
        Assert.Throws<InvalidOperationException>(() => OnMta(() =>
            SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents), [("ModifyNotify", (Func<int>)(() => 0))])));
        Assert.Equal(0, point.Advised);

        IDisposable? subscription = null;
        OnSta(() => subscription = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents), [("ModifyNotify", (Func<int>)(() => 0))]));
        Assert.Throws<InvalidOperationException>(() => OnMta(subscription!.Dispose));
        OnSta(subscription!.Dispose);
        Assert.Equal(1, point.Unadvised);
    }

    [Theory]
    [InlineData("part")]
    [InlineData("assembly")]
    [InlineData("drawing")]
    public void Tracking_a_document_observes_the_same_notices_through_a_single_advise(string kind) => OnSta(() =>
    {
        var (model, point, itf) = kind switch
        {
            "part" => Document<IComPart>(typeof(DPartDocEvents)),
            "assembly" => Document<IComAssembly>(typeof(DAssemblyDocEvents)),
            _ => Document<IComDrawing>(typeof(DDrawingDocEvents)),
        };
        var identity = Guid.NewGuid();
        using (var notices = new ReadSessionNotices(StandIn.Create<ISldWorks>(), trackSession: false))
        {
            notices.Track(StandIn.Create<ISldWorks>(), model, new UiDocument(@"C:\Work\doc", "doc", identity), trackPartUi: false);

            string[] expected = kind == "assembly" ? [.. DocumentNotices, "ComponentConfigurationChangeNotify"] : DocumentNotices;
            Assert.Equal(1, point.Advised);
            Assert.Equal(expected.Select(name => DispId(itf, name)).Order(), Assert.Single(point.Live).DispIds);

            point.Raise(DispId(itf, "AddItemNotify"), (int)SolidWorks.Interop.swconst.swNotifyEntityType_e.swNotifyFeature, "Boss-Extrude1");
            point.Raise(DispId(itf, "DestroyNotify2"), 0);
            Assert.Equal(ReadNoticeKind.Content, notices.FirstModelNotice(identity)?.Kind);
            Assert.Equal(2, notices.ModelEpoch(identity));
        }
        Assert.Equal(1, point.Unadvised);
    });

    [Fact]
    public void Undecodable_event_arguments_cost_a_read_its_notice_coverage() => OnSta(() =>
    {
        var (app, appPoint) = Source<IComApp>(typeof(DSldWorksEvents), ("RevisionNumber", _ => "34.0.0"));
        var (model, point, _) = Document<IComAssembly>(typeof(DAssemblyDocEvents));
        var identity = Guid.NewGuid();
        using var notices = new ReadSessionNotices(app);
        notices.Track(app, model, new UiDocument(@"C:\Work\top.sldasm", "top", identity));
        var baseline = notices.Observation.Epoch;

        point.RaiseRaw(DispId<DAssemblyDocEvents>("DestroyNotify2"), [new UndecodableVariant()]);

        var findings = new List<VerifiedReadFinding>();
        notices.Observation.ReportCoverageLoss(findings.Add);
        Assert.Equal("noticeCoverageLost", Assert.Single(findings).Kind);
        Assert.Throws<InvalidOperationException>(() => notices.Observation.RequirePreflightCoverage(baseline, "changed"));
        Assert.True(notices.ModelEpoch(identity) > 0);
        Assert.Equal(1, appPoint.Advised);
    });

    [Fact]
    public void Session_notices_and_part_ui_observation_share_the_application_and_part_sinks() => OnSta(() =>
    {
        var (app, appPoint) = Source<IComApp>(typeof(DSldWorksEvents), ("RevisionNumber", _ => "34.0.0"));
        var (part, partPoint, _) = Document<IComPart>(typeof(DPartDocEvents));
        var identity = Guid.NewGuid();
        using (var notices = new ReadSessionNotices(app))
        {
            notices.Track(app, part, new UiDocument(@"C:\Work\a.sldprt", "a", identity));
            notices.Track(app, part, new UiDocument(@"C:\Work\a.sldprt", "a", Guid.NewGuid()), trackPartUi: false);

            Assert.Equal((1, 1), (appPoint.Advised, partPoint.Advised));
            Assert.Contains(DispId<DPartDocEvents>("UserSelectionPostNotify"), Assert.Single(partPoint.Live).DispIds);
            partPoint.Raise(DispId<DPartDocEvents>("UserSelectionPostNotify"));
            appPoint.Raise(DispId<DSldWorksEvents>("FileOpenPostNotify"), @"C:\Work\b.sldprt");
            Assert.Equal(1, notices.PartSample(identity)?.UserSelectionNotices);
            Assert.Contains(notices.Notices, notice => notice is { Kind: ReadNoticeKind.Opened, Identity: @"C:\Work\b.sldprt" });
        }
        Assert.Equal((1, 1), (appPoint.Unadvised, partPoint.Unadvised));
    });

    [Fact]
    public void Document_notices_without_application_events_advise_nothing_on_the_application() => OnSta(() =>
    {
        var (app, appPoint) = Source<IComApp>(typeof(DSldWorksEvents), ("RevisionNumber", _ => "34.0.0"));
        var (part, partPoint, _) = Document<IComPart>(typeof(DPartDocEvents));
        var identity = Guid.NewGuid();
        using (var notices = new ReadSessionNotices(app, applicationEvents: false))
        {
            notices.Track(app, part, new UiDocument(@"C:\Work\a.sldprt", "a", identity));

            Assert.Equal((0, 1), (appPoint.Advised, partPoint.Advised));
            partPoint.Raise(DispId<DPartDocEvents>("UserSelectionPostNotify"));
            partPoint.Raise(DispId<DPartDocEvents>("ModifyNotify"));
            Assert.Equal(1, notices.PartSample(identity)?.UserSelectionNotices);
            Assert.Contains(notices.Notices, notice => notice.Model == identity && notice.Kind == ReadNoticeKind.Modified);
        }
        Assert.Equal(1, partPoint.Unadvised);
    });

    // Spike 14: an advised application sink can crash SolidWorks 2024, so there none is; a revision that cannot be read counts as it.
    [Theory]
    [InlineData("34.0.0", true)]
    [InlineData("34.1.1", true)]
    [InlineData("33.1.0", true)]
    [InlineData("32.5.0", false)]
    [InlineData("", false)]
    [InlineData("unknown", false)]
    [InlineData(null, false)]
    public void Only_a_readable_revision_that_is_not_2024_takes_an_application_sink(string? revision, bool allowed)
    {
        var app = StandIn.Create<ISldWorks>(("RevisionNumber", _ => revision ?? throw new InvalidOperationException("No revision.")));

        Assert.Equal(allowed, SolidWorksEvents.ApplicationSinkAllowed(app));
    }

    [Theory]
    [InlineData("32.5.0")]
    [InlineData("?")]
    public void No_application_event_is_advised_where_it_can_crash(string revision) => OnSta(() =>
    {
        var (app, appPoint) = Source<IComApp>(typeof(DSldWorksEvents), ("RevisionNumber", _ => revision),
            ("get_ActiveDoc", _ => null), ("GetDocuments", _ => Array.Empty<object>()));
        var (part, partPoint, _) = Document<IComPart>(typeof(DPartDocEvents));

        Assert.Throws<InvalidOperationException>(() => SolidWorksEvents.Subscribe(app, typeof(DSldWorksEvents),
            [("ActiveDocChangeNotify", (Func<int>)(() => 0))]));
        using (var notices = new ReadSessionNotices(app))
        {
            notices.Track(app, part, new UiDocument(@"C:\Work\a.sldprt", "a", Guid.NewGuid()));
            Assert.Equal((0, 1), (appPoint.Advised, partPoint.Advised));
        }
        Assert.Equal(1, partPoint.Unadvised);
    });

    // The sampled stand-in for the switch notices keeps what UiCleanup and the read ask of them.
    [Fact]
    public void Sampled_switches_count_as_one_switch_that_precedes_the_picks_heard_after_it() => OnSta(() =>
    {
        var first = StandIn.Create<ModelDoc2>(("GetPathName", _ => @"C:\Work\a.sldprt"), ("GetTitle", _ => "a"));
        var second = StandIn.Create<ModelDoc2>(("GetPathName", _ => @"C:\Work\b.sldprt"), ("GetTitle", _ => "b"));
        var active = first;
        var (app, _) = Source<IComApp>(typeof(DSldWorksEvents), ("get_ActiveDoc", _ => active));
        var (part, partPoint, _) = Document<IComPart>(typeof(DPartDocEvents));
        using var sampler = new ActiveDocumentSampler(app);
        using var observer = new PartUiObservation(null, (PartDoc)part, sampler);
        var checkpoint = observer.Read();

        active = second;
        partPoint.Raise(DispId<DPartDocEvents>("UserSelectionPostNotify"));
        var after = observer.Read();

        Assert.Equal(checkpoint.ActivationNotices + 1, after.ActivationNotices);
        Assert.True(after.ShowsActiveTakeoverAfter(checkpoint));

        // A switch away and back between two reads is not seen: the accepted limit.
        active = first;
        active = second;
        Assert.Equal(after.ActivationNotices, observer.Read().ActivationNotices);
    });

    [Fact]
    public void Sampled_activation_observation_counts_the_switch_a_show_makes_and_none_when_the_window_stays() => OnSta(() =>
    {
        var first = StandIn.Create<ModelDoc2>(("GetPathName", _ => @"C:\Work\a.sldprt"), ("GetTitle", _ => "a"));
        var second = StandIn.Create<ModelDoc2>(("GetPathName", _ => @"C:\Work\b.sldprt"), ("GetTitle", _ => "b"));
        var active = first;
        var (app, point) = Source<IComApp>(typeof(DSldWorksEvents), ("RevisionNumber", _ => "32.5.0"), ("get_ActiveDoc", _ => active));
        using var observation = new HiddenOpenPresentation.ActivationObservation(app);
        var checkpoint = observation.Read();

        Assert.Equal(checkpoint, observation.Read());
        active = second;
        // Exactly one more, which is what restoring the earlier window after a show asks for.
        Assert.Equal(checkpoint + 1, observation.Read());
        Assert.Equal(0, point.Advised);
    });

    // A temporary borrow looks at the active window alone: no walk of the open documents.
    [Fact]
    public void Sampling_the_active_window_moves_the_epoch_and_walks_no_document() => OnSta(() =>
    {
        var first = StandIn.Create<ModelDoc2>(("GetPathName", _ => @"C:\Work\a.sldprt"), ("GetTitle", _ => "a"));
        var second = StandIn.Create<ModelDoc2>(("GetPathName", _ => @"C:\Work\b.sldprt"), ("GetTitle", _ => "b"));
        var active = first;
        var walks = 0;
        var app = StandIn.Create<ISldWorks>(("RevisionNumber", _ => "32.5.0"), ("get_ActiveDoc", _ => active),
            ("GetDocuments", _ => { walks++; return Array.Empty<object>(); }));
        using var notices = new ReadSessionNotices(app);
        var (epoch, walked) = (notices.Epoch, walks);

        notices.SampleActive();
        Assert.Equal(epoch, notices.Epoch);
        active = second;
        notices.SampleActive();

        Assert.NotEqual(epoch, notices.Epoch);
        Assert.Equal(walked, walks);
    });

    internal static void OnSta(Action action) => OnThread(ApartmentState.STA, action);

    private static void OnMta(Action action) => OnThread(ApartmentState.MTA, action);

    private static void OnThread(ApartmentState apartment, Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
#pragma warning disable CA1031 // rethrown on the test thread
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
#pragma warning restore CA1031
        });
        thread.SetApartmentState(apartment);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    private static int DispId<T>(string name) => DispId(typeof(T), name);

    private static int DispId(Type itf, string name) =>
        itf.GetMethod(name)!.GetCustomAttributes(typeof(DispIdAttribute), false).Cast<DispIdAttribute>().Single().Value;

    private static (T Source, FakeConnectionPoint Point) Source<T>(Type itf, params (string, Func<object?[], object?>)[] answers) where T : class
    {
        var point = new FakeConnectionPoint(itf.GUID);
        return (StandIn.Create<T>([("FindConnectionPoint", args =>
        {
            Assert.Equal(itf.GUID, (Guid)args[0]!);
            args[1] = point;
            return null;
        }), .. answers]), point);
    }

    private static (ModelDoc2 Model, FakeConnectionPoint Point, Type Interface) Document<T>(Type itf) where T : class
    {
        var (source, point) = Source<T>(itf);
        return ((ModelDoc2)source, point, itf);
    }

    /// <summary>A COM-visible object for a VT_DISPATCH argument.</summary>
    [ComVisible(true)]
    public sealed class DisplayDimensionStandIn;

    /// <summary>A VARIANT of a type no runtime can decode.</summary>
    private sealed class UndecodableVariant;

    /// <summary>A connection point that records Advise and Unadvise and raises events into the advised sinks the way
    /// SolidWorks does: QueryInterface for the event interface, then IDispatch::Invoke through the native vtable with
    /// the arguments as VARIANTs, last to first.</summary>
    internal sealed class FakeConnectionPoint(Guid iid) : IConnectionPoint
    {
        private const int VariantSize = 24;
        private int _cookies = 40;

        public int Advised { get; private set; }
        public int Unadvised { get; private set; }
        public bool FailAdvise { get; set; }
        public bool FailUnadvise { get; set; }
        public Action? OnAdvise { get; set; }
        public Dictionary<int, SolidWorksEventSink> Sinks { get; } = [];
        public IReadOnlyCollection<SolidWorksEventSink> Live => Sinks.Values;

        public void Advise(object pUnkSink, out int pdwCookie)
        {
            if (FailAdvise)
                Marshal.ThrowExceptionForHR(unchecked((int)0x80040202)); // CONNECT_E_CANNOTCONNECT
            var sink = Assert.IsType<SolidWorksEventSink>(pUnkSink);
            Advised++;
            pdwCookie = ++_cookies;
            OnAdvise?.Invoke();
            Sinks.Add(pdwCookie, sink);
        }

        public void Unadvise(int dwCookie)
        {
            Assert.True(Sinks.Remove(dwCookie), "Unadvise of an unknown cookie.");
            Unadvised++;
            if (FailUnadvise)
                Marshal.ThrowExceptionForHR(unchecked((int)0x80010108)); // RPC_E_DISCONNECTED
        }

        public void GetConnectionInterface(out Guid pIID) => pIID = iid;
        public void GetConnectionPointContainer(out IConnectionPointContainer ppCPC) => throw new NotSupportedException();
        public void EnumConnections(out IEnumConnections ppEnum) => throw new NotSupportedException();

        internal (int HResult, int Result) Raise(int dispId, params object[] arguments) => RaiseRaw(dispId, arguments);

        internal (int HResult, int Result) RaiseRaw(int dispId, object[] arguments, int[]? named = null)
        {
            var sink = Assert.Single(Live);
            var variants = Marshal.AllocHGlobal(Math.Max(1, arguments.Length) * VariantSize);
            var names = Marshal.AllocHGlobal(Math.Max(1, named?.Length ?? 0) * sizeof(int));
            var parameters = Marshal.AllocHGlobal(Marshal.SizeOf<DISPPARAMS>());
            var result = Marshal.AllocHGlobal(VariantSize);
            var unknown = Marshal.GetIUnknownForObject(sink);
            var dispatch = nint.Zero;
            try
            {
                // Named arguments come first in rgvarg, in the order of rgdispidNamedArgs; the rest are reversed.
                var namedCount = named?.Length ?? 0;
                for (var index = 0; index < arguments.Length; index++)
                {
                    var slot = variants + index * VariantSize;
                    var argument = index < namedCount ? arguments[index] : arguments[namedCount + arguments.Length - 1 - index];
                    if (argument is UndecodableVariant)
                    {
                        Marshal.WriteInt64(slot, 0x7FFF); // vt 0x7FFF
                        Marshal.WriteInt64(slot, 8, 0);
                        Marshal.WriteInt64(slot, 16, 0);
                    }
                    else
                    {
                        Marshal.GetNativeVariantForObject(argument, slot);
                    }
                }
                for (var index = 0; index < namedCount; index++)
                    Marshal.WriteInt32(names, index * sizeof(int), named![index]);
                Marshal.StructureToPtr(new DISPPARAMS { rgvarg = variants, cArgs = arguments.Length, rgdispidNamedArgs = names, cNamedArgs = namedCount },
                    parameters, false);
                Marshal.GetNativeVariantForObject<object?>(null, result);
                var eventInterface = iid;
                Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, in eventInterface, out dispatch));
                var invoke = Marshal.GetDelegateForFunctionPointer<NativeInvoke>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(dispatch), 6 * nint.Size));
                var riid = Guid.Empty;
                var hresult = invoke(dispatch, dispId, ref riid, 0, 1, parameters, result, 0, 0);
                var answer = Marshal.GetObjectForNativeVariant(result);
                return (hresult, answer is null ? 0 : Convert.ToInt32(answer, System.Globalization.CultureInfo.InvariantCulture));
            }
            finally
            {
                for (var index = 0; index < arguments.Length; index++)
                    Clear(variants + index * VariantSize);
                if (dispatch != 0)
                    Marshal.Release(dispatch);
                Marshal.Release(unknown);
                Marshal.FreeHGlobal(variants);
                Marshal.FreeHGlobal(names);
                Marshal.FreeHGlobal(parameters);
                Marshal.FreeHGlobal(result);
            }
        }

        // What these tests put in a VARIANT that owns something: a string (VT_BSTR) or an object (VT_DISPATCH).
        private static void Clear(nint variant)
        {
            switch (Marshal.ReadInt16(variant))
            {
                case 8:
                    Marshal.FreeBSTR(Marshal.ReadIntPtr(variant, 8));
                    break;
                case 9:
                    Marshal.Release(Marshal.ReadIntPtr(variant, 8));
                    break;
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int NativeInvoke(nint self, int dispId, ref Guid riid, uint locale, ushort flags, nint parameters, nint result, nint exception, nint argumentError);
    }
}
