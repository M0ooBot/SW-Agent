using SwAgent.Core.Extensions;
using Xunit;

namespace SwAgent.Core.Tests.Extensions;

public sealed class WorkerFrameworkTests
{
    [Fact]
    public void SharedNamesComeFromTheWindowsWorkerRuntime()
    {
        Assert.True(WorkerLibraryFiles.IsShared("System.Text.Json"));
        Assert.True(WorkerLibraryFiles.IsShared("PresentationFramework"));
        Assert.True(WorkerLibraryFiles.IsShared("presentationframework"));
        Assert.True(WorkerLibraryFiles.IsShared("mscorlib"));
        Assert.False(WorkerLibraryFiles.IsShared("Microsoft.CodeAnalysis.CSharp"));
    }
}
