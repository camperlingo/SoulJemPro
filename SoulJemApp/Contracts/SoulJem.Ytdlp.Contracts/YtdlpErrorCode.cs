namespace SoulJem.Ytdlp.Contracts;

public enum YtdlpErrorCode
{
    None = 0,
    Unknown = 1,

    BinaryMissing = 10,
    BinaryInvalid = 11,
    JsRuntimeMissing = 12,
    JsRuntimeIncompatible = 13,

    ExtractorFailure = 20,
    HttpForbidden = 21,
    JavaScriptChallengeFailure = 22,
    RateLimited = 23,
    NetworkUnavailable = 24,
    VideoUnavailable = 25,
    AuthenticationRequired = 26,

    InvalidInput = 30,
    PermissionDenied = 31,
    DiskFull = 32,
    FfmpegUnavailable = 33,
    OutputMissing = 34,
    OutputConflict = 35,
    PostProcessingFailed = 36,

    Timeout = 40,
    Cancelled = 41,

    UpdateFailed = 50,
    PluginIncompatible = 51,
    PluginFailure = 52
}
