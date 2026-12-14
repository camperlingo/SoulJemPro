using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SoulJem.Ytdlp.Contracts;

namespace SoulJemApp.Services;

public sealed class YtdlpProcessStartException : Exception
{
    public int NativeErrorCode { get; }
    public YtdlpProcessStartException(string message, int nativeErrorCode, Exception? inner = null)
        : base(message, inner)
    {
        NativeErrorCode = nativeErrorCode;
    }
}

public sealed class YtdlpCallbackFaultException : Exception
{
    public YtdlpCallbackFaultException(string message) : base(message) { }
}

public sealed class YtdlpProcessStreamException : Exception
{
    public YtdlpErrorCode ErrorCode { get; }
    public YtdlpProcessStreamException(YtdlpErrorCode errorCode, string message, Exception? inner = null)
        : base(message, inner) => ErrorCode = errorCode;
}

/// <summary>
/// Process runner centralizzato dell'host (Sigillo API-01 / §8).
/// Garantisce ArgumentList, allowlist eseguibili, drain concorrente bounded di stdout/stderr,
/// isolamento eccezioni callback, timeout, tree-kill su cancellazione e tracking per shutdown.
/// </summary>
public sealed class YtdlpProcessRunner
{
    public const int MaxLineChars = 16 * 1024;
    public const int MaxJsonLineChars = 8 * 1024 * 1024;
    public const int MaxTailChars = 32 * 1024;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan MaxAllowedTimeout = TimeSpan.FromMinutes(60);

    private static readonly HashSet<string> ForbiddenEnvKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "LD_PRELOAD",
        "LD_LIBRARY_PATH",
        "DYLD_INSERT_LIBRARIES",
        "DYLD_LIBRARY_PATH",
        "PATH",
        "PATHEXT",
        "COMSPEC",
        "IFS",
        "PYTHONHOME",
        "PYTHONPATH"
    };

    private readonly YtdlpLogger _logger;
    private readonly int _maxJsonLineChars;
    private readonly ConcurrentDictionary<int, Process> _activeProcesses = new();
    private volatile bool _isShuttingDown;

    internal Func<TextReader, TextReader>? TestStdOutInterceptor { get; set; }
    public int ActiveProcessCount => _activeProcesses.Count;

    public YtdlpProcessRunner(YtdlpLogger logger, int maxJsonLineChars = MaxJsonLineChars)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _maxJsonLineChars = maxJsonLineChars > 0 ? maxJsonLineChars : MaxJsonLineChars;
    }

    public Task<YtdlpProcessResult> RunInternalAsync(
        YtdlpProcessRequest request,
        Action<string>? onStdOutLine = null,
        Action<string>? onStdErrLine = null,
        CancellationToken cancellationToken = default)
        => RunCoreAsync(request, allowedExecutables: null, onStdOutLine, onStdErrLine, cancellationToken);

    public Task<YtdlpProcessResult> RunForPluginAsync(
        YtdlpProcessRequest request,
        IReadOnlyCollection<string> allowedExecutables,
        Action<string>? onStdOutLine = null,
        Action<string>? onStdErrLine = null,
        CancellationToken cancellationToken = default,
        Action<int, bool, int, int>? onMetrics = null)
    {
        if (allowedExecutables is null || allowedExecutables.Count == 0)
            throw new InvalidOperationException("Nessun eseguibile autorizzato nella toolchain del tentativo.");

        return RunCoreAsync(request, allowedExecutables, onStdOutLine, onStdErrLine, cancellationToken, onMetrics);
    }

    private async Task<YtdlpProcessResult> RunCoreAsync(
        YtdlpProcessRequest request,
        IReadOnlyCollection<string>? allowedExecutables,
        Action<string>? onStdOutLine,
        Action<string>? onStdErrLine,
        CancellationToken cancellationToken,
        Action<int, bool, int, int>? onMetrics = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (_isShuttingDown)
            throw new OperationCanceledException("Sottosistema YouTube in fase di arresto.");

        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(request.FileName) || !Path.IsPathRooted(request.FileName))
            throw new ArgumentException("FileName deve essere un percorso assoluto.", nameof(request));

        string canonicalExe = Path.GetFullPath(request.FileName);
        if (!File.Exists(canonicalExe))
            throw new FileNotFoundException($"Eseguibile non trovato: '{canonicalExe}'.", canonicalExe);

        if (allowedExecutables is not null)
        {
            var comparer = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;

            bool allowed = false;
            foreach (string item in allowedExecutables)
            {
                if (!string.IsNullOrWhiteSpace(item) && comparer.Equals(Path.GetFullPath(item), canonicalExe))
                {
                    allowed = true;
                    break;
                }
            }

            if (!allowed)
                throw new UnauthorizedAccessException($"Eseguibile non autorizzato dalla toolchain attiva: '{canonicalExe}'.");
        }

        // Copia difensiva di argomenti e variabili ambiente in collezioni dell'host (API-01)
        var copiedArgs = new List<string>(request.Arguments?.Count ?? 0);
        if (request.Arguments is not null)
        {
            foreach (string arg in request.Arguments)
            {
                if (arg is null)
                    throw new ArgumentException("Un argomento del processo non può essere null.", nameof(request));
                copiedArgs.Add(arg);
            }
        }

        Dictionary<string, string>? copiedEnv = null;
        if (request.EnvironmentVariables is not null && request.EnvironmentVariables.Count > 0)
        {
            copiedEnv = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in request.EnvironmentVariables)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || ForbiddenEnvKeys.Contains(kv.Key))
                    throw new UnauthorizedAccessException($"Variabile d'ambiente non consentita: '{kv.Key}'.");
                copiedEnv[kv.Key] = kv.Value ?? string.Empty;
            }
        }

        string? workingDir = null;
        if (!string.IsNullOrWhiteSpace(request.WorkingDirectory))
        {
            workingDir = Path.GetFullPath(request.WorkingDirectory);
            if (!Directory.Exists(workingDir))
                throw new DirectoryNotFoundException($"WorkingDirectory non esistente: '{workingDir}'.");
        }

        TimeSpan timeout = request.Timeout ?? DefaultTimeout;
        if (timeout <= TimeSpan.Zero || timeout > MaxAllowedTimeout)
            throw new ArgumentOutOfRangeException(nameof(request), $"Timeout non valido: {timeout}.");

        var psi = new ProcessStartInfo
        {
            FileName = canonicalExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (workingDir is not null)
            psi.WorkingDirectory = workingDir;

        foreach (string arg in copiedArgs)
            psi.ArgumentList.Add(arg);

        if (copiedEnv is not null)
        {
            foreach (var kv in copiedEnv)
                psi.Environment[kv.Key] = kv.Value;
        }

        using var process = new Process { StartInfo = psi };

        try
        {
            if (!process.Start())
                throw new YtdlpProcessStartException($"Impossibile avviare il processo '{canonicalExe}'.", -1);
        }
        catch (Win32Exception wex)
        {
            throw new YtdlpProcessStartException(
                $"Avvio fallito per '{canonicalExe}': {wex.Message}",
                wex.NativeErrorCode,
                wex);
        }

        int pid = -1;
        try { pid = process.Id; } catch { }
        if (pid > 0)
            _activeProcesses[pid] = process;

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        bool callbacksClosed = false;
        string? callbackErrorMessage = null;
        object callbackStateLock = new();

        void CloseCallbacks()
        {
            lock (callbackStateLock)
            {
                callbacksClosed = true;
            }
        }

        void SafeInvoke(Action<string>? cb, string line)
        {
            if (cb is null)
                return;

            lock (callbackStateLock)
            {
                if (callbacksClosed)
                    return;
            }

            try
            {
                cb(line);
            }
            catch (Exception ex)
            {
                // Non conserviamo mai l'oggetto Exception proveniente dalla DLL (API-01)
                string msg = $"Callback plugin fallita ({ex.GetType().Name}): {ex.Message}";
                lock (callbackStateLock)
                {
                    callbacksClosed = true;
                    callbackErrorMessage ??= msg;
                }
                TryKillProcessTree(process);
            }
        }

        var outTail = new BoundedStringTail(MaxTailChars);
        var errTail = new BoundedStringTail(MaxTailChars);
        bool expectsSingleJson = copiedArgs.Contains("--dump-single-json");
        int stdoutLimit = expectsSingleJson ? _maxJsonLineChars : MaxLineChars;
        int outLines = 0, errLines = 0;
        YtdlpErrorCode streamErrCode = YtdlpErrorCode.OutputMissing;
        string? streamErrMsg = null;
        bool timedOut = false;
        bool userCancelled = false;

        bool IsExpectedStop()
        {
            if (cancellationToken.IsCancellationRequested || timeoutCts.IsCancellationRequested)
                return true;
            lock (callbackStateLock) return callbacksClosed;
        }

        void RecordStreamFault(YtdlpErrorCode code, string msg)
        {
            lock (callbackStateLock)
            {
                callbacksClosed = true;
                if (streamErrMsg is null) { streamErrCode = code; streamErrMsg = msg; }
            }
            TryKillProcessTree(process);
        }

        TextReader outReader = (allowedExecutables is not null && TestStdOutInterceptor is not null)
            ? TestStdOutInterceptor(process.StandardOutput) : process.StandardOutput;

        Task outTask = DrainReaderAsync(outReader, outTail, stdoutLimit, expectsSingleJson, "stdout",
            line => SafeInvoke(onStdOutLine, line), IsExpectedStop, RecordStreamFault,
            () => Interlocked.Increment(ref outLines));
        Task errTask = DrainReaderAsync(process.StandardError, errTail, MaxLineChars, false, "stderr",
            line => SafeInvoke(onStdErrLine, line), IsExpectedStop, RecordStreamFault,
            () => Interlocked.Increment(ref errLines));

        try
        {
            try
            {
                await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                CloseCallbacks();
                if (cancellationToken.IsCancellationRequested)
                {
                    userCancelled = true;
                }
                else if (timeoutCts.IsCancellationRequested)
                {
                    timedOut = true;
                }

                TryKillProcessTree(process);
                await WaitPostKillAsync(process, TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }

            // Attendi sempre il drain completo di entrambi i pipe prima di tornare (API-01)
            await Task.WhenAll(outTask, errTask).ConfigureAwait(false);
            CloseCallbacks();

            if (userCancelled)
                throw new OperationCanceledException("Operazione processo annullata dall'utente.", cancellationToken);

            if (streamErrMsg is not null && !timedOut)
            {
                onMetrics?.Invoke(-1, false, Volatile.Read(ref outLines), Volatile.Read(ref errLines));
                throw new YtdlpProcessStreamException(streamErrCode, streamErrMsg);
            }

            if (callbackErrorMessage is not null)
                throw new YtdlpCallbackFaultException(callbackErrorMessage);

            int exitCode = -1;
            if (!timedOut)
            {
                try
                {
                    if (process.HasExited)
                        exitCode = process.ExitCode;
                }
                catch
                {
                    exitCode = -1;
                }
            }

            int finalExit = timedOut ? -1 : exitCode;
            onMetrics?.Invoke(finalExit, timedOut, Volatile.Read(ref outLines), Volatile.Read(ref errLines));
            return new YtdlpProcessResult(
                ExitCode: finalExit,
                TimedOut: timedOut,
                StdOutTail: YtdlpLogger.Redact(outTail.ToString()),
                StdErrTail: YtdlpLogger.Redact(errTail.ToString()));
        }
        finally
        {
            CloseCallbacks();
            if (pid > 0)
                _activeProcesses.TryRemove(pid, out _);
        }
    }

    public async Task BeginShutdownAndKillAllAsync(TimeSpan deadline)
    {
        _isShuttingDown = true;

        var sw = Stopwatch.StartNew();
        foreach (var kv in _activeProcesses)
        {
            TryKillProcessTree(kv.Value);
        }

        while (!_activeProcesses.IsEmpty && sw.Elapsed < deadline)
        {
            await Task.Delay(50).ConfigureAwait(false);
        }

        if (!_activeProcesses.IsEmpty)
        {
            _logger.Warn("PROCESS", $"Shutdown: {_activeProcesses.Count} processi esterni ancora in uscita allo scadere del deadline.");
        }
    }

    private static async Task DrainReaderAsync(
        TextReader reader, BoundedStringTail tail, int maxLineChars, bool failOnOverflow, string streamName,
        Action<string> onLine, Func<bool> isExpectedStop,
        Action<YtdlpErrorCode, string> onStreamFault, Action onLineCounted)
    {
        var lineBuffer = new StringBuilder(256);
        char[] chunk = new char[4096];

        try
        {
            while (true)
            {
                int read = await reader.ReadAsync(chunk, 0, chunk.Length).ConfigureAwait(false);
                if (read <= 0) break;

                for (int i = 0; i < read; i++)
                {
                    char c = chunk[i];
                    if (c == '\r') continue;

                    if (c == '\n')
                    {
                        string line = lineBuffer.ToString();
                        lineBuffer.Clear();
                        onLineCounted();
                        tail.AppendLine(line);
                        onLine(line);
                    }
                    else if (lineBuffer.Length < maxLineChars)
                    {
                        lineBuffer.Append(c);
                    }
                    else if (failOnOverflow)
                    {
                        onStreamFault(YtdlpErrorCode.OutputMissing,
                            $"Output {streamName} supera il limite massimo consentito ({maxLineChars} caratteri).");
                        return;
                    }
                }
            }

            if (lineBuffer.Length > 0)
            {
                string last = lineBuffer.ToString();
                onLineCounted();
                tail.AppendLine(last);
                onLine(last);
            }
        }
        catch (Exception ex)
        {
            if (!isExpectedStop())
            {
                onStreamFault(YtdlpErrorCode.OutputMissing,
                    $"Errore lettura stream {streamName} ({ex.GetType().Name}): {ex.Message}");
            }
        }
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Processo già uscito o permesso negato su figlio già terminato
        }
    }

    private static async Task WaitPostKillAsync(Process process, TimeSpan maxWait)
    {
        try
        {
            using var cts = new CancellationTokenSource(maxWait);
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private sealed class BoundedStringTail
    {
        private readonly int _maxChars;
        private readonly Queue<string> _lines = new();
        private int _totalChars;

        public BoundedStringTail(int maxChars) => _maxChars = maxChars;

        public void AppendLine(string line)
        {
            string clipped = line.Length > MaxLineChars ? line[..MaxLineChars] : line;
            _lines.Enqueue(clipped);
            _totalChars += clipped.Length + 1;

            while (_totalChars > _maxChars && _lines.Count > 1)
            {
                string removed = _lines.Dequeue();
                _totalChars -= removed.Length + 1;
            }
        }

        public override string ToString() => string.Join(Environment.NewLine, _lines);
    }
}
