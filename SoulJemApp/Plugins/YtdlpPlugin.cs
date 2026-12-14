using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SoulJem.Ytdlp.Contracts;

namespace SoulJemApp.Plugins;

/// <summary>
/// Implementazione integrata di default/fallback del plugin YouTube (API v1).
/// Esegue un solo tentativo per invocazione usando esclusivamente IYtdlpPluginHost.
/// </summary>
public sealed class YtdlpPlugin : IYtdlpPlugin
{
    private const string FinalFileMarker = "__SOULJEM_FINAL_FILE__:";

    private static readonly Regex PercentRegex = new(@"(\d+(?:\.\d+)?)%", RegexOptions.Compiled);

    private static readonly HashSet<string> AllowedFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp3", "m4a", "flac", "wav"
    };

    private static readonly HashSet<string> AllowedSampleRates = new(StringComparer.Ordinal)
    {
        "44100", "48000"
    };

    private static readonly HashSet<string> AllowedBitrates = new(StringComparer.OrdinalIgnoreCase)
    {
        "320", "256", "192", "128"
    };

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly HashSet<string> ValidVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".webm", ".m4v", ".mov"
    };

    private readonly IYtdlpPluginHost _host;

    public int ContractVersion => 1;
    public string PluginVersion => "5.6.2-builtin";

    public YtdlpPlugin(IYtdlpPluginHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly Regex VideoIdRegex = new(@"^[A-Za-z0-9_-]{11}$", RegexOptions.Compiled);

    private static volatile string? _lastWorkingBrowser;

    private readonly struct TempAnonConsentCookie : IDisposable
    {
        private const string CookiePayload =
            "# Netscape HTTP Cookie File\n" +
            ".youtube.com\tTRUE\t/\tTRUE\t2147483647\tSOCS\tCAESEwgDEgk0ODE3Nzk3MjQaAml0IAEaBgiA_LyaBg\n";

        public string? FilePath { get; }
        private TempAnonConsentCookie(string? path) => FilePath = path;

        public static TempAnonConsentCookie Create()
        {
            try
            {
                string path = Path.Combine(Path.GetTempPath(), $"sj_yt_socs_{Guid.NewGuid():N}.txt");
                File.WriteAllText(path, CookiePayload, new System.Text.UTF8Encoding(false));
                return new TempAnonConsentCookie(path);
            }
            catch { return new TempAnonConsentCookie(null); }
        }

        public void Dispose()
        {
            if (string.IsNullOrEmpty(FilePath)) return;
            try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { }
        }
    }

    private static string ReadBrowserPreference(string ytdlpPath)
    {
        try
        {
            string? binDir = Path.GetDirectoryName(ytdlpPath);
            string? rootDir = binDir is not null ? Directory.GetParent(binDir)?.FullName : null;
            if (string.IsNullOrEmpty(rootDir)) return "auto";
            string prefPath = Path.Combine(rootDir, "yt_search_browser.txt");
            if (!File.Exists(prefPath)) return "auto";
            string raw = File.ReadAllText(prefPath).Trim().ToLowerInvariant();
            return raw is "auto" or "chrome" or "firefox" or "chromium" or "brave" or "edge" or "none" ? raw : "auto";
        }
        catch { return "auto"; }
    }

    private static List<string> ResolveBrowserCandidates(string preference)
    {
        if (preference == "none") return new List<string>();
        if (preference != "auto") return new List<string> { preference };

        var found = new List<string>();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (Directory.Exists(Path.Combine(local, "Google", "Chrome", "User Data"))) found.Add("chrome");
            if (Directory.Exists(Path.Combine(local, "Microsoft", "Edge", "User Data"))) found.Add("edge");
            if (Directory.Exists(Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data"))) found.Add("brave");
            if (Directory.Exists(Path.Combine(roaming, "Mozilla", "Firefox", "Profiles"))) found.Add("firefox");
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            if (Directory.Exists(Path.Combine(home, "Library/Application Support/Google/Chrome"))) found.Add("chrome");
            if (Directory.Exists(Path.Combine(home, "Library/Application Support/Firefox/Profiles"))) found.Add("firefox");
            if (Directory.Exists(Path.Combine(home, "Library/Application Support/BraveSoftware/Brave-Browser"))) found.Add("brave");
            if (Directory.Exists(Path.Combine(home, "Library/Application Support/Microsoft Edge"))) found.Add("edge");
        }
        else
        {
            if (Directory.Exists(Path.Combine(home, ".config/google-chrome"))) found.Add("chrome");
            if (Directory.Exists(Path.Combine(home, ".config/chromium"))) found.Add("chromium");
            if (Directory.Exists(Path.Combine(home, ".config/BraveSoftware/Brave-Browser"))) found.Add("brave");
            if (Directory.Exists(Path.Combine(home, ".config/microsoft-edge"))) found.Add("edge");
            if (Directory.Exists(Path.Combine(home, ".mozilla/firefox")) ||
                Directory.Exists(Path.Combine(home, "snap/firefox/common/.mozilla/firefox"))) found.Add("firefox");
        }

        string? cached = _lastWorkingBrowser;
        if (!string.IsNullOrEmpty(cached) && found.Remove(cached))
            found.Insert(0, cached);

        return found.Take(2).ToList();
    }

    public async Task<YtdlpResult<IReadOnlyList<YtdlpSearchResult>>> SearchAsync(
        string query,
        int maxResults = 9,
        IProgress<YtdlpProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Fail<IReadOnlyList<YtdlpSearchResult>>(YtdlpErrorCode.InvalidInput, "Query di ricerca vuota.");

        int clampedMax = Math.Clamp(maxResults, 1, 50);
        var tc = _host.GetToolchainSnapshot();
        string pref = ReadBrowserPreference(tc.YtdlpPath);
        var browsers = ResolveBrowserCandidates(pref);

        progress?.Report(new YtdlpProgress(YtdlpStage.Searching, null, "Ricerca su YouTube..."));

        foreach (string browser in browsers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (result, hardProtocolError) = await RunSingleSearchPassAsync(tc, query.Trim(), clampedMax, browser, cancellationToken).ConfigureAwait(false);
            if (hardProtocolError) return result;
            if (result.Success && result.Value is { Count: > 0 })
            {
                _lastWorkingBrowser = browser;
                return result;
            }
        }

        var (anonResult, _) = await RunSingleSearchPassAsync(tc, query.Trim(), clampedMax, null, cancellationToken).ConfigureAwait(false);
        return anonResult;
    }

    private async Task<(YtdlpResult<IReadOnlyList<YtdlpSearchResult>> Result, bool HardProtocolError)> RunSingleSearchPassAsync(
        YtdlpToolchain tc,
        string trimmedQuery,
        int clampedMax,
        string? browserCookies,
        CancellationToken cancellationToken)
    {
        using var anonCookie = browserCookies is null ? TempAnonConsentCookie.Create() : default;
        var args = BuildBaseArgs(tc);
        if (!string.IsNullOrEmpty(browserCookies))
        {
            args.Add("--cookies-from-browser");
            args.Add(browserCookies);
        }
        else if (!string.IsNullOrEmpty(anonCookie.FilePath))
        {
            args.Add("--cookies");
            args.Add(anonCookie.FilePath);
        }
        args.Add("--flat-playlist");
        args.Add("--dump-single-json");
        args.Add("--simulate");
        args.Add("--color");
        args.Add("never");
        args.Add("--");
        args.Add($"ytsearch{clampedMax}:{trimmedQuery}");

        var items = new List<YtdlpSearchResult>();
        bool receivedDocument = false;
        string? protocolError = null;

        var req = new YtdlpProcessRequest(tc.YtdlpPath, args, Timeout: TimeSpan.FromSeconds(60));
        var res = await _host.RunProcessAsync(
            req,
            onStdOutLine: line =>
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                if (receivedDocument) { protocolError = "Ricevuti documenti JSON multipli."; return; }
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object ||
                        !root.TryGetProperty("entries", out var entries) ||
                        entries.ValueKind != JsonValueKind.Array)
                    {
                        protocolError = "Risposta ricerca priva di entries valide.";
                        return;
                    }
                    receivedDocument = true;
                    foreach (var entry in entries.EnumerateArray())
                    {
                        if (entry.ValueKind != JsonValueKind.Object) { protocolError = "Elemento ricerca non valido."; continue; }
                        string title = GetString(entry, "title") ?? "Senza titolo";
                        string? url = GetString(entry, "webpage_url");
                        if (string.IsNullOrWhiteSpace(url)) url = GetString(entry, "url");
                        string? id = GetString(entry, "id");
                        if (!string.IsNullOrWhiteSpace(url) && !url.StartsWith("http", StringComparison.OrdinalIgnoreCase) && VideoIdRegex.IsMatch(url.Trim()))
                            url = $"https://www.youtube.com/watch?v={url.Trim()}";
                        if (string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(id) && VideoIdRegex.IsMatch(id.Trim()))
                            url = $"https://www.youtube.com/watch?v={id.Trim()}";
                        if (string.IsNullOrWhiteSpace(url)) continue;

                        string duration = GetString(entry, "duration_string") ?? FormatDuration(entry);
                        string? thumb = ExtractBestThumbnail(entry);
                        items.Add(new YtdlpSearchResult(title, url, duration, thumb));
                    }
                }
                catch { protocolError = "Documento JSON malformato o incompleto."; }
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (res.TimedOut)
            return (Fail<IReadOnlyList<YtdlpSearchResult>>(YtdlpErrorCode.Timeout, "Ricerca YouTube scaduta (timeout)."), browserCookies is null);

        if (res.ExitCode != 0)
        {
            var err = ClassifyProcessError(res.ExitCode, res.StdErrTail, res.StdOutTail);
            return (new YtdlpResult<IReadOnlyList<YtdlpSearchResult>>(null, err), false);
        }

        if (!receivedDocument || protocolError is not null)
            return (Fail<IReadOnlyList<YtdlpSearchResult>>(YtdlpErrorCode.OutputMissing, protocolError ?? "Risposta ricerca vuota o incompleta."), true);

        return (new YtdlpResult<IReadOnlyList<YtdlpSearchResult>>(items, null), false);
    }

    public async Task<YtdlpResult<string>> GetTitleFromUrlAsync(
        string url,
        IProgress<YtdlpProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidHttpUrl(url))
            return Fail<string>(YtdlpErrorCode.InvalidInput, "URL non valido.");

        var tc = _host.GetToolchainSnapshot();
        var args = BuildBaseArgs(tc);
        args.Add("--no-playlist");
        args.Add("--no-warnings");
        args.Add("--print");
        args.Add("%(title)s");
        args.Add(url.Trim());

        progress?.Report(new YtdlpProgress(YtdlpStage.RetrievingMetadata, null, "Lettura metadati brano..."));

        string? title = null;
        var req = new YtdlpProcessRequest(tc.YtdlpPath, args, Timeout: TimeSpan.FromSeconds(45));
        var res = await _host.RunProcessAsync(
            req,
            onStdOutLine: line =>
            {
                if (title is null && !string.IsNullOrWhiteSpace(line))
                    title = line.Trim();
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (res.TimedOut)
            return Fail<string>(YtdlpErrorCode.Timeout, "Recupero titolo scaduto (timeout).", res.ExitCode, res.StdErrTail);

        if (res.ExitCode != 0)
            return new YtdlpResult<string>(null, ClassifyProcessError(res.ExitCode, res.StdErrTail, res.StdOutTail));

        if (string.IsNullOrWhiteSpace(title))
            return Fail<string>(YtdlpErrorCode.OutputMissing, "Titolo non restituito da yt-dlp.", res.ExitCode, res.StdErrTail);

        return new YtdlpResult<string>(title, null);
    }

    public async Task<YtdlpResult<string>> DownloadOrSearchAsync(
        string query,
        string targetFolder,
        IProgress<YtdlpProgress>? progress = null,
        bool onlyAudio = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Fail<string>(YtdlpErrorCode.InvalidInput, "Query o URL vuoto.");

        string destFolder = string.IsNullOrWhiteSpace(targetFolder)
            ? _host.DefaultDownloadFolder
            : Path.GetFullPath(targetFolder);

        try
        {
            Directory.CreateDirectory(destFolder);
        }
        catch (UnauthorizedAccessException ex)
        {
            return Fail<string>(YtdlpErrorCode.PermissionDenied, $"Cartella destinazione non scrivibile: {ex.Message}");
        }
        catch (IOException ex)
        {
            return Fail<string>(YtdlpErrorCode.PermissionDenied, $"Impossibile preparare cartella destinazione: {ex.Message}");
        }

        var tc = _host.GetToolchainSnapshot();
        if (onlyAudio && string.IsNullOrWhiteSpace(tc.FfmpegDirectory))
            return Fail<string>(YtdlpErrorCode.FfmpegUnavailable, "FFmpeg/FFprobe non trovato per estrazione audio.");

        string jobId = Guid.NewGuid().ToString("N")[..12];
        string jobDir = Path.Combine(_host.JobsStagingRootFolder, jobId);
        Directory.CreateDirectory(jobDir);

        try
        {
            progress?.Report(new YtdlpProgress(YtdlpStage.Preparing, 0, "Preparazione download..."));

            string trimmedInput = query.Trim();
            string targetArg = IsValidHttpUrl(trimmedInput) || trimmedInput.StartsWith("ytsearch", StringComparison.OrdinalIgnoreCase)
                ? trimmedInput
                : $"ytsearch1:{trimmedInput}";

            string outputTemplate = Path.Combine(jobDir, "%(title).120B [%(id)s].%(ext)s");
            var args = BuildBaseArgs(tc);
            args.Add("--newline");
            args.Add("--color");
            args.Add("never");
            args.Add("--no-playlist");
            args.Add("--no-simulate");
            args.Add("--no-warnings");
            args.Add("--print");
            args.Add($"after_move:{FinalFileMarker}%(filepath)s");

            if (onlyAudio)
            {
                args.Add("-f");
                args.Add("bestaudio/best");
                args.Add("--extract-audio");
                args.Add("--audio-format");
                args.Add("mp3");
                args.Add("--audio-quality");
                args.Add("0");
            }
            else
            {
                args.Add("-f");
                args.Add("bestvideo[vcodec^=avc1][height<=720]+bestaudio[ext=m4a]/bestvideo[height<=720]+bestaudio/best[height<=720]/best");
                args.Add("--merge-output-format");
                args.Add("mp4");
                args.Add("--remux-video");
                args.Add("mp4");
            }

            args.Add("-o");
            args.Add(outputTemplate);
            args.Add("--");
            args.Add(targetArg);

            string? reportedPath = null;
            var req = new YtdlpProcessRequest(tc.YtdlpPath, args, WorkingDirectory: jobDir, Timeout: TimeSpan.FromMinutes(15));
            var res = await _host.RunProcessAsync(
                req,
                onStdOutLine: line =>
                {
                    if (line.StartsWith(FinalFileMarker, StringComparison.Ordinal))
                    {
                        reportedPath = line[FinalFileMarker.Length..].Trim();
                        return;
                    }

                    if (line.Contains("[ExtractAudio]", StringComparison.Ordinal) ||
                        line.Contains("[Merger]", StringComparison.Ordinal) ||
                        line.Contains("[VideoRemuxer]", StringComparison.Ordinal) ||
                        line.Contains("[Fixup", StringComparison.Ordinal))
                    {
                        progress?.Report(new YtdlpProgress(YtdlpStage.PostProcessing, null, "Elaborazione file..."));
                        return;
                    }

                    var m = PercentRegex.Match(line);
                    if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                    {
                        int clamped = Math.Clamp((int)Math.Round(pct), 0, 100);
                        progress?.Report(new YtdlpProgress(YtdlpStage.Downloading, clamped, $"Download {clamped}%"));
                    }
                },
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (res.TimedOut)
                return Fail<string>(YtdlpErrorCode.Timeout, "Download scaduto (timeout).", res.ExitCode, res.StdErrTail);

            if (res.ExitCode != 0)
                return new YtdlpResult<string>(null, ClassifyProcessError(res.ExitCode, res.StdErrTail, res.StdOutTail));

            var stagedCheck = ValidateStagedOutput(reportedPath, jobDir, onlyAudio ? ".mp3" : null, requireVideo: !onlyAudio);
            if (!stagedCheck.Success || stagedCheck.Value is null)
                return stagedCheck;

            string stagedFile = stagedCheck.Value;
            string published = PublishStagedFile(stagedFile, destFolder, Path.GetFileName(stagedFile), jobId, allowUniqueSuffixOnCollision: true, out var pubErr);
            if (pubErr is not null)
                return new YtdlpResult<string>(null, pubErr);

            return new YtdlpResult<string>(published, null);
        }
        finally
        {
            TryDeleteDirectory(jobDir);
        }
    }

    public async Task<YtdlpResult<string>> DownloadAudioCustomAsync(
        string url,
        string targetFolder,
        string fileName,
        string format,
        string bitrate,
        string hz,
        IProgress<YtdlpProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidHttpUrl(url))
            return Fail<string>(YtdlpErrorCode.InvalidInput, "URL YouTube non valido.");

        if (string.IsNullOrWhiteSpace(targetFolder))
            return Fail<string>(YtdlpErrorCode.InvalidInput, "Cartella destinazione non specificata.");

        string normalizedFormat = (format ?? string.Empty).Trim().ToLowerInvariant();
        if (!AllowedFormats.Contains(normalizedFormat))
            return Fail<string>(YtdlpErrorCode.InvalidInput, $"Formato audio non supportato: '{format}'.");

        string normalizedHz = (hz ?? string.Empty).Trim();
        if (!AllowedSampleRates.Contains(normalizedHz))
            return Fail<string>(YtdlpErrorCode.InvalidInput, $"Frequenza di campionamento non supportata: '{hz}'.");

        bool isLossless = normalizedFormat is "flac" or "wav";
        string? normalizedBitrate = null;
        bool isVbr = false;

        if (!isLossless)
        {
            string rawBr = (bitrate ?? string.Empty).Trim();
            if (rawBr.Contains("VBR", StringComparison.OrdinalIgnoreCase))
            {
                isVbr = true;
            }
            else if (AllowedBitrates.Contains(rawBr))
            {
                normalizedBitrate = rawBr;
            }
            else
            {
                return Fail<string>(YtdlpErrorCode.InvalidInput, $"Bitrate non supportato: '{bitrate}'.");
            }
        }

        if (!TryValidateBaseFileName(fileName, out string cleanBaseName, out string nameErr))
            return Fail<string>(YtdlpErrorCode.InvalidInput, nameErr);

        string destFolder = Path.GetFullPath(targetFolder);
        try
        {
            Directory.CreateDirectory(destFolder);
        }
        catch (Exception ex)
        {
            return Fail<string>(YtdlpErrorCode.PermissionDenied, $"Cartella destinazione non accessibile: {ex.Message}");
        }

        string desiredFileName = $"{cleanBaseName}.{normalizedFormat}";
        string intendedDestPath = Path.Combine(destFolder, desiredFileName);

        // Ottimizzazione preventiva: evita download se il file esiste già (l'arbitro definitivo resta File.Move overwrite=false)
        if (File.Exists(intendedDestPath))
            return Fail<string>(YtdlpErrorCode.OutputConflict, $"Il file '{desiredFileName}' esiste già nella cartella selezionata.");

        var tc = _host.GetToolchainSnapshot();
        if (string.IsNullOrWhiteSpace(tc.FfmpegDirectory))
            return Fail<string>(YtdlpErrorCode.FfmpegUnavailable, "FFmpeg/FFprobe non trovato.");

        bool isWin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        string ffmpegExe = Path.Combine(tc.FfmpegDirectory, isWin ? "ffmpeg.exe" : "ffmpeg");
        string ffprobeExe = Path.Combine(tc.FfmpegDirectory, isWin ? "ffprobe.exe" : "ffprobe");
        if (!File.Exists(ffmpegExe) || !File.Exists(ffprobeExe))
            return Fail<string>(YtdlpErrorCode.FfmpegUnavailable, "Coppia eseguibili ffmpeg/ffprobe incompleta.");

        string jobId = Guid.NewGuid().ToString("N")[..12];
        string jobDir = Path.Combine(_host.JobsStagingRootFolder, jobId);
        Directory.CreateDirectory(jobDir);

        try
        {
            progress?.Report(new YtdlpProgress(YtdlpStage.Preparing, 0, "Preparazione estrazione audio HQ..."));

            // Escape del carattere '%' letterale nel template yt-dlp (OUT-01)
            string escapedTemplateName = cleanBaseName.Replace("%", "%%", StringComparison.Ordinal);
            string outputTemplate = Path.Combine(jobDir, $"{escapedTemplateName}.%(ext)s");

            var args = BuildBaseArgs(tc);
            args.Add("--newline");
            args.Add("--color");
            args.Add("never");
            args.Add("--no-playlist");
            args.Add("--no-simulate");
            args.Add("--no-warnings");
            args.Add("--print");
            args.Add($"after_move:{FinalFileMarker}%(filepath)s");
            args.Add("-f");
            args.Add("bestaudio/best");
            args.Add("--extract-audio");
            args.Add("--audio-format");
            args.Add(normalizedFormat);

            if (!isLossless)
            {
                args.Add("--audio-quality");
                args.Add(isVbr ? "0" : $"{normalizedBitrate}K");
            }

            args.Add("--postprocessor-args");
            args.Add($"ExtractAudio+ffmpeg_o:-ar {normalizedHz}");
            args.Add("-o");
            args.Add(outputTemplate);
            args.Add("--");
            args.Add(url.Trim());

            string? reportedPath = null;
            var req = new YtdlpProcessRequest(tc.YtdlpPath, args, WorkingDirectory: jobDir, Timeout: TimeSpan.FromMinutes(15));
            var res = await _host.RunProcessAsync(
                req,
                onStdOutLine: line =>
                {
                    if (line.StartsWith(FinalFileMarker, StringComparison.Ordinal))
                    {
                        reportedPath = line[FinalFileMarker.Length..].Trim();
                        return;
                    }

                    if (line.Contains("[ExtractAudio]", StringComparison.Ordinal) ||
                        line.Contains("[Fixup", StringComparison.Ordinal))
                    {
                        progress?.Report(new YtdlpProgress(YtdlpStage.PostProcessing, null, "Conversione audio HQ..."));
                        return;
                    }

                    var m = PercentRegex.Match(line);
                    if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                    {
                        int clamped = Math.Clamp((int)Math.Round(pct), 0, 100);
                        progress?.Report(new YtdlpProgress(YtdlpStage.Downloading, clamped, $"Download {clamped}%"));
                    }
                },
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (res.TimedOut)
                return Fail<string>(YtdlpErrorCode.Timeout, "Download audio scaduto (timeout).", res.ExitCode, res.StdErrTail);

            if (res.ExitCode != 0)
                return new YtdlpResult<string>(null, ClassifyProcessError(res.ExitCode, res.StdErrTail, res.StdOutTail));

            var stagedCheck = ValidateStagedOutput(reportedPath, jobDir, $".{normalizedFormat}", requireVideo: false);
            if (!stagedCheck.Success || stagedCheck.Value is null)
                return stagedCheck;

            string stagedFile = stagedCheck.Value;

            // Verifica sample rate reale via ffprobe e transcodifica esplicita se ExtractAudio ha saltato la conversione (OUT-01 / E04)
            progress?.Report(new YtdlpProgress(YtdlpStage.PostProcessing, null, "Verifica frequenza audio con ffprobe..."));
            string? actualRate = await ProbeSampleRateAsync(ffprobeExe, stagedFile, cancellationToken).ConfigureAwait(false);

            if (!string.Equals(actualRate, normalizedHz, StringComparison.Ordinal))
            {
                progress?.Report(new YtdlpProgress(YtdlpStage.PostProcessing, null, $"Ricampionamento audio a {normalizedHz} Hz..."));
                string reencodedPath = Path.Combine(jobDir, $"reencoded_{jobId}.{normalizedFormat}");
                var reArgs = BuildFfmpegReencodeArgs(stagedFile, reencodedPath, normalizedFormat, isLossless, isVbr, normalizedBitrate, normalizedHz);

                var ffRes = await _host.RunProcessAsync(
                    new YtdlpProcessRequest(ffmpegExe, reArgs, WorkingDirectory: jobDir, Timeout: TimeSpan.FromMinutes(10)),
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                if (ffRes.TimedOut)
                    return Fail<string>(YtdlpErrorCode.Timeout, "Ricampionamento FFmpeg scaduto.", ffRes.ExitCode, ffRes.StdErrTail);

                if (ffRes.ExitCode != 0 || !File.Exists(reencodedPath) || new FileInfo(reencodedPath).Length == 0)
                    return Fail<string>(YtdlpErrorCode.PostProcessingFailed, "Errore ricampionamento audio FFmpeg.", ffRes.ExitCode, ffRes.StdErrTail);

                string? verifiedRate = await ProbeSampleRateAsync(ffprobeExe, reencodedPath, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(verifiedRate, normalizedHz, StringComparison.Ordinal))
                    return Fail<string>(YtdlpErrorCode.PostProcessingFailed, $"Sample rate finale non conforme (atteso {normalizedHz}, rilevato {verifiedRate ?? "N/D"}).");

                stagedFile = reencodedPath;
            }

            // Pubblicazione no-overwrite (arbitro finale delle collisioni: OUT-01 / C11 / E02)
            string published = PublishStagedFile(stagedFile, destFolder, desiredFileName, jobId, allowUniqueSuffixOnCollision: false, out var pubErr);
            if (pubErr is not null)
                return new YtdlpResult<string>(null, pubErr);

            return new YtdlpResult<string>(published, null);
        }
        finally
        {
            TryDeleteDirectory(jobDir);
        }
    }

    private static List<string> BuildBaseArgs(YtdlpToolchain tc)
    {
        var args = new List<string>
        {
            "--ignore-config",
            "--no-js-runtimes"
        };

        if (!string.IsNullOrWhiteSpace(tc.JsRuntimeName) && !string.IsNullOrWhiteSpace(tc.JsRuntimePath))
        {
            args.Add("--js-runtimes");
            args.Add($"{tc.JsRuntimeName}:{tc.JsRuntimePath}");
        }

        if (!string.IsNullOrWhiteSpace(tc.FfmpegDirectory))
        {
            args.Add("--ffmpeg-location");
            args.Add(tc.FfmpegDirectory);
        }

        return args;
    }

    private async Task<string?> ProbeSampleRateAsync(string ffprobeExe, string mediaPath, CancellationToken ct)
    {
        string? rate = null;
        var args = new[]
        {
            "-v", "error",
            "-select_streams", "a:0",
            "-show_entries", "stream=sample_rate",
            "-of", "default=noprint_wrappers=1:nokey=1",
            mediaPath
        };

        var res = await _host.RunProcessAsync(
            new YtdlpProcessRequest(ffprobeExe, args, Timeout: TimeSpan.FromSeconds(30)),
            onStdOutLine: line =>
            {
                if (rate is null && !string.IsNullOrWhiteSpace(line))
                    rate = line.Trim();
            },
            cancellationToken: ct).ConfigureAwait(false);

        return res.ExitCode == 0 && !res.TimedOut ? rate : null;
    }

    private static List<string> BuildFfmpegReencodeArgs(
        string inputPath,
        string outputPath,
        string format,
        bool isLossless,
        bool isVbr,
        string? bitrate,
        string hz)
    {
        var args = new List<string> { "-y", "-i", inputPath, "-vn", "-ar", hz };

        switch (format)
        {
            case "mp3":
                args.Add("-c:a");
                args.Add("libmp3lame");
                if (isVbr) { args.Add("-q:a"); args.Add("0"); }
                else { args.Add("-b:a"); args.Add($"{bitrate}k"); }
                break;

            case "m4a":
                args.Add("-c:a");
                args.Add("aac");
                if (isVbr) { args.Add("-q:a"); args.Add("2"); }
                else { args.Add("-b:a"); args.Add($"{bitrate}k"); }
                break;

            case "flac":
                args.Add("-c:a");
                args.Add("flac");
                break;

            case "wav":
                args.Add("-c:a");
                args.Add("pcm_s16le");
                break;
        }

        args.Add(outputPath);
        return args;
    }

    private static YtdlpResult<string> ValidateStagedOutput(string? reportedPath, string jobDir, string? requiredExt, bool requireVideo)
    {
        if (string.IsNullOrWhiteSpace(reportedPath))
            return Fail<string>(YtdlpErrorCode.OutputMissing, "yt-dlp non ha restituito il percorso del file finale.");

        string canonicalJobDir = Path.GetFullPath(jobDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        string canonicalFile;
        try
        {
            canonicalFile = Path.GetFullPath(reportedPath);
        }
        catch
        {
            return Fail<string>(YtdlpErrorCode.OutputMissing, "Percorso file finale non valido.");
        }

        var cmp = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!canonicalFile.StartsWith(canonicalJobDir, cmp))
            return Fail<string>(YtdlpErrorCode.OutputMissing, "Il file prodotto si trova fuori dalla directory di staging autorizzata.");

        if (!File.Exists(canonicalFile))
            return Fail<string>(YtdlpErrorCode.OutputMissing, "File finale dichiarato da yt-dlp inesistente.");

        var fi = new FileInfo(canonicalFile);
        if (fi.Length <= 0)
            return Fail<string>(YtdlpErrorCode.OutputMissing, "File finale vuoto (0 byte).");

        string ext = Path.GetExtension(canonicalFile);
        if (requiredExt is not null && !string.Equals(ext, requiredExt, StringComparison.OrdinalIgnoreCase))
            return Fail<string>(YtdlpErrorCode.PostProcessingFailed, $"Estensione finale non corrispondente: atteso '{requiredExt}', ottenuto '{ext}'.");

        if (requireVideo && !ValidVideoExtensions.Contains(ext))
            return Fail<string>(YtdlpErrorCode.PostProcessingFailed, $"Formato video finale non supportato: '{ext}'.");

        return new YtdlpResult<string>(canonicalFile, null);
    }

    private string PublishStagedFile(
        string stagedFile,
        string destFolder,
        string desiredFileName,
        string jobId,
        bool allowUniqueSuffixOnCollision,
        out YtdlpError? error)
    {
        error = null;
        string targetPath = Path.Combine(destFolder, desiredFileName);

        // Stesso filesystem garantito solo se destinazione è nella DefaultDownloadFolder (sotto Downloads/)
        bool guaranteedSameFs = IsSameRootTree(destFolder, _host.DefaultDownloadFolder);

        if (guaranteedSameFs)
        {
            if (TryAtomicMoveNoOverwrite(stagedFile, ref targetPath, jobId, allowUniqueSuffixOnCollision, out error))
                return targetPath;
            return string.Empty;
        }

        // Pubblicazione cross-volume sicura (Sigillo OUT-01 / E02):
        // Copia su file privato univoco sul volume target (FileMode.CreateNew), poi rename locale no-overwrite.
        string partName = $".{desiredFileName}.{jobId}.part";
        string partPath = Path.Combine(destFolder, partName);

        try
        {
            long expectedSize = new FileInfo(stagedFile).Length;
            using (var src = new FileStream(stagedFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var dst = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                src.CopyTo(dst);
                dst.Flush(flushToDisk: true);
            }

            if (new FileInfo(partPath).Length != expectedSize)
            {
                TryDeleteFile(partPath);
                error = new YtdlpError(YtdlpErrorCode.PostProcessingFailed, "Verifica integrità copia cross-volume fallita.");
                return string.Empty;
            }

            if (TryAtomicMoveNoOverwrite(partPath, ref targetPath, jobId, allowUniqueSuffixOnCollision, out error))
                return targetPath;

            TryDeleteFile(partPath);
            return string.Empty;
        }
        catch (UnauthorizedAccessException ex)
        {
            TryDeleteFile(partPath);
            error = new YtdlpError(YtdlpErrorCode.PermissionDenied, $"Permesso negato su cartella destinazione: {ex.Message}");
            return string.Empty;
        }
        catch (IOException ex) when (IsDiskFull(ex))
        {
            TryDeleteFile(partPath);
            error = new YtdlpError(YtdlpErrorCode.DiskFull, $"Spazio su disco esaurito: {ex.Message}");
            return string.Empty;
        }
        catch (Exception ex)
        {
            TryDeleteFile(partPath);
            error = new YtdlpError(YtdlpErrorCode.PostProcessingFailed, $"Pubblicazione file fallita: {ex.Message}");
            return string.Empty;
        }
    }

    private static bool TryAtomicMoveNoOverwrite(
        string sourcePath,
        ref string targetPath,
        string jobId,
        bool allowUniqueSuffixOnCollision,
        out YtdlpError? error)
    {
        error = null;
        try
        {
            File.Move(sourcePath, targetPath, overwrite: false);
            return true;
        }
        catch (IOException ex) when (IsAlreadyExists(ex, targetPath))
        {
            if (!allowUniqueSuffixOnCollision)
            {
                error = new YtdlpError(YtdlpErrorCode.OutputConflict, $"Il file '{Path.GetFileName(targetPath)}' esiste già.");
                return false;
            }

            string dir = Path.GetDirectoryName(targetPath) ?? string.Empty;
            string stem = Path.GetFileNameWithoutExtension(targetPath);
            string ext = Path.GetExtension(targetPath);
            string uniqueTarget = Path.Combine(dir, $"{stem}_{jobId}{ext}");

            try
            {
                File.Move(sourcePath, uniqueTarget, overwrite: false);
                targetPath = uniqueTarget;
                return true;
            }
            catch (Exception ex2)
            {
                error = new YtdlpError(YtdlpErrorCode.OutputConflict, $"Impossibile pubblicare file univoco: {ex2.Message}");
                return false;
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            error = new YtdlpError(YtdlpErrorCode.PermissionDenied, $"Permesso negato durante pubblicazione: {ex.Message}");
            return false;
        }
        catch (IOException ex) when (IsDiskFull(ex))
        {
            error = new YtdlpError(YtdlpErrorCode.DiskFull, $"Spazio su disco insufficiente: {ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            error = new YtdlpError(YtdlpErrorCode.PostProcessingFailed, $"Errore spostamento file finale: {ex.Message}");
            return false;
        }
    }

    public static YtdlpError ClassifyProcessError(int exitCode, string stdErr, string stdOut)
    {
        string combined = $"{stdErr}\n{stdOut}";
        string lower = combined.ToLowerInvariant();

        if (lower.Contains("http error 429") || lower.Contains("too many requests"))
            return new YtdlpError(YtdlpErrorCode.RateLimited, "Rate limit YouTube (HTTP 429). Riprova più tardi.", exitCode, stdErr);

        if (lower.Contains("private video") || lower.Contains("video unavailable") ||
            lower.Contains("this video has been removed") || lower.Contains("account associated with this video has been terminated") ||
            lower.Contains("is not available"))
            return new YtdlpError(YtdlpErrorCode.VideoUnavailable, "Video privato, rimosso o non disponibile.", exitCode, stdErr);

        if (lower.Contains("sign in to confirm") || lower.Contains("login required") ||
            lower.Contains("members-only") || lower.Contains("cookies") && lower.Contains("sign in"))
            return new YtdlpError(YtdlpErrorCode.AuthenticationRequired, "Video protetto da autenticazione YouTube.", exitCode, stdErr);

        if (lower.Contains("ffmpeg not found") || lower.Contains("ffprobe and ffmpeg not found") ||
            lower.Contains("postprocessing:") && lower.Contains("ffmpeg"))
            return new YtdlpError(YtdlpErrorCode.FfmpegUnavailable, "FFmpeg/FFprobe non disponibile.", exitCode, stdErr);

        if (lower.Contains("no space left on device") || lower.Contains("there is not enough space"))
            return new YtdlpError(YtdlpErrorCode.DiskFull, "Spazio su disco insufficiente.", exitCode, stdErr);

        if (lower.Contains("permission denied") || lower.Contains("access is denied"))
            return new YtdlpError(YtdlpErrorCode.PermissionDenied, "Permesso negato su disco.", exitCode, stdErr);

        if (lower.Contains("unable to resolve") || lower.Contains("temporary failure in name resolution") ||
            lower.Contains("getaddrinfo failed") || lower.Contains("network is unreachable") ||
            lower.Contains("failed to establish a new connection") || lower.Contains("connection reset by peer"))
            return new YtdlpError(YtdlpErrorCode.NetworkUnavailable, "Connessione di rete assente o instabile.", exitCode, stdErr);

        if (lower.Contains("js runtime") || lower.Contains("no supported javascript runtime") ||
            lower.Contains("deno") && lower.Contains("not found"))
            return new YtdlpError(YtdlpErrorCode.JsRuntimeMissing, "Runtime JavaScript (Deno/Node) mancante o non funzionante.", exitCode, stdErr);

        if (lower.Contains("n challenge") || lower.Contains("signature extraction failed") ||
            lower.Contains("sabr") || lower.Contains("ejs") && lower.Contains("failed") ||
            lower.Contains("unable to extract player"))
            return new YtdlpError(YtdlpErrorCode.JavaScriptChallengeFailure, "Errore challenge JavaScript / protocollo SABR YouTube.", exitCode, stdErr);

        if (lower.Contains("http error 403") || lower.Contains("403: forbidden"))
            return new YtdlpError(YtdlpErrorCode.HttpForbidden, "Accesso bloccato da YouTube (HTTP 403).", exitCode, stdErr);

        if (lower.Contains("unable to extract") || lower.Contains("unsupported url") && lower.Contains("youtube") ||
            lower.Contains("requested format is not available") || lower.Contains("youtube said:"))
            return new YtdlpError(YtdlpErrorCode.ExtractorFailure, "Errore estrattore YouTube (possibile cambio protocollo).", exitCode, stdErr);

        if (lower.Contains("postprocessing") || lower.Contains("error converting"))
            return new YtdlpError(YtdlpErrorCode.PostProcessingFailed, "Errore durante post-processing audio/video.", exitCode, stdErr);

        return new YtdlpError(YtdlpErrorCode.Unknown, $"yt-dlp terminato con codice {exitCode}.", exitCode, stdErr);
    }

    private static bool TryValidateBaseFileName(string rawName, out string cleanName, out string error)
    {
        cleanName = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(rawName))
        {
            error = "Nome file vuoto.";
            return false;
        }

        string trimmed = rawName.Trim();
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains("..", StringComparison.Ordinal))
        {
            error = "Il nome file non può contenere percorsi o '..'.";
            return false;
        }

        char[] invalidChars = Path.GetInvalidFileNameChars();
        if (trimmed.IndexOfAny(invalidChars) >= 0 || trimmed.Any(c => char.IsControl(c)))
        {
            error = "Il nome file contiene caratteri non validi.";
            return false;
        }

        string stem = trimmed.TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(stem) || stem.Length > 160)
        {
            error = "Nome file non valido o troppo lungo.";
            return false;
        }

        if (WindowsReservedNames.Contains(stem))
        {
            error = $"Nome file riservato dal sistema operativo: '{stem}'.";
            return false;
        }

        cleanName = stem;
        return true;
    }

    private static bool IsValidHttpUrl(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return false;

        return Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private static bool IsSameRootTree(string folder, string knownLocalFolder)
    {
        string f = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string k = Path.GetFullPath(knownLocalFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var cmp = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(f, k, cmp) || f.StartsWith(k + Path.DirectorySeparatorChar, cmp);
    }

    private static bool IsAlreadyExists(IOException ex, string targetPath)
    {
        const int ERROR_FILE_EXISTS = unchecked((int)0x80070050);
        const int ERROR_ALREADY_EXISTS = unchecked((int)0x800700B7);
        return ex.HResult == ERROR_FILE_EXISTS || ex.HResult == ERROR_ALREADY_EXISTS || File.Exists(targetPath);
    }

    private static bool IsDiskFull(IOException ex)
    {
        const int ERROR_DISK_FULL = unchecked((int)0x80070070);
        const int ERROR_HANDLE_DISK_FULL = unchecked((int)0x80070027);
        return ex.HResult == ERROR_DISK_FULL || ex.HResult == ERROR_HANDLE_DISK_FULL ||
               ex.Message.Contains("No space left", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static string FormatDuration(JsonElement root)
    {
        if (root.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetDouble(out double secs))
        {
            var ts = TimeSpan.FromSeconds(Math.Max(0, secs));
            return ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss");
        }
        return "N/A";
    }

    private static string ExtractBestThumbnail(JsonElement root)
    {
        string? direct = GetString(root, "thumbnail");
        if (!string.IsNullOrWhiteSpace(direct))
            return direct;

        if (root.TryGetProperty("thumbnails", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            string? last = null;
            foreach (var item in arr.EnumerateArray())
            {
                string? u = GetString(item, "url");
                if (!string.IsNullOrWhiteSpace(u))
                    last = u;
            }
            if (!string.IsNullOrWhiteSpace(last))
                return last;
        }

        return string.Empty;
    }

    private static YtdlpResult<T> Fail<T>(YtdlpErrorCode code, string message, int? exitCode = null, string? diag = null)
        where T : class
        => new(null, new YtdlpError(code, message, exitCode, diag));

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}
