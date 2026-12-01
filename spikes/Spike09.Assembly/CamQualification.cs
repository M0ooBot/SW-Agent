using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using ISldWorks = SolidWorks.Interop.sldworks.ISldWorks;

namespace SwAgent.Spikes.Spike09;

internal sealed record CamStartup(int Sw2024, int Sw2026, string Fingerprint);
internal sealed record CamSessionWitness(string Mode, int Pid, long StartTicks, string Id, string Module, CamStartup Startup,
    bool InitiallyLoaded, bool Loaded, string Image, string ModuleSha256);

internal static class CamQualification
{
    private const string Cam2024 = "{CCAC6208-0E19-6455-2019-2024CEB541FA}";
    private const string Cam2026 = "{CCAC6208-0E19-6455-2022-2026CEB541FA}";

    internal static async Task<CamSessionWitness?> Prepare(SwSession session, JsonLog log, string mode,
        CancellationToken cancel)
    {
        if (mode == "default") return null;
        if (!session.StartedHere)
            throw new InvalidOperationException("CAM qualification requires a newly launched disposable session.");
        var owned = OwnedInstances.Require(session.Pid);
        var (id, installation, digest) = session.Version == SwVersion.Sw2024
            ? (Cam2024, "SOLIDWORKS CAM (2)", "2E53526B2F3DE440E9A07B44893EB35919F2B8957923C67EC963158ABFA6A548")
            : (Cam2026, "SOLIDWORKS CAM", "2E6B5097F2A6B0313EBA8A76FCFFBBF630E690EC1352920574745A434F007F48");
        var module = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "SOLIDWORKS Corp", installation, "cwaddinu.dll");
        var startup = Startup();
        VerifyRegisteredModule(id, module, digest);
        var witness = new CamSessionWitness(mode, session.Pid, owned.StartTimeUtcTicks, id, module, startup,
            true, true, owned.ImagePath, digest);
        await session.Run(app =>
        {
            RequireEmpty(app, witness.Pid);
            Verify(witness);
        }).WaitAsync(TimeSpan.FromSeconds(20), cancel);

        log.Event("qualificationFixture.camVerified", new { witness });
        return witness;
    }

    private static void RequireEmpty(ISldWorks app, int pid)
    {
        var snapshot = Snap.Of(app);
        if (!snapshot.Readable || snapshot.Pid != pid || snapshot.Documents.Count != 0)
            throw new InvalidOperationException("CAM qualification requires the exact owned empty SolidWorks process.");
    }

    private static void VerifyRegisteredModule(string id, string expected, string digest)
    {
        using var registration = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Classes\CLSID\{id}\InprocServer32");
        if (registration?.GetValue(null) is not string module ||
            !StringComparer.OrdinalIgnoreCase.Equals(module, expected) ||
            (File.GetAttributes(expected) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(Path.GetDirectoryName(expected)!) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("The installed CAM identity did not match this qualification machine.");
        // These two exact module fingerprints were independently verified as Authenticode-valid.
        using var file = File.Open(expected, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (!StringComparer.OrdinalIgnoreCase.Equals(Convert.ToHexString(SHA256.HashData(file)), digest))
            throw new InvalidOperationException("The installed CAM module does not match the signed qualification binary.");
    }

    private static CamStartup Startup()
    {
        using var startup = Registry.CurrentUser.OpenSubKey(@"Software\SolidWorks\AddInsStartup")
            ?? throw new InvalidOperationException("The add-in startup registry inventory is unavailable.");
        var rows = new List<string>();
        foreach (var name in startup.GetSubKeyNames().Order(StringComparer.OrdinalIgnoreCase))
        {
            using var key = startup.OpenSubKey(name) ?? throw new InvalidOperationException("A startup entry vanished.");
            var kind = key.GetValueKind(null);
            var raw = key.GetValue(null, null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                ?? throw new InvalidOperationException("A startup value vanished.");
            var text = raw switch
            {
                int number when kind == RegistryValueKind.DWord => number.ToString(CultureInfo.InvariantCulture),
                string value when kind == RegistryValueKind.String => value,
                _ => throw new InvalidOperationException("An add-in startup value has an unexpected type."),
            };
            rows.Add($"{name.ToUpperInvariant()}:{kind}:{Convert.ToBase64String(Encoding.UTF8.GetBytes(text))}");
        }
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', rows))));
        return new(ReadStartup(Cam2024), ReadStartup(Cam2026), fingerprint);
    }

    internal static void Verify(CamSessionWitness? witness)
    {
        if (witness is null) return;
        if (Startup() != witness.Startup || Loaded(witness) != witness.Loaded)
            throw new InvalidOperationException("CAM module or persistent startup evidence changed for the exact fixture.");
    }

    private static int ReadStartup(string id)
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"Software\SolidWorks\AddInsStartup\{id}");
        return key?.GetValue(null) is int value && key.GetValueKind(null) == RegistryValueKind.DWord && value is 0 or 1
            ? value : throw new InvalidOperationException("The known CAM startup value is unavailable.");
    }

    private static bool Loaded(CamSessionWitness witness)
    {
        using var process = Process.GetProcessById(witness.Pid);
        _ = process.Handle;
        if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != witness.StartTicks ||
            !StringComparer.OrdinalIgnoreCase.Equals(process.MainModule?.FileName, witness.Image))
            throw new InvalidOperationException("The CAM module observation lost the exact disposable generation.");
        var loaded = false;
        foreach (ProcessModule module in process.Modules)
        {
            using (module)
            {
                if (!StringComparer.OrdinalIgnoreCase.Equals(module.ModuleName, "cwaddinu.dll")) continue;
                if (!StringComparer.OrdinalIgnoreCase.Equals(module.FileName, witness.Module))
                    throw new InvalidOperationException("An unexpected CAM add-in module is mapped in the fixture.");
                loaded = true;
            }
        }
        return loaded;
    }
}
