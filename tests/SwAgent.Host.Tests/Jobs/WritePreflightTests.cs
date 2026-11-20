using SwAgent.Host.Jobs;
using SwAgent.Win32.Files;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class WritePreflightTests
{
    [Fact]
    public void Output_inventory_includes_existing_file_and_directory_identities()
    {
        var folder = Directory.CreateTempSubdirectory("SwAgentExportScope");
        try
        {
            var nested = folder.CreateSubdirectory("nested");
            var step = Path.Combine(nested.FullName, "existing.step");
            File.WriteAllText(step, "original contents");
            var token = TestContext.Current.CancellationToken;
            var inventory = WritePreflight.Inventory(folder.FullName, new HashSet<FileObjectIdentity>(), token);
            Assert.Collection(inventory, item =>
            {
                Assert.True(item.Directory);
                Assert.Equal(nested.FullName, item.Path, StringComparer.OrdinalIgnoreCase);
                Assert.Equal(FileObjectIdentity.ReadDirectory(nested.FullName), item.Identity);
            }, item =>
            {
                Assert.False(item.Directory);
                Assert.Equal(step, item.Path, StringComparer.OrdinalIgnoreCase);
                Assert.Equal(FileObjectIdentity.Read(step), item.Identity);
                Assert.Equal(new FileInfo(step).Length, item.Length);
            });
            Assert.NotEqual(FileObjectIdentity.ReadDirectory(folder.FullName), inventory[0].Identity);

            var protectedFiles = new HashSet<FileObjectIdentity> { FileObjectIdentity.Read(step) };
            var refusal = Assert.Throws<IOException>(() => WritePreflight.Inventory(folder.FullName, protectedFiles, token));
            Assert.Contains("physical alias", refusal.Message, StringComparison.Ordinal);
        }
        finally { folder.Delete(recursive: true); }
    }
}
