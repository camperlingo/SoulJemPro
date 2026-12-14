using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using SoulJem.Ytdlp.Contracts;
using SoulJemApp.Services;

namespace SoulJemApp.Plugins;

public enum ProxyLifecycleState
{
    Running = 0,
    Stopping = 1,
    Closed = 2
}

/// <summary>
/// Punto unico di accesso applicativo al sottosistema YouTube (API-01 / CONC-01 / REC-01 / LIFE-01).
/// Orchestra lease toolchain/plugin, self-healing single-flight, retry controllato e shutdown.
/// </summary>
public sealed class YtdlpPluginProxy : IYtdlpPlugin
{
    private readonly YtdlpBinaryManager _binaryManager;
    private readonly YtdlpPluginLoader _pluginLoader;
    private readonly YtdlpProcessRunner _processRunner;
    private readonly YtdlpLogger _logger;
    private readonly AsyncLocal<ScopedAttemptHost?> _currentAttemptHost = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Lazy<Task> _offlineInitialization;
    private readonly object _stateLock = new();

    private long _operationSeq;
    private ProxyLifecycleState _state = ProxyLifecycleState.Running;
    private int _activeOperations;
    private TaskCompletionSource<bool>? _drainTcs;

    public string DefaultDownloadFolder { get; }
    public string JobsStagingRootFolder { get; }

    public int ContractVersion => 1;
    public string PluginVersion => _pluginLoader.ActivePluginVersion;
    public bool IsExternalPluginActive => _pluginLoader.IsExternalPluginActive;
    public ProxyLifecycleState LifecycleState { get { lock (_stateLock) return _state; } }
    public YtdlpLogger Logger => _logger;
    internal YtdlpPluginLoader Loader => _pluginLoader;
    internal YtdlpBinaryManager BinaryManager => _binaryManager;
    internal YtdlpProcessRunner ProcessRunner => _processRunner;

    public YtdlpPluginProxy(
        string userDataRoot,
        YtdlpBinaryManagerOptions? binaryOptions = null,
        YtdlpPluginLoaderOptions? loaderOptions = null,
        bool writeToConsole = true)
    {
        if (string.IsNullOrWhiteSpace(userDataRoot))
            throw new ArgumentException("userDataRoot obbligatorio.", nameof(userDataRoot));

        Directory.CreateDirectory(userDataRoot);

        string downloadsRoot = Path.Combine(userDataRoot, "Downloads");
        DefaultDownloadFolder = Path.Combine(downloadsRoot, "yt-v56");
        JobsStagingRootFolder = Path.Combine(downloadsRoot, ".jobs");
        Directory.CreateDirectory(DefaultDownloadFolder);
        Directory.CreateDirectory(JobsStagingRootFolder);

        _logger = new YtdlpLogger(userDataRoot, writeToConsole);
        _processRunner = new YtdlpProcessRunner(_logger);

        var binOpts = binaryOptions ?? new YtdlpBinaryManagerOptions { UserDataRoot = userDataRoot };
        var loadOpts = loaderOptions ?? new YtdlpPluginLoaderOptions { UserDataRoot = userDataRoot };

        _binaryManager = new YtdlpBinaryManager(binOpts, _processRunner, _logger);
        var hostBridge = new AmbientPluginHostBridge(this);
        _pluginLoader = new YtdlpPluginLoader(loadOpts, hostBridge, _logger);
        _offlineInitialization = new Lazy<Task>(
            () => Task.Run(() => InitializeOfflineCoreAsync(_shutdownCts.Token)),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    private async Task InitializeOfflineCoreAsync(CancellationToken ct)
    {
        await _binaryManager.InitializeLocalOfflineAsync(ct).ConfigureAwait(false);
        await _pluginLoader.InitializeFromDiskAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Barriera single-flight offline-safe al boot (Gate A01 / SEARCH-FIX01).
    /// </summary>
    public Task InitializeOfflineAsync(CancellationToken cancellationToken = default)
        => _offlineInitialization.Value.WaitAsync(cancellationToken);

    public async Task<YtdlpResult<IReadOnlyList<YtdlpSearchResult>>> SearchAsync(
        string query,
        int maxResults = 9,
        IProgress<YtdlpProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        int clampedMax = Math.Clamp(maxResults, 1, 50);
        var primary = await ExecuteSingleSearchQueryAsync(query, clampedMax, progress, cancellationToken).ConfigureAwait(false);
        if (!primary.Success || primary.Value is null || primary.Value.Count > 0)
            return primary;

        string? broadened = YouTubeSearchFallbackPlanner.BuildBroadenedQuery(query);
        if (string.IsNullOrWhiteSpace(broadened))
            return primary;

        _logger.Info("SEARCH", $"FALLBACK triggered originalLen={query.Trim().Length} broadenedLen={broadened.Length}");
        progress?.Report(new YtdlpProgress(YtdlpStage.Searching, null, "Ricerca alternativa su YouTube..."));

        int fallbackFetch = Math.Clamp(Math.Max(clampedMax * 2, 20), 1, 50);
        var secondary = await ExecuteSingleSearchQueryAsync(broadened, fallbackFetch, progress, cancellationToken).ConfigureAwait(false);
        if (!secondary.Success || secondary.Value is null || secondary.Value.Count == 0)
            return primary;

        var ranked = YouTubeSearchFallbackPlanner.RankAndDeduplicate(secondary.Value, query, clampedMax);
        _logger.Info("SEARCH", $"FALLBACK resolved raw={secondary.Value.Count} ranked={ranked.Count}");
        return new YtdlpResult<IReadOnlyList<YtdlpSearchResult>>(ranked, null);
    }

    private Task<YtdlpResult<IReadOnlyList<YtdlpSearchResult>>> ExecuteSingleSearchQueryAsync(
        string query,
        int maxResults,
        IProgress<YtdlpProgress>? progress,
        CancellationToken cancellationToken)
        => ExecuteWithRecoveryAsync(
            operationName: "Search",
            invokePlugin: (plugin, p, ct) => plugin.SearchAsync(query, maxResults, p, ct),
            materialize: list => (IReadOnlyList<YtdlpSearchResult>)list
                .Select(i => new YtdlpSearchResult(i.Title, i.Url, i.Duration, i.ThumbnailUrl))
                .ToArray(),
            progress: progress,
            cancellationToken: cancellationToken,
            searchMeta: (query?.Trim().Length ?? 0, Math.Clamp(maxResults, 1, 50)));

    public Task<YtdlpResult<string>> GetTitleFromUrlAsync(
        string url,
        IProgress<YtdlpProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => ExecuteWithRecoveryAsync(
            operationName: "GetTitle",
            invokePlugin: (plugin, p, ct) => plugin.GetTitleFromUrlAsync(url, p, ct),
            materialize: s => s,
            progress: progress,
            cancellationToken: cancellationToken);

    public Task<YtdlpResult<string>> DownloadOrSearchAsync(
        string query,
        string targetFolder,
        IProgress<YtdlpProgress>? progress = null,
        bool onlyAudio = false,
        CancellationToken cancellationToken = default)
        => ExecuteWithRecoveryAsync(
            operationName: "DownloadOrSearch",
            invokePlugin: (plugin, p, ct) => plugin.DownloadOrSearchAsync(query, targetFolder, p, onlyAudio, ct),
            materialize: s => s,
            progress: progress,
            cancellationToken: cancellationToken);

    public Task<YtdlpResult<string>> DownloadAudioCustomAsync(
        string url,
        string targetFolder,
        string fileName,
        string format,
        string bitrate,
        string hz,
        IProgress<YtdlpProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => ExecuteWithRecoveryAsync(
            operationName: "DownloadAudioCustom",
            invokePlugin: (plugin, p, ct) => plugin.DownloadAudioCustomAsync(url, targetFolder, fileName, format, bitrate, hz, p, ct),
            materialize: s => s,
            progress: progress,
            cancellationToken: cancellationToken);

    public async Task<YtdlpUpdateResult> UpdateYtdlpAsync(
        bool force = true,
        IProgress<YtdlpProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryEnterOperation())
        {
            return new YtdlpUpdateResult(false, false, null, null, null,
                new YtdlpError(YtdlpErrorCode.Cancelled, "Applicazione in chiusura."));
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
            await InitializeOfflineAsync(linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            _logger.Info("SOULJEM", force ? "Aggiornamento manuale yt-dlp/Deno richiesto." : "Verifica aggiornamento yt-dlp/Deno richiesta.");
            var res = await _binaryManager.EnsureOrUpdateAsync(force, failedGeneration: null, progress, linked.Token).ConfigureAwait(false);
            if (res.Success)
                progress?.Report(new YtdlpProgress(YtdlpStage.Completed, 100, res.Changed ? "Aggiornamento completato." : "Già aggiornato."));
            else
                progress?.Report(new YtdlpProgress(YtdlpStage.Failed, null, res.Error?.Message));
            return res;
        }
        finally
        {
            ExitOperation();
        }
    }

    public async Task<YtdlpResult<string>> ImportPluginAsync(
        Stream pluginStream,
        CancellationToken cancellationToken = default)
    {
        if (!TryEnterOperation())
            return new YtdlpResult<string>(null, new YtdlpError(YtdlpErrorCode.Cancelled, "Applicazione in chiusura."));

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
            await InitializeOfflineAsync(linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            return await _pluginLoader.ImportPluginAsync(pluginStream, linked.Token).ConfigureAwait(false);
        }
        finally
        {
            ExitOperation();
        }
    }

    public static bool IsRecoverableError(YtdlpErrorCode code) => code switch
    {
        YtdlpErrorCode.BinaryMissing => true,
        YtdlpErrorCode.BinaryInvalid => true,
        YtdlpErrorCode.JsRuntimeMissing => true,
        YtdlpErrorCode.JsRuntimeIncompatible => true,
        YtdlpErrorCode.ExtractorFailure => true,
        YtdlpErrorCode.HttpForbidden => true,
        YtdlpErrorCode.JavaScriptChallengeFailure => true,
        _ => false
    };

    private async Task<YtdlpResult<T>> ExecuteWithRecoveryAsync<T>(
        string operationName,
        Func<IYtdlpPlugin, IProgress<YtdlpProgress>?, CancellationToken, Task<YtdlpResult<T>>> invokePlugin,
        Func<T, T> materialize,
        IProgress<YtdlpProgress>? progress,
        CancellationToken cancellationToken,
        (int QueryLength, int MaxResults)? searchMeta = null)
        where T : class
    {
        if (!TryEnterOperation())
            throw new OperationCanceledException("Sottosistema YouTube in fase di arresto.");

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
        var ct = linkedCts.Token;

        int attemptSequence = 0;
        long opId = Interlocked.Increment(ref _operationSeq);

        IProgress<YtdlpProgress>? CreateFencedProgress(int myAttempt)
        {
            if (progress is null)
                return null;
            return new FencedProgress(progress, () => Volatile.Read(ref attemptSequence) == myAttempt);
        }

        PluginLease? pluginLease = null;
        try
        {
            await InitializeOfflineAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            pluginLease = _pluginLoader.AcquireLease();

            // 1. Acquisizione toolchain iniziale (se manca al primo avvio, installa prima del tentativo 1)
            var acquire1 = await _binaryManager.AcquireToolchainLeaseAsync(ct).ConfigureAwait(false);
            if (!acquire1.Success || acquire1.Lease is null)
            {
                if (acquire1.Error is not null && IsRecoverableError(acquire1.Error.Code))
                {
                    _logger.Warn("RECOVERY", $"[{operationName}] Toolchain non pronta ({acquire1.Error.Code}): avvio installazione condivisa...");
                    var initUpdate = await _binaryManager.EnsureOrUpdateAsync(force: false, failedGeneration: null, progress, ct).ConfigureAwait(false);
                    if (!initUpdate.Success)
                    {
                        var err = initUpdate.Error ?? acquire1.Error;
                        progress?.Report(new YtdlpProgress(YtdlpStage.Failed, null, err.Message));
                        return new YtdlpResult<T>(null, err);
                    }

                    acquire1 = await _binaryManager.AcquireToolchainLeaseAsync(ct).ConfigureAwait(false);
                }

                if (!acquire1.Success || acquire1.Lease is null)
                {
                    var err = acquire1.Error ?? new YtdlpError(YtdlpErrorCode.BinaryMissing, "Toolchain non disponibile.");
                    progress?.Report(new YtdlpProgress(YtdlpStage.Failed, null, err.Message));
                    return new YtdlpResult<T>(null, err);
                }
            }

            // 2. Tentativo 1 (rilascia SEMPRE acquire1.Lease prima di qualsiasi recovery: CONC-01!)
            long firstAttemptGen = acquire1.Lease.Toolchain.Generation;
            int attempt1Id = Interlocked.Increment(ref attemptSequence);
            var (result1, structuralFault1) = await RunSingleAttemptAsync(
                pluginLease, acquire1.Lease, invokePlugin, materialize,
                CreateFencedProgress(attempt1Id), ct, opId, attempt1Id, searchMeta).ConfigureAwait(false);

            if (result1.Success)
            {
                progress?.Report(new YtdlpProgress(YtdlpStage.Completed, 100, "Completato."));
                return result1;
            }

            // Guasto strutturale del plugin esterno -> disattiva generazione difettosa + 1 fallback integrato
            if (structuralFault1 && pluginLease.IsExternal)
            {
                long badGen = pluginLease.GenerationId;
                pluginLease.Dispose();
                pluginLease = null;

                _pluginLoader.RetireExternalGenerationAndFallback(badGen, result1.Error?.Message ?? "Guasto strutturale");
                pluginLease = _pluginLoader.AcquireLease();

                var fallbackAcquire = await _binaryManager.AcquireToolchainLeaseAsync(ct).ConfigureAwait(false);
                if (fallbackAcquire.Success && fallbackAcquire.Lease is not null)
                {
                    int attemptFallbackId = Interlocked.Increment(ref attemptSequence);
                    progress?.Report(new YtdlpProgress(YtdlpStage.Retrying, 0, "Nuovo tentativo con plugin integrato..."));
                    var (fallbackRes, _) = await RunSingleAttemptAsync(
                        pluginLease, fallbackAcquire.Lease, invokePlugin, materialize,
                        CreateFencedProgress(attemptFallbackId), ct, opId, attemptFallbackId, searchMeta).ConfigureAwait(false);

                    progress?.Report(new YtdlpProgress(
                        fallbackRes.Success ? YtdlpStage.Completed : YtdlpStage.Failed,
                        fallbackRes.Success ? 100 : null,
                        fallbackRes.Success ? "Completato." : fallbackRes.Error?.Message));
                    return fallbackRes;
                }
            }

            // 3. Decisione di recovery basata esclusivamente su YtdlpErrorCode (REC-01)
            var err1 = result1.Error ?? new YtdlpError(YtdlpErrorCode.Unknown, "Operazione fallita.");
            if (!IsRecoverableError(err1.Code))
            {
                progress?.Report(new YtdlpProgress(YtdlpStage.Failed, null, err1.Message));
                return result1;
            }

            // 4. Recovery self-healing condiviso (il lease binario del tentativo 1 è già rilasciato!)
            _logger.Warn("RECOVERY", $"[{operationName}] Errore recuperabile ({err1.Code}): avvio self-healing (gen={firstAttemptGen})...");
            var updateRes = await _binaryManager.EnsureOrUpdateAsync(
                force: false,
                failedGeneration: firstAttemptGen,
                progress: progress,
                cancellationToken: ct).ConfigureAwait(false);

            // 5. Tentativo 2 (massimo 1 retry logico se esiste una toolchain utilizzabile)
            var acquire2 = await _binaryManager.AcquireToolchainLeaseAsync(ct).ConfigureAwait(false);
            if (!acquire2.Success || acquire2.Lease is null)
            {
                var finalErr = updateRes.Error ?? acquire2.Error ?? err1;
                progress?.Report(new YtdlpProgress(YtdlpStage.Failed, null, finalErr.Message));
                return new YtdlpResult<T>(null, finalErr);
            }

            int attempt2Id = Interlocked.Increment(ref attemptSequence);
            progress?.Report(new YtdlpProgress(YtdlpStage.Retrying, 0, "Nuovo tentativo dopo aggiornamento..."));

            var (result2, _) = await RunSingleAttemptAsync(
                pluginLease, acquire2.Lease, invokePlugin, materialize,
                CreateFencedProgress(attempt2Id), ct, opId, attempt2Id, searchMeta).ConfigureAwait(false);

            if (result2.Success)
            {
                progress?.Report(new YtdlpProgress(YtdlpStage.Completed, 100, "Completato."));
                return result2;
            }

            progress?.Report(new YtdlpProgress(YtdlpStage.Failed, null, result2.Error?.Message));
            return result2;
        }
        catch (OperationCanceledException)
        {
            progress?.Report(new YtdlpProgress(YtdlpStage.Cancelled, null, "Operazione annullata."));
            throw;
        }
        finally
        {
            pluginLease?.Dispose();
            ExitOperation();
        }
    }

    private async Task<(YtdlpResult<T> Result, bool StructuralFault)> RunSingleAttemptAsync<T>(
        PluginLease pluginLease,
        ToolchainLease toolchainLease,
        Func<IYtdlpPlugin, IProgress<YtdlpProgress>?, CancellationToken, Task<YtdlpResult<T>>> invokePlugin,
        Func<T, T> materialize,
        IProgress<YtdlpProgress>? attemptProgress,
        CancellationToken ct,
        long opId,
        int attemptNo,
        (int QueryLength, int MaxResults)? searchMeta)
        where T : class
    {
        using (toolchainLease)
        {
            var sw = Stopwatch.StartNew();
            Action<int, bool, int, int>? onMetrics = searchMeta.HasValue
                ? (exit, to, outL, errL) => _logger.Info("PROCESS",
                    $"operation={opId} attempt={attemptNo} exit={exit} timeout={to.ToString().ToLowerInvariant()} stdoutLines={outL} stderrLines={errL}")
                : null;

            if (searchMeta.HasValue)
            {
                var tc = toolchainLease.Toolchain;
                _logger.Info("SEARCH",
                    $"BEGIN operation={opId} attempt={attemptNo} plugin={pluginLease.PluginVersion} pluginGen={pluginLease.GenerationId} toolchainGen={tc.Generation} js={tc.JsRuntimeName} queryLength={searchMeta.Value.QueryLength} maxResults={searchMeta.Value.MaxResults}");
            }

            var scopedHost = new ScopedAttemptHost(this, toolchainLease.Toolchain, onMetrics);
            var previousHost = _currentAttemptHost.Value;
            _currentAttemptHost.Value = scopedHost;

            try
            {
                var raw = await invokePlugin(pluginLease.Plugin, attemptProgress, ct).ConfigureAwait(false);
                if (raw is null)
                {
                    return (
                        new YtdlpResult<T>(null, new YtdlpError(YtdlpErrorCode.PluginFailure, "Il plugin ha restituito null.")),
                        StructuralFault: true);
                }

                if (raw.Success && raw.Value is not null)
                {
                    // Materializza entro il lease per non trattenere collezioni definite nella DLL (API-01)
                    T hostValue = materialize(raw.Value);
                    if (hostValue is string s && string.IsNullOrWhiteSpace(s))
                    {
                        return (
                            new YtdlpResult<T>(null, new YtdlpError(YtdlpErrorCode.OutputMissing, "Output stringa vuoto dal plugin.")),
                            StructuralFault: false);
                    }

                    if (searchMeta.HasValue && hostValue is IReadOnlyList<YtdlpSearchResult> list)
                        _logger.Info("SEARCH", $"END operation={opId} attempt={attemptNo} success=true jsonValid=true entries={list.Count} elapsedMs={sw.ElapsedMilliseconds}");
                    return (new YtdlpResult<T>(hostValue, null), StructuralFault: false);
                }

                // Copia l'errore in un record neutrale dell'host
                var neutralErr = raw.Error is not null
                    ? new YtdlpError(raw.Error.Code, raw.Error.Message, raw.Error.ExitCode, YtdlpLogger.Redact(raw.Error.Diagnostic))
                    : new YtdlpError(YtdlpErrorCode.PluginFailure, "Errore non specificato dal plugin.");

                if (searchMeta.HasValue)
                    _logger.Warn("SEARCH", $"END operation={opId} attempt={attemptNo} success=false error={neutralErr.Code} elapsedMs={sw.ElapsedMilliseconds} detail={neutralErr.Message}");

                bool isStruct = neutralErr.Code is YtdlpErrorCode.PluginFailure or YtdlpErrorCode.PluginIncompatible;
                return (new YtdlpResult<T>(null, neutralErr), StructuralFault: isStruct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (YtdlpProcessStartException startEx)
            {
                return (
                    new YtdlpResult<T>(null, new YtdlpError(YtdlpErrorCode.BinaryInvalid, startEx.Message, startEx.NativeErrorCode)),
                    StructuralFault: false);
            }
            catch (YtdlpProcessStreamException streamEx)
            {
                if (searchMeta.HasValue)
                    _logger.Warn("SEARCH", $"END operation={opId} attempt={attemptNo} success=false error={streamEx.ErrorCode} elapsedMs={sw.ElapsedMilliseconds} detail={streamEx.Message}");
                return (
                    new YtdlpResult<T>(null, new YtdlpError(streamEx.ErrorCode, streamEx.Message)),
                    StructuralFault: false);
            }
            catch (YtdlpCallbackFaultException cbEx)
            {
                return (
                    new YtdlpResult<T>(null, new YtdlpError(YtdlpErrorCode.PluginFailure, cbEx.Message)),
                    StructuralFault: true);
            }
            catch (Exception ex)
            {
                // Non conservare mai l'oggetto Exception proveniente dalla DLL (API-01)
                string msg = $"Eccezione interna plugin ({ex.GetType().Name}): {ex.Message}";
                return (
                    new YtdlpResult<T>(null, new YtdlpError(YtdlpErrorCode.PluginFailure, msg)),
                    StructuralFault: true);
            }
            finally
            {
                scopedHost.Invalidate();
                _currentAttemptHost.Value = previousHost;
            }
        }
    }

    private bool TryEnterOperation()
    {
        lock (_stateLock)
        {
            if (_state != ProxyLifecycleState.Running)
                return false;
            _activeOperations++;
            return true;
        }
    }

    private void ExitOperation()
    {
        TaskCompletionSource<bool>? toComplete = null;
        lock (_stateLock)
        {
            _activeOperations--;
            if (_state != ProxyLifecycleState.Running && _activeOperations == 0 && _drainTcs is not null)
                toComplete = _drainTcs;
        }
        toComplete?.TrySetResult(true);
    }

    public async Task ShutdownAsync(TimeSpan deadline)
    {
        Task? waitDrain = null;
        lock (_stateLock)
        {
            if (_state == ProxyLifecycleState.Closed)
                return;
            if (_state == ProxyLifecycleState.Running)
            {
                _state = ProxyLifecycleState.Stopping;
                if (_activeOperations > 0)
                {
                    _drainTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    waitDrain = _drainTcs.Task;
                }
            }
            else if (_drainTcs is not null)
            {
                waitDrain = _drainTcs.Task;
            }
        }

        var sw = Stopwatch.StartNew();
        try
        {
            try { _shutdownCts.Cancel(); } catch { }

            TimeSpan Remaining()
            {
                var rem = deadline - sw.Elapsed;
                return rem > TimeSpan.FromMilliseconds(100) ? rem : TimeSpan.FromMilliseconds(100);
            }

            await _processRunner.BeginShutdownAndKillAllAsync(Remaining()).ConfigureAwait(false);

            if (waitDrain is not null)
            {
                try
                {
                    await waitDrain.WaitAsync(Remaining()).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    _logger.Warn("SHUTDOWN", $"Deadline scaduto con {_activeOperations} operazioni ancora attive.");
                }
            }

            if (_offlineInitialization.IsValueCreated)
            {
                try { await _offlineInitialization.Value.WaitAsync(Remaining()).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (TimeoutException) { _logger.Warn("SHUTDOWN", "Timeout chiusura init offline."); }
                catch (Exception ex) { _logger.Warn("SHUTDOWN", $"Init offline chiusa con avviso: {ex.Message}"); }
            }

            await _pluginLoader.DisposeAsync(Remaining()).ConfigureAwait(false);
            _binaryManager.Dispose();
            _shutdownCts.Dispose();
        }
        finally
        {
            lock (_stateLock)
            {
                _state = ProxyLifecycleState.Closed;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
    }

    private sealed class AmbientPluginHostBridge : IYtdlpPluginHost
    {
        private readonly YtdlpPluginProxy _proxy;

        public AmbientPluginHostBridge(YtdlpPluginProxy proxy) => _proxy = proxy;

        public string DefaultDownloadFolder => _proxy.DefaultDownloadFolder;
        public string JobsStagingRootFolder => _proxy.JobsStagingRootFolder;

        public YtdlpToolchain GetToolchainSnapshot()
        {
            var scoped = _proxy._currentAttemptHost.Value;
            if (scoped is null)
                throw new InvalidOperationException("GetToolchainSnapshot non consentito fuori dal contesto di un tentativo attivo.");
            return scoped.GetToolchainSnapshot();
        }

        public Task<YtdlpProcessResult> RunProcessAsync(
            YtdlpProcessRequest request,
            Action<string>? onStdOutLine = null,
            Action<string>? onStdErrLine = null,
            CancellationToken cancellationToken = default)
        {
            var scoped = _proxy._currentAttemptHost.Value;
            if (scoped is null)
                throw new InvalidOperationException("RunProcessAsync non consentito fuori dal contesto di un tentativo attivo.");
            return scoped.RunProcessAsync(request, onStdOutLine, onStdErrLine, cancellationToken);
        }
    }

    private sealed class ScopedAttemptHost : IYtdlpPluginHost
    {
        private readonly YtdlpPluginProxy _proxy;
        private readonly YtdlpToolchain _toolchain;
        private readonly string[] _allowedExecutables;
        private readonly Action<int, bool, int, int>? _onMetrics;
        private int _invalidated;

        public string DefaultDownloadFolder => _proxy.DefaultDownloadFolder;
        public string JobsStagingRootFolder => _proxy.JobsStagingRootFolder;

        public ScopedAttemptHost(YtdlpPluginProxy proxy, YtdlpToolchain toolchain, Action<int, bool, int, int>? onMetrics = null)
        {
            _proxy = proxy;
            _toolchain = toolchain;
            _onMetrics = onMetrics;

            var allowed = new List<string> { toolchain.YtdlpPath };
            if (!string.IsNullOrWhiteSpace(toolchain.FfmpegDirectory))
            {
                bool isWin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
                allowed.Add(Path.Combine(toolchain.FfmpegDirectory, isWin ? "ffmpeg.exe" : "ffmpeg"));
                allowed.Add(Path.Combine(toolchain.FfmpegDirectory, isWin ? "ffprobe.exe" : "ffprobe"));
            }
            _allowedExecutables = allowed.ToArray();
        }

        public void Invalidate() => Interlocked.Exchange(ref _invalidated, 1);

        public YtdlpToolchain GetToolchainSnapshot()
        {
            if (Volatile.Read(ref _invalidated) != 0)
                throw new ObjectDisposedException(nameof(ScopedAttemptHost), "Lease tentativo scaduto.");
            return _toolchain;
        }

        public Task<YtdlpProcessResult> RunProcessAsync(
            YtdlpProcessRequest request,
            Action<string>? onStdOutLine = null,
            Action<string>? onStdErrLine = null,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _invalidated) != 0)
                throw new ObjectDisposedException(nameof(ScopedAttemptHost), "Lease tentativo scaduto.");

            return _proxy._processRunner.RunForPluginAsync(
                request,
                _allowedExecutables,
                onStdOutLine,
                onStdErrLine,
                cancellationToken,
                _onMetrics);
        }
    }

    private sealed class FencedProgress : IProgress<YtdlpProgress>
    {
        private readonly IProgress<YtdlpProgress> _inner;
        private readonly Func<bool> _isCurrent;

        public FencedProgress(IProgress<YtdlpProgress> inner, Func<bool> isCurrent)
        {
            _inner = inner;
            _isCurrent = isCurrent;
        }

        public void Report(YtdlpProgress value)
        {
            if (!_isCurrent())
                return;

            // Il plugin non può emettere stati riservati al proxy (recovery/terminali)
            if (value.Stage is YtdlpStage.WaitingForUpdate or YtdlpStage.UpdatingYtdlp or
                YtdlpStage.UpdatingJsRuntime or YtdlpStage.VerifyingBinaries or
                YtdlpStage.Retrying or YtdlpStage.Completed or YtdlpStage.Failed or YtdlpStage.Cancelled)
                return;

            int? clampedPct = value.Percent.HasValue ? Math.Clamp(value.Percent.Value, 0, 100) : null;
            _inner.Report(new YtdlpProgress(value.Stage, clampedPct, value.Message));
        }
    }
}
