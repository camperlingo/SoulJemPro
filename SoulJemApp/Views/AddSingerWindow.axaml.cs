using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using SoulJemApp.Models;
using SoulJemApp.Plugins;
using System;
using System.IO;

namespace SoulJemApp.Views
{
    public partial class AddSingerWindow : Window
    {
        private readonly YtdlpPluginProxy? _ytdlpProxy;
        private readonly MainWindow? _mainWindow;
        private SingerItem? _editingSinger = null;
        private bool _isClosed;

        // Costruttore designer (non istanzia plugin reali)
        public AddSingerWindow()
        {
            InitializeComponent();
        }

        public AddSingerWindow(string filePath, YtdlpPluginProxy ytdlpProxy, MainWindow? mainWindow = null, string knownTitle = "") : this()
        {
            _ytdlpProxy = ytdlpProxy ?? throw new ArgumentNullException(nameof(ytdlpProxy));
            _mainWindow = mainWindow;

            var pathInput = this.FindControl<TextBox>("PathInput");
            var titleInput = this.FindControl<TextBox>("SongTitleInput");

            if (pathInput != null && !string.IsNullOrEmpty(filePath))
            {
                pathInput.Text = filePath;

                if (titleInput != null)
                {
                    if (!string.IsNullOrEmpty(knownTitle))
                    {
                        titleInput.Text = knownTitle;
                    }
                    else if (filePath.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    {
                        titleInput.Text = "Video Web (Scrivi qui il Titolo!)";
                    }
                    else
                    {
                        titleInput.Text = Path.GetFileNameWithoutExtension(filePath);
                    }
                }
            }
        }

        public AddSingerWindow(SingerItem singerToEdit, YtdlpPluginProxy ytdlpProxy, MainWindow? mainWindow = null) : this()
        {
            _editingSinger = singerToEdit ?? throw new ArgumentNullException(nameof(singerToEdit));
            _ytdlpProxy = ytdlpProxy ?? throw new ArgumentNullException(nameof(ytdlpProxy));
            _mainWindow = mainWindow;

            var nameInput = this.FindControl<TextBox>("SingerNameInput");
            var titleInput = this.FindControl<TextBox>("SongTitleInput");
            var pathInput = this.FindControl<TextBox>("PathInput");
            var pitchSlider = this.FindControl<Slider>("PitchSlider");

            if (nameInput != null) nameInput.Text = singerToEdit.Name;
            if (titleInput != null) titleInput.Text = singerToEdit.SongTitle;
            if (pathInput != null) pathInput.Text = singerToEdit.SongPath;
            if (pitchSlider != null) pitchSlider.Value = singerToEdit.Pitch;
        }

        protected override void OnClosed(EventArgs e)
        {
            _isClosed = true;
            base.OnClosed(e);
        }

        private MainWindow? ResolveMainWindow()
        {
            if (_mainWindow is not null)
                return _mainWindow;

            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
                desktop.MainWindow is MainWindow mw)
            {
                return mw;
            }
            return null;
        }

        public void OnSearchWebClick(object sender, RoutedEventArgs e)
        {
            var titleInput = this.FindControl<TextBox>("SongTitleInput");
            string query = titleInput?.Text?.Trim() ?? "";

            if (string.IsNullOrEmpty(query) || query == "Video Web (Scrivi qui il Titolo!)") return;

            var proxy = _ytdlpProxy ?? ResolveMainWindow()?.YtdlpProxy;
            if (proxy is null) return;

            string finalQuery = "karaoke " + query;

            var searchWin = new YouTubeSearchWindow(finalQuery, "ytsearch", proxy, false, (selectedUrl) =>
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (_isClosed) return;
                    var pathInput = this.FindControl<TextBox>("PathInput");
                    if (pathInput != null && !string.IsNullOrEmpty(selectedUrl))
                    {
                        pathInput.Text = selectedUrl;
                    }
                });
            });
            searchWin.Show();
        }

        public async void OnBrowseClick(object sender, RoutedEventArgs e)
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Seleziona Base", AllowMultiple = false });
            if (files != null && files.Count > 0)
            {
                string path = files[0].Path.LocalPath;
                var pathInput = this.FindControl<TextBox>("PathInput");
                if (pathInput != null) pathInput.Text = path;

                var titleInput = this.FindControl<TextBox>("SongTitleInput");
                if (titleInput != null) titleInput.Text = Path.GetFileNameWithoutExtension(path);
            }
        }

        public void PitchMinus_Click(object sender, RoutedEventArgs e)
        {
            var pitchSlider = this.FindControl<Slider>("PitchSlider");
            if (pitchSlider != null && pitchSlider.Value > pitchSlider.Minimum) pitchSlider.Value -= 1;
        }

        public void PitchPlus_Click(object sender, RoutedEventArgs e)
        {
            var pitchSlider = this.FindControl<Slider>("PitchSlider");
            if (pitchSlider != null && pitchSlider.Value < pitchSlider.Maximum) pitchSlider.Value += 1;
        }

        private void OnAddToPlaylist(object sender, RoutedEventArgs e)
        {
            var nameInput = this.FindControl<TextBox>("SingerNameInput")?.Text ?? "Anonimo";
            var pathInput = this.FindControl<TextBox>("PathInput")?.Text?.Trim() ?? "";
            var titleInput = this.FindControl<TextBox>("SongTitleInput")?.Text?.Trim() ?? "";
            var pitchSlider = this.FindControl<Slider>("PitchSlider");

            int pitch = pitchSlider != null ? (int)pitchSlider.Value : 0;

            string title = titleInput;
            if (string.IsNullOrEmpty(title))
            {
                title = pathInput.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? "URL Web Sconosciuto"
                    : Path.GetFileNameWithoutExtension(pathInput);
            }

            var mainWin = ResolveMainWindow();

            if (_editingSinger != null)
            {
                bool pathChanged = !string.Equals(_editingSinger.SongPath, pathInput, StringComparison.Ordinal);
                bool pitchChanged = _editingSinger.Pitch != pitch;
                bool wasWaiting = _editingSinger.Status.Contains("CERCARE") ||
                                  _editingSinger.Status.Contains("ATTESA") ||
                                  _editingSinger.Status.Contains("ERRORE");

                _editingSinger.Name = nameInput;
                _editingSinger.SongPath = pathInput;
                _editingSinger.SongTitle = title;
                _editingSinger.Pitch = pitch;

                if (pathChanged || pitchChanged || (wasWaiting && pathInput.StartsWith("http", StringComparison.OrdinalIgnoreCase)))
                {
                    _editingSinger.Status = "DA ELABORARE";
                    if (mainWin != null)
                        _ = mainWin.ProcessSingerBackground(_editingSinger);
                }

                Console.WriteLine($"[SISTEMA] Cantante '{nameInput}' aggiornato!");
            }
            else
            {
                var newSinger = new SingerItem
                {
                    Name = nameInput,
                    SongPath = pathInput,
                    SongTitle = title,
                    Pitch = pitch,
                    Status = "IN ATTESA",
                    ProgressValue = 0
                };

                if (mainWin != null)
                {
                    mainWin.SingersQueue.Add(newSinger);
                    Console.WriteLine($"[SISTEMA] Cantante '{nameInput}' aggiunto!");
                    _ = mainWin.ProcessSingerBackground(newSinger);
                }
            }

            this.Close();
        }

        private void OnPianoBarInstant(object sender, RoutedEventArgs e)
        {
            var nameInput = this.FindControl<TextBox>("SingerNameInput")?.Text ?? "Piano Bar";
            var pathInput = this.FindControl<TextBox>("PathInput")?.Text?.Trim() ?? "";
            var titleInput = this.FindControl<TextBox>("SongTitleInput")?.Text?.Trim() ?? "";
            var pitchSlider = this.FindControl<Slider>("PitchSlider");

            int pitch = pitchSlider != null ? (int)pitchSlider.Value : 0;
            if (string.IsNullOrWhiteSpace(pathInput)) return;

            Console.WriteLine("[POPUP] Avvio PIANO BAR immediato! (Scavalco la coda)");

            string title = titleInput;
            if (string.IsNullOrEmpty(title))
            {
                title = pathInput.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? "Brano Web / Diretto"
                    : Path.GetFileNameWithoutExtension(pathInput);
            }

            var mainWin = ResolveMainWindow();
            if (mainWin != null)
            {
                var instantSinger = new SingerItem
                {
                    Name = nameInput,
                    SongTitle = title,
                    SongPath = pathInput,
                    Pitch = pitch,
                    Status = "IN ATTESA",
                    ProgressValue = 0
                };

                // Il lifetime del job appartiene a MainWindow, non a questa finestra (LIFE-01 / C09)
                _ = mainWin.StartPianoBarInstantAsync(instantSinger);
            }

            this.Close();
        }
    }
}
