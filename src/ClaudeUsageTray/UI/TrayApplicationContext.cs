using System.Diagnostics;
using System.Runtime.InteropServices;
using ClaudeUsageTray.App;
using ClaudeUsageTray.Models;
using ClaudeUsageTray.Services;
using ClaudeUsageTray.Utilities;
using Microsoft.Win32;

namespace ClaudeUsageTray.UI;

/// <summary>Composition root and tray UI. Talks to UsageService only; never touches HttpClient directly.</summary>
internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly bool _mock;
    private readonly ConfigStore _configStore = new();
    private readonly CredentialStore _credentialStore = new();
    private readonly StartupManager _startup = new();
    private readonly AppShortcuts _shortcuts = new();
    private readonly ClaudeUsageClient? _client;
    private readonly ClaudeCodeOAuthClient? _oauthClient;
    private readonly UsageService _service;
    private readonly NotificationPolicy _notifications = new();
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu = new();
    private readonly ToolStripMenuItem _usageItem = new() { Enabled = false };
    private readonly ToolStripMenuItem _weeklyItem = new() { Enabled = false, Visible = false };
    private readonly ToolStripMenuItem _statusItem = new() { Enabled = false, Visible = false };

    // polling follows local Claude Code activity; the watchers only nudge UsageService, they never fetch themselves
    private readonly PollingSchedule _schedule;
    private DebouncedFileWatcher? _activityWatcher;
    private DebouncedFileWatcher? _credentialsWatcher;

    // optional, display-only estimate between real polls (Settings > General); never feeds the icon or notifications
    private readonly TranscriptUsageLog _transcripts = new(Path.Combine(ClaudeDir, "projects"));
    private readonly object _estimateLock = new();
    private EstimateBaseline? _estimateBaseline;
    private int? _estimatePercent;

    private readonly UpdateChecker _updates = new();
    private readonly ToolStripMenuItem _updateItem = new() { Visible = false };
    private readonly DateTime _startedUtc = DateTime.UtcNow;
    private UpdateInfo? _update;
    private bool _updateCheckRunning;
    private readonly UsageForm _popup = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };

    // desktop overlay: created only while enabled; every call into it goes through Guard() so a fault never reaches the tray app
    private OverlayForm? _overlay;
    private readonly ToolStripMenuItem _overlayShowItem = new("Show overlay") { CheckOnClick = false };
    private readonly ToolStripMenuItem _overlayCompactItem = new("Compact size") { CheckOnClick = false };
    private readonly ToolStripMenuItem _overlayFullItem = new("Full size") { CheckOnClick = false };
    private readonly ToolStripMenuItem _overlayLockItem = new("Lock position (click-through)") { CheckOnClick = false };
    private readonly ToolStripMenuItem _overlayResetItem = new("Reset position");

    // Claude Code OAuth mode: when the login has expired, run "claude auth status" hidden. Claude Code renews its own
    // token on the way (no window, no prompt) and the credentials watcher picks up the new one. "claude auth login
    // --claudeai" in a PowerShell window is used only for the manual "Sign in..." menu item, in case the refresh token
    // itself is gone and a real login is needed.
    private readonly ClaudeCodeLauncher _claudeCodeAutoLauncher = new(arguments: "auth status", hidden: true);
    private ClaudeCodeLauncher? _claudeCodeSignInLauncher;
    private ClaudeCodeLauncher? _hiddenSignIn; // the windowless sign-in while the user finishes it in the browser
    private readonly System.Windows.Forms.Timer _signInWatchTimer = new() { Interval = 2000 };
    private readonly ToolStripMenuItem _signInItem = new("Sign in to Claude Code...") { Visible = false };
    private readonly System.Windows.Forms.Timer _launchRecheckTimer = new() { Interval = (int)AppConstants.ClaudeCodeLaunchRecheckDelay.TotalMilliseconds };
    private DateTimeOffset? _claudeCodeLastRenewal;
    private bool _claudeCodeSignInHintShown;
    private bool _lastBalloonOpensSignIn;
    private (bool HasLogin, DateTimeOffset? ExpiresAt) _signInBaseline; // the login as it was when "Sign in" was clicked
    private DateTimeOffset? _loginExpiresAt; // Claude Code's refreshTokenExpiresAt, re-read after every check
    private bool _loginExpiryWarned;
    private readonly AwayAlertHold _awayAlerts = new();

    private AppConfig _config;
    private string? _sessionKey;
    private UsageState _state = UsageState.Initial;
    private TrayIconHandle? _iconHandle;
    private string _iconKey = string.Empty;
    private Form? _openDialog;
    private bool _cleanedUp;

    public TrayApplicationContext(bool mock)
    {
        _mock = mock;
        _config = _configStore.Load();
        _sessionKey = mock ? null : _credentialStore.Load();

        IUsageProvider provider;
        if (mock)
        {
            provider = new MockUsageProvider();
        }
        else
        {
            _client = new ClaudeUsageClient(() => _sessionKey, () => _config.OrganizationId);
            _oauthClient = new ClaudeCodeOAuthClient();
            provider = new RoutingUsageProvider(() => _config.AuthMode, _client, _oauthClient);
        }

        _schedule = new PollingSchedule(() => _config.PollingMode);
        _service = new UsageService(provider, () => _schedule.Interval(DateTimeOffset.UtcNow));
        _service.StateChanged += OnStateChanged;
        _service.RefreshingChanged += OnRefreshingChanged;

        if (mock) _menu.Items.Add(new ToolStripMenuItem("Mock data") { Enabled = false });
        _menu.Items.AddRange([_usageItem, _weeklyItem, _statusItem]);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Refresh now", null, (_, _) => _service.RequestRefresh());

        var overlayMenu = new ToolStripMenuItem("Overlay");
        overlayMenu.DropDownItems.AddRange([_overlayShowItem, new ToolStripSeparator(), _overlayCompactItem, _overlayFullItem,
            new ToolStripSeparator(), _overlayLockItem, _overlayResetItem]);
        _menu.Items.Add(overlayMenu);
        _overlayShowItem.Click += (_, _) => UpdateOverlayConfig(c => c.OverlayEnabled = !c.OverlayEnabled);
        _overlayCompactItem.Click += (_, _) => UpdateOverlayConfig(c => c.OverlayCompact = true);
        _overlayFullItem.Click += (_, _) => UpdateOverlayConfig(c => c.OverlayCompact = false);
        _overlayLockItem.Click += (_, _) => UpdateOverlayConfig(c => c.OverlayLocked = !c.OverlayLocked);
        _overlayResetItem.Click += (_, _) => UpdateOverlayConfig(c => { c.OverlayX = null; c.OverlayY = null; }, replace: true);
        SyncOverlayMenu();

        _signInItem.Click += (_, _) => SignInToClaudeCode();
        _menu.Items.Add(_signInItem);
        SyncSignInMenuItem();

        _updateItem.Click += (_, _) => { if (_update is { } u) OpenUrl(u.ReleasePage.AbsoluteUri); };
        _menu.Items.Add(_updateItem);
        _menu.Items.Add("Open Claude", null, (_, _) => OpenClaude());
        _menu.Items.Add("Settings...", null, (_, _) => ShowSettings());
        _menu.Items.Add("Copy diagnostics", null, (_, _) => CopyDiagnostics());
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Exit", null, (_, _) => ExitApp());

        _launchRecheckTimer.Tick += (_, _) => { _launchRecheckTimer.Stop(); _service.RequestRefresh(); };
        _signInWatchTimer.Tick += (_, _) => Guard("sign-in watch", OnSignInWatchTick);

        _popup.RefreshClicked += (_, _) => _service.RequestRefresh();
        _popup.SettingsClicked += (_, _) => ShowSettings();
        _popup.OpenClaudeClicked += (_, _) => OpenClaude();
        _popup.ExitClicked += (_, _) => ExitApp();
        _popup.SignInClicked += (_, _) => { _popup.Hide(); SignInToClaudeCode(); };

        _notifyIcon = new NotifyIcon { ContextMenuStrip = _menu, Visible = true };
        // the clicked balloon is always the last one shown, so ShowBalloon's flag says whether it was a sign-in hint
        _notifyIcon.BalloonTipClicked += (_, _) => { if (_lastBalloonOpensSignIn) SignInToClaudeCode(); };
        _notifyIcon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) TogglePopup(); };

        _timer.Tick += (_, _) => { _service.Tick(); RefreshUi(); MaybeCheckForUpdates(); ReleaseAwayAlerts(); };
        _timer.Start();

        StartWatchers();

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.TimeChanged += OnTimeChanged;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        RefreshUi();
        _service.Start();
        ApplyOverlayState(replace: true);

        var needsSetup = _config.AuthMode == AuthMode.ClaudeCodeOAuth ? !_config.DisclaimerAccepted : _sessionKey is null;
        var offerShortcuts = !mock && !_config.ShortcutsOffered && !_shortcuts.Exist;
        if (!mock && (needsSetup || offerShortcuts))
        {
            // first run: open setup, then offer shortcuts, once the message loop is running
            var first = new System.Windows.Forms.Timer { Interval = 300 };
            first.Tick += (_, _) =>
            {
                first.Stop();
                first.Dispose();
                if (needsSetup) ShowSetup();
                if (offerShortcuts) OfferShortcuts();
            };
            first.Start();
        }
    }

    private void OnStateChanged(UsageState state)
    {
        _state = state;
        Notify(state);
        OnRealReading(state);
        _loginExpiresAt = !_mock && _config.AuthMode == AuthMode.ClaudeCodeOAuth ? _oauthClient?.LoginExpiresAt() : null;
        RefreshUi();
        MaybeAutoLaunchClaudeCode(state);
        MaybeWarnLoginExpiry();
    }

    /// <summary>Once per login: a balloon a couple of days before Claude Code's login runs out, so the tray never goes dark.</summary>
    private void MaybeWarnLoginExpiry()
    {
        var remaining = _loginExpiresAt - DateTimeOffset.UtcNow;
        if (!UsageText.LoginExpiresSoon(remaining))
        {
            _loginExpiryWarned = false; // a new login moved the date out: warn again next time
            return;
        }
        if (_loginExpiryWarned) return;
        _loginExpiryWarned = true;
        ShowSignInBalloon("Claude Code login expires soon", UsageText.LoginExpiryWarning(remaining!.Value) + " Click here to sign in.");
    }

    /// <summary>A balloon that opens the sign-in when clicked (see BalloonTipClicked).</summary>
    private void ShowSignInBalloon(string title, string text) => ShowBalloon(10_000, title, text, ToolTipIcon.Warning, opensSignIn: true);

    /// <summary>Every balloon goes through here, so a click is never mistaken for one on an older sign-in hint.</summary>
    private void ShowBalloon(int timeout, string title, string text, ToolTipIcon icon, bool opensSignIn = false)
    {
        _lastBalloonOpensSignIn = opensSignIn;
        _notifyIcon.ShowBalloonTip(timeout, title, text, icon);
    }

    /// <summary>
    /// When Claude Code's login has expired, renews it silently in the background (at most every few minutes, never two
    /// at once). Only if that does not help is the user told, once per failure episode, to sign in from the tray menu.
    /// </summary>
    private void MaybeAutoLaunchClaudeCode(UsageState state)
    {
        if (state.Error == UsageErrorKind.None)
        {
            _claudeCodeLastRenewal = null;
            _claudeCodeSignInHintShown = false;
            return;
        }
        // signed out: no background renewal can help, so say so at once (once per episode) and let the user sign in
        if (state.Error == UsageErrorKind.SignedOut)
        {
            if (!_claudeCodeSignInHintShown)
            {
                _claudeCodeSignInHintShown = true;
                ShowSignInBalloon("Signed out of Claude Code", UsageText.LongError(UsageErrorKind.SignedOut) + " Click here to sign in.");
            }
            return;
        }
        var now = DateTimeOffset.UtcNow;
        if (!ClaudeCodeRecoveryPolicy.ShouldAutoLaunch(_config.AuthMode, state.Error, _config.AutoLaunchClaudeCode,
                _claudeCodeLastRenewal, now, _claudeCodeAutoLauncher.IsRunning))
        {
            // a renewal already ran for this failure and the login is still not back: a real sign-in is needed
            if (_claudeCodeLastRenewal is not null && !_claudeCodeAutoLauncher.IsRunning && !_claudeCodeSignInHintShown &&
                state.Error == UsageErrorKind.CredentialUnavailable)
            {
                _claudeCodeSignInHintShown = true;
                ShowSignInBalloon("Claude Code sign-in needed",
                    "Claude Code's login could not be renewed automatically. Click here (or Sign in in the popup) to sign in.");
            }
            return;
        }

        _claudeCodeLastRenewal = now;
        if (!_claudeCodeAutoLauncher.IsAvailable)
        {
            // nothing to run; the credentials watcher refreshes as soon as Claude Code or the Claude app renews the login
            Logger.Info("Claude Code login expired and the claude CLI is not installed; waiting for it to be renewed.");
            return;
        }
        var (started, error) = _claudeCodeAutoLauncher.Launch();
        if (started)
        {
            Logger.Info("Claude Code login expired; renewing it in the background ('claude auth status', no window).");
            _launchRecheckTimer.Stop();
            _launchRecheckTimer.Start(); // give the CLI a few seconds to renew the token, then try again sooner than backoff would
        }
        else
        {
            Logger.Warn($"Could not run Claude Code to renew its login: {error}"); // avoid spamming a balloon on every retry
        }
    }

    /// <summary>
    /// "Sign in": runs "claude auth login --claudeai" with no window, so the user only sees the browser sign-in page.
    /// Clicking again while it waits, or the CLI ending (or timing out) without a login, opens the visible window instead.
    /// </summary>
    private void SignInToClaudeCode()
    {
        if (_hiddenSignIn is not null)
        {
            Logger.Info("Sign in clicked again while the browser sign-in was pending; opening the sign-in window.");
            StopHiddenSignIn();
            OpenSignInWindow();
            return;
        }
        var launcher = ClaudeCodeLauncher.ForHiddenSignIn();
        var (started, _) = launcher.Launch();
        if (!started)
        {
            launcher.Dispose();
            OpenSignInWindow(); // says why (e.g. claude not installed) or works where the hidden run could not start
            return;
        }
        _hiddenSignIn = launcher;
        _signInBaseline = LoginNow();
        Logger.Info("Started \"claude auth login --claudeai\" with no window; waiting for the user to finish in the browser.");
        _signInWatchTimer.Start();
        RefreshUi();
    }

    private void OnSignInWatchTick()
    {
        if (_hiddenSignIn is null)
        {
            _signInWatchTimer.Stop();
            return;
        }
        // done as soon as a new login is in the file (the CLI may take a moment to exit: let it, never kill it mid-write)
        var login = LoginNow();
        var signedIn = login.HasLogin && login != _signInBaseline;
        if (!signedIn && _hiddenSignIn.IsRunning) return; // IsRunning also stops it once SignInTimeout has passed

        if (signedIn)
        {
            _signInWatchTimer.Stop();
            _hiddenSignIn.Dispose(); // stops tracking only; the CLI finishes on its own
            _hiddenSignIn = null;
            Logger.Info("Claude Code sign-in finished.");
            _service.RequestRefresh(); // in case the file watcher missed the write
            ShowBalloon(5000, "Signed in", "Claude Code is signed in again. Usage will show in a moment.", ToolTipIcon.Info);
        }
        else
        {
            StopHiddenSignIn();
            Logger.Info("The browser sign-in ended without a new login; opening the sign-in window instead.");
            OpenSignInWindow();
        }
        RefreshUi();
    }

    private (bool HasLogin, DateTimeOffset? ExpiresAt) LoginNow() =>
        (_oauthClient?.HasLogin() == true, _oauthClient?.LoginExpiresAt());

    private void StopHiddenSignIn()
    {
        _signInWatchTimer.Stop();
        _hiddenSignIn?.Stop();
        _hiddenSignIn?.Dispose();
        _hiddenSignIn = null;
    }

    /// <summary>Fallback: a PowerShell window running "claude auth login --claudeai", where the user can answer any prompt.</summary>
    private void OpenSignInWindow()
    {
        if (_claudeCodeSignInLauncher?.IsRunning == true)
        {
            MessageBox.Show("The Claude Code sign-in window is already open.", "Claude Usage", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _claudeCodeSignInLauncher?.Dispose();
        _claudeCodeSignInLauncher = ClaudeCodeLauncher.ForSignIn();
        var (started, error) = _claudeCodeSignInLauncher.Launch();
        if (started)
        {
            Logger.Info("Opened a PowerShell window running \"claude auth login --claudeai\" for the user to sign in.");
            _launchRecheckTimer.Stop();
            _launchRecheckTimer.Start();
        }
        else
        {
            MessageBox.Show(error, "Claude Usage", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void SyncSignInMenuItem() => _signInItem.Visible = !_mock && _config.AuthMode == AuthMode.ClaudeCodeOAuth;

    private void OnRefreshingChanged(bool refreshing) => RefreshUi();

    /// <summary>Always evaluates (so baselines stay current) but only shows a toast when the user wants them.</summary>
    private void Notify(UsageState state)
    {
        var alerts = NotificationFilter.Apply(_notifications.Evaluate(state), _config, DateTime.Now);
        if (alerts.Count == 0) return;

        // a balloon nobody sees is lost: keep it until the user is back (see ReleaseAwayAlerts)
        if (IdleTime() >= AwayAlertHold.AwayAfter)
        {
            _awayAlerts.Hold(alerts);
            return;
        }
        ShowToast(alerts);
    }

    /// <summary>Called every second: once there is input again, shows what was held while the user was away.</summary>
    private void ReleaseAwayAlerts()
    {
        if (_awayAlerts.Count == 0 || IdleTime() >= TimeSpan.FromSeconds(30)) return;
        var held = NotificationFilter.Apply(_awayAlerts.Release(), _config, DateTime.Now); // settings or quiet hours may have changed
        if (held.Count > 0) ShowToast(held);
    }

    private void ShowToast(IReadOnlyList<UsageNotification> alerts)
    {
        var toast = UsageText.Toast(alerts, DateTimeOffset.UtcNow);
        ShowBalloon(10_000, toast.Title, toast.Text, toast.Warn ? ToolTipIcon.Warning : ToolTipIcon.Info);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    /// <summary>Time since the last keyboard or mouse input; zero if Windows cannot say (never hold alerts by mistake).</summary>
    private static TimeSpan IdleTime()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info)
            ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time))
            : TimeSpan.Zero;
    }

    private void RefreshUi()
    {
        if (_cleanedUp) return;

        var now = DateTimeOffset.UtcNow;
        var snapshot = _state.Snapshot;

        // the icon always shows the 5-hour session; weekly is in the popup and the right-click menu
        int? percent = snapshot is null ? null : UsageMath.DisplayUtilization(snapshot.FiveHour.Utilization);
        var level = UsageColor.Classify(percent);

        // re-render the icon only when something visible changed (each render allocates a GDI icon)
        // a quiet (brief, transient) failure keeps the normal icon; only a lasting problem marks the value stale
        var showStale = _state.IsStale && !_state.IsQuietFailure;
        int? weekly = _config.IconShowsWeekly && snapshot?.Usage.SevenDay is { } week ? UsageMath.DisplayUtilization(week.Utilization) : null;
        var key = $"{percent}|{level}|{showStale}|{weekly}";
        if (key != _iconKey)
        {
            var next = TrayIconRenderer.Render(percent, level, showStale, weekly);
            _notifyIcon.Icon = next.Icon;
            _iconHandle?.Dispose();
            _iconHandle = next;
            _iconKey = key;
        }

        _notifyIcon.Text = UsageText.Tooltip(_state, now, CurrentEstimate(now));

        var fiveHour = snapshot?.FiveHour;
        _usageItem.Text = fiveHour is null
            ? "5-hour: waiting for data"
            : $"5-hour: {UsageMath.DisplayUtilization(fiveHour.Utilization)}% · resets {UsageText.ResetText(_state, now, false)}";

        var sevenDay = snapshot?.Usage.SevenDay;
        _weeklyItem.Visible = sevenDay is not null;
        if (sevenDay is not null)
            _weeklyItem.Text = $"Weekly: {UsageMath.DisplayUtilization(sevenDay.Utilization)}%";

        var problem = _state.Error != UsageErrorKind.None && !_state.IsQuietFailure;
        _statusItem.Visible = problem;
        if (problem) _statusItem.Text = UsageText.ShortError(_state.Error) + (showStale ? " · showing last value" : string.Empty);

        PanelModel? model = null; // built at most once per refresh, shared by the popup and the overlay
        if (_popup.Visible) _popup.UpdateView(model ??= BuildModel(now), _service.IsRefreshing);
        if (_overlay is { Visible: true } overlay) Guard("update", () => overlay.UpdateView(model ??= BuildModel(now)));
    }

    // ---------- desktop overlay ----------

    /// <summary>Runs an overlay operation; on any failure logs it, switches the overlay off and lets the tray app carry on.</summary>
    private void Guard(string what, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Logger.Warn($"Overlay {what} failed, turning the overlay off: {ex.GetType().Name}: {ex.Message}");
            try { _overlay?.Dispose(); } catch (Exception) { /* already failing; nothing more to do */ }
            _overlay = null;
            _config.OverlayEnabled = false;
            SaveConfigQuietly();
            SyncOverlayMenu();
        }
    }

    private void SaveConfigQuietly()
    {
        try
        {
            _configStore.Save(_config);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Could not save settings: {ex.GetType().Name}");
        }
    }

    /// <summary>Change an overlay setting from the tray menu, persist it, and apply it.</summary>
    private void UpdateOverlayConfig(Action<AppConfig> change, bool replace = false)
    {
        change(_config);
        SaveConfigQuietly();
        ApplyOverlayState(replace);
    }

    /// <summary>Makes the overlay match the config: created/shown when enabled, hidden and disposed when not. Idempotent.</summary>
    private void ApplyOverlayState(bool replace = false)
    {
        Guard("update", () =>
        {
            if (_cleanedUp) return;
            SyncOverlayMenu();

            if (!_config.OverlayEnabled)
            {
                if (_overlay is null) return;
                _overlay.Hide();
                _overlay.Dispose();
                _overlay = null;
                return;
            }

            var created = _overlay is null;
            _overlay ??= CreateOverlay();
            _overlay.OpacityPercent = _config.OverlayOpacity;
            _overlay.Locked = _config.OverlayLocked;
            _overlay.Compact = _config.OverlayCompact;
            _overlay.UpdateView(BuildModel(DateTimeOffset.UtcNow));

            if (created || replace) _overlay.PlaceAt(_config.OverlayX, _config.OverlayY);
            if (!_overlay.Visible) _overlay.Show();
        });
    }

    private OverlayForm CreateOverlay()
    {
        var overlay = new OverlayForm();
        overlay.PlacementCommitted += p => Guard("move", () =>
        {
            _config.OverlayX = p.X;
            _config.OverlayY = p.Y;
            SaveConfigQuietly();
        });
        overlay.CompactChanged += compact => Guard("resize", () =>
        {
            if (_config.OverlayCompact == compact) return;
            _config.OverlayCompact = compact;
            SaveConfigQuietly();
        });
        overlay.LockedChanged += locked => Guard("lock", () =>
        {
            if (_config.OverlayLocked == locked) return;
            _config.OverlayLocked = locked;
            SaveConfigQuietly();
            SyncOverlayMenu();
        });
        // hiding disposes the form, so do it after the overlay's own menu handler has returned
        overlay.HideRequested += () => PostToUi(() => UpdateOverlayConfig(c => c.OverlayEnabled = false));
        overlay.DetailsRequested += anchor => Guard("details", () =>
        {
            _popup.UpdateView(BuildModel(DateTimeOffset.UtcNow), _service.IsRefreshing);
            _popup.ShowNearTray(anchor);
        });
        return overlay;
    }

    private void SyncOverlayMenu()
    {
        _overlayShowItem.Checked = _config.OverlayEnabled;
        _overlayCompactItem.Checked = _config.OverlayCompact;
        _overlayFullItem.Checked = !_config.OverlayCompact;
        _overlayLockItem.Checked = _config.OverlayLocked;
        _overlayCompactItem.Enabled = _overlayFullItem.Enabled = _overlayLockItem.Enabled = _overlayResetItem.Enabled = _config.OverlayEnabled;
    }

    private void PostToUi(Action action)
    {
        if (_ui is not null) _ui.Post(_ => { if (!_cleanedUp) action(); }, null);
        else action();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) =>
        PostToUi(() => Guard("display change", () => { if (_overlay is { } overlay) overlay.PlaceAt(overlay.Location.X, overlay.Location.Y); }));

    private PanelModel BuildModel(DateTimeOffset now) =>
        PanelModelBuilder.Build(_state, now, _service.BurnRates, SourceBadge(), CredentialAgeDays(), _service.IsRefreshing,
            CurrentEstimate(now), _loginExpiresAt - now, signingIn: _hiddenSignIn is not null);

    private string SourceBadge() =>
        _mock ? "Mock data" : _config.AuthMode == AuthMode.ClaudeCodeOAuth ? "Claude Code" : "Cookie";

    private int? CredentialAgeDays() =>
        _config.AuthMode == AuthMode.WebCookie && _config.CredentialSavedAt is { } saved
            ? Math.Max(0, (int)(DateTimeOffset.UtcNow - saved).TotalDays)
            : null;

    private void TogglePopup()
    {
        if (_popup.Visible)
        {
            _popup.Hide();
            return;
        }
        // the click that just deactivated the popup must not immediately re-open it
        if (DateTime.UtcNow - _popup.LastHiddenUtc < TimeSpan.FromMilliseconds(300)) return;

        _popup.UpdateView(BuildModel(DateTimeOffset.UtcNow), _service.IsRefreshing);
        _popup.ShowNearTray(Cursor.Position);
    }

    private void ShowSettings()
    {
        if (ActivateOpenDialog()) return;

        using var form = new SettingsForm(_config, _startup.IsEnabled, CredentialAgeDays(),
            updateCredential: () => ShowSetup(parent: _openDialog),
            removeCredential: RemoveCredential,
            credentialAvailable: _sessionKey is not null,
            mode: _config.AuthMode,
            claudeCliAvailable: _claudeCodeAutoLauncher.IsAvailable,
            previewOverlayOpacity: percent => { if (_overlay is { } overlay) Guard("opacity", () => overlay.OpacityPercent = percent); },
            resetOverlayPosition: () => UpdateOverlayConfig(c => { c.OverlayX = null; c.OverlayY = null; }, replace: true),
            shortcutsExist: _shortcuts.Exist);
        _openDialog = form;
        try
        {
            if (form.ShowDialog() != DialogResult.OK)
            {
                ApplyOverlayState(); // undo the live opacity preview
                return;
            }

            form.ApplyTo(_config);
            if (!_startup.SetEnabled(form.StartWithWindows))
            {
                _config.StartWithWindows = _startup.IsEnabled;
                MessageBox.Show("Could not change the Startup shortcut.", "Claude Usage", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            if (form.Shortcuts != _shortcuts.Exist && !_shortcuts.SetEnabled(form.Shortcuts))
                MessageBox.Show("Could not change the Start menu and desktop shortcuts.", "Claude Usage", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _config.ShortcutsOffered = true;
            _configStore.Save(_config);
            ApplyOverlayState();
            ResetEstimate();
            _service.RequestRefresh();
        }
        finally
        {
            _openDialog = null;
        }
    }

    private bool ShowSetup(Form? parent = null)
    {
        if (_mock || _client is null || _oauthClient is null)
        {
            MessageBox.Show("Running with --mock; no credential is needed.", "Claude Usage");
            return false;
        }
        if (parent is null && ActivateOpenDialog()) return false;

        using var form = new SetupForm(_client, _oauthClient, _credentialStore, _configStore, _config);
        var previous = _openDialog;
        _openDialog = form;
        try
        {
            var result = parent is null ? form.ShowDialog() : form.ShowDialog(parent);
            if (result != DialogResult.OK) return false;

            _config = _configStore.Load();
            _sessionKey = _credentialStore.Load();
            SyncSignInMenuItem();
            _service.RequestRefresh();
            return true;
        }
        finally
        {
            _openDialog = previous;
        }
    }

    /// <summary>
    /// Asked once: the portable .exe has no installer, so offer the Start menu and desktop shortcuts an installed program
    /// would have. Skipped when the installer already made them. Can be changed later in Settings.
    /// </summary>
    private void OfferShortcuts()
    {
        if (_cleanedUp || _openDialog is not null) return;
        _config.ShortcutsOffered = true;
        SaveConfigQuietly();

        var answer = MessageBox.Show(
            "Add Claude Usage Tray to the Start menu and the desktop, so you can open it like any other program?\n\n" +
            "The shortcuts point to this file, so keep it where it is:\n" + Environment.ProcessPath +
            "\n\nYou can change this later in Settings.",
            "Claude Usage", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer == DialogResult.Yes && !_shortcuts.SetEnabled(true))
            MessageBox.Show("Could not create the shortcuts.", "Claude Usage", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void RemoveCredential()
    {
        _credentialStore.Delete();
        _sessionKey = null;
        _config.CredentialSavedAt = null;
        _configStore.Save(_config);
        _service.RequestRefresh();
    }

    private bool ActivateOpenDialog()
    {
        if (_openDialog is null || _openDialog.IsDisposed) return false;
        _openDialog.Activate();
        return true;
    }

    /// <summary>Once a day (first check a minute after start), off the UI thread; failures are silent.</summary>
    private async void MaybeCheckForUpdates()
    {
        if (_mock || _updateCheckRunning || !_config.CheckForUpdates) return;
        if (DateTime.UtcNow - _startedUtc < TimeSpan.FromMinutes(1)) return;
        if (_config.LastUpdateCheck is { } last && DateTimeOffset.UtcNow - last < UpdateChecker.Interval) return;

        _updateCheckRunning = true;
        try
        {
            _config.LastUpdateCheck = DateTimeOffset.UtcNow;
            SaveConfigQuietly();
            _update = await _updates.CheckAsync(UpdateChecker.CurrentVersion, CancellationToken.None);
            if (_cleanedUp || _update is null) return;
            _updateItem.Text = $"Update available: {_update.Tag}...";
            _updateItem.Visible = true;
            Logger.Info($"Update available: {_update.Tag}");
        }
        finally
        {
            _updateCheckRunning = false;
        }
    }

    private static void OpenClaude() => OpenUrl(AppConstants.ClaudeHomeUrl);

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Logger.Warn($"Could not open browser: {ex.GetType().Name}");
        }
    }

    // SystemEvents callbacks arrive on a background thread; RequestRefresh and Paused are thread-safe.
    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;
        Logger.Info("Resumed from sleep");
        _ = RefreshWhenOnlineAsync();
    }

    /// <summary>After sleep the network can take a while; asking before it is back only produces a "network" error.</summary>
    private async Task RefreshWhenOnlineAsync()
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable() && DateTime.UtcNow < deadline)
            await Task.Delay(1000).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false); // DNS and Wi-Fi settle just after the link comes up
        _service.RequestRefresh();
    }

    /// <summary>No automatic requests while the PC is locked; one refresh on unlock so the value is fresh.</summary>
    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
            _service.Paused = true;
        else if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
            _service.Paused = false;
    }

    private static string ClaudeDir => Path.GetDirectoryName(ClaudeCodeOAuthClient.DefaultCredentialsPath)!;

    private void StartWatchers()
    {
        var claudeDir = ClaudeDir;

        // Claude Code writes its transcripts as you use it: that is when usage moves, so poll more often then
        // (with --mock it only drives the local estimate, so the estimate can be seen without a real account)
        _activityWatcher = new DebouncedFileWatcher(Path.Combine(claudeDir, "projects"), "*.jsonl",
            includeSubdirectories: true, delay: TimeSpan.FromSeconds(20), OnLocalActivity);
        if (_mock) return;

        // Claude Code (or the Claude app) rewrites this file when it renews the login: recover right away
        _credentialsWatcher = new DebouncedFileWatcher(claudeDir, Path.GetFileName(ClaudeCodeOAuthClient.DefaultCredentialsPath),
            includeSubdirectories: false, delay: TimeSpan.FromSeconds(3), () =>
            {
                if (_config.AuthMode != AuthMode.ClaudeCodeOAuth || _service.State.Error == UsageErrorKind.None) return;
                Logger.Info("Claude Code login file changed; refreshing.");
                _service.RequestRefresh();
            });
    }

    private void OnLocalActivity()
    {
        var now = DateTimeOffset.UtcNow;
        if (!_mock)
        {
            _schedule.RecordActivity(now);
            if (!_service.Paused && _schedule.ShouldRefreshOnActivity(_service.State.LastSuccessfulUpdate, now))
                _service.RequestRefresh();
        }
        UpdateEstimate(); // already on a thread-pool thread
    }

    // ---------- local estimate between polls ----------

    /// <summary>The estimate to show right now, or null. Only while the real value it was scaled from is still on screen.</summary>
    private int? CurrentEstimate(DateTimeOffset now)
    {
        if (!_config.ShowLocalEstimate || _state.Snapshot is not { } snapshot || (_state.IsStale && !_state.IsQuietFailure)) return null;
        lock (_estimateLock)
        {
            if (_estimateBaseline is not { } baseline || baseline.ReadingAt != snapshot.FetchedAt || now >= baseline.WindowEnd) return null;
            return _estimatePercent;
        }
    }

    /// <summary>A new real reading replaces the estimate; the transcripts are re-read off the UI thread to set the next baseline.</summary>
    private void OnRealReading(UsageState state)
    {
        if (!_config.ShowLocalEstimate || state.Snapshot is not { } snapshot || state.IsStale) return;
        lock (_estimateLock)
        {
            if (_estimateBaseline?.ReadingAt == snapshot.FetchedAt) return;
            _estimateBaseline = null;
            _estimatePercent = null;
        }
        _ = Task.Run(() =>
        {
            var reading = snapshot.FiveHour;
            if (reading.ResetsAt is { } end) _transcripts.Scan(end - LocalUsageEstimator.WindowLength);
            var baseline = LocalUsageEstimator.Baseline(reading.Utilization, reading.ResetsAt, snapshot.FetchedAt, _transcripts.WeightBetween);
            lock (_estimateLock)
            {
                // a newer reading may have arrived while this one was scanning
                if (_state.Snapshot?.FetchedAt == snapshot.FetchedAt) _estimateBaseline = baseline;
            }
        });
    }

    private void UpdateEstimate()
    {
        if (!_config.ShowLocalEstimate) return;
        EstimateBaseline? baseline;
        lock (_estimateLock) baseline = _estimateBaseline;
        if (baseline is null) return;

        var now = DateTimeOffset.UtcNow;
        _transcripts.Scan(baseline.WindowStart);
        var estimate = LocalUsageEstimator.Estimate(baseline, _transcripts.WeightBetween(baseline.WindowStart, now), now);
        int? percent = estimate is { } e ? UsageMath.DisplayUtilization(e) : null;
        lock (_estimateLock)
        {
            if (!ReferenceEquals(_estimateBaseline, baseline) || _estimatePercent == percent) return;
            _estimatePercent = percent;
        }
        if (percent is not null) Logger.Info($"Local estimate ≈{percent}% (real reading {UsageMath.DisplayUtilization(baseline.Percent)}%)");
        PostToUi(RefreshUi);
    }

    /// <summary>After Settings change: drop any estimate and, when on, start from the value on screen.</summary>
    private void ResetEstimate()
    {
        lock (_estimateLock)
        {
            _estimateBaseline = null;
            _estimatePercent = null;
        }
        OnRealReading(_state);
    }

    private void CopyDiagnostics()
    {
        var version = typeof(TrayApplicationContext).Assembly.GetName().Version?.ToString(3) ?? "?";
        var now = DateTimeOffset.UtcNow;
        var lines = new List<string>
        {
            $"Claude Usage Tray {version} on {Environment.OSVersion.VersionString}",
            $"Source: {SourceBadge()} · polling: {_config.PollingMode} ({(_schedule.IsActive(now) ? "active" : "idle")}, every {UsageText.Countdown(_schedule.Interval(now))})",
            $"Claude CLI found: {_claudeCodeAutoLauncher.IsAvailable} · state: {_state.Error}{(_state.IsQuietFailure ? " (quiet)" : string.Empty)}",
            "--- recent log ---",
        };
        lines.AddRange(Logger.Tail(50));
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, lines));
            ShowBalloon(3000, "Claude Usage", "Diagnostics copied to the clipboard.", ToolTipIcon.Info);
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            Logger.Warn($"Could not copy diagnostics: {ex.GetType().Name}");
        }
    }

    private void OnTimeChanged(object? sender, EventArgs e) => _service.RequestRefresh();

    /// <summary>Light/dark switch while running: re-read the setting, repaint the popup and rebuild the tray icon.</summary>
    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle))
            return;

        void Apply()
        {
            if (_cleanedUp) return;
            Theme.Refresh();
            _popup.ApplyTheme();
            if (_overlay is { } overlay) Guard("theme", overlay.ApplyTheme);
            _iconKey = string.Empty;
            RefreshUi();
        }

        if (_ui is not null) _ui.Post(_ => Apply(), null);
        else Apply();
    }

    private void ExitApp()
    {
        Cleanup();
        ExitThread();
    }

    private void Cleanup()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;

        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.TimeChanged -= OnTimeChanged;
        _activityWatcher?.Dispose();
        _credentialsWatcher?.Dispose();
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        try { _overlay?.Dispose(); } catch (Exception) { /* shutting down anyway */ }
        _overlay = null;
        _timer.Stop();
        _timer.Dispose();
        _launchRecheckTimer.Stop();
        _launchRecheckTimer.Dispose();
        // disposing only stops tracking the process handle; it does not close a CLI window the user is still using
        _claudeCodeAutoLauncher.Dispose();
        _claudeCodeSignInLauncher?.Dispose();
        StopHiddenSignIn();
        _signInWatchTimer.Dispose();
        _service.StateChanged -= OnStateChanged;
        _service.RefreshingChanged -= OnRefreshingChanged;
        _service.Dispose();
        _updates.Dispose();
        _client?.Dispose();
        _oauthClient?.Dispose();

        _notifyIcon.Visible = false; // otherwise the icon lingers in the tray until hovered
        _notifyIcon.Dispose();
        _iconHandle?.Dispose();
        _popup.Dispose();
        _menu.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Cleanup();
        base.Dispose(disposing);
    }
}
