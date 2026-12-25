using System.Net;
using ExitLink.Web.Pages;
using ExitLink.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class PanelUpdateTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
    private readonly Releases _releases = new();
    private const string Prefix = "https://github.com/owner/project/releases/";

    private PanelUpdates Create(string? repo = "owner/project")
    {
        File.WriteAllText(Path.Combine(_directory.FullName, "VERSION"), "v1.9.0\n");
        if (repo != null) File.WriteAllText(Path.Combine(_directory.FullName, "update-repo"), repo + "\n");
        return new PanelUpdates(_releases, NullLogger<PanelUpdates>.Instance, _directory.FullName);
    }

    [Theory]
    [InlineData("v1.9.0", "v1.10.0", true)]
    [InlineData("v1.10.0-beta.2", "v1.10.0", true)]
    [InlineData("v1.10.0", "v1.10.0", false)]
    [InlineData("v1.10.0", "v1.9.0", false)]
    [InlineData("v1.10.0-beta.1", "v1.9.1", false)]
    [InlineData("v2.0.0", "v3.0.0-beta.1", false)]
    [InlineData("dev", "v1.9.0", false)]
    [InlineData("v1.8.0", "v1.09.0", false)]
    [InlineData("v1.8.0", "v1.9.0/extra", false)]
    public void OnlyOffersHigherStableVersions(string current, string latest, bool available)
        => Assert.Equal(available, PanelUpdates.IsNewer(current, latest));

    [Fact]
    public async Task ChecksAtStartup_AndRejectsUnconfirmedTags()
    {
        var ct = TestContext.Current.CancellationToken;
        using var updates = Create();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        updates.Changed += () => { if (!updates.Check.Checking) finished.TrySetResult(); };
        await updates.StartAsync(ct);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await updates.StopAsync(ct);
        Assert.True(updates.Check.Available);
        Assert.Equal("v1.10.0", updates.Check.Latest);
        Assert.NotNull(updates.Check.CheckedAt);
        Assert.Equal(1, _releases.Calls);
        Assert.False(await updates.RequestInstallAsync("v1.11.0", ct));
        var page = new UpdatingModel(updates);
        Assert.Equal("/settings/update?rejected=1", Assert.IsType<RedirectResult>(await page.OnPostAsync(null, ct)).Url);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://external.invalid/repo")]
    [InlineData("owner/..")]
    [InlineData("owner/repo?x=y")]
    public async Task LocalOrInvalidSourcesNeverContactGitHub(string? repo)
    {
        using var updates = Create(repo);
        await updates.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Null(updates.Repository);
        Assert.Equal(0, _releases.Calls);
    }

    [Theory]
    [InlineData("https://example.org/owner/project/releases/tag/v9.0.0")]
    [InlineData("https://github.com/other/project/releases/tag/v9.0.0")]
    [InlineData(Prefix + "tag/v9.0.0-beta.1")]
    [InlineData(Prefix + "tag/v9.0.0?url=other")]
    [InlineData(null)]
    public async Task FailureInvalidatesOldOfferAndManualRetryRecovers(string? redirect)
    {
        var ct = TestContext.Current.CancellationToken;
        using var updates = Create();
        await updates.CheckAsync(ct);
        Assert.True(updates.Check.Available);
        _releases.Location = redirect;
        await updates.CheckAsync(ct);
        Assert.NotNull(updates.Check.Error);
        Assert.False(updates.Check.Available);
        _releases.Location = Prefix + "tag/v1.9.0";
        await updates.CheckAsync(ct);
        Assert.Null(updates.Check.Error);
        Assert.False(updates.Check.Available);
    }

    [Fact]
    public void ProgressSurvivesRestartAndInterruptedJobsExpire()
    {
        var status = Path.Combine(_directory.FullName, "status");
        File.WriteAllText(status, "running v1.10.0\n");
        Assert.Equal(("running", "v1.10.0"), PanelUpdates.ReadStatus(status));
        File.SetLastWriteTimeUtc(status, DateTime.UtcNow.AddHours(-1));
        Assert.Equal(("failed", "v1.10.0"), PanelUpdates.ReadStatus(status));
        File.WriteAllText(status, "success v1.10.0\n");
        Assert.Equal(("success", "v1.10.0"), PanelUpdates.ReadStatus(status));
    }

    private sealed class Releases : HttpMessageHandler, IHttpClientFactory
    {
        public string? Location { get; set; } = Prefix + "tag/v1.10.0";
        public int Calls { get; private set; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal(HttpMethod.Head, request.Method);
            Assert.Equal(Prefix + "latest", request.RequestUri?.OriginalString);
            if (Location is null) throw new HttpRequestException("Offline");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(Location) } });
        }
    }

    public void Dispose()
    {
        _releases.Dispose();
        _directory.Delete(recursive: true);
    }
}
