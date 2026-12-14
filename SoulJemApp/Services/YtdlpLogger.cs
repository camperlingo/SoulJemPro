using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace SoulJemApp.Services;

public sealed class YtdlpLogger
{
    private const long MaxLogBytes = 2 * 1024 * 1024; // 2 MB per file
    private readonly object _sync = new();
    private readonly string _logFilePath;
    private readonly bool _writeToConsole;

    private static readonly Regex SensitivePattern = new(
        @"(?i)(authorization\s*[:=]\s*[^\s""']+|cookie\s*[:=]\s*[^\r\n]+|(?:api[_-]?key|token|password|passwd|secret)\s*[:=]\s*[^\s&""']+)",
        RegexOptions.Compiled);

    public string LogFilePath => _logFilePath;

    public YtdlpLogger(string userDataRoot, bool writeToConsole = true)
    {
        string logsDir = Path.Combine(userDataRoot, "logs");
        Directory.CreateDirectory(logsDir);
        _logFilePath = Path.Combine(logsDir, "ytdlp.log");
        _writeToConsole = writeToConsole;
    }

    public void Info(string category, string message) => Write("INFO", category, message, ConsoleColor.Gray);
    public void Success(string category, string message) => Write("OK", category, message, ConsoleColor.Green);
    public void Warn(string category, string message) => Write("WARN", category, message, ConsoleColor.Yellow);
    public void Error(string category, string message) => Write("ERR", category, message, ConsoleColor.Red);

    public static string Redact(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;
        return SensitivePattern.Replace(input, "[REDACTED]");
    }

    private void Write(string level, string category, string message, ConsoleColor color)
    {
        string safeMessage = Redact(message);
        string line = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff} [{level}] [{category}] {safeMessage}";

        lock (_sync)
        {
            if (_writeToConsole)
            {
                try
                {
                    var prev = Console.ForegroundColor;
                    Console.ForegroundColor = color;
                    Console.WriteLine($"[{category}] {safeMessage}");
                    Console.ForegroundColor = prev;
                }
                catch
                {
                    // WinExe senza console collegata
                }
            }

            try
            {
                RotateIfNeeded();
                File.AppendAllText(_logFilePath, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // Il logger non deve mai interrompere il flusso live
            }
        }
    }

    private void RotateIfNeeded()
    {
        if (!File.Exists(_logFilePath))
            return;

        var info = new FileInfo(_logFilePath);
        if (info.Length < MaxLogBytes)
            return;

        string backup = _logFilePath + ".1";
        File.Move(_logFilePath, backup, overwrite: true);
    }
}
