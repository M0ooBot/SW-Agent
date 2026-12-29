using System.Text.Json.Nodes;

namespace SwAgent.Spikes.Spike12;

/// <summary>
/// The other COM client: a second process attached to the same disposable SolidWorks, which makes each change while the
/// parent only listens and reads.
/// </summary>
internal static class Child
{
    public static async Task<int> Run(int pid, string fixturesRoot, bool dry)
    {
        using var log = new JsonLog("tamper").To(ChildProtocol.OpenOutput());
        using var sta = new Sta("spike12-tamper", log, TimeSpan.FromSeconds(30));
        var fixtures = new Fixtures12(fixturesRoot);
        var session = dry ? null : await SwSession.Attach(sta, log, pid);
        var serial = 0;
        Tamper.Pending? pending = null;
        await ChildProtocol.Run(log, async (command, args) =>
        {
            if (dry)
                return new { echoed = command };
            Case Test() => Case.All.Single(c => c.Id == args["test"]!.GetValue<string>());
            return command switch
            {
                "dirty" => await session!.Run(app => { Tamper.Dirty(app, fixtures); return (object)new { }; }),
                "setup" => await session!.Run(app => { Tamper.Setup(app, fixtures, Test()); return (object)new { }; }),
                "change" => await session!.Run(app =>
                {
                    pending = Tamper.Begin(app, fixtures, Test(), args["mode"]!.GetValue<string>());
                    return (object)pending.Changed;
                }),
                "restore" => await session!.Run(_ => (object)new { at = pending!.Restore() }),
                "readback" => await session!.Run(_ => (object)new { value = pending!.ReadBack() }),
                "deliver" => await session!.Run(app => (object)Delivery.Change(app, fixtures, args["kind"]!.GetValue<string>(),
                    args["count"]!.GetValue<int>(), args["inProgress"]!.GetValue<bool>(), ref serial)),
                "release" => await session!.Run(app => { pending?.Restore(); pending = null; Spike11.Probe.Collect(); return (object)new { }; }),
                _ => throw new ArgumentException($"Unknown command {command}."),
            };
        });
        if (session is not null)
            await session.Run(_ => Spike11.Probe.Collect());
        return 0;
    }
}
