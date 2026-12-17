using PulseReader.Settings;
using PulseReader.Setup;
using PulseReader.Tray;

namespace PulseReader.Updates;

// Own the entire check/download lifecycle. The application only supplies the
// tray surfaces and owns the final exit once the helper acknowledges handoff.
internal sealed class TrayUpdateController : IDisposable
{
    private readonly TrayMenuForm _trayMenu;
    private readonly NotifyIcon _trayIcon;
    private readonly TrayIconAnimator? _trayIconAnimator;
    private readonly CancellationToken _shutdown;
    private readonly Action<string, string, ToolTipIcon> _notify;
    private readonly Func<Task> _exit;
    private bool _automaticChecks;
    private bool _disposed;
    private readonly System.Windows.Forms.Timer _updateCheckTimer = new() { Interval = 5000 };
    private readonly UpdateClient _updateClient;
    private UpdateInstallation? _updateInstallation;
    private UpdateCheckStateStore? _updateStateStore;
    private UpdateCheckState _updateState = new();
    private UpdateOffer? _updateOffer;
    private UpdateMenuMode _updateMenuMode = UpdateMenuMode.Unsupported;
    private CancellationTokenSource? _updateCancellation;
    private Task<bool>? _updateTask;
    private bool _automaticUpdateInFlight;

    internal TrayUpdateController(UpdateClient client, TrayMenuForm menu, NotifyIcon icon,
        TrayIconAnimator? animator, CancellationToken shutdown, Action<string, string, ToolTipIcon> notify,
        Func<Task> exit, bool automaticChecks, string root, UpdateCheckStateStore? stateStore = null)
    {
        _updateClient = client;
        _trayMenu = menu;
        _trayIcon = icon;
        _trayIconAnimator = animator;
        _shutdown = shutdown;
        _notify = notify;
        _exit = exit;
        _automaticChecks = automaticChecks;
        _updateStateStore = stateStore;
        InitializeUpdates(root);
    }

    internal UpdateMenuMode Mode => _updateMenuMode;
    internal UpdateInstallation? Installation => _updateInstallation;
    internal UpdateOffer? Offer => _updateOffer;
    internal Task<bool>? Operation => _updateTask;
    internal bool TimerEnabled => _updateCheckTimer.Enabled;

    internal void SetAutomaticChecks(bool enabled)
    {
        _automaticChecks = enabled;
        if (enabled && _updateInstallation is not null && !_shutdown.IsCancellationRequested)
            _updateCheckTimer.Start();
        else
        {
            _updateCheckTimer.Stop();
            if (_automaticUpdateInFlight) _updateCancellation?.Cancel();
        }
    }

    internal Task DrainAsync()
    {
        _updateCheckTimer.Stop();
        return _updateTask ?? Task.CompletedTask;
    }

    private void InitializeUpdates(string root)
    {
        var version = typeof(Program).Assembly.GetName().Version ?? new Version(1, 0, 0);
        _trayMenu.UpdateRequested += OnUpdateRequested;
        _updateCheckTimer.Tick += OnUpdateCheckTimerTick;
        if (!UpdateInstallationDiscovery.TryRead(root, version,
                out _updateInstallation, out var reason))
        {
            System.Diagnostics.Trace.WriteLine(reason);
            SetUpdateMenuState(UpdateMenuMode.Unsupported);
            return;
        }
        _updateStateStore ??= new(Path.Combine(UpdateHandoff.OperationsRoot, "update-check.json"));
        _updateState = _updateStateStore.Load();
        SetUpdateMenuState(CachedUpdateVersion() is null ? UpdateMenuMode.Idle : UpdateMenuMode.Available);
        if (_automaticChecks) _updateCheckTimer.Start();
    }

    private Version? CachedUpdateVersion() =>
        UpdateVersionPolicy.TryParseStable(_updateState.AvailableVersion, false, out var version)
        && _updateInstallation is not null && version! > _updateInstallation.Version ? version : null;

    private void SetUpdateMenuState(UpdateMenuMode mode, int? progress = null)
    {
        if (_disposed) return;
        _updateMenuMode = mode;
        var available = _updateOffer?.Version ?? CachedUpdateVersion();
        _trayMenu.SetUpdateState(mode, available?.ToString(), progress);
        _trayIconAnimator?.SetUpdateAvailable(available is not null);
        var detail = mode switch
        {
            UpdateMenuMode.Available => "Update " + available,
            UpdateMenuMode.Checking => "Checking for updates",
            UpdateMenuMode.Downloading => progress is { } percent ? $"Downloading update {percent}%" : "Downloading update",
            UpdateMenuMode.Cancelling => "Cancelling update",
            UpdateMenuMode.Applying => "Applying update",
            _ => null
        };
        var tooltip = detail is null ? "Pulse Reader" : "Pulse Reader | " + detail;
        _trayIcon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;
    }

    private async void OnUpdateCheckTimerTick(object? sender, EventArgs e)
    {
        _updateCheckTimer.Interval = 60000;
        if (_shutdown.IsCancellationRequested || _disposed || !_automaticChecks
            || _updateInstallation is null || _updateTask is { IsCompleted: false }
            || !UpdateCheckStateStore.IsDue(_updateState, DateTimeOffset.UtcNow)) return;
        _updateTask = RunUpdateOperationAsync(manual: false, requestedVersion: null);
        await _updateTask;
    }

    private async void OnUpdateRequested(object? sender, EventArgs e)
    {
        if (_shutdown.IsCancellationRequested || _disposed || _updateInstallation is null) return;
        if (_updateMenuMode == UpdateMenuMode.Downloading)
        {
            SetUpdateMenuState(UpdateMenuMode.Cancelling);
            _updateCancellation?.Cancel();
            return;
        }
        if (_updateTask is { IsCompleted: false } || _updateMenuMode == UpdateMenuMode.Applying) return;
        if (UpdateCheckStateStore.IsDeferred(_updateState, DateTimeOffset.UtcNow))
        {
            _notify("Update check deferred", "GitHub has temporarily paused update checks. Please try again later.", ToolTipIcon.Warning);
            return;
        }
        var requested = _updateMenuMode == UpdateMenuMode.Available
            ? _updateOffer?.Version ?? CachedUpdateVersion() : null;
        _updateTask = RunUpdateOperationAsync(manual: true, requested);
        if (await _updateTask && !_shutdown.IsCancellationRequested && !_disposed) await _exit();
    }

    private async Task<bool> RunUpdateOperationAsync(bool manual, Version? requestedVersion)
    {
        if (_updateInstallation is null) return false;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown);
        _updateCancellation = cancellation;
        _automaticUpdateInFlight = !manual;
        string? operationDirectory = null;
        string? completionTooltip = null;
        var handedOff = false;
        try
        {
            SetUpdateMenuState(UpdateMenuMode.Checking);
            _updateState = _updateState with { LastAttempt = DateTimeOffset.UtcNow };
            _updateStateStore?.TrySave(_updateState);
            var check = await _updateClient.CheckAsync(_updateInstallation, cancellation.Token);
            if (_shutdown.IsCancellationRequested || _disposed) return false;
            if (check.RetryAfter is not null)
            {
                _updateState = _updateState with { RetryAfter = check.RetryAfter };
                _updateStateStore?.TrySave(_updateState);
                if (manual) _notify("Update check deferred", "GitHub has temporarily paused update checks. Please try again later.", ToolTipIcon.Warning);
                return false;
            }
            _updateOffer = check.Offer;
            _updateState = _updateState with
            {
                LastSuccess = DateTimeOffset.UtcNow, RetryAfter = null,
                AvailableVersion = _updateOffer?.Version.ToString()
            };
            _updateStateStore?.TrySave(_updateState);
            if (_updateOffer is null)
            {
                SetUpdateMenuState(UpdateMenuMode.Idle);
                if (manual) completionTooltip = check.NoRelease ? "Pulse Reader | No published release yet" : "Pulse Reader | Up to date";
                return false;
            }
            SetUpdateMenuState(UpdateMenuMode.Available);
            // A check never silently turns into installation; a changed version
            // gets a fresh Update action before the user accepts its package.
            if (!manual || requestedVersion != _updateOffer.Version) return false;
            var offer = _updateOffer;
            var receipt = new RegistryDistributionTermsReceiptStore().ReadAcceptedSha256();
            if (!string.Equals(receipt, offer.TermsSha256, StringComparison.OrdinalIgnoreCase))
            {
                using var terms = new DistributionTermsForm(offer.TermsText, isUpdate: true);
                if (terms.ShowDialog() != DialogResult.OK) return false;
            }
            cancellation.Token.ThrowIfCancellationRequested();
            operationDirectory = UpdateHandoff.CreateOperationDirectory();
            SetUpdateMenuState(UpdateMenuMode.Downloading);
            var progress = new Progress<SetupProgress>(value =>
            {
                if (_shutdown.IsCancellationRequested || _disposed || cancellation.IsCancellationRequested
                    || _updateMenuMode != UpdateMenuMode.Downloading) return;
                var percent = value.TotalBytes is > 0
                    ? (int?)Math.Clamp(value.BytesReceived * 100d / value.TotalBytes.Value, 0, 100) : null;
                SetUpdateMenuState(UpdateMenuMode.Downloading, percent);
            });
            var prepared = await _updateClient.PrepareAsync(_updateInstallation, offer,
                operationDirectory, progress, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            SetUpdateMenuState(UpdateMenuMode.Applying);
            handedOff = await new UpdateHandoff().StartAsync(prepared, offer.TermsSha256, cancellation.Token);
            if (!handedOff) throw new IOException("The update helper did not accept the update. Pulse Reader is still running.");
            return true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return false; }
        catch (Exception exception) when (exception is IOException or InvalidDataException
            or UnauthorizedAccessException or HttpRequestException or TimeoutException
            or InvalidOperationException or System.Text.Json.JsonException
            or System.ComponentModel.Win32Exception or System.Security.SecurityException)
        {
            System.Diagnostics.Trace.WriteLine(exception);
            if (exception is UpdateRateLimitException rateLimit)
            {
                _updateState = _updateState with { RetryAfter = rateLimit.RetryAfter };
                _updateStateStore?.TrySave(_updateState);
            }
            if (manual && !_shutdown.IsCancellationRequested && !_disposed)
                _notify("Update did not finish", exception.Message
                    + (operationDirectory is null ? "" : "\nUpdate details: " + operationDirectory), ToolTipIcon.Warning);
            return false;
        }
        finally
        {
            _updateCancellation = null;
            _automaticUpdateInFlight = false;
            if (!handedOff && !_shutdown.IsCancellationRequested && !_disposed)
            {
                SetUpdateMenuState(_updateOffer is not null || CachedUpdateVersion() is not null
                    ? UpdateMenuMode.Available : UpdateMenuMode.Idle);
                if (completionTooltip is not null) _trayIcon.Text = completionTooltip;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _trayMenu.UpdateRequested -= OnUpdateRequested;
        _updateCheckTimer.Tick -= OnUpdateCheckTimerTick;
        _updateCheckTimer.Dispose();
        _updateCancellation?.Cancel();
        _updateClient.Dispose();
    }
}
