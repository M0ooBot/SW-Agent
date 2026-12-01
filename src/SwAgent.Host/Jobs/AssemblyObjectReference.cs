namespace SwAgent.Host.Jobs;

internal static class AssemblyObjectReference
{
    internal static string Encode(string documentRef, string kind, string nativeToken) =>
        $"assembly-object:{documentRef}:{kind}:{nativeToken}";

    internal static string Decode(string value, string documentRef, string kind)
    {
        var prefix = $"assembly-object:{documentRef}:{kind}:";
        if (!value.StartsWith(prefix, StringComparison.Ordinal) || value.Length > 8192)
            throw new ArgumentException("The assembly object reference is not bound to the requested document and object type.");
        var native = value[prefix.Length..];
        byte[] bytes;
        try { bytes = Convert.FromBase64String(native); }
        catch (FormatException error) { throw new ArgumentException("The assembly object reference is malformed.", error); }
        if (bytes.Length == 0 || Convert.ToBase64String(bytes) != native)
            throw new ArgumentException("The assembly object reference does not contain a canonical native token.");
        return native;
    }

    internal static AssemblyOccurrence Publish(string document, AssemblyOccurrence item) =>
        item with { Identity = Encode(document, "component", item.Identity) };

    private static AssemblyMate Publish(string document, AssemblyMate item) =>
        item with { Identity = Encode(document, "mate", item.Identity),
            Endpoints = item.Endpoints.Select(endpoint => endpoint with { Entity = "", PortableEntity = null }).ToArray() };

    internal static AssemblyStateChange<AssemblyOccurrence> Publish(string document,
        AssemblyStateChange<AssemblyOccurrence> item) => new(Publish(document, item.Before), Publish(document, item.After));

    internal static AssemblyDifference Publish(string document, AssemblyDifference difference) => difference with
    {
        Created = Publish(document, difference.Created),
        Removed = Publish(document, difference.Removed),
        ChangedComponents = difference.ChangedComponents.Select(item => Publish(document, item)).ToArray(),
        ChangedMates = difference.ChangedMates.Select(item =>
            new AssemblyStateChange<AssemblyMate>(Publish(document, item.Before), Publish(document, item.After))).ToArray(),
        Moved = difference.Moved.Select(item => Publish(document, item)).ToArray(),
    };

    private static AssemblyObjectSet Publish(string document, AssemblyObjectSet items) =>
        new(items.Components.Select(item => Publish(document, item)).ToArray(),
            items.Mates.Select(item => Publish(document, item)).ToArray());
}
