#if DEBUG
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Win32.Files;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class R3HeavyTemplateHandleTests
{
    [Fact]
    public void A_valid_current_path_does_not_substitute_for_the_acquired_native_input_identity()
    {
        var scratch = Directory.CreateTempSubdirectory("SwAgentR3TemplateHandle");
        try
        {
            var expectedPath = Path.Combine(scratch.FullName, "approved.fixture");
            var wrongPath = Path.Combine(scratch.FullName, "other.fixture");
            File.WriteAllText(expectedPath, "identical synthetic fixture");
            File.WriteAllText(wrongPath, "identical synthetic fixture");

            using var directory = OutputDirectory.Pin(scratch.FullName, FileObjectIdentity.ReadDirectory(scratch.FullName));
            var template = new AgentAcceptanceFixture.R3Template(expectedPath, FileFingerprint.Read(expectedPath),
                "Default", "exact", "Bevel20", 20, 4, 6, 0, "source");
            using var wrong = directory.OpenForBackup(Path.GetFileName(wrongPath));
            using var approved = directory.OpenForBackup(Path.GetFileName(expectedPath));

            // Simulate an acquired file handle that does not identify the approved object,
            // even when the path resolves back to the correct file and the bytes agree.
            Assert.Equal(template.File.Sha256, wrong.State.Sha256);
            Assert.Throws<IOException>(() => AgentAcceptanceFixture.RequireR3Template(directory, template, wrong.State));
            Assert.Throws<IOException>(() => AgentAcceptanceFixture.RequireR3Template(directory, template,
                approved.State with { Length = approved.State.Length + 1 }));
            Assert.Throws<IOException>(() => AgentAcceptanceFixture.RequireR3Template(directory, template,
                approved.State with { Sha256 = "invalid" }));
            AgentAcceptanceFixture.RequireR3Template(directory, template, approved.State);
        }
        finally { scratch.Delete(recursive: true); }
    }
}
#endif
