using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulJem.Ytdlp.Contracts;
using SoulJemApp.Plugins;
using SoulJemApp.Models;

namespace SoulJemApp.Views
{
    public partial class StudioDownloaderWindow : Window
    {
        private readonly IYtdlpPlugin? _ytdlp;
        private readonly CancellationTokenSource _lifecycleCts = new();
        private CancellationTokenSource? _searchCts;
        private List<YouTubeResultItem> _currentResults = new();
        private bool _isDownloading;
        private volatile bool _isClosed;

        // Costruttore designer (non istanzia plugin reali)
        public StudioDownloaderWindow()
        {
            InitializeComponent();
        }

        public StudioDownloaderWindow(IYtdlpPlugin ytdlpProxy) : this()
        {
            _ytdlp = ytdlpProxy ?? throw new ArgumentNullException(nameof(ytdlpProxy));

            string defaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "SoulJem_v5", "MP3_DOWNLOADS");
            if (!Directory.Exists(defaultDir)) Directory.CreateDirectory(defaultDir);

            var folderInput = this.FindControl<TextBox>("FolderInput");
            if (folderInput != null) folderInput.Text = defaultDir;

            UpdateBitrateAvailability();
        }

        private void OnFormatSelectionChanged(object? sender, SelectionChangedEventArgs e)
        {
            UpdateBitrateAvailability();
        }

        private void UpdateBitrateAvailability()
        {
            var fmtCombo = this.FindControl<ComboBox>("FmtCombo");
            var bitCombo = this.FindControl<ComboBox>("BitrateCombo");
            if (fmtCombo == null || bitCombo == null) return;

            string fmt = (fmtCombo.SelectedItem as ComboBoxItem)?.Content?.ToString()?.ToLowerInvariant() ?? "mp3";
            bool isLossless = fmt is "flac" or "wav";
            bitCombo.IsEnabled = !isLossless;
            bitCombo.Opacity = isLossless ? 0.45 : 1.0;
        }

        private async void OnBrowseClick(object sender, RoutedEventArgs e)
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Seleziona Cartella di Destinazione", AllowMultiple = false });
            if (folders != null && folders.Count > 0)
            {
                var folderInput = this.FindControl<TextBox>("FolderInput");
                if (folderInput != null) folderInput.Text = folders[0].Path.LocalPath;
            }
        }

        private async void OnSearchClick(object sender, RoutedEventArgs e) => await PerformSearchAsync();
        private async void OnSearchKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) await PerformSearchAsync(); }

        private async Task PerformSearchAsync()
        {
            if (_ytdlp == null || _isClosed) return;

            var searchInput = this.FindControl<TextBox>("SearchInput");
            string query = searchInput?.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(query)) return;

            // Impedisce ricerche sovrapposte annullando l'eventuale ricerca precedente (LIFE-01)
            var prevSearch = Interlocked.Exchange(ref _searchCts, CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token));
            try { prevSearch?.Cancel(); } catch { }
            try { prevSearch?.Dispose(); } catch { }

            var myCts = _searchCts!;
            var ct = myCts.Token;

            var searchBtn = this.FindControl<Button>("SearchBtn");
            var statusLabel = this.FindControl<TextBlock>("StatusLabel");
            if (searchBtn != null)
            {
                searchBtn.Content = "Ricerco...";
                searchBtn.IsEnabled = false;
            }
            if (statusLabel != null) statusLabel.Text = "🔍 Ricerca su YouTube in corso...";

            try
            {
                var res = await _ytdlp.SearchAsync(query, 10, cancellationToken: ct);
                if (_isClosed || ct.IsCancellationRequested) return;

                if (res.Success && res.Value is not null)
                {
                    var nextItems = res.Value.Select(YouTubeResultItem.FromDto).ToList();
                    var list = this.FindControl<ListBox>("ResultsList");
                    if (list != null) list.ItemsSource = null;

                    foreach (var old in _currentResults) old.Dispose();
                    _currentResults = nextItems;

                    if (list != null) list.ItemsSource = _currentResults;
                    if (statusLabel != null)
                        statusLabel.Text = _currentResults.Count == 0
                            ? "ℹ️ Nessun risultato trovato."
                            : $"✅ Trovati {_currentResults.Count} risultati.";
                }
                else if (statusLabel != null)
                {
                    statusLabel.Text = $"❌ Ricerca fallita: {res.Error?.Message}";
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (!_isClosed && ReferenceEquals(_searchCts, myCts) && searchBtn != null)
                {
                    searchBtn.Content = "Cerca";
                    searchBtn.IsEnabled = true;
                }
            }
        }

        private void OnResultDoubleTapped(object sender, TappedEventArgs e)
        {
            var list = this.FindControl<ListBox>("ResultsList");
            if (list?.SelectedItem is YouTubeResultItem selected)
            {
                var urlInput = this.FindControl<TextBox>("UrlInput");
                if (urlInput != null) urlInput.Text = selected.Url;

                SetTitleAndEnable(selected.Title);
            }
        }

        private async void OnInfoClick(object sender, RoutedEventArgs e)
        {
            if (_ytdlp == null || _isClosed) return;

            var urlInput = this.FindControl<TextBox>("UrlInput");
            string url = urlInput?.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(url)) return;

            var infoBtn = this.FindControl<Button>("InfoBtn");
            var statusLabel = this.FindControl<TextBlock>("StatusLabel");

            if (infoBtn != null) infoBtn.IsEnabled = false;
            if (statusLabel != null) statusLabel.Text = "⏳ Analisi del link in corso...";

            try
            {
                var res = await _ytdlp.GetTitleFromUrlAsync(url, cancellationToken: _lifecycleCts.Token);
                if (_isClosed) return;

                if (res.Success && !string.IsNullOrWhiteSpace(res.Value))
                {
                    SetTitleAndEnable(res.Value);
                }
                else
                {
                    if (statusLabel != null)
                        statusLabel.Text = $"⚠️ Impossibile leggere il titolo ({res.Error?.Message}), scrivilo a mano!";
                    var btn = this.FindControl<Button>("DownloadBtn");
                    if (btn != null && !_isDownloading)
                    {
                        btn.IsEnabled = true;
                        btn.Background = Avalonia.Media.SolidColorBrush.Parse("#4CAF50");
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (!_isClosed && infoBtn != null) infoBtn.IsEnabled = true;
            }
        }

        private void SetTitleAndEnable(string rawTitle)
        {
            string cleanTitle = new string(rawTitle.Where(c => char.IsLetterOrDigit(c) || " .-_()".Contains(c)).ToArray()).Trim();

            var nameInput = this.FindControl<TextBox>("FileNameInput");
            if (nameInput != null) nameInput.Text = cleanTitle;

            var btn = this.FindControl<Button>("DownloadBtn");
            if (btn != null && !_isDownloading)
            {
                btn.IsEnabled = true;
                btn.Background = Avalonia.Media.SolidColorBrush.Parse("#4CAF50");
            }

            var statusLabel = this.FindControl<TextBlock>("StatusLabel");
            if (statusLabel != null) statusLabel.Text = "✅ Brano caricato! Scegli la qualità e clicca su SCARICA ORA.";
        }

        private async void OnDownloadClick(object sender, RoutedEventArgs e)
        {
            if (_ytdlp == null || _isDownloading || _isClosed) return;

            var urlInput = this.FindControl<TextBox>("UrlInput");
            var nameInput = this.FindControl<TextBox>("FileNameInput");
            var folderInput = this.FindControl<TextBox>("FolderInput");

            string url = urlInput?.Text?.Trim() ?? "";
            string fileName = nameInput?.Text?.Trim() ?? "";
            string folder = folderInput?.Text?.Trim() ?? "";

            var fmtCombo = this.FindControl<ComboBox>("FmtCombo");
            var bitCombo = this.FindControl<ComboBox>("BitrateCombo");
            var hzCombo = this.FindControl<ComboBox>("HzCombo");

            string fmt = (fmtCombo?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "mp3";
            string bitrate = (bitCombo?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "320";
            string hz = (hzCombo?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "48000";

            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(fileName)) return;

            _isDownloading = true;
            var btn = this.FindControl<Button>("DownloadBtn");
            var progressBar = this.FindControl<ProgressBar>("DownloadProgress");
            var percentLbl = this.FindControl<TextBlock>("PercentLabel");
            var status = this.FindControl<TextBlock>("StatusLabel");

            if (btn != null)
            {
                btn.IsEnabled = false;
                btn.Background = Avalonia.Media.SolidColorBrush.Parse("#B0BEC5");
            }
            if (progressBar != null)
            {
                progressBar.IsIndeterminate = false;
                progressBar.Value = 0;
            }
            if (percentLbl != null) percentLbl.Text = "0%";
            if (status != null) status.Text = "🚀 Avvio download...";

            var progress = new Progress<YtdlpProgress>(p =>
            {
                if (_isClosed) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_isClosed || progressBar == null) return;

                    switch (p.Stage)
                    {
                        case YtdlpStage.Downloading:
                            progressBar.IsIndeterminate = false;
                            if (p.Percent.HasValue)
                            {
                                progressBar.Value = p.Percent.Value;
                                if (percentLbl != null) percentLbl.Text = $"{p.Percent.Value}%";
                            }
                            if (status != null) status.Text = "⬇️ Scaricamento file in corso...";
                            break;
                        case YtdlpStage.WaitingForUpdate:
                        case YtdlpStage.UpdatingYtdlp:
                        case YtdlpStage.UpdatingJsRuntime:
                        case YtdlpStage.VerifyingBinaries:
                            progressBar.IsIndeterminate = true;
                            if (percentLbl != null) percentLbl.Text = "UPDATE";
                            if (status != null) status.Text = $"🔄 {p.Message ?? "Aggiornamento motore YouTube..."}";
                            break;
                        case YtdlpStage.Retrying:
                            progressBar.IsIndeterminate = false;
                            progressBar.Value = 0;
                            if (percentLbl != null) percentLbl.Text = "RETRY";
                            if (status != null) status.Text = "🔁 Nuovo tentativo dopo aggiornamento...";
                            break;
                        case YtdlpStage.PostProcessing:
                            progressBar.IsIndeterminate = true;
                            if (percentLbl != null) percentLbl.Text = "ESTRAZIONE";
                            if (status != null) status.Text = $"⚙️ {p.Message ?? "FFmpeg sta elaborando l'audio HQ..."}";
                            break;
                    }
                });
            });

            try
            {
                var result = await _ytdlp.DownloadAudioCustomAsync(
                    url, folder, fileName, fmt, bitrate, hz,
                    progress: progress,
                    cancellationToken: _lifecycleCts.Token);

                if (_isClosed) return;

                if (progressBar != null) progressBar.IsIndeterminate = false;

                if (result.Success && !string.IsNullOrWhiteSpace(result.Value))
                {
                    if (status != null) status.Text = $"✅ Salvato: {Path.GetFileName(result.Value)}";
                    if (percentLbl != null) percentLbl.Text = "COMPLETATO";
                    if (progressBar != null) progressBar.Value = 100;
                }
                else
                {
                    string errText = result.Error?.Code == YtdlpErrorCode.OutputConflict
                        ? $"⚠️ File già esistente (non sovrascritto): cambia il nome file."
                        : $"❌ Errore [{result.Error?.Code}]: {result.Error?.Message}";

                    if (status != null) status.Text = errText;
                    if (percentLbl != null) percentLbl.Text = "ERRORE";
                }
            }
            catch (OperationCanceledException)
            {
                if (!_isClosed && status != null)
                    status.Text = "⏹ Operazione annullata.";
            }
            finally
            {
                _isDownloading = false;
                if (!_isClosed && btn != null)
                {
                    btn.IsEnabled = true;
                    btn.Background = Avalonia.Media.SolidColorBrush.Parse("#4CAF50");
                }
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            _isClosed = true;
            try { _searchCts?.Cancel(); } catch { }
            try { _searchCts?.Dispose(); } catch { }
            try { _lifecycleCts.Cancel(); } catch { }

            var list = this.FindControl<ListBox>("ResultsList");
            if (list != null) list.ItemsSource = null;

            foreach (var item in _currentResults) item.Dispose();
            _currentResults.Clear();

            _lifecycleCts.Dispose();
            base.OnClosed(e);
        }
    }
}
