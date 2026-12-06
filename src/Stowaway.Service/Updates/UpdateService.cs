using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Stowaway.Service.Api;
using Stowaway.Service.Hosting;

namespace Stowaway.Service.Updates;

/// <summary>
/// Whether to check for updates. The installed service keeps it in <c>HKLM\Software\Stowaway\CheckForUpdates</c>,
/// where setup reads it (and shows it on its Updates page) and writes it; elsewhere in <c>updates.json</c> in the data directory.
/// </summary>
public sealed record UpdateSettings(bool Suggest = true);

/// <summary>A release on GitHub, as far as Stowaway needs it.</summary>
/// <param name="Notes">The release notes (Markdown, from the changelog), without the install line.</param>
/// <param name="MsiUrl">The installer, when the release has one (and its checksum file).</param>
public sealed record ReleaseInfo(string Version, string Name, string Notes, string Url, DateTimeOffset? PublishedAt, string? MsiUrl, long? MsiSize, string? ChecksumUrl);

public enum InstallState
{
    Idle,
    Downloading,
    Verifying,
    Installing,
    Failed,
}

public sealed record InstallProgress(InstallState State, int? Percent = null, string? Error = null, string? Version = null);

/// <summary>
/// Looks for a newer release on GitHub at start and once a day (only for the installed service, and only while the owner
/// wants update suggestions), and installs one on request: downloads the MSI into the protected data folder, checks it
/// against the release's SHA-256 file, and hands it to Windows Installer, which stops, replaces and restarts the service.
/// The check sends nothing but a plain request for the latest release.
/// </summary>
/// <param name="settingsKey">The HKLM key that holds the setting (the installed service), or null for a file.</param>
public sealed partial class UpdateService(AppPaths paths, TimeProvider time, ILogger<UpdateService> logger, bool installed, HttpMessageHandler? handler = null,
    string? settingsKey = null)
    : BackgroundService
{
    public const string Repository = "niogtres/stowaway";
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    private const string FileName = "updates.json";
    public const string SettingsKey = @"Software\Stowaway";
    private const string SettingsValue = "CheckForUpdates";
    private static readonly string DownloadPrefix = $"https://github.com/{Repository}/releases/download/";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly SemaphoreSlim _checking = new(1, 1);
    private readonly Lock _gate = new();
    private UpdateSettings? _settings;

    public string Current { get; init; } = SystemEndpoints.ProductVersion;

    public ReleaseInfo? Latest { get; private set; }

    public DateTimeOffset? CheckedAt { get; private set; }

    public string? Error { get; private set; }

    public InstallProgress Install { get; private set; } = new(InstallState.Idle);

    /// <summary>Installing replaces the service: only the installed Windows service can do it.</summary>
    public bool CanInstall => installed;

    /// <summary>The latest release, when it's newer than this build.</summary>
    public ReleaseInfo? Available => Latest is { } latest && IsNewer(latest.Version, Current) ? latest : null;

    public UpdateSettings Settings
    {
        get
        {
            lock (_gate)
            {
                return _settings ??= Load();
            }
        }
    }

    public void Save(UpdateSettings settings)
    {
        lock (_gate)
        {
            if (settingsKey is not null)
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(settingsKey);
                key.SetValue(SettingsValue, settings.Suggest ? "1" : "0", Microsoft.Win32.RegistryValueKind.String);
            }
            else
            {
                Directory.CreateDirectory(paths.Root);
                File.WriteAllText(Path.Combine(paths.Root, FileName), JsonSerializer.Serialize(settings, Json));
            }

            _settings = settings;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!installed)
        {
            return; // development and tests never call out on their own
        }

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), time, stoppingToken); // let the service settle after a start or an upgrade
            while (!stoppingToken.IsCancellationRequested)
            {
                if (Settings.Suggest)
                {
                    await CheckAsync(stoppingToken);
                }

                await Task.Delay(Interval, time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // stopping
        }
    }

    /// <summary>Asks GitHub for the latest release. Never throws for network trouble: <see cref="Error"/> says what went wrong.</summary>
    public async Task CheckAsync(CancellationToken ct)
    {
        await _checking.WaitAsync(ct);
        try
        {
            using var http = Client(TimeSpan.FromSeconds(30));
            using var response = await http.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest", ct);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                Latest = null; // no release yet
            }
            else
            {
                response.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                Latest = Parse(doc.RootElement);
            }

            Error = null;
            if (Available is { } available)
            {
                logger.LogInformation("Stowaway {Version} is available (this is {Current})", available.Version, Current);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            Error = "Couldn't reach GitHub to check for updates.";
            logger.LogInformation("Update check failed: {Message}", ex.Message);
        }
        finally
        {
            CheckedAt = time.GetUtcNow();
            _checking.Release();
        }
    }

    /// <summary>Starts downloading and installing the available release. Returns an error message instead when it can't.</summary>
    public string? StartInstall(string by)
    {
        if (!installed)
        {
            return "Stowaway isn't running as the installed service here; install the update yourself.";
        }

        if (Available is not { MsiUrl: { } msiUrl, ChecksumUrl: { } checksumUrl } release)
        {
            return "There's no update with an installer to install.";
        }

        lock (_gate)
        {
            if (Install.State is InstallState.Downloading or InstallState.Verifying or InstallState.Installing)
            {
                return null; // already on its way
            }

            Install = new InstallProgress(InstallState.Downloading, 0, Version: release.Version);
        }

        logger.LogWarning("Update to {Version} requested by {By}", release.Version, by);
        _ = Task.Run(() => InstallAsync(release, msiUrl, checksumUrl));
        return null;
    }

    private async Task InstallAsync(ReleaseInfo release, string msiUrl, string checksumUrl)
    {
        try
        {
            // The data folder is SYSTEM and Administrators only, so nobody else can swap the file after it's checked.
            var folder = Path.Combine(paths.Root, "updates");
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }

            Directory.CreateDirectory(folder);
            var msi = Path.Combine(folder, $"Stowaway-{release.Version}-x64.msi");

            using var http = Client(TimeSpan.FromMinutes(30));
            var checksum = ParseChecksum(await http.GetStringAsync(checksumUrl)) ?? throw new InvalidOperationException("The release's checksum file couldn't be read.");

            using (var response = await http.GetAsync(msiUrl, HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength ?? release.MsiSize;
                await using var source = await response.Content.ReadAsStreamAsync();
                await using var target = File.Create(msi);
                var buffer = new byte[81920];
                long done = 0;
                int read;
                while ((read = await source.ReadAsync(buffer)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read));
                    done += read;
                    if (total > 0)
                    {
                        Install = Install with { Percent = (int)(done * 100 / total.Value) };
                    }
                }
            }

            Install = Install with { State = InstallState.Verifying, Percent = null };
            await using (var file = File.OpenRead(msi))
            {
                var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file));
                if (!string.Equals(hash, checksum, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("The downloaded installer doesn't match the release's checksum, so it wasn't installed.");
                }
            }

            Install = Install with { State = InstallState.Installing };
            var log = Path.Combine(paths.Logs, $"update-{release.Version}.log");
            logger.LogWarning("Installing Stowaway {Version}; the service restarts when Windows Installer is done (log: {Log})", release.Version, log);

            // Windows Installer stops this service, replaces it and starts the new one; msiexec outlives this process.
            Process.Start(new ProcessStartInfo("msiexec.exe", ["/i", msi, "/qn", "/norestart", "/l*v", log])
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            })?.Dispose();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Installing update {Version} failed", release.Version);
            Install = new InstallProgress(InstallState.Failed, Error: ex is InvalidOperationException ? ex.Message : $"The update couldn't be downloaded: {ex.Message}", Version: release.Version);
        }
    }

    private HttpClient Client(TimeSpan timeout)
    {
        var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = timeout;
        // GitHub requires a user agent; a generic one, nothing about this computer.
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Stowaway", "update-check"));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return http;
    }

    private UpdateSettings Load()
    {
        try
        {
            if (settingsKey is not null)
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(settingsKey);
                return new UpdateSettings(Suggest: key?.GetValue(SettingsValue) as string != "0"); // on unless turned off
            }

            var path = Path.Combine(paths.Root, FileName);
            return File.Exists(path) ? JsonSerializer.Deserialize<UpdateSettings>(File.ReadAllText(path), Json) ?? new UpdateSettings() : new UpdateSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new UpdateSettings();
        }
    }

    /// <summary>Reads GitHub's release JSON. Installer links are taken only from this repository's release downloads.</summary>
    internal static ReleaseInfo? Parse(JsonElement release)
    {
        if (Str(release, "tag_name") is not { } tag || !TryVersion(tag, out _))
        {
            return null;
        }

        var version = tag.TrimStart('v', 'V');
        string? msiUrl = null, checksumUrl = null;
        long? msiSize = null;
        if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = Str(asset, "name");
                var url = Str(asset, "browser_download_url");
                if (url is null || !url.StartsWith(DownloadPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                if (name == $"Stowaway-{version}-x64.msi")
                {
                    msiUrl = url;
                    msiSize = asset.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Number ? size.GetInt64() : null;
                }
                else if (name == $"Stowaway-{version}-x64.msi.sha256")
                {
                    checksumUrl = url;
                }
            }
        }

        var htmlUrl = Str(release, "html_url");
        return new ReleaseInfo(
            version,
            Str(release, "name") ?? $"Stowaway {tag}",
            Notes(Str(release, "body") ?? string.Empty),
            htmlUrl is not null && htmlUrl.StartsWith($"https://github.com/{Repository}/", StringComparison.Ordinal) ? htmlUrl : $"https://github.com/{Repository}/releases",
            release.TryGetProperty("published_at", out var published) && published.ValueKind == JsonValueKind.String && published.TryGetDateTimeOffset(out var at) ? at : null,
            msiUrl is not null && checksumUrl is not null ? msiUrl : null,
            msiSize,
            msiUrl is not null ? checksumUrl : null);
    }

    /// <summary>The changelog part of the release notes: without the install line the release workflow adds, and not endless.</summary>
    internal static string Notes(string body)
    {
        var text = InstallLine().Replace(body.Replace("\r\n", "\n"), string.Empty).Trim();
        const int max = 6000;
        if (text.Length <= max)
        {
            return text;
        }

        var cut = text.LastIndexOf('\n', max);
        return text[..(cut > 0 ? cut : max)] + "\n\n…";
    }

    /// <summary>The hash from a <c>sha256sum</c>-style line (<c>&lt;hex&gt;  file</c>).</summary>
    internal static string? ParseChecksum(string text)
    {
        var first = text.Trim().Split([' ', '\t', '\n', '\r'], 2)[0];
        return first.Length == 64 && first.All(char.IsAsciiHexDigit) ? first.ToLowerInvariant() : null;
    }

    /// <summary>Whether <paramref name="candidate"/> is a later X.Y.Z than <paramref name="current"/> (build metadata ignored).</summary>
    internal static bool IsNewer(string candidate, string current) =>
        TryVersion(candidate, out var a) && TryVersion(current, out var b) && a > b;

    private static bool TryVersion(string text, out Version version)
    {
        var core = text.Trim().TrimStart('v', 'V').Split('+')[0];
        if (core.Contains('-'))
        {
            version = new Version();
            return false; // pre-releases aren't suggested
        }

        return Version.TryParse(core, out version!) && version.Build >= 0;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    [GeneratedRegex(@"\n*^Install: download .*$", RegexOptions.Multiline)]
    private static partial Regex InstallLine();
}
