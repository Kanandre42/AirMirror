using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AirMirror.Services;

namespace AirMirror;

/// <summary>
/// Diagnostic run with "AirMirror.exe --selftest": checks the engine, the audio
/// device and the Win32 layer without opening a window.
/// </summary>
internal static class SelfTest
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);

    public static int Run()
    {
        AttachConsole(-1);

        var report = new StringBuilder();
        var failures = 0;

        void Check(string name, bool ok, string detail = "")
        {
            if (!ok)
            {
                failures++;
            }

            var line = $"[{(ok ? "OK  " : "FAIL")}] {name}{(detail.Length > 0 ? " — " + detail : "")}";
            report.AppendLine(line);
            Console.WriteLine(line);
        }

        // 1. Settings: JSON round-trip (written through the atomic temp file).
        var temp = Path.Combine(Path.GetTempPath(), $"airmirror-selftest-{Guid.NewGuid():N}.json");
        var settings = new AppSettings { DeviceName = "Test-PC", Port = 47100 };
        var saved = settings.Save(temp);
        var reloaded = AppSettings.Load(temp);
        Check("Settings persisted", saved && reloaded.DeviceName == "Test-PC" && reloaded.Port == 47100);
        File.Delete(temp);

        // 1a. A damaged file blocks ordinary saves until access settings are recovered explicitly.
        var corrupt = Path.Combine(Path.GetTempPath(), $"airmirror-selftest-{Guid.NewGuid():N}.json");
        const string damagedJson = "{ not json";
        File.WriteAllText(corrupt, damagedJson);
        var recovered = AppSettings.Load(corrupt);
        Check("Damaged settings require access recovery",
            recovered.LoadError is not null && !recovered.Save(corrupt) &&
            File.ReadAllText(corrupt) == damagedJson && AppSettings.Load(corrupt).LoadError is not null);
        recovered.Password = "test-password";
        var recoverySaved = recovered.Save(corrupt, recover: true);
        var setAside = Directory.GetFiles(Path.GetDirectoryName(corrupt)!, Path.GetFileName(corrupt) + ".corrupt-*");
        var recoveredOnDisk = AppSettings.Load(corrupt);
        Check("Explicit recovery preserves the previous file",
            recoverySaved && recoveredOnDisk.LoadError is null && recoveredOnDisk.Password == recovered.Password &&
            setAside.Length == 1 && File.ReadAllText(setAside[0]) == damagedJson);
        File.Delete(corrupt);
        foreach (var file in setAside)
        {
            File.Delete(file);
        }

        var args = reloaded.BuildEngineArguments("d3d11h264dec");
        Check("Engine arguments", args.Contains("-vsync") && args.Contains("-p") && args.Contains("-vd"),
            string.Join(' ', args));
        Check("Dropped connections close the mirror window", args.Contains("-nofreeze"));

        // 1b. Video quality profiles.
        var fluid = QualityProfile.ById("fluid");
        var eco = QualityProfile.ById("eco");
        Check("Video quality profiles", QualityProfile.All.Length >= 4 &&
                                          fluid is { Fps: 60, Resolution: "1920x1080" } &&
                                          eco is { Fps: 30, Resolution: "1280x720" },
            string.Join(", ", Array.ConvertAll(QualityProfile.All, p => p.Short)));

        // 1c. Access control: password and device allow-list reach the engine.
        var guarded = new AppSettings
        {
            Password = "secret123",
            RestrictClients = true,
            AllowedDeviceIds = { "AA:BB", "CC:DD" }
        };
        var guardedArgs = guarded.BuildEngineArguments();
        Check("Access control arguments",
            guardedArgs.Contains("-pw") && guardedArgs.Contains("secret123") &&
            guardedArgs.Contains("-restrict") &&
            guardedArgs.Count(a => a == "-allow") == 2,
            "-pw … -restrict -allow AA:BB -allow CC:DD");

        File.WriteAllText(corrupt, """{"RestrictClients":true,"AllowedDeviceIds":[]}""");
        Check("Empty restricted allow-list requires recovery", AppSettings.Load(corrupt).LoadError is not null);
        File.Delete(corrupt);

        // The engine enforces its own minimum password length: never pass an empty -pw.
        var noPassword = new AppSettings().BuildEngineArguments();
        Check("No empty password argument", !noPassword.Contains("-pw"));

        var profileArgs = new AppSettings { Quality = "minimal" }.BuildEngineArguments();
        var fpsIndex = profileArgs.IndexOf("-fps");
        var resIndex = profileArgs.IndexOf("-s");
        Check("Profile applied to arguments",
            fpsIndex >= 0 && profileArgs[fpsIndex + 1] == "60" &&
            resIndex >= 0 && profileArgs[resIndex + 1] == "1280x720",
            "minimal → 1280x720 @ 60 fps");

        // 1c-bis. A measurement that never got an answer, or whose link rate is
        // unknown, must not be turned into a lower profile.
        var silent = new NetworkSample("192.0.2.1", false, 0, 0, 0, 0, 100, 0, true, ResponseCount: 0);
        Check("No reply leaves quality unchanged", QualityProfile.Recommend(silent) is null);

        var zero = new NetworkSample("192.0.2.1", false, 0, 0, 0, 0, 0, 1000, true, ResponseCount: 8);
        Check("Zero-millisecond replies count as a measurement",
            zero.HasResponse && zero.LossKnown && QualityProfile.Recommend(zero) == "fluid");

        var unknownSpeed = new NetworkSample("192.0.2.1", false, 5, 12, 18, 2, 0, 0, true, ResponseCount: 8);
        Check("Unknown link rate is not read as slow", QualityProfile.Recommend(unknownSpeed) == "fluid",
            QualityProfile.Recommend(unknownSpeed) ?? "null");

        var tcpLatency = new NetworkSample("192.0.2.1", false, 5, 10, 12, 1, 100, 1000, true, ResponseCount: 1, ViaTcp: true);
        Check("TCP latency ignores ICMP loss", QualityProfile.Recommend(tcpLatency) == "fluid",
            QualityProfile.Recommend(tcpLatency) ?? "null");

        // 1d. Network latency measurement (to the connected iPhone, otherwise the gateway).
        var sample = QualityProbe.MeasureAsync(settings.Port).GetAwaiter().GetResult();
        Check("Network latency measurement", sample is not null,
            sample is null
                ? "no reachable target"
                : $"{sample.Peer}: avg {sample.AvgMs:0} ms, jitter {sample.JitterMs:0.0} ms, " +
                  $"loss {(sample.LossKnown ? sample.LossPercent.ToString("0") + " %" : "unknown")}, " +
                  $"link {sample.LinkMbps:0} Mbit/s → " +
                  (QualityProfile.Recommend(sample) is { } rec
                      ? QualityProfile.ById(rec).Short
                      : "not measurable (profile kept)"));

        // 2. AirPlay engine.
        var enginePath = EngineLocator.Find(settings.EnginePath);
        Check("uxplay.exe engine found", enginePath is not null, enginePath ?? "missing");

        if (enginePath is not null)
        {
            var gst = EngineLocator.GStreamerBinDirectory(enginePath);
            Check("GStreamer DLLs available", EngineLocator.HasGStreamer(gst), gst);
        }

        // 3. Audio output (Core Audio).
        var audio = new AudioOutput();
        Check("Default audio device", audio.IsAvailable);

        if (audio.IsAvailable)
        {
            var volume = audio.Volume;
            var muted = audio.Muted;

            // Write a different level and read it back: setting the current value
            // again would pass even with a completely broken setter.
            var testLevel = volume >= 0.5 ? 0.4 : 0.6;
            audio.Volume = testLevel;
            var readBack = audio.Volume;
            audio.Volume = volume;
            audio.Muted = muted;

            Check("Volume read/write", Math.Abs(readBack - testLevel) < 0.05,
                $"set {Math.Round(testLevel * 100)} %, read back {Math.Round(readBack * 100)} %" +
                $"{(muted ? ", muted" : "")}");
        }

        // 5. Engine socket check (missing mDNS is a silent failure).
        var (portsOk, portsText) = PortCheck.Describe(0, settings.Port);
        Check("Engine port check",
            portsText.Contains("47101") && portsText.Contains("5353"),
            portsText + (portsOk ? "" : " (no engine running: expected when not receiving)"));

        // 5b. The check must tell processes apart: otherwise it would report
        // another program's port as the engine's (the shared mDNS case).
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var probePort = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        var own = PortCheck.TcpListening(Environment.ProcessId, probePort);
        var foreign = PortCheck.TcpListening(Environment.ProcessId + 1, probePort);
        probe.Stop();
        Check("Per-process port check", own && !foreign,
            $"port {probePort}: seen for this process, not for another");

        // 4. Win32 layer.
        var windows = MirrorWindow.CountVisibleTopLevel();
        Check("Window enumeration", windows > 0, $"{windows} visible windows");

        var logPath = Path.Combine(AppContext.BaseDirectory, "selftest.log");
        try
        {
            File.WriteAllText(logPath, report.ToString(), Encoding.UTF8);
            Console.WriteLine($"Report: {logPath}");
        }
        catch
        {
            // The report is not critical.
        }

        Console.WriteLine(failures == 0 ? "RESULT: OK" : $"RESULT: {failures} failure(s)");
        return failures;
    }
}
