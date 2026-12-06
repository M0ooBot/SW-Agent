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
/// many handlers and subscribers, and the sink's decoding of what SolidWorks sends.
/// </summary>
public sealed partial class SolidWorksEventsTests
{
    // Documents as SolidWorks hands them out: models that are also connection-point containers.
    public interface IComPart : ModelDoc2, PartDoc, IConnectionPointContainer;
    public interface IComAssembly : ModelDoc2, AssemblyDoc, IConnectionPointContainer;
    public interface IComDrawing : ModelDoc2, DrawingDoc, IConnectionPointContainer;
    public interface IComApp : ISldWorks, IConnectionPointContainer;

    // The events ReadSessionNotices.Track subscribed with one += each before #51; the sink must observe the same set.
    private static readonly string[] DocumentNotices =
    [
        "ModifyNotify", "DimensionChangeNotify", "ActiveConfigChangePostNotify", "UndoPostNotify", "RedoPostNotify",
        "ChangeCustomPropertyNotify", "AddCustomPropertyNotify", "DeleteCustomPropertyNotify", "RenameItemNotify",
        "AddItemNotify", "DeleteItemNotify", "FileSavePostNotify", "NewSelectionNotify", "DestroyNotify2",
    ];

    [Fact]
    public void Every_handler_of_every_subscriber_shares_one_advise_until_the_last_one_leaves()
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
        Assert.Equal(0, point.Raise(DispId<DPartDocEvents>("NewSelectionNotify")).Result);
        Assert.Equal(2, selected);
    }

    [Fact]
    public void Arguments_arrive_in_declared_order_and_the_first_non_zero_answer_is_returned()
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

        Assert.Equal(0, answer.HResult);
        Assert.Equal(7, answer.Result);
        Assert.Equal([(2, @"C:\Work\a.sldprt")], seen);
    }

    [Fact]
    public void Numeric_arguments_are_converted_to_the_handler_s_type_and_unsubscribed_events_are_ignored()
    {
        var (part, point) = Source<IComPart>(typeof(DPartDocEvents));
        var destroyed = new List<int>();
        using var subscription = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents),
            [("DestroyNotify2", (Func<int, int>)(kind => { destroyed.Add(kind); return 0; }))]);

        point.Raise(DispId<DPartDocEvents>("DestroyNotify2"), (short)3);
        var ignored = point.Raise(DispId<DPartDocEvents>("ModifyNotify"));

        Assert.Equal([3], destroyed);
        Assert.Equal((0, 0), (ignored.HResult, ignored.Result));
    }

    [Fact]
    public void A_failing_handler_does_not_stop_the_others_and_its_failure_is_returned_as_an_hresult()
    {
        var (part, point) = Source<IComPart>(typeof(DPartDocEvents));
        var after = 0;
        using var subscription = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents),
        [
            ("ModifyNotify", (Func<int>)(() => throw new InvalidOperationException("handler bug"))),
            ("ModifyNotify", (Func<int>)(() => ++after)),
        ]);

        var answer = point.Raise(DispId<DPartDocEvents>("ModifyNotify"));

        Assert.Equal(new InvalidOperationException().HResult, answer.HResult);
        Assert.Equal(1, after);
    }

    [Fact]
    public void A_handler_of_the_wrong_signature_or_an_unknown_event_is_refused_before_anything_is_advised()
    {
        var (part, point) = Source<IComPart>(typeof(DPartDocEvents));

        Assert.Throws<ArgumentException>(() => SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents),
            [("ModifyNotify", (Func<int>)(() => 0)), ("FileSavePostNotify", (Func<string, int>)(_ => 0))]));
        Assert.Throws<ArgumentException>(() => SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents),
            [("NoSuchNotify", (Func<int>)(() => 0))]));
        Assert.Equal(0, point.Advised);
    }

    [Fact]
    public void Any_delegate_type_of_the_event_s_signature_is_accepted()
    {
        var (part, point) = Source<IComPart>(typeof(DPartDocEvents));
        var calls = 0;
        DPartDocEvents_ModifyNotifyEventHandler interop = () => ++calls;
        System.Linq.Expressions.Expression<Func<int>> built = () => 5;
        using var subscription = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents),
            [("ModifyNotify", interop), ("ModifyNotify", built.Compile())]);

        Assert.Equal(1, point.Raise(DispId<DPartDocEvents>("ModifyNotify")).Result);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void A_failed_advise_leaves_no_connection_behind()
    {
        var (part, point) = Source<IComPart>(typeof(DPartDocEvents));
        point.FailAdvise = true;
        var before = SolidWorksEvents.ConnectionCount;

        Assert.Throws<COMException>(() => SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents), [("ModifyNotify", (Func<int>)(() => 0))]));

        Assert.Equal(before, SolidWorksEvents.ConnectionCount);
        point.FailAdvise = false;
        using var retried = SolidWorksEvents.Subscribe(part, typeof(DPartDocEvents), [("ModifyNotify", (Func<int>)(() => 0))]);
        Assert.Equal(1, point.Advised);
    }

    [Theory]
    [InlineData("part")]
    [InlineData("assembly")]
    [InlineData("drawing")]
    public void Tracking_a_document_observes_the_same_notices_through_a_single_advise(string kind)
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
            Assert.Equal(expected.Select(name => DispId(itf, name)).Order(), point.Sink!.DispIds);

            point.Raise(DispId(itf, "AddItemNotify"), (int)SolidWorks.Interop.swconst.swNotifyEntityType_e.swNotifyFeature, "Boss-Extrude1");
            point.Raise(DispId(itf, "DestroyNotify2"), 0);
            Assert.Equal(ReadNoticeKind.Content, notices.FirstModelNotice(identity)?.Kind);
            Assert.Equal(2, notices.ModelEpoch(identity));
        }
        Assert.Equal(1, point.Unadvised);
    }

    [Fact]
    public void Session_notices_and_part_ui_observation_share_the_application_and_part_sinks()
    {
        var (app, appPoint) = Source<IComApp>(typeof(DSldWorksEvents));
        var (part, partPoint, _) = Document<IComPart>(typeof(DPartDocEvents));
        var identity = Guid.NewGuid();
        using (var notices = new ReadSessionNotices(app))
        {
            notices.Track(app, part, new UiDocument(@"C:\Work\a.sldprt", "a", identity));
            notices.Track(app, part, new UiDocument(@"C:\Work\a.sldprt", "a", Guid.NewGuid()), trackPartUi: false);

            Assert.Equal((1, 1), (appPoint.Advised, partPoint.Advised));
            Assert.Contains(DispId<DPartDocEvents>("UserSelectionPostNotify"), partPoint.Sink!.DispIds);
            partPoint.Raise(DispId<DPartDocEvents>("UserSelectionPostNotify"));
            appPoint.Raise(DispId<DSldWorksEvents>("FileOpenPostNotify"), @"C:\Work\b.sldprt");
            Assert.Equal(1, notices.PartSample(identity)?.UserSelectionNotices);
            Assert.Contains(notices.Notices, notice => notice is { Kind: ReadNoticeKind.Opened, Identity: @"C:\Work\b.sldprt" });
        }
        Assert.Equal((1, 1), (appPoint.Unadvised, partPoint.Unadvised));
    }

    [Fact]
    public void Product_code_never_names_an_interop_event_interface()
    {
        // A type test against one (model is DPartDocEvents_Event) is a FindConnectionPoint that faults SolidWorks on
        // an assembly (#51); the banned-symbol analyzer catches += but not casts or patterns.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src")))
            root = root.Parent;
        Assert.NotNull(root);
        var offending = Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .SelectMany(path => File.ReadLines(path).Select((line, index) => (path, line, index)))
            .Where(entry => !entry.line.TrimStart().StartsWith("//", StringComparison.Ordinal) && EventInterfaceName().IsMatch(entry.line))
            .Select(entry => $"{Path.GetRelativePath(root.FullName, entry.path)}:{entry.index + 1}")
            .ToArray();
        Assert.Empty(offending);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\bD\w+Events_Event\b")]
    private static partial System.Text.RegularExpressions.Regex EventInterfaceName();

    private static int DispId<T>(string name) => DispId(typeof(T), name);

    private static int DispId(Type itf, string name) =>
        itf.GetMethod(name)!.GetCustomAttributes(typeof(DispIdAttribute), false).Cast<DispIdAttribute>().Single().Value;

    private static (T Source, FakeConnectionPoint Point) Source<T>(Type itf) where T : class
    {
        var point = new FakeConnectionPoint(itf.GUID);
        return (StandIn.Create<T>(("FindConnectionPoint", args =>
        {
            Assert.Equal(itf.GUID, (Guid)args[0]!);
            args[1] = point;
            return null;
        })), point);
    }

    private static (ModelDoc2 Model, FakeConnectionPoint Point, Type Interface) Document<T>(Type itf) where T : class
    {
        var (source, point) = Source<T>(itf);
        return ((ModelDoc2)source, point, itf);
    }

    /// <summary>A connection point that records Advise and Unadvise and raises events into the advised sink the way
    /// SolidWorks does: IDispatch::Invoke with the arguments as VARIANTs, last to first.</summary>
    private sealed class FakeConnectionPoint(Guid iid) : IConnectionPoint
    {
        public int Advised { get; private set; }
        public int Unadvised { get; private set; }
        public bool FailAdvise { get; set; }
        public SolidWorksEventSink? Sink { get; private set; }

        public void Advise(object pUnkSink, out int pdwCookie)
        {
            if (FailAdvise)
                Marshal.ThrowExceptionForHR(unchecked((int)0x80040202)); // CONNECT_E_CANNOTCONNECT
            Sink = Assert.IsType<SolidWorksEventSink>(pUnkSink);
            Advised++;
            pdwCookie = 41 + Advised;
        }

        public void Unadvise(int dwCookie)
        {
            Assert.Equal(41 + Advised, dwCookie);
            Unadvised++;
        }

        public void GetConnectionInterface(out Guid pIID) => pIID = iid;
        public void GetConnectionPointContainer(out IConnectionPointContainer ppCPC) => throw new NotSupportedException();
        public void EnumConnections(out IEnumConnections ppEnum) => throw new NotSupportedException();

        internal (int HResult, int Result) Raise(int dispId, params object[] arguments)
        {
            Assert.NotNull(Sink);
            const int variantSize = 24;
            var variants = Marshal.AllocHGlobal(Math.Max(1, arguments.Length) * variantSize);
            var parameters = Marshal.AllocHGlobal(Marshal.SizeOf<DISPPARAMS>());
            var result = Marshal.AllocHGlobal(variantSize);
            try
            {
                for (var index = 0; index < arguments.Length; index++)
                    Marshal.GetNativeVariantForObject(arguments[arguments.Length - 1 - index], variants + index * variantSize);
                Marshal.StructureToPtr(new DISPPARAMS { rgvarg = variants, cArgs = arguments.Length }, parameters, false);
                Marshal.GetNativeVariantForObject<object?>(null, result);
                var riid = Guid.Empty;
                var hresult = ((IEventDispatch)Sink).Invoke(dispId, ref riid, 0, 1, parameters, result, 0, 0);
                var answer = Marshal.GetObjectForNativeVariant(result);
                return (hresult, answer is null ? 0 : Convert.ToInt32(answer, System.Globalization.CultureInfo.InvariantCulture));
            }
            finally
            {
                for (var index = 0; index < arguments.Length; index++)
                    FreeString(variants + index * variantSize);
                Marshal.FreeHGlobal(variants);
                Marshal.FreeHGlobal(parameters);
                Marshal.FreeHGlobal(result);
            }
        }

        // The only VARIANTs these tests make that own memory are strings (VT_BSTR).
        private static void FreeString(nint variant)
        {
            if (Marshal.ReadInt16(variant) == 8)
                Marshal.FreeBSTR(Marshal.ReadIntPtr(variant, 8));
        }
    }
}
