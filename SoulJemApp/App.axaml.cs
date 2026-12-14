using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Data.Core.Plugins;
using Avalonia.Markup.Xaml;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SoulJemApp.Plugins;
using SoulJemApp.ViewModels;
using SoulJemApp.Views;

namespace SoulJemApp;

public partial class App : Application
{
    private YtdlpPluginProxy? _ytdlpProxy;
    private MainWindow? _mainWindow;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            DisableAvaloniaDataAnnotationValidation();

            string userRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "SoulJem_v5");

            _ytdlpProxy = new YtdlpPluginProxy(userRoot);
            _ = Task.Run(async () =>
            {
                try { await _ytdlpProxy.InitializeOfflineAsync().ConfigureAwait(false); }
                catch (Exception ex) { _ytdlpProxy.Logger.Warn("BOOT", $"Init offline YouTube: {ex.Message}"); }
            });

            _mainWindow = new MainWindow(_ytdlpProxy)
            {
                DataContext = new MainWindowViewModel()
            };

            desktop.MainWindow = _mainWindow;
            desktop.ShutdownRequested += OnDesktopShutdownRequested;
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void OnDesktopShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        if (_mainWindow is not null && !_mainWindow.IsShutdownCompleted)
        {
            e.Cancel = true;
            _ = _mainWindow.RequestControlledShutdownAsync();
        }
    }

    private void DisableAvaloniaDataAnnotationValidation()
    {
        var dataValidationPluginsToRemove =
            BindingPlugins.DataValidators.OfType<DataAnnotationsValidationPlugin>().ToArray();

        foreach (var plugin in dataValidationPluginsToRemove)
        {
            BindingPlugins.DataValidators.Remove(plugin);
        }
    }
}
