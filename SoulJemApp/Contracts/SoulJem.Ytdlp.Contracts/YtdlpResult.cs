namespace SoulJem.Ytdlp.Contracts;

public sealed record YtdlpResult<T>(
    T? Value,
    YtdlpError? Error)
    where T : class
{
    public bool Success =>
        Error is null && Value is not null;
}
