#if DEBUG
using SwAgent.Tests.Shared;

if (args is ["--extension", var repository, var tag, var packagePath])
{
    await using var extensionFeed = FakeKnowledgeFeed.Start(repository);
    extensionFeed.Latest = new FeedRelease(tag, "Extension fixture",
        [new FeedAsset(Path.GetFileName(packagePath), File.ReadAllBytes(packagePath))]);
    Console.WriteLine(extensionFeed.Argument);
    Console.WriteLine($"Release identity: https://github.com/{repository}/releases/tag/{tag}");
    Console.WriteLine("Press Enter to stop.");
    _ = await Console.In.ReadLineAsync();
    return 0;
}

if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: SwAgent.FakeFeed <new folder for the pinned test zip>");
    return 2;
}
var output = Path.GetFullPath(args[0]);
Directory.CreateDirectory(output);
var zip = Path.Combine(output, "sw-macro-database-2.0.0.zip");
if (File.Exists(zip))
{
    Console.Error.WriteLine($"The test zip already exists at {zip}. Give a new folder.");
    return 2;
}
var pinned = TestPackageBuilder.Standard("2.0.0");
pinned.WriteZip(zip);
var bytes = File.ReadAllBytes(zip);
await using var feed = FakeKnowledgeFeed.Start();
feed.AddDownload("v2.0.0", new FeedAsset(Path.GetFileName(zip), bytes));
feed.Latest = FeedRelease.Of(pinned);
Console.WriteLine(feed.Argument);
Console.WriteLine($"pin: v2.0.0 sha256:{TestPackageBuilder.Sha256(bytes)}");
Console.WriteLine($"zip: {zip}");
Console.WriteLine("Commands: latest <version> [unchanged|changed], fail, recover, quit.");
while (await Console.In.ReadLineAsync() is { } input)
{
    var fields = input.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    switch (fields)
    {
        case ["latest", var version, .. var modifiers] when modifiers is [] or ["unchanged"] or ["changed"]:
            if (!Version.TryParse(version, out var parsed) || parsed.Revision != -1 || parsed.Build < 0)
            {
                Console.Error.WriteLine("Use a major.minor.patch test version.");
                break;
            }
            var next = TestPackageBuilder.Standard(version);
            next.Gotchas[0] = next.Gotchas[0] with { Title = $"Keep COM calls on the worker ({version})" };
            if (fields.Length == 3 && fields[2] == "changed")
                next.Scripts[0] = next.Scripts[0] with { Code = next.Scripts[0].Code + $"// Changed for {version}.\n" };
            feed.Latest = FeedRelease.Of(next, $"## Test release {version}\n\n- Knowledge entries updated.\n");
            Console.WriteLine($"Serving v{version}");
            break;
        case ["fail"]:
            feed.FailWith500 = true;
            Console.WriteLine("Serving HTTP 500");
            break;
        case ["recover"]:
            feed.FailWith500 = false;
            Console.WriteLine("Serving releases");
            break;
        case ["quit"]:
            return 0;
        default:
            Console.Error.WriteLine("Use latest <version> [unchanged|changed], fail, recover, or quit.");
            break;
    }
}
return 0;
#else
Console.Error.WriteLine("SwAgent.FakeFeed is a Debug-only test utility.");
return 2;
#endif
