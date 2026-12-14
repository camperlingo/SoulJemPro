using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace SoulJemApp.Services;

public sealed record FfmpegNativeResolution(
    string RootPath,
    bool IsPortable,
    bool IsConsistentAbiSet,
    string Diagnostic);

public sealed record FfmpegCliResolution(
    string? Directory,
    string? FfmpegPath,
    string? FfprobePath)
{
    public bool IsComplete =>
        !string.IsNullOrWhiteSpace(Directory) &&
        !string.IsNullOrWhiteSpace(FfmpegPath) &&
        !string.IsNullOrWhiteSpace(FfprobePath);
}

/// <summary>
/// Risoluzione centralizzata, idempotente e cross-platform per:
/// 1) Librerie native FFmpeg (FFmpeg.AutoGen / MpvLiteEngine) con verifica coerenza ABI.
/// 2) Coppia eseguibili CLI ffmpeg + ffprobe (post-processing e verifica output).
/// </summary>
public static class FfmpegPathResolver
{
    private static readonly object ConfigLock = new();
    private static FfmpegNativeResolution? _cachedNative;

    public static FfmpegNativeResolution ConfigureNativeLibraries(string? baseDirectory = null)
    {
        lock (ConfigLock)
        {
            if (_cachedNative is not null && baseDirectory is null)
                return _cachedNative;

            var resolution = ResolveNativeLibraries(baseDirectory ?? AppContext.BaseDirectory);
            ffmpeg.RootPath = resolution.RootPath;

            if (baseDirectory is null)
                _cachedNative = resolution;

            Console.WriteLine($"[FFMPEG RESOLVER] {resolution.Diagnostic}");
            return resolution;
        }
    }

    public static FfmpegNativeResolution ResolveNativeLibraries(string appBaseDir)
    {
        string normalizedAppDir = Path.GetFullPath(appBaseDir);

        int expectedAvFormat = GetExpectedLibraryVersion("avformat");
        int expectedAvCodec = GetExpectedLibraryVersion("avcodec");
        int expectedAvUtil = GetExpectedLibraryVersion("avutil");

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            if (HasConsistentWindowsSet(normalizedAppDir, expectedAvFormat, expectedAvCodec, expectedAvUtil))
            {
                return new FfmpegNativeResolution(
                    normalizedAppDir,
                    IsPortable: true,
                    IsConsistentAbiSet: true,
                    Diagnostic: $"Windows portabile ABI OK (avformat-{expectedAvFormat}, avcodec-{expectedAvCodec}, avutil-{expectedAvUtil}) in '{normalizedAppDir}'.");
            }

            foreach (string candidate in GetSystemPathDirectories())
            {
                if (HasConsistentWindowsSet(candidate, expectedAvFormat, expectedAvCodec, expectedAvUtil))
                {
                    return new FfmpegNativeResolution(
                        candidate,
                        IsPortable: false,
                        IsConsistentAbiSet: true,
                        Diagnostic: $"Windows sistema ABI OK in '{candidate}'.");
                }
            }

            // Non impostare mai un percorso Linux su Windows
            return new FfmpegNativeResolution(
                normalizedAppDir,
                IsPortable: false,
                IsConsistentAbiSet: false,
                Diagnostic: $"Windows: set nativo completo (avformat-{expectedAvFormat}/avcodec-{expectedAvCodec}/avutil-{expectedAvUtil}) non trovato; mantenuto '{normalizedAppDir}'.");
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            if (HasConsistentLinuxSet(normalizedAppDir, expectedAvFormat, expectedAvCodec, expectedAvUtil, strictAbi: true))
            {
                return new FfmpegNativeResolution(
                    normalizedAppDir,
                    IsPortable: true,
                    IsConsistentAbiSet: true,
                    Diagnostic: $"Linux portabile ABI OK (so.{expectedAvFormat}/{expectedAvCodec}/{expectedAvUtil}) in '{normalizedAppDir}'.");
            }

            if (HasConsistentLinuxSet(normalizedAppDir, expectedAvFormat, expectedAvCodec, expectedAvUtil, strictAbi: false))
            {
                return new FfmpegNativeResolution(
                    normalizedAppDir,
                    IsPortable: true,
                    IsConsistentAbiSet: false,
                    Diagnostic: $"Linux portabile presente in '{normalizedAppDir}' (versione ABI da verificare rispetto a {expectedAvFormat}/{expectedAvCodec}/{expectedAvUtil}).");
            }

            string[] linuxCandidates =
            {
                "/usr/lib/x86_64-linux-gnu",
                "/usr/lib64",
                "/usr/lib"
            };

            foreach (string candidate in linuxCandidates)
            {
                if (HasConsistentLinuxSet(candidate, expectedAvFormat, expectedAvCodec, expectedAvUtil, strictAbi: true))
                {
                    return new FfmpegNativeResolution(
                        candidate,
                        IsPortable: false,
                        IsConsistentAbiSet: true,
                        Diagnostic: $"Linux sistema ABI OK in '{candidate}'.");
                }
            }

            foreach (string candidate in linuxCandidates)
            {
                if (HasConsistentLinuxSet(candidate, expectedAvFormat, expectedAvCodec, expectedAvUtil, strictAbi: false))
                {
                    return new FfmpegNativeResolution(
                        candidate,
                        IsPortable: false,
                        IsConsistentAbiSet: false,
                        Diagnostic: $"Linux sistema fallback in '{candidate}' (set libav* presente).");
                }
            }

            return new FfmpegNativeResolution(
                "/usr/lib/x86_64-linux-gnu",
                IsPortable: false,
                IsConsistentAbiSet: false,
                Diagnostic: "Linux: nessuna libreria libav* trovata nei percorsi standard; fallback '/usr/lib/x86_64-linux-gnu'.");
        }

        return new FfmpegNativeResolution(
            normalizedAppDir,
            IsPortable: false,
            IsConsistentAbiSet: false,
            Diagnostic: $"Piattaforma non certificata: mantenuto '{normalizedAppDir}'.");
    }

    public static FfmpegCliResolution ResolveCliExecutables(string? appBaseDir = null, string? userBinDir = null)
    {
        bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        string ffmpegName = isWindows ? "ffmpeg.exe" : "ffmpeg";
        string ffprobeName = isWindows ? "ffprobe.exe" : "ffprobe";

        var candidateDirs = new List<string>();

        string baseDir = appBaseDir ?? AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(baseDir))
            candidateDirs.Add(baseDir);

        if (!string.IsNullOrWhiteSpace(userBinDir))
            candidateDirs.Add(userBinDir);

        candidateDirs.AddRange(GetSystemPathDirectories());

        var seen = new HashSet<string>(isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (string rawDir in candidateDirs)
        {
            if (string.IsNullOrWhiteSpace(rawDir) || !Directory.Exists(rawDir))
                continue;

            string dir;
            try { dir = Path.GetFullPath(rawDir); }
            catch { continue; }

            if (!seen.Add(dir))
                continue;

            string ff = Path.Combine(dir, ffmpegName);
            string fp = Path.Combine(dir, ffprobeName);
            if (File.Exists(ff) && File.Exists(fp))
                return new FfmpegCliResolution(dir, ff, fp);
        }

        return new FfmpegCliResolution(null, null, null);
    }

    private static int GetExpectedLibraryVersion(string libraryName)
    {
        try
        {
            if (ffmpeg.LibraryVersionMap.TryGetValue(libraryName, out int ver))
                return ver;
        }
        catch
        {
        }
        return -1;
    }

    private static bool HasConsistentWindowsSet(string dir, int avFormat, int avCodec, int avUtil)
    {
        if (!Directory.Exists(dir))
            return false;

        if (avFormat > 0 && avCodec > 0 && avUtil > 0)
        {
            return File.Exists(Path.Combine(dir, $"avformat-{avFormat}.dll")) &&
                   File.Exists(Path.Combine(dir, $"avcodec-{avCodec}.dll")) &&
                   File.Exists(Path.Combine(dir, $"avutil-{avUtil}.dll"));
        }

        return Directory.EnumerateFiles(dir, "avformat-*.dll").Any() &&
               Directory.EnumerateFiles(dir, "avcodec-*.dll").Any() &&
               Directory.EnumerateFiles(dir, "avutil-*.dll").Any();
    }

    private static bool HasConsistentLinuxSet(string dir, int avFormat, int avCodec, int avUtil, bool strictAbi)
    {
        if (!Directory.Exists(dir))
            return false;

        if (strictAbi && avFormat > 0 && avCodec > 0 && avUtil > 0)
        {
            return File.Exists(Path.Combine(dir, $"libavformat.so.{avFormat}")) &&
                   File.Exists(Path.Combine(dir, $"libavcodec.so.{avCodec}")) &&
                   File.Exists(Path.Combine(dir, $"libavutil.so.{avUtil}"));
        }

        return Directory.EnumerateFiles(dir, "libavformat.so.*").Any() &&
               Directory.EnumerateFiles(dir, "libavcodec.so.*").Any() &&
               Directory.EnumerateFiles(dir, "libavutil.so.*").Any();
    }

    private static IEnumerable<string> GetSystemPathDirectories()
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
            yield break;

        foreach (string entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!string.IsNullOrWhiteSpace(entry))
                yield return entry;
        }
    }
}
