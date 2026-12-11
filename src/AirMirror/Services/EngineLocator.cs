using System;
using System.IO;
using System.Linq;

namespace AirMirror.Services;

/// <summary>Locates uxplay.exe (the AirPlay engine) on the machine.</summary>
public static class EngineLocator
{
    public static string? Find(string? overridePath)
    {
        foreach (var candidate in EnumerateCandidates(overridePath))
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    private static System.Collections.Generic.IEnumerable<string?> EnumerateCandidates(string? overridePath)
    {
        yield return overridePath;

        var baseDir = AppContext.BaseDirectory;

        // 1. Engine shipped with the application.
        yield return Path.Combine(baseDir, "engine", "uxplay.exe");
        yield return Path.Combine(baseDir, "uxplay.exe");

        // 2. "engine\" folder of the repository (running from bin\Debug\...).
        var dir = new DirectoryInfo(baseDir);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            yield return Path.Combine(dir.FullName, "engine", "uxplay.exe");
        }

        // 3. Standard MSYS2 installation (see scripts/build-engine.sh).
        yield return @"C:\msys64\ucrt64\bin\uxplay.exe";
        yield return @"C:\msys64\mingw64\bin\uxplay.exe";

        // 4. PATH.
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var part in path.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            yield return Path.Combine(part.Trim(), "uxplay.exe");
        }
    }

    /// <summary>
    /// Folder holding the GStreamer/OpenSSL DLLs uxplay.exe needs.
    /// UxPlay built under MSYS2 loads them from C:\msys64\ucrt64\bin.
    /// </summary>
    public static string GStreamerBinDirectory(string enginePath)
    {
        var engineDir = Path.GetDirectoryName(enginePath) ?? "";

        if (HasGStreamer(engineDir))
        {
            return engineDir;
        }

        const string msys = @"C:\msys64\ucrt64\bin";
        if (HasGStreamer(msys))
        {
            return msys;
        }

        return engineDir;
    }

    /// <summary>
    /// Bundled GStreamer plugins living next to the engine (engine\gstreamer-1.0),
    /// so a clean PC needs no MSYS2 installation at all.
    /// </summary>
    public static string? GStreamerPluginDirectory(string enginePath)
    {
        var dir = Path.Combine(Path.GetDirectoryName(enginePath) ?? "", "gstreamer-1.0");
        return Directory.Exists(dir) ? dir : null;
    }

    /// <summary>
    /// H.264 decoder to request from the engine. UxPlay uses <c>decodebin</c> by
    /// default, which picks <c>d3d12h264dec</c> (rank 258) — advised against by
    /// UxPlay's documentation on some NVIDIA cards. The stable DXVA path
    /// <c>d3d11h264dec</c> is forced when its plugin is present: measured at
    /// ~2 ms per frame in 1080p, against ~87 ms with software decoding.
    /// </summary>
    public static string PreferredDecoder(string pluginDirectory)
    {
        try
        {
            return Directory.Exists(pluginDirectory) &&
                   Directory.EnumerateFiles(pluginDirectory, "libgstd3d11.dll").Any()
                ? "d3d11h264dec"
                : "decodebin";
        }
        catch
        {
            return "decodebin";
        }
    }

    /// <summary>True if the folder holds the GStreamer DLLs (MinGW name: libgstreamer-*).</summary>
    public static bool HasGStreamer(string directory)
    {
        try
        {
            return Directory.Exists(directory) &&
                   Directory.EnumerateFiles(directory, "*gstreamer-1.0-0.dll").Any();
        }
        catch
        {
            return false;
        }
    }
}
