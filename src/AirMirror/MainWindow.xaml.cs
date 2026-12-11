using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AirMirror.Services;

namespace AirMirror;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly AudioOutput _audio = new();
    private readonly AirPlayEngine _engine;
    private readonly DispatcherTimer _timer;
    private const int MaxLogLines = 200;
    private readonly Queue<string> _pendingLog = new();
    private readonly List<string> _logLines = new();

    private const int MaxPortraitFixes = 12;

    private IntPtr _mirrorHwnd = IntPtr.Zero;
    private string? _enginePath;
    private int _tick;
    private int _portraitFixes;
    private bool _ready;
    private bool _syncingVolume;
    private long? _accessChangeVersion;
    private bool _started;
    private bool _measuring;
    private bool _autoMeasurePending;
    private bool _qualityPending;
    private int _qualitySelectionVersion;
    private int _mirrorGoneTicks;
    private NetworkSample? _lastSample;

    public MainWindow()
    {
        _settings = AppSettings.Load();
        InitializeComponent();

        _engine = new AirPlayEngine(_settings, Dispatcher);
        _engine.LogReceived += AppendLog;
        _engine.Changed += () => Dispatcher.BeginInvoke(new Action(RefreshState));

        NameBox.Text = _settings.DeviceName;
        FitCheck.IsChecked = _settings.FitIPhoneWindow;
        TopMostCheck.IsChecked = _settings.KeepMirrorOnTop;
        LowLatencyCheck.IsChecked = _settings.LowLatency;
        PasswordInput.Password = _settings.Password ?? "";
        RestrictCheck.IsChecked = _settings.RestrictClients;
        AllowBox.Text = string.Join(", ", _settings.AllowedDeviceIds);
        UpdateAccessNote();

        QualityBox.ItemsSource = Array.ConvertAll(QualityProfile.All, p => p.Label);
        QualityBox.SelectedIndex = Array.FindIndex(QualityProfile.All, p =>
            p.Id == (_settings.Quality.Length == 0 ? "fluid" : _settings.Quality));
        UpdateQualityNote();

        FitToWorkArea(SystemParameters.WorkArea);

        SyncVolumeFromSystem();
        _ready = true;

        AppendLog($"AirMirror ready. Default audio device: {(_audio.IsAvailable ? "found" : "missing")}.");
        if (_settings.LoadError is { } loadError)
        {
            AppendLog(loadError);
        }

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => RefreshState();
        _timer.Start();

        // The receiver starts by itself: the PC is visible as soon as the app opens.
        // In automatic mode, the Wi-Fi is measured before choosing the profile.
        Loaded += async (_, _) => await StartReceiverAsync();

        RefreshState();
    }

    private void FitToWorkArea(Rect workArea)
    {
        const double screenMargin = 24;
        if (workArea.Width > screenMargin && workArea.Height > screenMargin)
        {
            Width = Math.Min(Width, workArea.Width - screenMargin);
            Height = Math.Min(Height, workArea.Height - screenMargin);
        }

        HomeHint.Visibility = Height < 400 ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task StartReceiverAsync()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        if (_settings.LoadError is not null)
        {
            return;
        }

        _enginePath = EngineLocator.Find(_settings.EnginePath);
        if (_enginePath is null)
        {
            RefreshState();
            return;
        }

        if (_settings.Quality == "auto")
        {
            await RefreshAutoProfileAsync(log: false);
        }

        _engine.Start();
        RefreshState();
    }

    // ======================= State =======================

    private void RefreshState()
    {
        _tick++;

        // The engine lookup no longer runs on every tick (it walks the PATH).
        if (_enginePath is null && _tick % 8 == 0)
        {
            _enginePath = EngineLocator.Find(_settings.EnginePath);
        }

        var warning = _enginePath is null ? Visibility.Visible : Visibility.Collapsed;
        if (EngineWarning.Visibility != warning)
        {
            EngineWarning.Visibility = warning;
        }

        var pid = _engine.ProcessId;
        if (pid is int processId)
        {
            var hwnd = MirrorWindow.Find(processId);
            if (hwnd != _mirrorHwnd)
            {
                _mirrorHwnd = hwnd;
                _portraitFixes = 0;

                if (hwnd != IntPtr.Zero)
                {
                    MirrorWindow.SetTitle(hwnd, $"iPhone mirror — {_engine.ServerName}");
                    MirrorWindow.SetTopMost(hwnd, _settings.KeepMirrorOnTop);
                    AppendLog("Client connected: mirror window found.");
                    _autoMeasurePending = _settings.Quality == "auto";
                }
            }

            EnforcePortraitWindow();
            _engine.SetClientConnected(_mirrorHwnd != IntPtr.Zero);
        }
        else if (_mirrorHwnd != IntPtr.Zero)
        {
            _mirrorHwnd = IntPtr.Zero;
            MirrorWindow.PruneClosedWindows();
        }

        ResolvePendingQuality();
        UpdateAccessNote();

        UpdateControls();
        UpdateStatus();
        FlushLog();

        if (_tick % 4 == 0)
        {
            SyncVolumeIfChanged();
        }

        if (_autoMeasurePending && _mirrorHwnd != IntPtr.Zero)
        {
            _autoMeasurePending = false;
            _ = MeasureDuringSessionAsync();
        }
    }

    // ======================= Quality and latency =======================

    private void UpdateQualityNote()
    {
        QualityNote.Text = _settings.EffectiveProfile.Short + (_qualityPending ? " (pending)" : "");
    }

    private void Quality_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || QualityBox.SelectedIndex < 0)
        {
            return;
        }

        var profile = QualityProfile.All[QualityBox.SelectedIndex];
        if (profile.Id == _settings.Quality || (profile.Id == "fluid" && _settings.Quality.Length == 0))
        {
            return;
        }

        var selectionVersion = ++_qualitySelectionVersion;
        _settings.Quality = profile.Id;
        _settings.Save();
        UpdateQualityNote();

        if (profile.Id == "auto")
        {
            _ = ApplyAutoQualityAsync(selectionVersion);
            return;
        }

        ApplyQualityChange(profile.Short);
    }

    /// <summary>Automatic mode: measure the link, derive a profile and apply it.</summary>
    private async Task ApplyAutoQualityAsync(int selectionVersion)
    {
        var sample = await MeasureNetworkAsync();
        if (selectionVersion != _qualitySelectionVersion)
        {
            return;
        }

        if (sample is null)
        {
            AppendLog($"Automatic profile: nothing to measure; keeping {_settings.EffectiveProfile.Short}.");
            ApplyQualityChange(_settings.EffectiveProfile.Short);
            return;
        }

        if (QualityProfile.Recommend(sample) is not { } recommended)
        {
            AppendLog($"Automatic profile: {Describe(sample)} — latency unknown, keeping {_settings.EffectiveProfile.Short}.");
            UpdateQualityNote();
            ApplyQualityChange(_settings.EffectiveProfile.Short);
            return;
        }

        _settings.AutoProfile = recommended;
        _settings.Save();
        UpdateQualityNote();
        AppendLog($"Automatic profile: {Describe(sample)} → {_settings.EffectiveProfile.Short}.");
        ApplyQualityChange(_settings.EffectiveProfile.Short);
    }

    private async Task MeasureDuringSessionAsync()
    {
        var selectionVersion = _qualitySelectionVersion;
        var launchVersion = _engine.LaunchVersion;
        // Let the first frame and the video stream settle before testing.
        await Task.Delay(3000);
        if (_mirrorHwnd == IntPtr.Zero || _settings.Quality != "auto" ||
            selectionVersion != _qualitySelectionVersion || launchVersion != _engine.LaunchVersion)
        {
            return;
        }

        if (await RefreshAutoProfileAsync(log: true, launchVersion))
        {
            ApplyQualityChange(_settings.EffectiveProfile.Short);
        }
    }

    /// <summary>Measures the network and stores the recommended profile. Returns true if it changed.</summary>
    private async Task<bool> RefreshAutoProfileAsync(bool log, long? launchVersion = null)
    {
        var selectionVersion = _qualitySelectionVersion;
        var sample = await MeasureNetworkAsync();
        if (sample is null || selectionVersion != _qualitySelectionVersion ||
            (launchVersion is { } measuredLaunch && measuredLaunch != _engine.LaunchVersion))
        {
            return false;
        }

        if (QualityProfile.Recommend(sample) is not { } recommended)
        {
            if (log)
            {
                AppendLog($"Wi-Fi: {Describe(sample)} — latency unknown, quality left unchanged.");
            }

            return false;
        }

        var changed = recommended != _settings.AutoProfile;
        _settings.AutoProfile = recommended;
        _settings.Save();
        UpdateQualityNote();

        if (log)
        {
            AppendLog(changed
                ? $"Wi-Fi: {Describe(sample)} → profile {_settings.EffectiveProfile.Short} " +
                  (_mirrorHwnd != IntPtr.Zero
                      ? "(queued; applied when this session ends)."
                      : "(applied on the next engine start).")
                : $"Wi-Fi: {Describe(sample)} → profile {_settings.EffectiveProfile.Short} confirmed.");
        }

        return changed;
    }

    /// <summary>
    /// Applies frame rate/resolution. UxPlay does not change them at runtime:
    /// the engine has to be restarted, which ends the current mirroring session.
    /// </summary>
    private void ApplyQualityChange(string label)
    {
        if (_engine.ProcessId is null)
        {
            _qualityPending = false;
            UpdateQualityNote();
            AppendLog($"Video quality: {label} (applied when reception starts).");
            return;
        }

        if (_mirrorHwnd != IntPtr.Zero)
        {
            // UxPlay reads -s/-fps at startup only: the stream cannot change mid-session,
            // so the change is queued instead of pretending it is already active.
            _qualityPending = true;
            UpdateQualityNote();
            AppendLog($"Video quality: {label} — queued; the receiver restarts when this mirroring session ends (or press Disconnect).");
            return;
        }

        _engine.Restart();
        _portraitFixes = 0;
        _qualityPending = false;
        UpdateQualityNote();
        AppendLog($"Video quality: {label} — receiver restarted.");
        RefreshState();
    }

    private async Task<NetworkSample?> MeasureNetworkAsync()
    {
        if (_measuring)
        {
            return _lastSample;
        }

        _measuring = true;
        NetworkDetail.Text = "Measuring…";
        try
        {
            var sample = await QualityProbe.MeasureAsync(_settings.Port);
            _lastSample = sample;
            UpdateNetworkCard(sample);
            return sample;
        }
        catch (Exception ex)
        {
            AppendLog("Network measurement failed: " + ex.Message);
            NetworkTitle.Text = "Network unavailable";
            NetworkDetail.Text = "Measurement failed: " + ex.Message;
            return null;
        }
        finally
        {
            _measuring = false;
        }
    }

    private void UpdateNetworkCard(NetworkSample? sample)
    {
        if (sample is null)
        {
            NetworkTitle.Text = "Network unavailable";
            NetworkDetail.Text = "No gateway or AirPlay session to measure.";
            return;
        }

        NetworkTitle.Text = sample.IsClient
            ? $"iPhone {sample.Peer}"
            : $"Router / gateway {sample.Peer}";

        if (!sample.HasResponse)
        {
            NetworkDetail.Text =
                $"No reply (host or router may filter pings): latency unknown, quality left unchanged. {LinkText(sample)}.";

            return;
        }

        var method = sample.ViaTcp ? "TCP" : "ICMP";
        var jitter = sample.JitterMs > 0 ? $"jitter {sample.JitterMs:0.0} ms" : "no jitter";
        var loss = !sample.LossKnown
            ? "loss unknown (ICMP filtered)"
            : sample.LossPercent > 0 ? $"{sample.LossPercent:0} % loss" : "no loss";
        NetworkDetail.Text =
            $"Latency {sample.AvgMs:0} ms (min {sample.MinMs:0}, max {sample.MaxMs:0}, {jitter}) • {loss} • {method} • {LinkText(sample)}";
    }

    private static string LinkText(NetworkSample sample) => sample.LinkMbps > 0
        ? $"{(sample.Wireless ? "Wi-Fi" : "link")} {sample.LinkMbps:0} Mbit/s"
        : "unknown rate";

    private static string Describe(NetworkSample sample) => sample.HasResponse
        ? $"{sample.AvgMs:0} ms{(sample.ViaTcp ? " (TCP)" : "")}, jitter {sample.JitterMs:0.0} ms, " +
          $"loss {(sample.LossKnown ? sample.LossPercent.ToString("0") + " %" : "unknown")}, {LinkText(sample)}"
        : $"no reply, latency unknown, {LinkText(sample)}";

    private async void Measure_Click(object sender, RoutedEventArgs e)
    {
        var selectionVersion = _qualitySelectionVersion;
        MeasureButton.IsEnabled = false;
        try
        {
            var sample = await MeasureNetworkAsync();
            if (sample is null || selectionVersion != _qualitySelectionVersion)
            {
                return;
            }

            if (QualityProfile.Recommend(sample) is not { } recommended)
            {
                AppendLog($"Measurement: {Describe(sample)} — quality left unchanged.");
                return;
            }
            var changed = recommended != _settings.AutoProfile;
            _settings.AutoProfile = recommended;
            _settings.Save();
            UpdateQualityNote();

            AppendLog($"Measurement: {Describe(sample)} → " +
                      (_settings.Quality == "auto"
                          ? $"{_settings.EffectiveProfile.Short}."
                          : $"recommended {QualityProfile.ById(recommended).Short} (automatic mode only)."));

            if (_settings.Quality == "auto" && changed)
            {
                ApplyQualityChange(_settings.EffectiveProfile.Short);
            }

        }
        finally
        {
            MeasureButton.IsEnabled = true;
        }
    }

    private void LowLatency_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        _settings.LowLatency = LowLatencyCheck.IsChecked == true;
        _settings.Save();
        ApplyQualityChange(_settings.LowLatency ? "minimum latency" : "smoothness first");
    }

    /// <summary>
    /// Keeps the mirror window in the iPhone shape. GStreamer resizes its window
    /// when the first frame arrives (and on every rotation): sizing it once at
    /// discovery time does not hold.
    /// </summary>
    private void EnforcePortraitWindow()
    {
        if (_mirrorHwnd == IntPtr.Zero || !_settings.FitIPhoneWindow)
        {
            return;
        }

        if (MirrorWindow.IsFullscreen(_mirrorHwnd))
        {
            return;
        }

        // Stop fighting manual resizes after a few attempts, unless the window
        // becomes oversized again (rotation).
        if (_portraitFixes >= MaxPortraitFixes && !MirrorWindow.IsOversized(_mirrorHwnd))
        {
            return;
        }

        if (!MirrorWindow.IsPortraitSized(_mirrorHwnd, 14))
        {
            MirrorWindow.ApplyPortrait(_mirrorHwnd);
            _portraitFixes++;

            if (_portraitFixes <= 2)
            {
                var (width, height) = MirrorWindow.SizeOf(_mirrorHwnd);
                AppendLog($"iPhone-shaped mirror window ({width}x{height}).");
            }
        }
    }

    /// <summary>
    /// Applies a queued quality change as soon as the mirroring session is over:
    /// UxPlay only reads -s/-fps at startup, and claiming "next connection" without
    /// a restart would leave the promised profile unapplied.
    /// </summary>
    private void ResolvePendingQuality()
    {
        if (_mirrorHwnd != IntPtr.Zero)
        {
            _mirrorGoneTicks = 0;
            return;
        }

        if (!_qualityPending)
        {
            return;
        }

        if (_engine.ProcessId is null)
        {
            // Reception is stopped: the next start reads the current settings.
            _qualityPending = false;
            UpdateQualityNote();
            return;
        }

        // Wait a moment: a window recreated by GStreamer (rotation) must not be
        // mistaken for the end of the session.
        if (++_mirrorGoneTicks < 4)
        {
            return;
        }

        _qualityPending = false;
        _engine.Restart();
        _portraitFixes = 0;
        UpdateQualityNote();
        AppendLog($"Video quality applied: {_settings.EffectiveProfile.Short} (receiver restarted after the session ended).");
    }

    private void UpdateControls()
    {
        var running = _engine.ProcessId is not null;
        var connected = _mirrorHwnd != IntPtr.Zero;

        var startText = running ? "Stop receiving" : "Start receiving";
        if (!Equals(StartButton.Content, startText))
        {
            StartButton.Content = startText;
        }

        StartButton.IsEnabled = _settings.LoadError is null;
        DisconnectButton.IsEnabled = running;
        FullscreenButton.IsEnabled = connected;
        FirewallButton.IsEnabled = _enginePath is not null;
    }

    private void UpdateStatus()
    {
        var running = _engine.ProcessId is not null;
        var connected = _mirrorHwnd != IntPtr.Zero;

        if (_settings.LoadError is not null)
        {
            SetStatus("Receiver paused", "MutedBrush",
                "Open Settings and apply the access settings before starting reception.");
        }
        else if (_enginePath is null)
        {
            SetStatus("Engine not found", "MutedBrush",
                "Open Diagnostics for engine setup instructions.");
        }
        else if (!running)
        {
            SetStatus("Receiver stopped", "MutedBrush",
                "Select Start receiving, then open Control Center → Screen Mirroring on the iPhone.");
        }
        else if (!connected)
        {
            SetStatus("Ready — waiting for the iPhone", "AccentBrush",
                $"Choose \"{_engine.ServerName}\" in Screen Mirroring.");
        }
        else
        {
            SetStatus("iPhone connected", "OkBrush",
                _qualityPending
                    ? $"Mirror shown. New quality ({_settings.EffectiveProfile.Short}) applies when this session ends."
                    : "Mirror shown in its window. Use \"Full screen\" to enlarge it.");
        }
    }

    private void SetStatus(string title, string brushKey, string detail)
    {
        // Avoid rebuilding the labels on every tick (a source of UI stutter).
        if (StatusTitle.Text != title)
        {
            StatusTitle.Text = title;
        }

        if (StatusDetail.Text != detail)
        {
            StatusDetail.Text = detail;
        }

        var brush = (Brush)FindResource(brushKey);
        if (!ReferenceEquals(StatusDot.Fill, brush))
        {
            StatusDot.Fill = brush;
        }
    }

    private void AppendLog(string line)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action<string>(AppendLog), line);
            return;
        }

        // The log is updated in batches (FlushLog): rewriting the text box on
        // every engine line made the UI hitch.
        _pendingLog.Enqueue($"{DateTime.Now:HH:mm:ss}  {line}");
    }

    private void FlushLog()
    {
        if (_pendingLog.Count == 0)
        {
            return;
        }

        while (_pendingLog.Count > 0)
        {
            _logLines.Add(_pendingLog.Dequeue());
        }

        if (_logLines.Count > MaxLogLines)
        {
            _logLines.RemoveRange(0, _logLines.Count - MaxLogLines);
        }

        LogBox.Text = string.Join(Environment.NewLine, _logLines);
        LogBox.ScrollToEnd();
    }

    // ======================= Volume =======================

    private void SyncVolumeFromSystem()
    {
        _syncingVolume = true;
        try
        {
            var volume = _audio.Volume * 100;
            VolumeSlider.Value = Math.Round(volume);
            VolumeText.Text = $"{Math.Round(volume)} %";
            MuteCheck.IsChecked = _audio.Muted;
        }
        finally
        {
            _syncingVolume = false;
        }
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready || _syncingVolume)
        {
            return;
        }

        _audio.Volume = e.NewValue / 100.0;
        VolumeText.Text = $"{Math.Round(e.NewValue)} %";

        if (e.NewValue > 0 && _audio.Muted)
        {
            _audio.Muted = false;
            _syncingVolume = true;
            MuteCheck.IsChecked = false;
            _syncingVolume = false;
        }
    }

    /// <summary>Reflects in the UI a volume changed outside the application.</summary>
    private void SyncVolumeIfChanged()
    {
        if (VolumeSlider.IsMouseCaptureWithin)
        {
            return;
        }

        var volume = _audio.Volume * 100;
        var muted = _audio.Muted;
        if (Math.Abs(VolumeSlider.Value - volume) < 0.75 && MuteCheck.IsChecked == muted)
        {
            return;
        }

        _syncingVolume = true;
        try
        {
            VolumeSlider.Value = Math.Round(volume);
            VolumeText.Text = $"{Math.Round(volume)} %";
            MuteCheck.IsChecked = muted;
        }
        finally
        {
            _syncingVolume = false;
        }
    }

    private void Mute_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _syncingVolume)
        {
            return;
        }

        _audio.Muted = MuteCheck.IsChecked == true;
    }

    // ======================= Actions =======================

    private void StartStop_Click(object sender, RoutedEventArgs e)
    {
        if (_engine.ProcessId is null)
        {
            _engine.Start();
        }
        else if (_engine.Stop())
        {
            AppendLog("Reception stopped.");
        }

        RefreshState();
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        if (!_engine.DisconnectClient())
        {
            RefreshState();
            return;
        }

        _mirrorHwnd = IntPtr.Zero;
        if (_qualityPending)
        {
            _qualityPending = false;
            UpdateQualityNote();
        }

        AppendLog(_engine.ProcessId is not null
            ? "Disconnected: AirPlay session closed, receiver restarted."
            : "Disconnected: AirPlay session closed, receiver stopped.");
        RefreshState();
    }

    private void Fullscreen_Click(object sender, RoutedEventArgs e)
    {
        if (_mirrorHwnd == IntPtr.Zero)
        {
            AppendLog("No active mirror window.");
            return;
        }

        MirrorWindow.ToggleFullscreen(_mirrorHwnd);

        var fullscreen = MirrorWindow.IsFullscreen(_mirrorHwnd);
        if (!fullscreen)
        {
            // Back to a window: reapply the iPhone shape right away.
            _portraitFixes = 0;
            if (_settings.FitIPhoneWindow)
            {
                MirrorWindow.ApplyPortrait(_mirrorHwnd);
            }
        }

        var (width, height) = MirrorWindow.SizeOf(_mirrorHwnd);
        AppendLog(fullscreen
            ? $"Mirror in full screen ({width}x{height})."
            : $"Mirror back in a window ({width}x{height}).");
    }

    private void Fit_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        _settings.FitIPhoneWindow = FitCheck.IsChecked == true;
        _settings.Save();
        _portraitFixes = 0;

        if (_mirrorHwnd != IntPtr.Zero && _settings.FitIPhoneWindow)
        {
            MirrorWindow.ApplyPortrait(_mirrorHwnd);
        }
    }

    private void TopMost_Changed(object sender, RoutedEventArgs e)
    {
        _settings.KeepMirrorOnTop = TopMostCheck.IsChecked == true;
        _settings.Save();
        MirrorWindow.SetTopMost(_mirrorHwnd, _settings.KeepMirrorOnTop);
    }

    private void NameBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => ApplyDeviceName();

    private void NameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyDeviceName();
            Keyboard.ClearFocus();
        }
    }

    private void ApplyDeviceName()
    {
        var name = NameBox.Text.Trim();
        if (name.Length == 0 || name == _settings.DeviceName)
        {
            return;
        }

        _settings.DeviceName = name;
        _settings.Save();

        if (_engine.ProcessId is not null && _mirrorHwnd == IntPtr.Zero)
        {
            // The name is announced when the engine starts: restart it cold.
            _engine.Restart();
            AppendLog($"Receiver name: \"{name}\".");
        }
    }

    // ======================= Access control =======================

    private void ApplyAccess_Click(object sender, RoutedEventArgs e)
    {
        AccessFeedback.Visibility = Visibility.Collapsed;
        var enteredPassword = PasswordInput.Password;
        var password = enteredPassword.Trim();
        if (enteredPassword.Length > 0 && !AppSettings.IsValidPassword(password))
        {
            ShowAccessFeedback("Use at least 6 characters and begin the password with a character other than a dash.", warning: true);
            return;
        }

        var ids = ParseDeviceIds(AllowBox.Text);
        var restrict = RestrictCheck.IsChecked == true;
        if (restrict && ids.Count == 0)
        {
            ShowAccessFeedback("Add at least one device ID to enable the restriction.", warning: true);
            AllowBox.Focus();
            return;
        }

        var recovering = _settings.LoadError is not null;
        var previousPassword = _settings.Password;
        var previousRestriction = _settings.RestrictClients;
        var previousIds = _settings.AllowedDeviceIds;
        var idsChanged = !ids.SequenceEqual(previousIds, StringComparer.OrdinalIgnoreCase);
        var accessChanged = password != previousPassword || restrict != previousRestriction ||
            (restrict && idsChanged);

        if (recovering || accessChanged || idsChanged)
        {
            _settings.Password = password;
            _settings.RestrictClients = restrict;
            _settings.AllowedDeviceIds = ids;
            if (!_settings.Save(recover: recovering))
            {
                _settings.Password = previousPassword;
                _settings.RestrictClients = previousRestriction;
                _settings.AllowedDeviceIds = previousIds;
                ShowAccessFeedback("Could not save access settings. Check the settings folder and try again.", warning: true);
                return;
            }

            PasswordInput.Password = password;
            AllowBox.Text = string.Join(", ", ids);
            if (accessChanged)
            {
                _accessChangeVersion = _engine.LaunchVersion;
            }

            ShowAccessFeedback(recovering
                ? "Access settings recovered. Select Start receiving on Home."
                : "Access settings saved.");
        }

        if (_accessChangeVersion is { } changedAt && changedAt == _engine.LaunchVersion &&
            _engine.ProcessId is not null)
        {
            _engine.Restart();
            if (_engine.LaunchVersion > changedAt)
            {
                _qualityPending = false;
                UpdateQualityNote();
            }
        }

        RefreshState();
    }

    private void ShowAccessFeedback(string message, bool warning = false)
    {
        AccessFeedback.Text = message;
        AccessFeedback.SetResourceReference(TextBlock.ForegroundProperty, warning ? "WarnBrush" : "OkBrush");
        AccessFeedback.Visibility = Visibility.Visible;
        AppendLog(message);
    }

    private void UpdateAccessNote()
    {
        if (_accessChangeVersion is { } changedAt && _engine.LaunchVersion > changedAt)
        {
            _accessChangeVersion = null;
        }

        AccessNote.Text = _settings.LoadError is not null ? "recovery required"
            : _engine.ProcessId is null ? "on next start"
            : _accessChangeVersion is not null ? "restart pending"
            : _settings.Password.Length > 0 ? "password required"
            : "no password";
    }

    private static List<string> ParseDeviceIds(string text) => text
        .Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
        .Select(id => id.Trim())
        .Where(id => id.Length > 0)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    private void Firewall_Click(object sender, RoutedEventArgs e)
    {
        _enginePath ??= EngineLocator.Find(_settings.EnginePath);
        var exe = _enginePath;
        if (exe is null)
        {
            AppendLog("Engine not found: firewall not configured.");
            return;
        }

        // Only the Base64 alphabet is inserted into the script. PowerShell receives the path as data.
        var encodedPath = Convert.ToBase64String(Encoding.Unicode.GetBytes(exe));
        var command =
            $"$enginePath = [Text.Encoding]::Unicode.GetString([Convert]::FromBase64String('{encodedPath}')); " +
            "New-NetFirewallRule -DisplayName 'AirMirror (UxPlay)' -Direction Inbound " +
            "-Program $enginePath -Action Allow -Profile Any -Protocol Any -ErrorAction Stop";
        var encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));

        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
                "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                UseShellExecute = true,
                Verb = "runas"
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-EncodedCommand");
            psi.ArgumentList.Add(encodedCommand);

            Process.Start(psi);
            AppendLog("UAC prompt requested: accept it so the iPhone can see this PC.");
        }
        catch (Exception ex)
        {
            AppendLog("Firewall: " + ex.Message);
        }
    }

    // ======================= Window =======================

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        try
        {
            // DragMove throws if the button is released too quickly.
            DragMove();
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel)
        {
            return;
        }

        if (!_engine.Stop())
        {
            e.Cancel = true;
            FlushLog();
            return;
        }

        _settings.Save();
        _timer.Stop();
    }
}
