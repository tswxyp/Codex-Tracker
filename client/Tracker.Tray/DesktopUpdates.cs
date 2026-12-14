using Microsoft.Win32;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using Velopack;
using Velopack.Sources;

namespace CodexTracker.Tray;

internal enum UpdateState { Idle, Checking, Downloading, Ready, Current, Failed }

internal sealed class DesktopUpdates(string directory) : IDisposable
{
    const string VersionUrl = "https://codex-tracker-updates.tswxyp.workers.dev/v1/latest";
    static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(30);
    static readonly TimeSpan FallbackInterval = TimeSpan.FromHours(6);
    readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 512 };
    // Cloudflare provides only a hint. GitHub and Velopack retain control of package selection and verification.
    readonly UpdateManager manager = new(new GithubSource(CommunityDialog.Repository, null, prerelease: false));
    readonly System.Windows.Forms.Timer timer = new() { Interval = 15_000 };
    readonly CancellationTokenSource lifetime = new();
    readonly string stateFile = Path.Combine(directory, "update-check.json");
    sealed record CheckState(DateTimeOffset CheckedAt = default, DateTimeOffset FallbackAt = default,
        string? Version = null, string? Notified = null);
    CheckState saved = new();
    VelopackAsset? pending;
    internal string? ReadyVersion => pending?.Version.ToNormalizedString();
    internal UpdateState State { get; private set; }
    internal bool Installed => manager.IsInstalled && !manager.IsPortable;
    internal event Action? Changed;

    internal void Start()
    {
        if (!Installed) return;
        try
        {
            if (File.Exists(stateFile) && new FileInfo(stateFile).Length <= 4096)
                saved = JsonSerializer.Deserialize<CheckState>(File.ReadAllText(stateFile)) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        timer.Tick += OnTimer;
        timer.Start();
    }

    void Save(CheckState state)
    {
        saved = state;
        try
        {
            File.WriteAllText(stateFile + ".tmp", JsonSerializer.Serialize(state));
            File.Move(stateFile + ".tmp", stateFile, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal bool ShouldNotify => ReadyVersion is {} version && saved.Notified != version;
    internal void MarkNotified() => Save(saved with { Notified = ReadyVersion });

    static bool Due(DateTimeOffset last, TimeSpan interval)
    {
        var elapsed = DateTimeOffset.UtcNow - last;
        return elapsed < TimeSpan.Zero || elapsed >= interval;
    }

    // The timer checks the local deadline only. A missed check runs once after wake or reconnection.
    async void OnTimer(object? sender, EventArgs e)
    {
        if (!Due(saved.CheckedAt, CheckInterval)) return;
        try { if (!NetworkInterface.GetIsNetworkAvailable()) return; }
        catch (NetworkInformationException) { return; }
        await Check(automatic: true);
    }

    static Version? ParseVersion(string? text) =>
        Version.TryParse(text, out var number) && number.Build >= 0 && number.Revision < 0 &&
        number.ToString() == text ? number : null;

    async Task<bool> NeedsDownloadCheck(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, VersionUrl);
        var latest = ParseVersion(saved.Version);
        if (latest != null) request.Headers.IfNoneMatch.Add(new($"\"v{latest}\""));
        try
        {
            using var response = await http.SendAsync(request, token);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
                var root = json.RootElement;
                latest = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("version", out var value) &&
                    value.ValueKind == JsonValueKind.String ? ParseVersion(value.GetString()) : null;
            }
            else if (response.StatusCode != HttpStatusCode.NotModified)
                throw new HttpRequestException("Version service unavailable.");
            if (latest == null) throw new JsonException("Invalid version marker.");
            Save(saved with { Version = latest.ToString(), CheckedAt = DateTimeOffset.UtcNow });
            // A 304 can still denote an update whose previous download failed.
            var local = manager.CurrentVersion!;
            return latest > new Version(local.Major, local.Minor, local.Patch);
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            bool fallback = Due(saved.FallbackAt, FallbackInterval);
            Save(saved with { CheckedAt = DateTimeOffset.UtcNow, FallbackAt = fallback ? DateTimeOffset.UtcNow : saved.FallbackAt });
            if (!fallback) throw;
            return true;
        }
    }

    internal async Task Check(bool automatic = false)
    {
        if (!Installed || State is UpdateState.Checking or UpdateState.Downloading or UpdateState.Ready) return;
        timer.Stop();
        var token = lifetime.Token;
        SetState(UpdateState.Checking);
        try
        {
            if (automatic && !await NeedsDownloadCheck(token))
            {
                if (!token.IsCancellationRequested) SetState(UpdateState.Current);
                return;
            }
            if (token.IsCancellationRequested) return;
            var update = await manager.CheckForUpdatesAsync();
            if (token.IsCancellationRequested) return;
            if (update == null)
            {
                SetState(UpdateState.Current);
                return;
            }
            SetState(UpdateState.Downloading);
            await manager.DownloadUpdatesAsync(update, cancelToken: token);
            if (token.IsCancellationRequested) return;
            pending = update.TargetFullRelease;
            SetState(UpdateState.Ready);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            SetState(UpdateState.Failed);
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        finally
        {
            if (!token.IsCancellationRequested && State != UpdateState.Ready)
            {
                timer.Start();
            }
        }
    }

    internal bool ScheduleRestart()
    {
        if (pending == null) return false;
        try
        {
            manager.WaitExitThenApplyUpdates(pending, silent: true, restart: true);
            return true;
        }
        catch (Exception)
        {
            // Keep the downloaded package for another attempt or the next launch.
            return false;
        }
    }

    void SetState(UpdateState state)
    {
        State = state;
        Changed?.Invoke();
    }

    internal const string LoginKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string LoginValue = "CodexTracker.Tray";
    internal static string LoginCommand => "\"" + Environment.ProcessPath + "\"";

    internal static void MigrateLogin(bool uninstall)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(LoginKey, writable: true);
            if (key?.GetValue(LoginValue) is not string existing) return;
            if (uninstall)
            {
                if (string.Equals(existing, LoginCommand, StringComparison.OrdinalIgnoreCase)) key.DeleteValue(LoginValue, false);
            }
            else if (string.Equals(Path.GetFileName(existing.Trim('"')), "CodexTracker.Tray.exe", StringComparison.OrdinalIgnoreCase))
            {
                key.SetValue(LoginValue, LoginCommand);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    public void Dispose()
    {
        timer.Dispose();
        lifetime.Cancel();
        http.Dispose();
        lifetime.Dispose();
    }
}
