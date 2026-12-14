using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SoulJem.Ytdlp.Contracts;

namespace SoulJemApp.Services;

public sealed record YtdlpUpdateResult(
    bool Success,
    bool Changed,
    string? YtdlpVersion,
    string? JsRuntimeName,
    string? JsRuntimeVersion,
    YtdlpError? Error);

public sealed class ToolchainLease : IDisposable
{
    private CrossProcessLock? _toolchainLock;
    public YtdlpToolchain Toolchain { get; }

    internal ToolchainLease(YtdlpToolchain toolchain, CrossProcessLock toolchainLock)
    {
        Toolchain = toolchain;
        _toolchainLock = toolchainLock;
    }

    public void Dispose()
    {
        var l = Interlocked.Exchange(ref _toolchainLock, null);
        l?.Dispose();
    }
}

public sealed record ToolchainAcquireResult(
    ToolchainLease? Lease,
    YtdlpError? Error)
{
    public bool Success => Lease is not null && Error is null;
}

public static class JsRuntimePolicy
{
    public static readonly Version MinDenoVersion = new(2, 3, 0);
    public static readonly Version MinNodeVersion = new(22, 0, 0);
}

public sealed class YtdlpBinaryManagerOptions
{
    public string UserDataRoot { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "SoulJem_v5");
    public string? AppBaseDirectory { get; init; }
    public TimeSpan RecoveryCooldown { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan HttpTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public long MaxAssetBytes { get; init; } = 150L * 1024 * 1024;
    public string YtdlpRepoBaseUrl { get; init; } = "https://github.com/yt-dlp/yt-dlp";
    public string DenoRepoBaseUrl { get; init; } = "https://github.com/denoland/deno";
    public bool AllowLoopbackHttpForTesting { get; init; } = false;
    public bool AllowSystemJsRuntimes { get; init; } = true;
    public HttpMessageHandler? CustomHttpHandler { get; init; }
    public Action<string>? FaultInjectionHook { get; init; }
}

internal sealed class ToolchainManifest
{
    public long Generation { get; set; }
    public string? YtdlpVersion { get; set; }
    public string? YtdlpSha256 { get; set; }
    public string? DenoVersion { get; set; }
    public string? DenoSha256 { get; set; }
    public DateTimeOffset? LastRecoveryAttemptUtc { get; set; }
    public bool LastRecoverySucceeded { get; set; }
    public bool LastRecoveryChanged { get; set; }
    public string? LastRecoveryErrorCode { get; set; }
    public string? LastRecoveryErrorMessage { get; set; }
}

internal sealed class TransactionJournal
{
    public string TransactionId { get; set; } = string.Empty;
    public string Phase { get; set; } = string.Empty;
    public bool HasYtdlpBackup { get; set; }
    public bool HasDenoBackup { get; set; }
    public string? OldYtdlpSha256 { get; set; }
    public string? NewYtdlpSha256 { get; set; }
    public string? OldDenoSha256 { get; set; }
    public string? NewDenoSha256 { get; set; }
    public DateTimeOffset StartedUtc { get; set; }
}

/// <summary>
/// Gestisce installazione, verifica, aggiornamento verificato SHA-256,
/// lease cross-processo, generation fencing persistente e rollback dei binari (CONC-01 / REC-01 / UPD-01).
/// </summary>
public sealed class YtdlpBinaryManager : IDisposable
{
    private static readonly Regex SafeTagRegex = new(@"^[A-Za-z0-9._\-]+$", RegexOptions.Compiled);
    private static readonly Regex SemVerRegex = new(@"(\d+)\.(\d+)\.(\d+)", RegexOptions.Compiled);
    private static readonly Regex Hex64Regex = new(@"^[0-9a-fA-F]{64}$", RegexOptions.Compiled);

    private static readonly HashSet<string> AllowedGithubHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    };

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly YtdlpBinaryManagerOptions _options;
    private readonly YtdlpProcessRunner _processRunner;
    private readonly YtdlpLogger _logger;
    private readonly SemaphoreSlim _localUpdateGate = new(1, 1);
    private readonly HttpClient _httpNoRedirect;
    private readonly bool _ownsHttpHandler;
    private readonly CancellationTokenSource _shutdownCts = new();

    private Task<YtdlpUpdateResult>? _inFlightUpdateTask;
    private readonly object _inFlightLock = new();

    public string BinDir { get; }
    public string StagingRoot { get; }
    public string BackupDir { get; }
    public string YtdlpExecutablePath { get; }
    public string LocalDenoExecutablePath { get; }
    public string ManifestPath { get; }
    public string JournalPath { get; }

    public string UpdateLockPath { get; }
    public string AdmissionLockPath { get; }
    public string ToolchainLockPath { get; }

    public YtdlpBinaryManager(
        YtdlpBinaryManagerOptions options,
        YtdlpProcessRunner processRunner,
        YtdlpLogger logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        BinDir = Path.Combine(_options.UserDataRoot, "bin");
        StagingRoot = Path.Combine(BinDir, ".staging");
        BackupDir = Path.Combine(BinDir, ".backup");

        bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        YtdlpExecutablePath = Path.Combine(BinDir, isWindows ? "yt-dlp.exe" : "yt-dlp");
        LocalDenoExecutablePath = Path.Combine(BinDir, isWindows ? "deno.exe" : "deno");
        ManifestPath = Path.Combine(BinDir, "toolchain.manifest.json");
        JournalPath = Path.Combine(BinDir, "transaction.journal.json");

        UpdateLockPath = Path.Combine(BinDir, ".update.lock");
        AdmissionLockPath = Path.Combine(BinDir, ".admission.lock");
        ToolchainLockPath = Path.Combine(BinDir, ".toolchain.lock");

        Directory.CreateDirectory(BinDir);
        Directory.CreateDirectory(StagingRoot);
        Directory.CreateDirectory(BackupDir);

        CrossProcessLock.EnsureLockFileExists(UpdateLockPath);
        CrossProcessLock.EnsureLockFileExists(AdmissionLockPath);
        CrossProcessLock.EnsureLockFileExists(ToolchainLockPath);

        if (_options.CustomHttpHandler is not null)
        {
            _httpNoRedirect = new HttpClient(_options.CustomHttpHandler, disposeHandler: false);
            _ownsHttpHandler = false;
        }
        else
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            _httpNoRedirect = new HttpClient(handler, disposeHandler: true);
            _ownsHttpHandler = true;
        }
        _httpNoRedirect.Timeout = _options.HttpTimeout;
        _httpNoRedirect.DefaultRequestHeaders.UserAgent.ParseAdd("SoulJemPro/5.6");
    }

    /// <summary>
    /// Controllo esclusivamente locale all'avvio (Gate A01: zero rete, mai yt-dlp -U).
    /// Ripristina eventuali transazioni interrotte tramite journal locale.
    /// </summary>
    public async Task InitializeLocalOfflineAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await RecoverPendingTransactionOfflineAsync(cancellationToken).ConfigureAwait(false);
            CleanupOrphanStagingDirs();

            var manifest = ReadManifestSafe();
            bool hasYtdlp = File.Exists(YtdlpExecutablePath);
            var js = await ResolveBestJsRuntimeAsync(cancellationToken).ConfigureAwait(false);

            _logger.Info("BINARY",
                $"Avvio offline-safe: yt-dlp={(hasYtdlp ? manifest.YtdlpVersion ?? "presente" : "assente")}, " +
                $"JS={(js.Name is not null ? $"{js.Name} {js.Version} ({js.Source})" : "assente")}, gen={manifest.Generation}.");
        }
        catch (Exception ex)
        {
            _logger.Warn("BINARY", $"Verifica locale iniziale incompleta (degrado solo YouTube): {ex.Message}");
        }
    }

    /// <summary>
    /// Acquisisce un lease condiviso cross-processo sulla toolchain attiva (CONC-01).
    /// Ordine lock fisso: admission(SH) -> toolchain(SH) -> release admission.
    /// Ritorna errore esplicito senza tenere il lease se mancano binari validi.
    /// </summary>
    public async Task<ToolchainAcquireResult> AcquireToolchainLeaseAsync(CancellationToken cancellationToken = default)
    {
        CrossProcessLock? admission = null;
        CrossProcessLock? toolchainLock = null;
        try
        {
            admission = await CrossProcessLock.AcquireSharedAsync(AdmissionLockPath, _options.LockTimeout, cancellationToken)
                .ConfigureAwait(false);
            toolchainLock = await CrossProcessLock.AcquireSharedAsync(ToolchainLockPath, _options.LockTimeout, cancellationToken)
                .ConfigureAwait(false);
            admission.Dispose();
            admission = null;

            var manifest = ReadManifestSafe();

            if (!File.Exists(YtdlpExecutablePath))
            {
                toolchainLock.Dispose();
                return new ToolchainAcquireResult(null, new YtdlpError(
                    YtdlpErrorCode.BinaryMissing,
                    "Binario yt-dlp locale non ancora installato."));
            }

            if (new FileInfo(YtdlpExecutablePath).Length < 1024)
            {
                toolchainLock.Dispose();
                return new ToolchainAcquireResult(null, new YtdlpError(
                    YtdlpErrorCode.BinaryInvalid,
                    "Binario yt-dlp locale corrotto o incompleto."));
            }

            var js = await ResolveBestJsRuntimeAsync(cancellationToken).ConfigureAwait(false);
            if (js.Name is null || js.Path is null)
            {
                toolchainLock.Dispose();
                return new ToolchainAcquireResult(null, new YtdlpError(
                    js.FoundIncompatible ? YtdlpErrorCode.JsRuntimeIncompatible : YtdlpErrorCode.JsRuntimeMissing,
                    js.Diagnostic));
            }

            var ffCli = FfmpegPathResolver.ResolveCliExecutables(_options.AppBaseDirectory, BinDir);

            var snapshot = new YtdlpToolchain(
                YtdlpPath: YtdlpExecutablePath,
                JsRuntimeName: js.Name,
                JsRuntimePath: js.Path,
                FfmpegDirectory: ffCli.Directory,
                Generation: manifest.Generation);

            var lease = new ToolchainLease(snapshot, toolchainLock);
            toolchainLock = null;
            return new ToolchainAcquireResult(lease, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ToolchainAcquireResult(null, new YtdlpError(
                YtdlpErrorCode.Unknown,
                $"Impossibile acquisire il lease toolchain: {ex.Message}"));
        }
        finally
        {
            admission?.Dispose();
            toolchainLock?.Dispose();
        }
    }

    /// <summary>
    /// Single-flight update/recovery coordinato intra-processo e cross-processo (CONC-01 / REC-01 / UPD-01).
    /// La cancellazione del singolo chiamante non annulla l'update condiviso in corso.
    /// </summary>
    public async Task<YtdlpUpdateResult> EnsureOrUpdateAsync(
        bool force,
        long? failedGeneration,
        IProgress<YtdlpProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Task<YtdlpUpdateResult> sharedTask;
        bool joinedExisting = false;

        lock (_inFlightLock)
        {
            if (_inFlightUpdateTask is not null && !_inFlightUpdateTask.IsCompleted)
            {
                sharedTask = _inFlightUpdateTask;
                joinedExisting = true;
            }
            else
            {
                sharedTask = ExecuteUpdateSharedAsync(force, failedGeneration, progress);
                _inFlightUpdateTask = sharedTask;
            }
        }

        if (joinedExisting)
        {
            progress?.Report(new YtdlpProgress(YtdlpStage.WaitingForUpdate, null, "Attesa aggiornamento già in corso..."));
        }

        try
        {
            return await sharedTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_inFlightLock)
            {
                if (_inFlightUpdateTask == sharedTask && sharedTask.IsCompleted)
                    _inFlightUpdateTask = null;
            }
        }
    }

    private async Task<YtdlpUpdateResult> ExecuteUpdateSharedAsync(
        bool force,
        long? failedGeneration,
        IProgress<YtdlpProgress>? progress)
    {
        var sharedCt = _shutdownCts.Token;

        if (!IsSupportedPlatform(out string platformError))
        {
            return new YtdlpUpdateResult(false, false, null, null, null,
                new YtdlpError(YtdlpErrorCode.UpdateFailed, platformError));
        }

        if (_localUpdateGate.CurrentCount == 0)
            progress?.Report(new YtdlpProgress(YtdlpStage.WaitingForUpdate, null, "Attesa lock aggiornamento..."));

        await _localUpdateGate.WaitAsync(sharedCt).ConfigureAwait(false);
        CrossProcessLock? crossUpdateLock = null;
        string? txStagingDir = null;

        try
        {
            progress?.Report(new YtdlpProgress(YtdlpStage.WaitingForUpdate, null, "Coordinamento aggiornamento tra istanze..."));
            crossUpdateLock = await CrossProcessLock.AcquireExclusiveAsync(UpdateLockPath, _options.LockTimeout, sharedCt)
                .ConfigureAwait(false);

            // Rileggi sempre lo stato persistito dopo acquisizione del lock (CONC-01)
            await RecoverPendingTransactionOfflineAsync(sharedCt).ConfigureAwait(false);
            var manifest = ReadManifestSafe();

            bool ytdlpPresent = File.Exists(YtdlpExecutablePath) && new FileInfo(YtdlpExecutablePath).Length >= 1024;
            var currentJs = await ResolveBestJsRuntimeAsync(sharedCt).ConfigureAwait(false);
            bool jsReady = currentJs.Name is not null && currentJs.Path is not null;

            // Generation fencing & deduplicazione (A05 / E01)
            if (!force && failedGeneration.HasValue && manifest.Generation > failedGeneration.Value && ytdlpPresent && jsReady)
            {
                _logger.Info("UPDATE",
                    $"Aggiornamento già completato da un'altra operazione/istanza (gen {failedGeneration.Value} -> {manifest.Generation}).");
                return new YtdlpUpdateResult(
                    Success: true,
                    Changed: true,
                    YtdlpVersion: manifest.YtdlpVersion,
                    JsRuntimeName: currentJs.Name,
                    JsRuntimeVersion: currentJs.Version?.ToString(),
                    Error: null);
            }

            // Cooldown automatico (5 minuti) per evitare update storm (A06)
            if (!force && manifest.LastRecoveryAttemptUtc.HasValue)
            {
                var elapsed = DateTimeOffset.UtcNow - manifest.LastRecoveryAttemptUtc.Value;
                if (elapsed < _options.RecoveryCooldown)
                {
                    bool canReuseLastDecision = ytdlpPresent && jsReady;
                    if (canReuseLastDecision || !manifest.LastRecoverySucceeded)
                    {
                        _logger.Warn("UPDATE",
                            $"Cooldown attivo ({(int)(_options.RecoveryCooldown - elapsed).TotalSeconds}s residui): riuso ultimo esito senza ricontattare GitHub.");

                        if (manifest.LastRecoverySucceeded)
                        {
                            return new YtdlpUpdateResult(
                                Success: true,
                                Changed: false,
                                YtdlpVersion: manifest.YtdlpVersion,
                                JsRuntimeName: currentJs.Name,
                                JsRuntimeVersion: currentJs.Version?.ToString(),
                                Error: null);
                        }

                        var prevCode = Enum.TryParse<YtdlpErrorCode>(manifest.LastRecoveryErrorCode, out var parsed)
                            ? parsed
                            : YtdlpErrorCode.UpdateFailed;

                        return new YtdlpUpdateResult(
                            Success: false,
                            Changed: false,
                            YtdlpVersion: manifest.YtdlpVersion,
                            JsRuntimeName: currentJs.Name,
                            JsRuntimeVersion: currentJs.Version?.ToString(),
                            Error: new YtdlpError(prevCode, manifest.LastRecoveryErrorMessage ?? "Ultimo aggiornamento fallito (cooldown attivo)."));
                    }
                }
            }

            string txId = Guid.NewGuid().ToString("N")[..12];
            txStagingDir = Path.Combine(StagingRoot, txId);
            Directory.CreateDirectory(txStagingDir);

            // 1. Download e verifica SHA-256 yt-dlp
            progress?.Report(new YtdlpProgress(YtdlpStage.UpdatingYtdlp, 10, "Risoluzione ultima release yt-dlp..."));
            var ytdlpCandidate = await StageAndVerifyYtdlpAsync(txStagingDir, progress, sharedCt).ConfigureAwait(false);

            // 2. Verifica / Download Runtime JS secondo policy
            StagedBinary? denoCandidate = null;
            bool needDenoDownload = !jsReady || (force && File.Exists(LocalDenoExecutablePath));

            if (needDenoDownload)
            {
                progress?.Report(new YtdlpProgress(YtdlpStage.UpdatingJsRuntime, 55, "Verifica/download runtime JavaScript Deno..."));
                denoCandidate = await StageAndVerifyDenoAsync(txStagingDir, progress, sharedCt).ConfigureAwait(false);
            }

            progress?.Report(new YtdlpProgress(YtdlpStage.VerifyingBinaries, 85, "Attesa rilascio processi e attivazione toolchain..."));

            // 3. Commit protetto cross-processo: admission(EX) -> toolchain(EX) -> backup/move/verify/rollback
            var commitResult = await CommitStagedToolchainAsync(
                txId, manifest, ytdlpCandidate, denoCandidate, currentJs, force, sharedCt).ConfigureAwait(false);

            return commitResult;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var errCode = ClassifyUpdateException(ex);
            _logger.Error("UPDATE", $"Aggiornamento fallito ({errCode}): {ex.Message}");

            var manifest = ReadManifestSafe();
            if (!force)
            {
                manifest.LastRecoveryAttemptUtc = DateTimeOffset.UtcNow;
                manifest.LastRecoverySucceeded = false;
                manifest.LastRecoveryChanged = false;
                manifest.LastRecoveryErrorCode = errCode.ToString();
                manifest.LastRecoveryErrorMessage = ex.Message;
                WriteManifestAtomic(manifest);
            }

            var currentJs = await ResolveBestJsRuntimeAsync(CancellationToken.None).ConfigureAwait(false);
            return new YtdlpUpdateResult(
                Success: false,
                Changed: false,
                YtdlpVersion: manifest.YtdlpVersion,
                JsRuntimeName: currentJs.Name,
                JsRuntimeVersion: currentJs.Version?.ToString(),
                Error: new YtdlpError(errCode, ex.Message));
        }
        finally
        {
            if (txStagingDir is not null)
                TryDeleteDirectory(txStagingDir);

            crossUpdateLock?.Dispose();
            _localUpdateGate.Release();
        }
    }

    private async Task<StagedBinary> StageAndVerifyYtdlpAsync(
        string stagingDir,
        IProgress<YtdlpProgress>? progress,
        CancellationToken ct)
    {
        bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        string assetName = isWindows ? "yt-dlp.exe" : "yt-dlp_linux";

        string tag = await ResolveLatestReleaseTagAsync(_options.YtdlpRepoBaseUrl, ct).ConfigureAwait(false);
        string sumsUrl = $"{_options.YtdlpRepoBaseUrl.TrimEnd('/')}/releases/download/{tag}/SHA2-256SUMS";
        string binUrl = $"{_options.YtdlpRepoBaseUrl.TrimEnd('/')}/releases/download/{tag}/{assetName}";

        string sumsContent = await DownloadSmallTextAsync(sumsUrl, ct).ConfigureAwait(false);
        string expectedSha = ParseExpectedSha256(sumsContent, assetName);

        progress?.Report(new YtdlpProgress(YtdlpStage.UpdatingYtdlp, 25, $"Scaricamento {assetName} ({tag})..."));
        string stagedPath = Path.Combine(stagingDir, isWindows ? "yt-dlp.exe" : "yt-dlp");
        string actualSha = await DownloadAndHashFileAsync(binUrl, stagedPath, ct).ConfigureAwait(false);

        if (!string.Equals(expectedSha, actualSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Verifica SHA-256 fallita per {assetName}: atteso {expectedSha}, calcolato {actualSha}.");

        SetExecutablePermissionIfUnix(stagedPath);

        progress?.Report(new YtdlpProgress(YtdlpStage.VerifyingBinaries, 45, "Verifica yt-dlp --version..."));
        string version = await VerifyYtdlpExecutableAsync(stagedPath, ct).ConfigureAwait(false);
        _logger.Success("VERIFY", $"yt-dlp {version} verificato (SHA-256 OK).");

        return new StagedBinary(stagedPath, version, actualSha);
    }

    private async Task<StagedBinary> StageAndVerifyDenoAsync(
        string stagingDir,
        IProgress<YtdlpProgress>? progress,
        CancellationToken ct)
    {
        bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        string assetName = isWindows
            ? "deno-x86_64-pc-windows-msvc.zip"
            : "deno-x86_64-unknown-linux-gnu.zip";
        string exeName = isWindows ? "deno.exe" : "deno";

        string tag = await ResolveLatestReleaseTagAsync(_options.DenoRepoBaseUrl, ct).ConfigureAwait(false);
        string shaUrl = $"{_options.DenoRepoBaseUrl.TrimEnd('/')}/releases/download/{tag}/{assetName}.sha256sum";
        string zipUrl = $"{_options.DenoRepoBaseUrl.TrimEnd('/')}/releases/download/{tag}/{assetName}";

        string shaContent = await DownloadSmallTextAsync(shaUrl, ct).ConfigureAwait(false);
        string expectedSha = ParseExpectedSha256(shaContent, assetName);

        progress?.Report(new YtdlpProgress(YtdlpStage.UpdatingJsRuntime, 65, $"Scaricamento {assetName} ({tag})..."));
        string zipPath = Path.Combine(stagingDir, assetName);
        string actualZipSha = await DownloadAndHashFileAsync(zipUrl, zipPath, ct).ConfigureAwait(false);

        if (!string.Equals(expectedSha, actualZipSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Verifica SHA-256 fallita per {assetName}: atteso {expectedSha}, calcolato {actualZipSha}.");

        // Estrazione protetta da path traversal (UPD-01)
        string stagedExePath = Path.Combine(stagingDir, exeName);
        ExtractSingleBinaryFromZipSafe(zipPath, exeName, stagedExePath);
        TryDeleteFile(zipPath);

        SetExecutablePermissionIfUnix(stagedExePath);

        var probe = await ProbeJsRuntimeAsync("deno", stagedExePath, JsRuntimePolicy.MinDenoVersion, ct).ConfigureAwait(false);
        if (!probe.IsValid || probe.Version is null)
            throw new InvalidDataException($"Candidato Deno non valido o versione incompatibile (< {JsRuntimePolicy.MinDenoVersion}): {probe.Diagnostic}");

        string binSha = ComputeFileSha256(stagedExePath);
        _logger.Success("VERIFY", $"Deno {probe.Version} verificato (SHA-256 OK).");

        return new StagedBinary(stagedExePath, probe.Version.ToString(), binSha);
    }

    private async Task<YtdlpUpdateResult> CommitStagedToolchainAsync(
        string txId,
        ToolchainManifest manifest,
        StagedBinary ytdlpCandidate,
        StagedBinary? denoCandidate,
        JsRuntimeProbe fallbackJs,
        bool force,
        CancellationToken ct)
    {
        CrossProcessLock? admission = null;
        CrossProcessLock? toolchainLock = null;

        try
        {
            // Ordine lock fisso CONC-01: admission(EX) -> toolchain(EX)
            admission = await CrossProcessLock.AcquireExclusiveAsync(AdmissionLockPath, _options.LockTimeout, ct)
                .ConfigureAwait(false);
            toolchainLock = await CrossProcessLock.AcquireExclusiveAsync(ToolchainLockPath, _options.LockTimeout, ct)
                .ConfigureAwait(false);

            bool ytdlpChanged = !File.Exists(YtdlpExecutablePath) ||
                                !string.Equals(manifest.YtdlpSha256, ytdlpCandidate.Sha256, StringComparison.OrdinalIgnoreCase);

            bool denoChanged = denoCandidate is not null &&
                               (!File.Exists(LocalDenoExecutablePath) ||
                                !string.Equals(manifest.DenoSha256, denoCandidate.Sha256, StringComparison.OrdinalIgnoreCase));

            bool anyChanged = ytdlpChanged || denoChanged;

            if (anyChanged)
            {
                string ytdlpBackup = Path.Combine(BackupDir, Path.GetFileName(YtdlpExecutablePath));
                string denoBackup = Path.Combine(BackupDir, Path.GetFileName(LocalDenoExecutablePath));

                var journal = new TransactionJournal
                {
                    TransactionId = txId,
                    Phase = "BackingUp",
                    HasYtdlpBackup = ytdlpChanged && File.Exists(YtdlpExecutablePath),
                    HasDenoBackup = denoChanged && File.Exists(LocalDenoExecutablePath),
                    OldYtdlpSha256 = manifest.YtdlpSha256,
                    NewYtdlpSha256 = ytdlpCandidate.Sha256,
                    OldDenoSha256 = manifest.DenoSha256,
                    NewDenoSha256 = denoCandidate?.Sha256,
                    StartedUtc = DateTimeOffset.UtcNow
                };
                WriteJournalAtomic(journal);

                try
                {
                    if (journal.HasYtdlpBackup)
                        File.Copy(YtdlpExecutablePath, ytdlpBackup, overwrite: true);

                    if (journal.HasDenoBackup)
                        File.Copy(LocalDenoExecutablePath, denoBackup, overwrite: true);

                    _options.FaultInjectionHook?.Invoke("AfterBackup");

                    journal.Phase = "Committing";
                    WriteJournalAtomic(journal);

                    if (ytdlpChanged)
                        File.Move(ytdlpCandidate.Path, YtdlpExecutablePath, overwrite: true);

                    _options.FaultInjectionHook?.Invoke("AfterYtdlpMove");

                    if (denoChanged && denoCandidate is not null)
                        File.Move(denoCandidate.Path, LocalDenoExecutablePath, overwrite: true);

                    _options.FaultInjectionHook?.Invoke("AfterDenoMove");

                    // Verifica finale sui binari pubblicati prima del commit manifest
                    string verifiedYtVer = await VerifyYtdlpExecutableAsync(YtdlpExecutablePath, ct).ConfigureAwait(false);
                    string? verifiedDenoVer = manifest.DenoVersion;
                    if (denoChanged)
                    {
                        var probe = await ProbeJsRuntimeAsync("deno", LocalDenoExecutablePath, JsRuntimePolicy.MinDenoVersion, ct)
                            .ConfigureAwait(false);
                        if (!probe.IsValid || probe.Version is null)
                            throw new IOException($"Verifica post-commit Deno fallita: {probe.Diagnostic}");
                        verifiedDenoVer = probe.Version.ToString();
                    }

                    manifest.Generation++;
                    manifest.YtdlpVersion = verifiedYtVer;
                    manifest.YtdlpSha256 = ytdlpCandidate.Sha256;
                    if (denoChanged && denoCandidate is not null)
                    {
                        manifest.DenoVersion = verifiedDenoVer;
                        manifest.DenoSha256 = denoCandidate.Sha256;
                    }

                    manifest.LastRecoveryAttemptUtc = force ? null : DateTimeOffset.UtcNow;
                    manifest.LastRecoverySucceeded = true;
                    manifest.LastRecoveryChanged = true;
                    manifest.LastRecoveryErrorCode = null;
                    manifest.LastRecoveryErrorMessage = null;

                    WriteManifestAtomic(manifest);
                    TryDeleteFile(JournalPath);

                    _logger.Success("COMMIT",
                        $"Nuova toolchain attivata (gen={manifest.Generation}, yt-dlp={manifest.YtdlpVersion}, deno={manifest.DenoVersion ?? fallbackJs.Version?.ToString() ?? "sistema"}).");
                }
                catch (Exception ex)
                {
                    _logger.Error("ROLLBACK", $"Errore durante commit toolchain ({ex.Message}). Avvio rollback automatico...");
                    RollbackFromJournal(journal);
                    throw;
                }
            }
            else
            {
                if (!force)
                {
                    manifest.LastRecoveryAttemptUtc = DateTimeOffset.UtcNow;
                    manifest.LastRecoverySucceeded = true;
                    manifest.LastRecoveryChanged = false;
                    manifest.LastRecoveryErrorCode = null;
                    manifest.LastRecoveryErrorMessage = null;
                    WriteManifestAtomic(manifest);
                }
                _logger.Info("COMMIT", $"Toolchain già aggiornata (yt-dlp={manifest.YtdlpVersion}, gen={manifest.Generation}).");
            }

            var finalJs = await ResolveBestJsRuntimeAsync(ct).ConfigureAwait(false);
            return new YtdlpUpdateResult(
                Success: true,
                Changed: anyChanged,
                YtdlpVersion: manifest.YtdlpVersion,
                JsRuntimeName: finalJs.Name,
                JsRuntimeVersion: finalJs.Version?.ToString(),
                Error: null);
        }
        finally
        {
            toolchainLock?.Dispose();
            admission?.Dispose();
        }
    }

    private async Task RecoverPendingTransactionOfflineAsync(CancellationToken ct)
    {
        if (!File.Exists(JournalPath))
            return;

        CrossProcessLock? admission = null;
        CrossProcessLock? toolchainLock = null;
        try
        {
            admission = await CrossProcessLock.AcquireExclusiveAsync(AdmissionLockPath, _options.LockTimeout, ct).ConfigureAwait(false);
            toolchainLock = await CrossProcessLock.AcquireExclusiveAsync(ToolchainLockPath, _options.LockTimeout, ct).ConfigureAwait(false);

            if (!File.Exists(JournalPath))
                return;

            var journal = JsonSerializer.Deserialize<TransactionJournal>(File.ReadAllText(JournalPath, Encoding.UTF8));
            if (journal is not null)
            {
                _logger.Warn("RECOVERY", $"Rilevata transazione interrotta ({journal.TransactionId}, fase={journal.Phase}). Esecuzione rollback locale...");
                RollbackFromJournal(journal);
            }
            else
            {
                TryDeleteFile(JournalPath);
            }
        }
        finally
        {
            toolchainLock?.Dispose();
            admission?.Dispose();
        }
    }

    private void RollbackFromJournal(TransactionJournal journal)
    {
        try
        {
            string ytdlpBackup = Path.Combine(BackupDir, Path.GetFileName(YtdlpExecutablePath));
            string denoBackup = Path.Combine(BackupDir, Path.GetFileName(LocalDenoExecutablePath));

            if (journal.HasYtdlpBackup && File.Exists(ytdlpBackup))
            {
                File.Copy(ytdlpBackup, YtdlpExecutablePath, overwrite: true);
                SetExecutablePermissionIfUnix(YtdlpExecutablePath);
            }

            if (journal.HasDenoBackup && File.Exists(denoBackup))
            {
                File.Copy(denoBackup, LocalDenoExecutablePath, overwrite: true);
                SetExecutablePermissionIfUnix(LocalDenoExecutablePath);
            }

            TryDeleteFile(JournalPath);
            _logger.Warn("ROLLBACK", "Ripristino versione precedente funzionante completato.");
        }
        catch (Exception ex)
        {
            _logger.Error("ROLLBACK", $"Rollback incompleto: {ex.Message}");
        }
    }

    /// <summary>
    /// Policy Runtime JS ratificata (REC-01):
    /// 1) Deno locale in SoulJem_v5/bin (>= 2.3.0)
    /// 2) Deno di sistema in sola lettura (>= 2.3.0)
    /// 3) Node.js di sistema in sola lettura (>= 22.0.0)
    /// </summary>
    private async Task<JsRuntimeProbe> ResolveBestJsRuntimeAsync(CancellationToken ct)
    {
        bool foundIncompatible = false;
        string lastDiag = "Nessun runtime JS (Deno/Node) trovato.";

        // 1. Deno locale gestito
        if (File.Exists(LocalDenoExecutablePath))
        {
            var localDeno = await ProbeJsRuntimeAsync("deno", LocalDenoExecutablePath, JsRuntimePolicy.MinDenoVersion, ct)
                .ConfigureAwait(false);
            if (localDeno.IsValid)
                return localDeno with { Source = "locale" };
            foundIncompatible |= localDeno.FoundIncompatible;
            lastDiag = localDeno.Diagnostic;
        }

        if (_options.AllowSystemJsRuntimes)
        {
            // 2. Deno di sistema (sola lettura)
            string? sysDenoPath = FindExecutableOnSystemPath(RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "deno.exe" : "deno");
            if (sysDenoPath is not null && !PathsEqual(sysDenoPath, LocalDenoExecutablePath))
            {
                var sysDeno = await ProbeJsRuntimeAsync("deno", sysDenoPath, JsRuntimePolicy.MinDenoVersion, ct)
                    .ConfigureAwait(false);
                if (sysDeno.IsValid)
                    return sysDeno with { Source = "sistema" };
                foundIncompatible |= sysDeno.FoundIncompatible;
                lastDiag = sysDeno.Diagnostic;
            }

            // 3. Node.js di sistema (sola lettura)
            string? sysNodePath = FindExecutableOnSystemPath(RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "node.exe" : "node");
            if (sysNodePath is not null)
            {
                var sysNode = await ProbeJsRuntimeAsync("node", sysNodePath, JsRuntimePolicy.MinNodeVersion, ct)
                    .ConfigureAwait(false);
                if (sysNode.IsValid)
                    return sysNode with { Source = "sistema" };
                foundIncompatible |= sysNode.FoundIncompatible;
                lastDiag = sysNode.Diagnostic;
            }
        }

        return new JsRuntimeProbe(null, null, null, false, foundIncompatible, lastDiag, "nessuno");
    }

    private async Task<JsRuntimeProbe> ProbeJsRuntimeAsync(string name, string absPath, Version minVersion, CancellationToken ct)
    {
        try
        {
            var req = new YtdlpProcessRequest(absPath, new[] { "--version" }, Timeout: TimeSpan.FromSeconds(10));
            var res = await _processRunner.RunInternalAsync(req, cancellationToken: ct).ConfigureAwait(false);
            if (res.TimedOut || res.ExitCode != 0)
                return new JsRuntimeProbe(null, null, null, false, true, $"{name} ('{absPath}') exit={res.ExitCode}.", "probe");

            var match = SemVerRegex.Match(res.StdOutTail);
            if (!match.Success)
                return new JsRuntimeProbe(null, null, null, false, true, $"Output versione {name} non riconoscibile.", "probe");

            var ver = new Version(
                int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture));

            if (ver < minVersion)
            {
                return new JsRuntimeProbe(null, null, ver, false, true,
                    $"{name} {ver} incompatibile (minimo richiesto: {minVersion}).", "probe");
            }

            return new JsRuntimeProbe(name, Path.GetFullPath(absPath), ver, true, false, "OK", "probe");
        }
        catch (Exception ex)
        {
            return new JsRuntimeProbe(null, null, null, false, true, $"Probe {name} fallito: {ex.Message}", "probe");
        }
    }

    private async Task<string> VerifyYtdlpExecutableAsync(string absPath, CancellationToken ct)
    {
        var req = new YtdlpProcessRequest(absPath, new[] { "--version" }, Timeout: TimeSpan.FromSeconds(15));
        var res = await _processRunner.RunInternalAsync(req, cancellationToken: ct).ConfigureAwait(false);

        if (res.TimedOut || res.ExitCode != 0)
            throw new InvalidOperationException($"Verifica yt-dlp --version fallita (exit={res.ExitCode}, timedOut={res.TimedOut}): {res.StdErrTail}");

        string ver = res.StdOutTail.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(ver) || ver.Length > 64)
            throw new InvalidDataException("Output versione yt-dlp non valido.");

        return ver;
    }

    private async Task<string> ResolveLatestReleaseTagAsync(string repoBaseUrl, CancellationToken ct)
    {
        string latestUrl = $"{repoBaseUrl.TrimEnd('/')}/releases/latest";
        ValidateAuthorizedUri(new Uri(latestUrl), isInitialRepoUrl: true);

        using var headReq = new HttpRequestMessage(HttpMethod.Head, latestUrl);
        using var headResp = await _httpNoRedirect.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        HttpResponseMessage resp = headResp;
        HttpResponseMessage? getResp = null;

        try
        {
            if (headResp.StatusCode == HttpStatusCode.MethodNotAllowed || headResp.StatusCode == HttpStatusCode.NotImplemented)
            {
                using var getReq = new HttpRequestMessage(HttpMethod.Get, latestUrl);
                getResp = await _httpNoRedirect.SendAsync(getReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                resp = getResp;
            }

            if ((int)resp.StatusCode is < 300 or >= 400 || resp.Headers.Location is null)
                throw new HttpRequestException($"Risposta redirect /releases/latest non valida (HTTP {(int)resp.StatusCode}).");

            Uri location = resp.Headers.Location.IsAbsoluteUri
                ? resp.Headers.Location
                : new Uri(new Uri(latestUrl), resp.Headers.Location);

            ValidateAuthorizedUri(location, isInitialRepoUrl: true);

            const string marker = "/releases/tag/";
            int idx = location.AbsolutePath.IndexOf(marker, StringComparison.Ordinal);
            if (idx < 0)
                throw new InvalidDataException($"URL redirect tag non valido: {location.AbsolutePath}");

            string tag = Uri.UnescapeDataString(location.AbsolutePath[(idx + marker.Length)..]).Trim('/');
            if (string.IsNullOrWhiteSpace(tag) || !SafeTagRegex.IsMatch(tag))
                throw new InvalidDataException($"Tag release non valido: '{tag}'.");

            return tag;
        }
        finally
        {
            getResp?.Dispose();
        }
    }

    private async Task<string> DownloadSmallTextAsync(string url, CancellationToken ct)
    {
        using var resp = await SendValidatedGetWithRedirectsAsync(url, ct).ConfigureAwait(false);
        if (resp.Content.Headers.ContentLength is > 2 * 1024 * 1024)
            throw new InvalidDataException("File checksum troppo grande.");

        return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private async Task<string> DownloadAndHashFileAsync(string url, string destPath, CancellationToken ct)
    {
        using var resp = await SendValidatedGetWithRedirectsAsync(url, ct).ConfigureAwait(false);
        if (resp.Content.Headers.ContentLength is long cl && cl > _options.MaxAssetBytes)
            throw new InvalidDataException($"Asset supera il limite massimo consentito ({cl} byte).");

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var fileStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        byte[] buffer = new byte[81920];
        long totalRead = 0;

        while (true)
        {
            int read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0)
                break;

            totalRead += read;
            if (totalRead > _options.MaxAssetBytes)
                throw new InvalidDataException($"Download interrotto: superato il limite di {_options.MaxAssetBytes} byte.");

            sha.AppendData(buffer, 0, read);
            await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }

        await fileStream.FlushAsync(ct).ConfigureAwait(false);
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    private async Task<HttpResponseMessage> SendValidatedGetWithRedirectsAsync(string startUrl, CancellationToken ct)
    {
        Uri currentUri = new(startUrl);
        ValidateAuthorizedUri(currentUri, isInitialRepoUrl: true);

        const int maxRedirects = 5;
        for (int hop = 0; hop <= maxRedirects; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            var resp = await _httpNoRedirect.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is not null)
            {
                Uri next = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location
                    : new Uri(currentUri, resp.Headers.Location);
                resp.Dispose();
                ValidateAuthorizedUri(next, isInitialRepoUrl: false);
                currentUri = next;
                continue;
            }

            if (!resp.IsSuccessStatusCode)
            {
                int code = (int)resp.StatusCode;
                resp.Dispose();
                throw new HttpRequestException($"Download fallito da {currentUri.Host} (HTTP {code}).", null, resp.StatusCode);
            }

            return resp;
        }

        throw new HttpRequestException("Troppi redirect durante il download dell'asset.");
    }

    private void ValidateAuthorizedUri(Uri uri, bool isInitialRepoUrl)
    {
        if (_options.AllowLoopbackHttpForTesting && uri.IsLoopback && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            return;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Schema URL non autorizzato: {uri.Scheme}");

        if (isInitialRepoUrl)
        {
            if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Host repository non autorizzato: {uri.Host}");
        }
        else if (!AllowedGithubHosts.Contains(uri.Host))
        {
            throw new InvalidOperationException($"Host redirect asset non autorizzato: {uri.Host}");
        }
    }

    public static string ParseExpectedSha256(string checksumText, string assetFileName)
    {
        if (string.IsNullOrWhiteSpace(checksumText))
            throw new InvalidDataException($"File checksum vuoto per '{assetFileName}'.");

        var lines = checksumText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // Formato singolo digest (usato spesso da deno .sha256sum)
        if (lines.Length == 1)
        {
            string[] parts = lines[0].Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 1 && Hex64Regex.IsMatch(parts[0]))
                return parts[0].ToLowerInvariant();
        }

        string? matched = null;
        foreach (string line in lines)
        {
            string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !Hex64Regex.IsMatch(parts[0]))
                continue;

            string entryName = parts[1].TrimStart('*');
            if (string.Equals(entryName, assetFileName, StringComparison.Ordinal) ||
                string.Equals(Path.GetFileName(entryName), assetFileName, StringComparison.Ordinal))
            {
                if (matched is not null)
                    throw new InvalidDataException($"Digest ambiguo per '{assetFileName}'.");
                matched = parts[0].ToLowerInvariant();
            }
        }

        if (matched is null)
            throw new InvalidDataException($"Digest SHA-256 non trovato per '{assetFileName}'.");

        return matched;
    }

    public static void ExtractSingleBinaryFromZipSafe(string zipPath, string expectedEntryName, string destExePath)
    {
        string destFull = Path.GetFullPath(destExePath);
        string destDir = Path.GetDirectoryName(destFull) ?? throw new InvalidOperationException("Directory destinazione non valida.");

        using var archive = ZipFile.OpenRead(zipPath);
        ZipArchiveEntry? target = null;

        foreach (var entry in archive.Entries)
        {
            // Protezione path traversal su ogni entry
            string combined = Path.GetFullPath(Path.Combine(destDir, entry.FullName));
            if (!combined.StartsWith(destDir + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                !string.Equals(combined, destDir, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"ZIP path traversal rilevato: '{entry.FullName}'.");
            }

            if (string.Equals(entry.Name, expectedEntryName, StringComparison.OrdinalIgnoreCase) &&
                !entry.FullName.EndsWith('/'))
            {
                target = entry;
            }
        }

        if (target is null)
            throw new InvalidDataException($"Binario '{expectedEntryName}' non trovato nell'archivio ZIP.");

        if (target.Length > 200L * 1024 * 1024)
            throw new InvalidDataException($"Binario estratto supera il limite consentito ({target.Length} byte).");

        using var src = target.Open();
        using var dst = new FileStream(destFull, FileMode.Create, FileAccess.Write, FileShare.None);
        src.CopyTo(dst);
    }

    private static string ComputeFileSha256(string path)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }

    private static void SetExecutablePermissionIfUnix(string path)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }

    private static bool IsSupportedPlatform(out string error)
    {
        bool isX64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;
        bool isLinux = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
        bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        if (isX64 && (isLinux || isWindows))
        {
            error = string.Empty;
            return true;
        }

        error = $"Piattaforma non certificata per SoulJem v5.6: {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture}).";
        return false;
    }

    private static string? FindExecutableOnSystemPath(string exeName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
            return null;

        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                string candidate = Path.Combine(dir, exeName);
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            catch
            {
            }
        }
        return null;
    }

    private static bool PathsEqual(string a, string b)
    {
        var cmp = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        return cmp.Equals(Path.GetFullPath(a), Path.GetFullPath(b));
    }

    private static YtdlpErrorCode ClassifyUpdateException(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => YtdlpErrorCode.RateLimited,
        HttpRequestException => YtdlpErrorCode.NetworkUnavailable,
        TaskCanceledException => YtdlpErrorCode.Timeout,
        TimeoutException => YtdlpErrorCode.Timeout,
        UnauthorizedAccessException => YtdlpErrorCode.PermissionDenied,
        InvalidDataException => YtdlpErrorCode.BinaryInvalid,
        _ => YtdlpErrorCode.UpdateFailed
    };

    private ToolchainManifest ReadManifestSafe()
    {
        try
        {
            if (File.Exists(ManifestPath))
            {
                var m = JsonSerializer.Deserialize<ToolchainManifest>(File.ReadAllText(ManifestPath, Encoding.UTF8));
                if (m is not null)
                    return m;
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("MANIFEST", $"Manifest illeggibile, uso stato base: {ex.Message}");
        }
        return new ToolchainManifest();
    }

    private void WriteManifestAtomic(ToolchainManifest manifest)
    {
        string tmp = ManifestPath + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(manifest, JsonOpts), Encoding.UTF8);
        File.Move(tmp, ManifestPath, overwrite: true);
    }

    private void WriteJournalAtomic(TransactionJournal journal)
    {
        string tmp = JournalPath + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(journal, JsonOpts), Encoding.UTF8);
        File.Move(tmp, JournalPath, overwrite: true);
    }

    private void CleanupOrphanStagingDirs()
    {
        try
        {
            foreach (string dir in Directory.GetDirectories(StagingRoot))
            {
                if (Directory.GetCreationTimeUtc(dir) < DateTime.UtcNow.AddHours(-1))
                    TryDeleteDirectory(dir);
            }
        }
        catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    public void Dispose()
    {
        try { _shutdownCts.Cancel(); } catch { }
        _shutdownCts.Dispose();
        if (_ownsHttpHandler)
            _httpNoRedirect.Dispose();
        _localUpdateGate.Dispose();
    }

    private sealed record StagedBinary(string Path, string Version, string Sha256);
    private sealed record JsRuntimeProbe(
        string? Name,
        string? Path,
        Version? Version,
        bool IsValid,
        bool FoundIncompatible,
        string Diagnostic,
        string Source);
}
