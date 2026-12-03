using System.Text.Json;
using SolidWorks.Interop.sldworks;

namespace SwAgent.Spikes.Spike09;

internal sealed record IdentityToken(string Kind, string OriginalName, string Reference, int? ComponentId);
internal sealed record IdentityInput(string Path, IdentityToken[] Tokens, string[] ExpectedNames);
internal sealed record IdentityResult(IdentityToken Token, int? Status, string? Resolved, string? ComponentIdMatch);

internal static class IdentityChild
{
    public static async Task<int> Run(int pid, string input, string output)
    {
        if (!OwnDocuments.IsOwnPath(input) || !OwnDocuments.IsOwnPath(output))
            throw new InvalidOperationException("Identity child input and output must be under the owned fixtures root.");
        var request = JsonSerializer.Deserialize<IdentityInput>(await File.ReadAllTextAsync(input))
            ?? throw new InvalidOperationException("Identity input is missing.");
        if (!OwnDocuments.IsOwnPath(request.Path)) throw new InvalidOperationException("Model path must be under the owned fixtures root.");
        using var log = new JsonLog("spike09.identity");
        using var sta = new Sta("spike09-identity-child", log, TimeSpan.FromSeconds(10));
        var connection = await SwSession.Attach(sta, log, pid, TimeSpan.FromSeconds(20));
        try
        {
            var sample = await connection.Run(app =>
            {
                if (app.GetProcessID() != pid) throw new InvalidOperationException("Identity child attached to the wrong PID.");
                using var com = new ComScope();
                var doc = com.Add(Docs.Find(app, request.Path)) ?? throw new InvalidOperationException("Identity assembly is not open.");
                var identities = Resolve(doc, request.Tokens);
                Check(identities, request.ExpectedNames);
                return new { pid, connection.Revision, workerPid = System.Environment.ProcessId, identities };
            });
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(sample));
            return 0;
        }
        finally { await connection.Detach(); }
    }

    public static void Check(IdentityResult[] identities, string[] expectedNames)
    {
        if (identities.Length != expectedNames.Length)
            throw new InvalidOperationException("An identity result was missing.");

        foreach (var (item, name) in identities.Zip(expectedNames))
            if (item.Status != 0 || item.Resolved != name || (item.Token.ComponentId.HasValue && item.ComponentIdMatch != name))
                throw new InvalidOperationException($"Identity for {item.Token.Kind} did not resolve to {name}: {item}.");
    }

    public static IdentityResult[] Resolve(ModelDoc2 doc, IdentityToken[] tokens)
    {
        using var com = new ComScope();
        var extension = com.Add(doc.Extension);
        var components = ((AssemblyDoc)doc).GetComponents(false) as object[] ?? [];
        foreach (var component in components) _ = com.Add(component);
        return tokens.Select(token =>
        {
            int? status = null;
            object? found = null;
            if (token.Reference.Length > 0)
            {
                found = com.Add(extension.GetObjectByPersistReference3(Convert.FromBase64String(token.Reference), out int error));
                status = error;
            }
            var match = token.ComponentId is int id ? components.OfType<Component2>().SingleOrDefault(component => component.GetID() == id) : null;
            string? resolved = found switch { Component2 component => component.Name2, Feature feature => feature.Name, _ => null };
            return new IdentityResult(token, status, resolved, match?.Name2);
        }).ToArray();
    }
}
