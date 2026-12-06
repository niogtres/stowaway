using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Stowaway.Service.Hosting;
using Stowaway.Service.Updates;

namespace Stowaway.Tests;

/// <summary>The update check and install, against a made-up GitHub: nothing here goes over the network.</summary>
public sealed class UpdateTests : IDisposable
{
    private const string Download = "https://github.com/niogtres/stowaway/releases/download/v0.14.0/";
    private readonly string _root = Directory.CreateTempSubdirectory("Stowaway.Updates.").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Release(string tag = "v0.14.0", string? msiUrl = null) => JsonSerializer.Serialize(new
    {
        tag_name = tag,
        name = $"Stowaway {tag}",
        html_url = $"https://github.com/niogtres/stowaway/releases/tag/{tag}",
        published_at = "2026-12-06T10:00:00Z",
        body = "### Added\r\n\r\n- Update checks.\r\n\r\nInstall: download `Stowaway-0.14.0-x64.msi` below. Checksum in the `.sha256` file.",
        assets = new object[]
        {
            new { name = "Stowaway-0.14.0-x64.msi", browser_download_url = msiUrl ?? Download + "Stowaway-0.14.0-x64.msi", size = 4 },
            new { name = "Stowaway-0.14.0-x64.msi.sha256", browser_download_url = Download + "Stowaway-0.14.0-x64.msi.sha256", size = 91 },
        },
    });

    private UpdateService Service(FakeGitHub github, bool installed = false, string current = "0.13.0")
    {
        var paths = AppPaths.Resolve(new ServiceOptions { DataDirectory = _root }, _root);
        paths.EnsureCreated(restrictAccess: false);
        return new UpdateService(paths, TimeProvider.System, NullLogger<UpdateService>.Instance, installed, github) { Current = current };
    }

    [Theory]
    [InlineData("0.14.0", "0.13.0", true)]
    [InlineData("v1.0.0", "0.13.2", true)]
    [InlineData("0.13.0", "0.13.1", false)] // an internal build after the release
    [InlineData("0.13.0", "0.13.0+abc123", false)]
    [InlineData("0.14.0-beta.1", "0.13.0", false)] // pre-releases aren't suggested
    [InlineData("nonsense", "0.13.0", false)]
    public void Compares_versions(string candidate, string current, bool newer) => Assert.Equal(newer, UpdateService.IsNewer(candidate, current));

    [Fact]
    public void Reads_a_release_and_drops_the_install_line()
    {
        using var doc = JsonDocument.Parse(Release());
        var release = UpdateService.Parse(doc.RootElement)!;
        Assert.Equal("0.14.0", release.Version);
        Assert.Equal("### Added\n\n- Update checks.", release.Notes);
        Assert.Equal(Download + "Stowaway-0.14.0-x64.msi", release.MsiUrl);
        Assert.Equal(Download + "Stowaway-0.14.0-x64.msi.sha256", release.ChecksumUrl);
    }

    [Fact]
    public void Installers_come_only_from_this_repository()
    {
        using var doc = JsonDocument.Parse(Release(msiUrl: "https://example.com/Stowaway-0.14.0-x64.msi"));
        var release = UpdateService.Parse(doc.RootElement)!;
        Assert.Null(release.MsiUrl); // still suggested, but not installable from here
        Assert.Null(release.ChecksumUrl);
    }

    [Fact]
    public void Reads_sha256sum_lines()
    {
        var hash = new string('a', 64);
        Assert.Equal(hash, UpdateService.ParseChecksum($"{hash.ToUpperInvariant()}  Stowaway-0.14.0-x64.msi\n"));
        Assert.Null(UpdateService.ParseChecksum("not a hash"));
    }

    [Fact]
    public async Task A_newer_release_is_available_an_older_one_is_not()
    {
        var github = new FakeGitHub { Latest = Release() };
        var service = Service(github);
        await service.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Equal("0.14.0", service.Available?.Version);
        Assert.NotNull(service.CheckedAt);
        Assert.Null(service.Error);

        var current = Service(github, current: "0.14.0");
        await current.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Null(current.Available);
    }

    [Fact]
    public async Task Network_trouble_is_reported_not_thrown()
    {
        var service = Service(new FakeGitHub { Fail = true });
        await service.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Null(service.Available);
        Assert.Equal("Couldn't reach GitHub to check for updates.", service.Error);
    }

    [Fact]
    public void Suggestions_are_on_by_default_and_the_choice_is_kept()
    {
        Assert.True(Service(new FakeGitHub()).Settings.Suggest);
        Service(new FakeGitHub()).Save(new UpdateSettings(Suggest: false));
        Assert.False(Service(new FakeGitHub()).Settings.Suggest);
    }

    [Fact]
    public async Task Outside_the_installed_service_nothing_is_checked_or_installed()
    {
        var github = new FakeGitHub { Latest = Release() };
        var service = Service(github, installed: false);
        await service.StartAsync(TestContext.Current.CancellationToken);
        await service.StopAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, github.Requests); // development and tests never call out on their own

        await service.CheckAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(service.StartInstall("test"));
        Assert.Equal(InstallState.Idle, service.Install.State);
    }

    [Fact]
    public async Task A_download_that_does_not_match_the_checksum_is_not_installed()
    {
        var github = new FakeGitHub { Latest = Release(), Msi = "fake"u8.ToArray(), Checksum = new string('0', 64) + "  Stowaway-0.14.0-x64.msi" };
        var service = Service(github, installed: true);
        await service.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Null(service.StartInstall("test"));

        for (var i = 0; i < 100 && service.Install.State is not InstallState.Failed and not InstallState.Installing; i++)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        Assert.Equal(InstallState.Failed, service.Install.State);
        Assert.Contains("doesn't match the release's checksum", service.Install.Error);
    }

    private sealed class FakeGitHub : HttpMessageHandler
    {
        public string? Latest { get; init; }
        public bool Fail { get; init; }
        public byte[] Msi { get; init; } = [];
        public string Checksum { get; init; } = string.Empty;
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (Fail)
            {
                throw new HttpRequestException("offline");
            }

            var url = request.RequestUri!.ToString();
            Assert.Equal("Stowaway/update-check", request.Headers.UserAgent.ToString());
            HttpContent? content = url switch
            {
                "https://api.github.com/repos/niogtres/stowaway/releases/latest" when Latest is not null => new StringContent(Latest, Encoding.UTF8, "application/json"),
                _ when url.EndsWith(".msi", StringComparison.Ordinal) => new ByteArrayContent(Msi),
                _ when url.EndsWith(".sha256", StringComparison.Ordinal) => new StringContent(Checksum),
                _ => null,
            };
            return Task.FromResult(content is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
