using Avalonia;
using System;
using SoulJemApp.Services;

namespace SoulJemApp;

sealed class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Risoluzione cross-platform unica e idempotente (Linux/Windows, FFmpeg 6/7)
        FfmpegPathResolver.ConfigureNativeLibraries();

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace()
            .With(new SkiaOptions
            {
                MaxGpuResourceSizeBytes = 8096000 * 256
            });
}
