using System.Reflection;
using ExitLink.Web.Components.Layout;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class PanelVersionTests
{
    [Fact]
    public void Release_UsesFirstLineOfPackagedVersion()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "VERSION"), "v2.3.4-beta.1\n");
            Assert.Equal("v2.3.4-beta.1", MainLayout.ReadPanelVersion(directory.FullName));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void SourceBuild_PreservesPrereleaseAndShortensCommit()
    {
        var build = typeof(MainLayout).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!;
        var version = MainLayout.ReadPanelVersion(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()));
        Assert.StartsWith(version, build.InformationalVersion);
        Assert.Equal(build.InformationalVersion.Split('+')[0], version.Split('+')[0]);
        if (build.InformationalVersion.Contains('+'))
            Assert.Equal(7, version.Split('+')[1].Length);
    }
}
