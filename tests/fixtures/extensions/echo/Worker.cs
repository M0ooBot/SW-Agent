using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SwAgent.Extensions;

[assembly: SupportedOSPlatform("windows")]

namespace Echo;

internal static class Marker
{
#pragma warning disable CA2255 // A fixture proves that the initializer does not run during metadata resolution.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Record()
    {
        var package = System.Environment.GetEnvironmentVariable("SW_AGENT_X2_ECHO_MARKER");
        if (!string.IsNullOrEmpty(package))
            File.WriteAllText(package, "echo initializer ran");
    }
}

public sealed class Revision : IExtensionJob
{
    public void Run(ExtensionJobContext ctx)
    {
        WaitForFrontendExitProbe();
        string? featureType = null;
        double[]? transform = null;
        if (ctx.Job.TryGetProperty("feature", out var name) && ctx.Sw.ActiveDoc is ModelDoc2 model &&
            model is PartDoc part && part.FeatureByName(name.GetString()) is Feature feature)
        {
            featureType = feature.GetTypeName2();
            transform = model.Extension.GetCoordinateSystemTransformByName(feature.Name)?.ArrayData as double[];
        }
        ctx.SetResult(new { revision = ctx.Sw.RevisionNumber(), dependency = ReadDependency(), featureType, transform });
    }

    private static void WaitForFrontendExitProbe()
    {
        var gate = System.Environment.GetEnvironmentVariable("SW_AGENT_X5_ECHO_REVISION_GATE");
        if (string.IsNullOrEmpty(gate) || !File.Exists(gate + ".arm") || File.Exists(gate + ".release"))
            return;
        File.WriteAllText(gate + ".entered", System.Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (!File.Exists(gate + ".release"))
        {
            if (wait.Elapsed >= TimeSpan.FromSeconds(45))
                throw new TimeoutException("The isolated frontend exit probe did not release the native read.");
            Thread.Sleep(100);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string ReadDependency() => Dependency.Version;
}

public sealed class Coordinates : IExtensionJob
{
    public void Run(ExtensionJobContext ctx)
    {
        var model = ctx.Document ?? throw new InvalidOperationException("Expected the approved part.");
        var manager = model.SketchManager;
        model.ClearSelection2(true);
        manager.Insert3DSketch(true);
        SketchSegment x;
        SketchSegment y;
        try
        {
            x = manager.CreateLine(0, 0, 0, .010, 0, 0);
            y = manager.CreateLine(0, 0, 0, 0, .010, 0);
        }
        finally { manager.Insert3DSketch(true); }
        var origin = ((SketchLine)x).GetStartPoint2();
        model.ClearSelection2(true);
        var feature = model.FeatureManager.CreateCoordinateSystem(origin, new object[] { x }, new object[] { y }, null)
            ?? throw new InvalidOperationException("Coordinate-system creation failed.");
        var name = ctx.Job.GetProperty("feature").GetString()!;
        feature.Name = name;
        if (!feature.Name.Equals(name, StringComparison.Ordinal) || !model.EditRebuild3())
            throw new InvalidOperationException("The named feature did not rebuild.");
        model.ClearSelection2(true);
        ctx.SetResult(new { feature = feature.Name });
    }
}

public sealed class Fail : IExtensionJob
{
    public void Run(ExtensionJobContext ctx) => throw new ExtensionJobFailedException(
        "Fixture requested a structured failure.", JsonSerializer.SerializeToElement(new { reason = "fixture" }));
}

public sealed class FirstSave : IExtensionJob
{
    public void Run(ExtensionJobContext ctx)
    {
        var model = ctx.Document ?? throw new InvalidOperationException("Expected the approved part.");
        var path = Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName"));
        SwAgent.Kit.Docs.FirstSaveOpenPart(model.GetTitle(), path);
        ctx.SetResult(new { saved = ctx.Job.GetProperty("case").GetString() });
    }
}

public sealed class ThrowingJob : IExtensionJob
{
    public void Run(ExtensionJobContext ctx) => throw new InvalidOperationException("Fixture threw on the job STA.");
}

public sealed class Overflow : IExtensionJob
{
    public void Run(ExtensionJobContext ctx) => OverflowStack();

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static void OverflowStack()
    {
        // Use large frames so Windows can report the overflow without unwinding thousands of calls.
        Span<byte> frame = stackalloc byte[16 * 1024];
        frame[0] = 1;
#pragma warning disable CA2011 // Deliberately exhaust the worker stack in qualification.
        OverflowStack();
#pragma warning restore CA2011
        GC.KeepAlive(frame[0]);
    }
}

public sealed class Spin : IExtensionJob
{
    public void Run(ExtensionJobContext ctx)
    {
        while (true)
            Thread.SpinWait(10000);
    }
}

public sealed partial class Native : IExtensionJob
{
    public void Run(ExtensionJobContext ctx) => ctx.SetResult(ForbiddenCall());

    [LibraryImport("sw-agent-test-native")]
    private static partial int ForbiddenCall();
}

public sealed class Leak : IExtensionJob
{
    public void Run(ExtensionJobContext ctx)
    {
        var thread = new Thread(ThrowLater) { IsBackground = true };
        thread.Start();
        ctx.SetResult(new { started = true });
    }

    private static void ThrowLater()
    {
        Thread.Sleep(TimeSpan.FromSeconds(5));
        throw new InvalidOperationException("Fixture background thread escaped the job.");
    }
}
