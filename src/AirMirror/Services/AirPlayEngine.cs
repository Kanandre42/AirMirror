using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace AirMirror.Services;

public enum EngineState
{
    Stopped,
    Starting,
    Listening,
    Streaming
}

/// <summary>
/// Drives the uxplay.exe process: the engine is what really speaks the AirPlay
/// protocol (mDNS discovery, FairPlay, H.264, AAC).
/// </summary>
public sealed class AirPlayEngine : IDisposable
{
    private readonly AppSettings _settings;
    private readonly Dispatcher _dispatcher;
    private Process? _process;
    private string? _startupConfigPath;
    private bool _stopping;
    private bool _retriedWithFallbackSink;
    private bool _startingFallback;
    private int _mdnsRetries;
    private string? _preferredSink;
    private string? _preferredDecoder;
    private DateTime _startedAt;

    public AirPlayEngine(AppSettings settings, Dispatcher dispatcher)
    {
        _settings = settings;
        _dispatcher = dispatcher;
    }

    public event Action<string>? LogReceived;
    public event Action? Changed;

    public EngineState State { get; private set; } = EngineState.Stopped;
    public int? ProcessId => _process is { HasExited: false } p ? p.Id : null;
    public long LaunchVersion { get; private set; }
    public string? EnginePath { get; private set; }
    public string ServerName => string.IsNullOrWhiteSpace(_settings.DeviceName)
        ? Environment.MachineName
        : _settings.DeviceName.Trim();

    /// <summary>
    /// State update fed by the UI (mirror window detection).
    /// No event here: the caller already refreshes its UI, raising one would
    /// cause a refresh loop.
    /// </summary>
    public void SetClientConnected(bool connected)
    {
        _dispatcher.VerifyAccess();
        if (State is EngineState.Stopped or EngineState.Starting)
        {
            return;
        }

        State = connected ? EngineState.Streaming : EngineState.Listening;
    }

    public void Start()
    {
        _dispatcher.VerifyAccess();
        if (_settings.LoadError is { } loadError)
        {
            Log(loadError);
            return;
        }

        if (_process is { } previous)
        {
            if (!previous.HasExited)
            {
                return;
            }

            _process = null;
            previous.Dispose();
            RemoveStartupConfig();
        }

        // The fallback (autovideosink + decodebin) only makes sense for the
        // attempt that failed: without this reset, a whole session would stay on
        // non-accelerated software decoding after a startup incident.
        if (!_startingFallback && _retriedWithFallbackSink)
        {
            if (_preferredSink is not null)
            {
                _settings.VideoSink = _preferredSink;
            }

            if (_preferredDecoder is not null)
            {
                _settings.VideoDecoder = _preferredDecoder;
            }

            _preferredSink = null;
            _preferredDecoder = null;
            _retriedWithFallbackSink = false;
        }

        var path = EngineLocator.Find(_settings.EnginePath);
        if (path is null)
        {
            State = EngineState.Stopped;
            Changed?.Invoke();
            return;
        }

        EnginePath = path;
        _stopping = false;
        _startedAt = DateTime.UtcNow;

        var psi = new ProcessStartInfo
        {
            FileName = path,
            WorkingDirectory = Path.GetDirectoryName(path) ?? ".",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        // The MSYS2 binary needs its DLLs (GStreamer, OpenSSL, plist...).
        var gstBin = EngineLocator.GStreamerBinDirectory(path);
        psi.Environment["PATH"] = gstBin + ";" + (Environment.GetEnvironmentVariable("PATH") ?? "");

        // Plugins shipped next to the engine: GStreamer is pointed at that folder
        // only, so a local MSYS2 install can neither help nor get in the way.
        var gstPlugins = EngineLocator.GStreamerPluginDirectory(path);
        if (gstPlugins is not null)
        {
            psi.Environment["GST_PLUGIN_SYSTEM_PATH_1_0"] = gstPlugins;
            psi.Environment["GST_PLUGIN_PATH_1_0"] = gstPlugins;
        }

        // Explicit hardware decoding (d3d11) unless asked otherwise: it is what
        // guarantees a smooth picture at 1080p60.
        var decoder = string.IsNullOrWhiteSpace(_settings.VideoDecoder)
            ? EngineLocator.PreferredDecoder(gstPlugins ?? Path.Combine(gstBin, "..", "lib", "gstreamer-1.0"))
            : _settings.VideoDecoder;

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => Log(e.Data);
        process.ErrorDataReceived += (_, e) => Log(e.Data);
        process.Exited += (_, _) =>
        {
            _dispatcher.BeginInvoke(new Action(() => OnProcessExited(process)));
        };

        try
        {
            // An explicit empty startup file prevents UxPlay from inheriting access rules.
            _startupConfigPath = Path.GetTempFileName();
            psi.ArgumentList.Add("-rc");
            psi.ArgumentList.Add(_startupConfigPath);
            foreach (var arg in _settings.BuildEngineArguments(decoder))
            {
                psi.ArgumentList.Add(arg);
            }

            if (!process.Start())
            {
                throw new InvalidOperationException("Could not start uxplay.exe.");
            }

            _process = process;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            LaunchVersion++;
            State = EngineState.Listening;
            Log($"Engine started: {path} (name \"{ServerName}\", ports {_settings.Port}-{_settings.Port + 2}, " +
                $"{_settings.EffectiveResolution} @ {_settings.EffectiveFps} fps, decoder {decoder})");
            _ = VerifyPortsAsync(process);
        }
        catch (Exception ex)
        {
            Log("Engine start error: " + ex.Message);
            if (ReferenceEquals(_process, process))
            {
                Stop();
            }
            else
            {
                process.Dispose();
                RemoveStartupConfig();
                State = EngineState.Stopped;
            }
        }

        Changed?.Invoke();
    }

    public bool Stop()
    {
        _dispatcher.VerifyAccess();
        if (_process is { } process)
        {
            _stopping = true;
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    if (!process.WaitForExit(3000))
                    {
                        Log("The engine did not stop in time.");
                        return false;
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                if (!process.HasExited)
                {
                    Log("Could not stop the engine: " + ex.Message);
                    return false;
                }
            }

            _process = null;
            process.Dispose();
            RemoveStartupConfig();
        }

        State = EngineState.Stopped;
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Forced client disconnect: the AirPlay session belongs to the engine, so it
    /// is ended by restarting the receiver. The iPhone then shows "Screen
    /// Mirroring" as stopped.
    /// </summary>
    public bool DisconnectClient()
    {
        var wasListening = State is EngineState.Listening or EngineState.Streaming;
        if (!Stop())
        {
            return false;
        }

        if (wasListening)
        {
            Start();
        }

        return true;
    }

    public void Restart()
    {
        if (Stop())
        {
            Start();
        }
    }

    /// <summary>
    /// A few seconds after startup, checks that the engine really opened its
    /// sockets. Without mDNS (UDP 5353) the iPhone does not see the PC, and uxplay
    /// does not report it: this check is the only clue available.
    /// </summary>
    private async Task VerifyPortsAsync(Process process)
    {
        await Task.Delay(2500).ConfigureAwait(false);
        await _dispatcher.InvokeAsync(() => VerifyPorts(process));
    }

    private void VerifyPorts(Process process)
    {
        if (!ReferenceEquals(process, _process) || _stopping || process.HasExited)
        {
            return;
        }

        var (ok, text) = PortCheck.Describe(process.Id, _settings.Port);
        Log(text);

        if (PortCheck.MdnsBound(process.Id))
        {
            _mdnsRetries = 0;
            return;
        }

        // Binding port 5353 is a race with the other mDNS responders on the
        // machine: when the engine loses, it stays alive but invisible to the
        // iPhone, with no error message. Retry instead of letting it go.
        if (_mdnsRetries < 2)
        {
            _mdnsRetries++;
            Log($"mDNS unavailable (port 5353 already taken by {PortCheck.MdnsOwners(process.Id)}): " +
                $"restarting the engine ({_mdnsRetries}/2).");
            Restart();
            return;
        }

        Log(PortCheck.FailureHint);
        if (!ok)
        {
            Log($"Ports still missing after {_mdnsRetries} restarts.");
        }
    }

    private void OnProcessExited(Process process)
    {
        if (!ReferenceEquals(process, _process))
        {
            return;
        }

        _process = null;
        process.Dispose();
        RemoveStartupConfig();
        State = EngineState.Stopped;

        var lived = DateTime.UtcNow - _startedAt;
        var sinkFailed = _settings.VideoSink != "autovideosink" && lived < TimeSpan.FromSeconds(6);

        if (!_stopping && sinkFailed && !_retriedWithFallbackSink)
        {
            // The configured videosink or decoder does not exist in this
            // GStreamer: retry once with the automatic choices.
            _retriedWithFallbackSink = true;
            _preferredSink ??= _settings.VideoSink;
            _preferredDecoder ??= _settings.VideoDecoder;
            Log($"The videosink \"{_settings.VideoSink}\" failed, retrying with autovideosink.");
            _settings.VideoSink = "autovideosink";
            _settings.VideoDecoder = "decodebin";
            _startingFallback = true;
            try
            {
                Start();
            }
            finally
            {
                _startingFallback = false;
            }

            return;
        }

        Log("The engine stopped.");
        Changed?.Invoke();
    }

    private void RemoveStartupConfig()
    {
        if (_startupConfigPath is not { } configPath)
        {
            return;
        }

        _startupConfigPath = null;
        try
        {
            File.Delete(configPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log("Could not remove the temporary engine configuration: " + ex.Message);
        }
    }

    private void Log(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        LogReceived?.Invoke(line.TrimEnd());
    }

    public void Dispose() => Stop();
}
