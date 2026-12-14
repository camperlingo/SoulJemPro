using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using SoulJemApp.Plugins;
using System.Collections.ObjectModel;
using System.IO;
using System;

namespace SoulJemApp.Views
{
    public class HistoryItem
    {
        public string Time { get; set; } = "";
        public string SingerName { get; set; } = "";
        public string SongTitle { get; set; } = "";
        public string SongPath { get; set; } = "";
        public DateTime DateAdded { get; set; } = DateTime.Now;
    }

    public partial class HistoryWindow : Window
    {
        public ObservableCollection<HistoryItem>? HistoryList { get; set; }
        private MainWindow? _mainWindow;
        private YtdlpPluginProxy? _ytdlpProxy;

        public HistoryWindow()
        {
            InitializeComponent();
        }

        public HistoryWindow(ObservableCollection<HistoryItem> history, MainWindow mainWin, YtdlpPluginProxy? ytdlpProxy = null) : this()
        {
            HistoryList = history;
            _mainWindow = mainWin;
            _ytdlpProxy = ytdlpProxy ?? mainWin.YtdlpProxy;

            var grid = this.FindControl<DataGrid>("HistoryGrid");
            if (grid != null) grid.ItemsSource = HistoryList;
        }

        private void ReloadButton_Click(object? sender, RoutedEventArgs e)
        {
            var grid = this.FindControl<DataGrid>("HistoryGrid");
            if (grid?.SelectedItem is HistoryItem selected && _mainWindow != null)
            {
                _mainWindow.AddSingerToQueue(selected.SingerName, selected.SongTitle, selected.SongPath);
                this.Close();
            }
        }

        private void CloseButton_Click(object? sender, RoutedEventArgs e) => this.Close();

        public void OnHistoryDoubleTapped(object sender, Avalonia.Input.TappedEventArgs e)
        {
            var grid = sender as DataGrid;
            if (grid?.SelectedItem is HistoryItem selected && _ytdlpProxy is not null)
            {
                var addWin = new AddSingerWindow(selected.SongPath, _ytdlpProxy, _mainWindow);
                addWin.ShowDialog(this);
            }
        }

        public async void OnSaveBaseClick(object? sender, RoutedEventArgs e)
        {
            var grid = this.FindControl<DataGrid>("HistoryGrid");
            if (grid?.SelectedItem is HistoryItem selected && !string.IsNullOrEmpty(selected.SongPath) && File.Exists(selected.SongPath))
            {
                var file = await this.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "Salva Base nel PC",
                    SuggestedFileName = Path.GetFileName(selected.SongPath)
                });

                if (file != null)
                {
                    File.Copy(selected.SongPath, file.Path.LocalPath, true);
                    Console.WriteLine($"[SISTEMA] Base esportata con successo: {file.Path.LocalPath}");
                }
            }
        }
    }
}
