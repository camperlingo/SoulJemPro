using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulJem.Ytdlp.Contracts;
using SoulJemApp.Services;

namespace SoulJemApp.Plugins;

public sealed class YtdlpPluginLoaderOptions
{
    public string UserDataRoot { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "SoulJem_v5");
    public long MaxDllBytes { get; init; } = 5L * 1024 * 1024; // 5 MB
    public int MaxRetiredLiveGenerations { get; init; } = 8;
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public Action<string>? FaultInjectionHook { get; init; }
}

internal sealed class PluginManifest
{
    public string? Sha256 { get; set; }
    public string? PluginVersion { get; set; }
    public DateTimeOffset InstalledUtc { get; set; }
}

internal sealed class PluginTransactionJournal
{
    public string TransactionId { get; set; } = string.Empty;
    public string Phase { get; set; } = string.Empty;
    public bool HasBackup { get; set; }
    public string? ExpectedSha256 { get; set; }
}

public sealed class PluginLease : IDisposable
{
    private readonly PluginGeneration _generation;
    private int _released;

    public IYtdlpPlugin Plugin => _generation.Plugin;
    public long GenerationId => _generation.GenerationId;
    public bool IsExternal => _generation.IsExternal;
    public string PluginVersion => _generation.PluginVersion;

    internal PluginLease(PluginGeneration generation)
    {
        _generation = generation;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
            _generation.ReleaseLease();
    }
}

internal sealed class PluginGeneration
{
    private readonly object _sync = new();
    private readonly Action<PluginGeneration> _onReadyToUnload;
    private int _activeLeases;
    private bool _retired;
    private bool _unloadDispatched;

    public long GenerationId { get; }
    public bool IsExternal { get; }
    public string PluginVersion { get; }
    public IYtdlpPlugin Plugin { get; }
    internal CollectiblePluginLoadContext? LoadContext { get; }

    public PluginGeneration(
        long generationId,
        bool isExternal,
        string pluginVersion,
        IYtdlpPlugin plugin,
        CollectiblePluginLoadContext? loadContext,
        Action<PluginGeneration> onReadyToUnload)
    {
        GenerationId = generationId;
        IsExternal = isExternal;
        PluginVersion = pluginVersion;
        Plugin = plugin;
        LoadContext = loadContext;
        _onReadyToUnload = onReadyToUnload;
    }

    public bool TryAcquireLease()
    {
        lock (_sync)
        {
            if (_retired)
                return false;
            _activeLeases++;
            return true;
        }
    }

    public void ReleaseLease()
    {
        bool shouldUnload = false;
        lock (_sync)
        {
            _activeLeases--;
            if (_retired && _activeLeases == 0 && !_unloadDispatched)
            {
                _unloadDispatched = true;
                shouldUnload = true;
            }
        }

        if (shouldUnload)
            _onReadyToUnload(this);
    }

    public void MarkRetired()
    {
        bool shouldUnload = false;
        lock (_sync)
        {
            _retired = true;
            if (_activeLeases == 0 && !_unloadDispatched)
            {
                _unloadDispatched = true;
                shouldUnload = true;
            }
        }

        if (shouldUnload)
            _onReadyToUnload(this);
    }
}

internal sealed class CollectiblePluginLoadContext : AssemblyLoadContext
{
    private static readonly Assembly ContractsAssembly = typeof(IYtdlpPlugin).Assembly;
    private static readonly string ContractsAssemblyName = ContractsAssembly.GetName().Name ?? "SoulJem.Ytdlp.Contracts";

    public CollectiblePluginLoadContext(string name) : base(name, isCollectible: true) { }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (string.Equals(assemblyName.Name, ContractsAssemblyName, StringComparison.OrdinalIgnoreCase))
            return ContractsAssembly;

        return null;
    }
}

/// <summary>
/// Gestisce validazione, caricamento collectible da stream, hot-swap atomico con lease per generazione,
/// persistenza con rollback e fallback automatico al plugin integrato (API-01 / CONC-01 / LIFE-01).
/// </summary>
public sealed class YtdlpPluginLoader : IAsyncDisposable
{
    public const string ExpectedEntryPointType = "SoulJem.YtdlpPlugin.YtdlpPlugin";
    public const int SupportedContractVersion = 1;

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private static readonly HashSet<string> ExactAllowedRefs = new(StringComparer.OrdinalIgnoreCase)
    {
        "SoulJem.Ytdlp.Contracts",
        "netstandard",
        "mscorlib"
    };

    private readonly YtdlpPluginLoaderOptions _options;
    private readonly IYtdlpPluginHost _pluginHostBridge;
    private readonly YtdlpLogger _logger;
    private readonly SemaphoreSlim _upgradeGate = new(1, 1);
    private readonly object _genSync = new();
    private readonly List<WeakReference> _retiredContextRefs = new();
    private readonly List<Task> _pendingDisposals = new();

    private PluginGeneration _activeGeneration;
    private long _nextGenerationId = 1;
    private volatile bool _disposed;

    public string PluginsDir { get; }
    public string ActiveDllPath { get; }
    public string StagingDir { get; }
    public string BackupDir { get; }
    public string ManifestPath { get; }
    public string JournalPath { get; }
    public string PluginLockPath { get; }

    public string ActivePluginVersion
    {
        get { lock (_genSync) return _activeGeneration.PluginVersion; }
    }

    public bool IsExternalPluginActive
    {
        get { lock (_genSync) return _activeGeneration.IsExternal; }
    }

    public int LiveRetiredContextCount
    {
        get
        {
            lock (_genSync)
            {
                _retiredContextRefs.RemoveAll(wr => !wr.IsAlive);
                return _retiredContextRefs.Count;
            }
        }
    }

    public YtdlpPluginLoader(
        YtdlpPluginLoaderOptions options,
        IYtdlpPluginHost pluginHostBridge,
        YtdlpLogger logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _pluginHostBridge = pluginHostBridge ?? throw new ArgumentNullException(nameof(pluginHostBridge));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        PluginsDir = Path.Combine(_options.UserDataRoot, "plugins");
        ActiveDllPath = Path.Combine(PluginsDir, "SoulJem.YtdlpPlugin.dll");
        StagingDir = Path.Combine(PluginsDir, ".staging");
        BackupDir = Path.Combine(PluginsDir, ".backup");
        ManifestPath = Path.Combine(PluginsDir, "plugin.manifest.json");
        JournalPath = Path.Combine(PluginsDir, "plugin.journal.json");
        PluginLockPath = Path.Combine(PluginsDir, ".plugin.lock");

        Directory.CreateDirectory(PluginsDir);
        Directory.CreateDirectory(StagingDir);
        Directory.CreateDirectory(BackupDir);
        CrossProcessLock.EnsureLockFileExists(PluginLockPath);

        _activeGeneration = CreateBuiltinGeneration();
    }

    public async Task InitializeFromDiskAsync(CancellationToken cancellationToken = default)
    {
        await _upgradeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        CrossProcessLock? crossLock = null;
        try
        {
            crossLock = await CrossProcessLock.AcquireExclusiveAsync(PluginLockPath, _options.LockTimeout, cancellationToken)
                .ConfigureAwait(false);

            RecoverPendingJournalNoLock();

            if (!File.Exists(ActiveDllPath))
            {
                _logger.Info("PLUGIN", $"Nessuna Micro-DLL esterna trovata: attivo plugin integrato ({_activeGeneration.PluginVersion}).");
                return;
            }

            byte[] dllBytes = await File.ReadAllBytesAsync(ActiveDllPath, cancellationToken).ConfigureAwait(false);
            var (gen, err) = TryLoadCandidateGeneration(dllBytes);
            if (gen is null || err is not null)
            {
                _logger.Warn("PLUGIN", $"Micro-DLL esterna non caricabile ({err?.Message}): fallback automatico al plugin integrato.");
                return;
            }

            SwapActiveGeneration(gen);
            _logger.Success("PLUGIN", $"Micro-DLL esterna caricata all'avvio: {gen.PluginVersion} (gen={gen.GenerationId}).");
        }
        catch (Exception ex)
        {
            _logger.Warn("PLUGIN", $"Errore inizializzazione plugin esterno ({ex.Message}): attivo fallback integrato.");
        }
        finally
        {
            crossLock?.Dispose();
            _upgradeGate.Release();
        }
    }

    public PluginLease AcquireLease()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(YtdlpPluginLoader));

        while (true)
        {
            PluginGeneration current;
            lock (_genSync)
            {
                current = _activeGeneration;
            }

            if (current.TryAcquireLease())
                return new PluginLease(current);
        }
    }

    public async Task<YtdlpResult<string>> ImportPluginAsync(
        Stream pluginStream,
        CancellationToken cancellationToken = default)
    {
        if (pluginStream is null)
            return new YtdlpResult<string>(null, new YtdlpError(YtdlpErrorCode.InvalidInput, "Stream plugin nullo."));

        if (_disposed)
            return new YtdlpResult<string>(null, new YtdlpError(YtdlpErrorCode.Cancelled, "Loader in fase di chiusura."));

        await _upgradeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        CrossProcessLock? crossLock = null;
        string? stagedPath = null;

        try
        {
            // Verifica cap generazioni ritirate ancora vive (LIFE-01)
            if (LiveRetiredContextCount >= _options.MaxRetiredLiveGenerations)
            {
                return new YtdlpResult<string>(null, new YtdlpError(
                    YtdlpErrorCode.PluginFailure,
                    $"Troppi plugin precedenti ancora in rilascio ({_options.MaxRetiredLiveGenerations}). Riprova fra qualche istante."));
            }

            // Lettura bounded dello stream (LIFE-01)
            byte[] dllBytes;
            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[65536];
                long total = 0;
                while (true)
                {
                    int read = await pluginStream.ReadAsync(buf, cancellationToken).ConfigureAwait(false);
                    if (read <= 0)
                        break;
                    total += read;
                    if (total > _options.MaxDllBytes)
                    {
                        return new YtdlpResult<string>(null, new YtdlpError(
                            YtdlpErrorCode.PluginIncompatible,
                            $"La DLL supera la dimensione massima consentita ({_options.MaxDllBytes / (1024 * 1024)} MB)."));
                    }
                    ms.Write(buf, 0, read);
                }
                dllBytes = ms.ToArray();
            }

            if (dllBytes.Length < 1024)
            {
                return new YtdlpResult<string>(null, new YtdlpError(
                    YtdlpErrorCode.PluginIncompatible,
                    "File DLL troppo piccolo o corrotto."));
            }

            // Validazione e caricamento in memoria PRIMA di toccare il file su disco
            var (candidateGen, loadErr) = TryLoadCandidateGeneration(dllBytes);
            if (candidateGen is null || loadErr is not null)
            {
                _logger.Error("PLUGIN", $"Upgrade rifiutato (plugin attivo preservato): {loadErr?.Message}");
                return new YtdlpResult<string>(null, loadErr ?? new YtdlpError(YtdlpErrorCode.PluginIncompatible, "Plugin non valido."));
            }

            crossLock = await CrossProcessLock.AcquireExclusiveAsync(PluginLockPath, _options.LockTimeout, cancellationToken)
                .ConfigureAwait(false);

            string txId = Guid.NewGuid().ToString("N")[..12];
            string sha256 = Convert.ToHexString(SHA256.HashData(dllBytes)).ToLowerInvariant();
            stagedPath = Path.Combine(StagingDir, $"SoulJem.YtdlpPlugin.{txId}.dll");
            string backupPath = Path.Combine(BackupDir, "SoulJem.YtdlpPlugin.dll");

            await File.WriteAllBytesAsync(stagedPath, dllBytes, cancellationToken).ConfigureAwait(false);

            var journal = new PluginTransactionJournal
            {
                TransactionId = txId,
                Phase = "BackingUp",
                HasBackup = File.Exists(ActiveDllPath),
                ExpectedSha256 = sha256
            };
            WriteJournalAtomic(journal);

            try
            {
                if (journal.HasBackup)
                    File.Copy(ActiveDllPath, backupPath, overwrite: true);

                _options.FaultInjectionHook?.Invoke("PluginAfterBackup");

                journal.Phase = "Committing";
                WriteJournalAtomic(journal);

                File.Move(stagedPath, ActiveDllPath, overwrite: true);
                stagedPath = null;

                _options.FaultInjectionHook?.Invoke("PluginAfterMove");

                var manifest = new PluginManifest
                {
                    Sha256 = sha256,
                    PluginVersion = candidateGen.PluginVersion,
                    InstalledUtc = DateTimeOffset.UtcNow
                };
                WriteManifestAtomic(manifest);
                TryDeleteFile(JournalPath);
            }
            catch (Exception ex)
            {
                _logger.Error("PLUGIN", $"Commit persistente fallito ({ex.Message}). Esecuzione rollback e rilascio candidato...");
                RollbackJournalNoLock(journal);
                candidateGen.MarkRetired();
                return new YtdlpResult<string>(null, new YtdlpError(YtdlpErrorCode.PluginFailure, $"Installazione plugin fallita: {ex.Message}"));
            }

            SwapActiveGeneration(candidateGen);
            _logger.Success("PLUGIN", $"Upgrade a caldo completato: {candidateGen.PluginVersion} (SHA-256: {sha256[..12]}..., gen={candidateGen.GenerationId}).");
            return new YtdlpResult<string>(candidateGen.PluginVersion, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new YtdlpResult<string>(null, new YtdlpError(YtdlpErrorCode.PluginFailure, $"Errore importazione plugin: {ex.Message}"));
        }
        finally
        {
            if (stagedPath is not null)
                TryDeleteFile(stagedPath);
            crossLock?.Dispose();
            _upgradeGate.Release();
        }
    }

    public bool RetireExternalGenerationAndFallback(long faultyGenerationId, string reason)
    {
        PluginGeneration? toRetire = null;
        lock (_genSync)
        {
            if (!_activeGeneration.IsExternal || _activeGeneration.GenerationId != faultyGenerationId)
                return false;

            toRetire = _activeGeneration;
            _activeGeneration = CreateBuiltinGeneration();
        }

        _logger.Warn("PLUGIN", $"Guasto strutturale plugin esterno (gen={faultyGenerationId}): {reason}. Attivato fallback integrato.");
        toRetire.MarkRetired();
        return true;
    }

    /// <summary>
    /// Esposto per il test deterministico B07 (WeakReference unloadability).
    /// </summary>
    internal WeakReference? GetLastRetiredContextWeakReference()
    {
        lock (_genSync)
        {
            return _retiredContextRefs.LastOrDefault();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private (PluginGeneration? Generation, YtdlpError? Error) TryLoadCandidateGeneration(byte[] dllBytes)
    {
        CollectiblePluginLoadContext? alc = null;
        try
        {
            long genId = Interlocked.Increment(ref _nextGenerationId);
            alc = new CollectiblePluginLoadContext($"SoulJem.YtdlpPlugin.Gen{genId}");

            Assembly asm;
            using (var ms = new MemoryStream(dllBytes, writable: false))
            {
                asm = alc.LoadFromStream(ms);
            }

            // Verifica allowlist dipendenze (nessuna libreria UI/esterna non autorizzata)
            foreach (var refName in asm.GetReferencedAssemblies())
            {
                string n = refName.Name ?? string.Empty;
                if (!ExactAllowedRefs.Contains(n) && !n.StartsWith("System.", StringComparison.OrdinalIgnoreCase))
                {
                    alc.Unload();
                    return (null, new YtdlpError(
                        YtdlpErrorCode.PluginIncompatible,
                        $"Dipendenza esterna non autorizzata nella DLL: '{n}'."));
                }
            }

            Type? entryType = asm.GetType(ExpectedEntryPointType, throwOnError: false, ignoreCase: false);
            if (entryType is null || !entryType.IsClass || entryType.IsAbstract)
            {
                alc.Unload();
                return (null, new YtdlpError(
                    YtdlpErrorCode.PluginIncompatible,
                    $"Entry point richiesto '{ExpectedEntryPointType}' non trovato."));
            }

            if (!typeof(IYtdlpPlugin).IsAssignableFrom(entryType))
            {
                alc.Unload();
                return (null, new YtdlpError(
                    YtdlpErrorCode.PluginIncompatible,
                    $"Il tipo '{ExpectedEntryPointType}' non implementa IYtdlpPlugin (possibile copia privata del contratto)."));
            }

            var ctor = entryType.GetConstructor(new[] { typeof(IYtdlpPluginHost) });
            if (ctor is null)
            {
                alc.Unload();
                return (null, new YtdlpError(
                    YtdlpErrorCode.PluginIncompatible,
                    $"Costruttore richiesto 'public YtdlpPlugin(IYtdlpPluginHost host)' mancante."));
            }

            object? instanceObj = ctor.Invoke(new object[] { _pluginHostBridge });
            if (instanceObj is not IYtdlpPlugin plugin)
            {
                alc.Unload();
                return (null, new YtdlpError(YtdlpErrorCode.PluginIncompatible, "Istanza plugin non valida."));
            }

            if (plugin.ContractVersion != SupportedContractVersion)
            {
                int foundVer = plugin.ContractVersion;
                try { plugin.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
                alc.Unload();
                return (null, new YtdlpError(
                    YtdlpErrorCode.PluginIncompatible,
                    $"ContractVersion incompatibile: atteso {SupportedContractVersion}, trovato {foundVer}."));
            }

            string version = string.IsNullOrWhiteSpace(plugin.PluginVersion) ? "ext-unknown" : plugin.PluginVersion.Trim();
            var generation = new PluginGeneration(
                genId,
                isExternal: true,
                version,
                plugin,
                alc,
                DispatchUnloadGeneration);

            return (generation, null);
        }
        catch (Exception ex)
        {
            string msg = $"{ex.GetType().Name}: {ex.InnerException?.Message ?? ex.Message}";
            try { alc?.Unload(); } catch { }
            return (null, new YtdlpError(YtdlpErrorCode.PluginIncompatible, $"Caricamento DLL fallito ({msg})."));
        }
    }

    private PluginGeneration CreateBuiltinGeneration()
    {
        long genId = Interlocked.Increment(ref _nextGenerationId);
        var builtin = new YtdlpPlugin(_pluginHostBridge);
        return new PluginGeneration(
            genId,
            isExternal: false,
            builtin.PluginVersion,
            builtin,
            loadContext: null,
            DispatchUnloadGeneration);
    }

    private void SwapActiveGeneration(PluginGeneration newGen)
    {
        PluginGeneration oldGen;
        lock (_genSync)
        {
            oldGen = _activeGeneration;
            _activeGeneration = newGen;
            if (oldGen.LoadContext is not null)
            {
                _retiredContextRefs.RemoveAll(wr => !wr.IsAlive);
                _retiredContextRefs.Add(new WeakReference(oldGen.LoadContext, trackResurrection: true));
            }
        }

        oldGen.MarkRetired();
    }

    private void DispatchUnloadGeneration(PluginGeneration gen)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var disposeTask = gen.Plugin.DisposeAsync().AsTask();
                await disposeTask.WaitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Warn("PLUGIN", $"DisposeAsync plugin gen={gen.GenerationId} interrotto: {ex.Message}");
            }
            finally
            {
                try { gen.LoadContext?.Unload(); } catch { }
            }
        });

        lock (_genSync)
        {
            _pendingDisposals.RemoveAll(t => t.IsCompleted);
            _pendingDisposals.Add(task);
        }
    }

    private void RecoverPendingJournalNoLock()
    {
        if (!File.Exists(JournalPath))
            return;

        try
        {
            var journal = JsonSerializer.Deserialize<PluginTransactionJournal>(File.ReadAllText(JournalPath, Encoding.UTF8));
            if (journal is not null)
            {
                _logger.Warn("PLUGIN", $"Rilevata installazione plugin interrotta ({journal.TransactionId}). Ripristino...");
                RollbackJournalNoLock(journal);
            }
            else
            {
                TryDeleteFile(JournalPath);
            }
        }
        catch
        {
            TryDeleteFile(JournalPath);
        }
    }

    private void RollbackJournalNoLock(PluginTransactionJournal journal)
    {
        try
        {
            string backupPath = Path.Combine(BackupDir, "SoulJem.YtdlpPlugin.dll");
            if (journal.HasBackup && File.Exists(backupPath))
            {
                File.Copy(backupPath, ActiveDllPath, overwrite: true);
            }
            else if (!journal.HasBackup && File.Exists(ActiveDllPath))
            {
                TryDeleteFile(ActiveDllPath);
            }
            TryDeleteFile(JournalPath);
        }
        catch (Exception ex)
        {
            _logger.Error("PLUGIN", $"Rollback plugin incompleto: {ex.Message}");
        }
    }

    private void WriteManifestAtomic(PluginManifest manifest)
    {
        string tmp = ManifestPath + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(manifest, JsonOpts), Encoding.UTF8);
        File.Move(tmp, ManifestPath, overwrite: true);
    }

    private void WriteJournalAtomic(PluginTransactionJournal journal)
    {
        string tmp = JournalPath + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(journal, JsonOpts), Encoding.UTF8);
        File.Move(tmp, JournalPath, overwrite: true);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync(TimeSpan deadline)
    {
        if (_disposed)
            return;
        _disposed = true;

        PluginGeneration current;
        Task[] pending;
        lock (_genSync)
        {
            current = _activeGeneration;
            pending = _pendingDisposals.ToArray();
        }

        current.MarkRetired();

        lock (_genSync)
        {
            pending = _pendingDisposals.ToArray();
        }

        if (pending.Length > 0)
        {
            try
            {
                await Task.WhenAll(pending).WaitAsync(deadline).ConfigureAwait(false);
            }
            catch
            {
                _logger.Warn("PLUGIN", "Timeout scaduto durante DisposeAsync dei plugin in chiusura.");
            }
        }

        _upgradeGate.Dispose();
    }
}
