using ExitLink.Application.Abstractions;
using ExitLink.Infrastructure.Xray;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class XrayVersionProbeTests
{
    [Theory]
    [InlineData("Xray 26.11.9 (Xray, Penetrates Everything.) 676eaf6 (go1.27.3 windows/amd64)", "26.11.9")]
    [InlineData("Xray 26.5.9 (Xray, Penetrates Everything.) 1bdb488 (go1.26.3 linux/amd64)", "26.5.9")]
    [InlineData("xray v1.8.24 (Xray, Penetrates Everything.)", "1.8.24")]
    public void Parse_ReadsVersionFromFirstLine(string line, string expected)
        => Assert.Equal(Version.Parse(expected), XrayVersionProbe.Parse(line));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("A unified platform for anti-censorship.")]
    public void Parse_ReturnsNullForUnknownOutput(string? line)
        => Assert.Null(XrayVersionProbe.Parse(line));

    [Fact]
    public void IsAtLeast_ComparesParsedVersion()
    {
        var minimum = new Version(26, 7, 11);
        Assert.False(new XrayVersionInfo(new Version(26, 5, 9), null, null).IsAtLeast(minimum));
        Assert.True(new XrayVersionInfo(new Version(26, 11, 9), null, null).IsAtLeast(minimum));
        Assert.False(new XrayVersionInfo(null, null, "missing").IsAtLeast(minimum));
    }
}
