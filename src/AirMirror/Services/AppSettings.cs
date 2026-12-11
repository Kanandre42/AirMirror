using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AirMirror.Services;

/// <summary>Settings persisted in %APPDATA%\AirMirror\settings.json.</summary>
public sealed class AppSettings
{
    public string DeviceName { get; set; } = Environment.MachineName;
    public int Port { get; set; } = 47100;
    public string EnginePath { get; set; } = "";
    public string VideoSink { get; set; } = "d3d11videosink force-aspect-ratio=true";
    public string AudioSink { get; set; } = "wasapisink";
    public string Resolution { get; set; } = "1920x1080";
    public int Fps { get; set; } = 60;
    public bool KeepMirrorOnTop { get; set; }
    public bool FitIPhoneWindow { get; set; } = true;

    /// <summary>
    /// Quality profile: "auto", "fluid", "minimal", "balanced", "eco",
    /// or empty / "custom" to use Resolution/Fps as they are (legacy format).
    /// </summary>
    public string Quality { get; set; } = "";

    /// <summary>Profile chosen by the last network measurement (automatic mode).</summary>
    public string AutoProfile { get; set; } = "";

    /// <summary>Forced H.264 decoder ("" = d3d11 if available, otherwise decodebin).</summary>
    public string VideoDecoder { get; set; } = "";

    /// <summary>
    /// true = no timestamp synchronisation (<c>-vsync no</c>): minimum latency
    /// but network jitter shows in the picture.
    /// false (default) = frame timed by timestamps: smoother.
    /// </summary>
    public bool LowLatency { get; set; }

    /// <summary>AirPlay password (<c>-pw</c>). Empty = anyone on the network can connect.</summary>
    public string Password { get; set; } = "";

    /// <summary>When true, only the devices in <see cref="AllowedDeviceIds"/> may connect (<c>-restrict</c>).</summary>
    public bool RestrictClients { get; set; }

    /// <summary>Allowed client device IDs (<c>-allow</c>). UxPlay prints them in the engine log.</summary>
    public List<string> AllowedDeviceIds { get; set; } = new();

    public bool UsesCustomQuality => Quality is "" or "custom";

    /// <summary>Effective profile (automatic mode is resolved by the network measurement).</summary>
    public QualityProfile EffectiveProfile => UsesCustomQuality
        ? new QualityProfile("custom", "Custom", Resolution, Fps)
        : QualityProfile.ById(Quality == "auto"
            ? (string.IsNullOrEmpty(AutoProfile) ? "fluid" : AutoProfile)
            : Quality);

    public string EffectiveResolution => UsesCustomQuality ? Resolution : EffectiveProfile.Resolution;

    public int EffectiveFps => UsesCustomQuality ? Fps : EffectiveProfile.Fps;

    [JsonIgnore]
    public string? LoadError { get; private set; }

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AirMirror", "settings.json");

    public static AppSettings Load(string? path = null)
    {
        try
        {
            var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path ?? FilePath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return (loaded ?? throw new JsonException("Missing settings object.")).Normalized();
        }
        catch (FileNotFoundException)
        {
            return new AppSettings();
        }
        catch (DirectoryNotFoundException)
        {
            return new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new AppSettings
            {
                LoadError = $"Settings could not be read ({ex.GetType().Name}). Reception is stopped until access settings are saved."
            };
        }
    }

    /// <summary>Writes settings atomically. An explicit recovery also backs up the old file.</summary>
    public bool Save(string? path = null, bool recover = false)
    {
        if (LoadError is not null && !recover)
        {
            return false;
        }

        var file = path ?? FilePath;
        var temp = $"{file}.{Guid.NewGuid():N}.tmp";

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
            File.WriteAllText(temp, JsonSerializer.Serialize(this,
                new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);

            if (LoadError is null)
            {
                File.Move(temp, file, overwrite: true);
            }
            else
            {
                try
                {
                    File.Replace(temp, file, $"{file}.corrupt-{Guid.NewGuid():N}");
                }
                catch (FileNotFoundException)
                {
                    File.Move(temp, file);
                }
            }

            LoadError = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                // Cleanup is best effort.
            }

            return false;
        }
    }

    /// <summary>Arguments passed to uxplay.exe.</summary>
    public List<string> BuildEngineArguments(string? decoder = null)
    {
        var name = string.IsNullOrWhiteSpace(DeviceName) ? Environment.MachineName : DeviceName.Trim();
        var port = Port is >= 1024 and <= 65532 ? Port : 47100;

        var args = new List<string>
        {
            "-n", name,
            // Fixed ports: required so the firewall rule stays valid.
            "-p", port.ToString()
        };

        // Access control is read by uxplay at startup only: a change needs a restart.
        var password = Password?.Trim() ?? "";
        if (password.Length > 0)
        {
            args.Add("-pw");
            args.Add(password);
        }

        var allowed = new List<string>();
        foreach (var id in AllowedDeviceIds ?? new List<string>())
        {
            var clean = id?.Trim();
            if (!string.IsNullOrEmpty(clean))
            {
                allowed.Add(clean);
            }
        }

        if (RestrictClients)
        {
            args.Add("-restrict");
            foreach (var id in allowed)
            {
                args.Add("-allow");
                args.Add(id);
            }
        }

        args.AddRange(new[]
        {
            // Windowed video output (never full screen at startup).
            "-vs", VideoSink,
            "-as", AudioSink,
            // Frame rate and resolution requested from the iPhone (quality profile).
            "-s", EffectiveResolution,
            "-fps", EffectiveFps.ToString(),
            // The iPhone sends its stream statistics (actual frames/s) to the engine.
            "-FPSdata",
            // Close frozen video windows after a dropped connection.
            "-nofreeze"
        });

        if (!string.IsNullOrWhiteSpace(decoder))
        {
            args.Add("-vd");
            args.Add(decoder);
        }

        args.Add("-vsync");
        if (LowLatency)
        {
            args.Add("no");
        }

        return args;
    }

    private AppSettings Normalized()
    {
        var password = Password?.Trim() ?? "";
        AllowedDeviceIds ??= new List<string>();
        if ((Password is { Length: > 0 } && !IsValidPassword(password)) ||
            (RestrictClients && !AllowedDeviceIds.Exists(id => !string.IsNullOrWhiteSpace(id))))
        {
            throw new JsonException("Invalid access settings.");
        }

        Password = password;
        return this;
    }

    public static bool IsValidPassword(string password) => password.Length >= 6 && !password.StartsWith('-');
}
