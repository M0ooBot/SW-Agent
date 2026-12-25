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
        var propertyCount = 0;
        await ChildProtocol.Run(log, async (command, args) =>
        {
            if (dry)
                return new { echoed = command };
            Case Test() => Case.All.Single(c => c.Id == args["test"]!.GetValue<string>());
            return command switch
            {
                "setup" => await session!.Run(app => { Tamper.Setup(app, fixtures, Test()); return (object)new { }; }),
                "change" => await session!.Run(app =>
                {
                    var r = Tamper.Run(app, fixtures, Test(), args["mode"]!.GetValue<string>());
                    return (object)new Changed(r.Before, r.After, r.Start, r.End, r.Error);
                }),
                "add-properties" => await session!.Run(app => (object)Delivery.AddProperties(app, fixtures,
                    args["count"]!.GetValue<int>(), args["inProgress"]!.GetValue<bool>(), ref propertyCount)),
                "release" => await session!.Run(app => { Spike11.Probe.Collect(); return (object)new { }; }),
                _ => throw new ArgumentException($"Unknown command {command}."),
            };
        });
        if (session is not null)
            await session.Run(_ => Spike11.Probe.Collect());
        return 0;
    }
}
