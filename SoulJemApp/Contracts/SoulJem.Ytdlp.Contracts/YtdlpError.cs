namespace SoulJem.Ytdlp.Contracts;

public sealed record YtdlpError(
    YtdlpErrorCode Code,
    string Message,
    int? ExitCode = null,
    string? Diagnostic = null);
