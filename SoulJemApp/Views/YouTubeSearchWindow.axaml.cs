using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using SoulJem.Ytdlp.Contracts;
using SoulJemApp.Models;
using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SoulJemApp.Views
{
    public partial class YouTubeSearchWindow : Window
    {
        public string? SelectedUrl { get; private set; } = null;
        private string _query = "";
        private string _prefix = "ytsearch";
        private IYtdlpPlugin? _ytdlp;
        private YouTubeSearchSalaWindow? _salaWindow;
        private bool _showOnTv = true;
        private Action<string>? _onSelectCallback;

        private readonly CancellationTokenSource _lifecycleCts = new();
        private readonly List<YouTubeResultItem> _loadedItems = new();
        private volatile bool _isClosed;
        private volatile bool _isSearching;

        public YouTubeSearchWindow()
        {
            InitializeComponent();
        }

        public YouTubeSearchWindow(string query, string prefix, IYtdlpPlugin ytdlp, bool showOnTv, Action<string> onSelectCallback) : this()
        {
            _query = query;
            _prefix = prefix;
            _ytdlp = ytdlp ?? throw new ArgumentNullException(nameof(ytdlp));
            _showOnTv = showOnTv;
            _onSelectCallback = onSelectCallback;

            var titleText = this.FindControl<TextBlock>("TitleText");
            if (titleText != null) titleText.Text = $"⏳ Ricerca in corso per: '{query}'...";
        }

        protected override void OnOpened(EventArgs e)
        {
            base.OnOpened(e);

            if (_showOnTv)
            {
                _salaWindow = new YouTubeSearchSalaWindow();

                if (this.Screens.All.Count > 1)
                {
                    _salaWindow.Position = this.Screens.All[1].Bounds.Position;
                    _salaWindow.SystemDecorations = SystemDecorations.None;
                    _salaWindow.WindowState = WindowState.FullScreen;
                }
                else
                {
                    _salaWindow.SystemDecorations = SystemDecorations.Full;
                    _salaWindow.WindowState = WindowState.Normal;
                    _salaWindow.Width = 1150;
                    _salaWindow.Height = 750;
                    _salaWindow.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                }

                _salaWindow.Show();
                this.Activate();
            }

            _ = PerformSearchOffThreadAsync();
        }

        private async Task PerformSearchOffThreadAsync()
        {
            if (_ytdlp == null || _isSearching) return;
            _isSearching = true;
            var ct = _lifecycleCts.Token;

            var progress = new Progress<YtdlpProgress>(p =>
            {
                if (_isClosed) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_isClosed) return;
                    var titleText = this.FindControl<TextBlock>("TitleText");
                    if (titleText == null) return;

                    titleText.Text = p.Stage switch
                    {
                        YtdlpStage.WaitingForUpdate => "⏳ Attesa aggiornamento yt-dlp...",
                        YtdlpStage.UpdatingYtdlp => "🔄 Aggiornamento yt-dlp in corso...",
                        YtdlpStage.UpdatingJsRuntime => "🔄 Aggiornamento runtime JS...",
                        YtdlpStage.VerifyingBinaries => "🔎 Verifica binari YouTube...",
                        YtdlpStage.Retrying => $"🔁 Nuovo tentativo ricerca: '{_query}'...",
                        _ => titleText.Text
                    };
                });
            });

            try
            {
                var res = await _ytdlp.SearchAsync(_query, 10, progress, ct).ConfigureAwait(false);
                if (_isClosed || ct.IsCancellationRequested)
                    return;

                if (!res.Success || res.Value is null)
                {
                    string errMsg = res.Error?.Message ?? "Errore sconosciuto durante la ricerca.";
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_isClosed) return;
                        var titleText = this.FindControl<TextBlock>("TitleText");
                        if (titleText != null) titleText.Text = $"❌ Ricerca fallita: {errMsg}";
                    });
                    return;
                }

                var uiItems = res.Value.Select(YouTubeResultItem.FromDto).ToList();

                Dispatcher.UIThread.Post(() =>
                {
                    if (_isClosed)
                    {
                        foreach (var item in uiItems) item.Dispose();
                        return;
                    }

                    _loadedItems.Clear();
                    _loadedItems.AddRange(uiItems);

                    var titleText = this.FindControl<TextBlock>("TitleText");
                    if (titleText != null)
                    {
                        titleText.Text = uiItems.Count == 0
                            ? $"ℹ️ Nessun risultato trovato per: '{_query}'"
                            : $"✅ Risultati per: '{_query}'";
                    }

                    var listBox = this.FindControl<ListBox>("ResultsList");
                    if (listBox != null)
                    {
                        listBox.ItemsSource = uiItems;
                        if (uiItems.Count > 0)
                            _ = LoadThumbnailsAsync(uiItems, listBox, ct);
                    }

                    var emptyPanel = this.FindControl<Border>("EmptyStatePanel");
                    if (emptyPanel != null) emptyPanel.IsVisible = uiItems.Count == 0;
                    var broadBtn = this.FindControl<Button>("BroadSearchBtn");
                    if (broadBtn != null) broadBtn.IsVisible = _query.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 2;
                    _salaWindow?.UpdateResults(_query, uiItems);
                });
            }
            catch (OperationCanceledException)
            {
                // Finestra chiusa prima del completamento
            }
            catch (Exception ex)
            {
                if (_isClosed) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_isClosed) return;
                    var titleText = this.FindControl<TextBlock>("TitleText");
                    if (titleText != null) titleText.Text = $"❌ Errore ricerca: {ex.Message}";
                });
            }
            finally { _isSearching = false; }
        }

        public void OnOpenInBrowserClick(object? sender, RoutedEventArgs e)
        {
            try
            {
                string url = "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(_query);
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            catch { }
        }

        public void OnBroadSearchClick(object? sender, RoutedEventArgs e)
        {
            if (_isSearching) return;
            var parts = _query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return;
            bool hasKaraoke = parts.Any(x => x.Equals("karaoke", StringComparison.OrdinalIgnoreCase));
            string next = hasKaraoke && !parts[0].Equals("karaoke", StringComparison.OrdinalIgnoreCase)
                ? $"{parts[0]} karaoke"
                : parts[0];
            if (next.Equals(_query, StringComparison.OrdinalIgnoreCase)) return;

            _query = next;
            var emptyPanel = this.FindControl<Border>("EmptyStatePanel");
            if (emptyPanel != null) emptyPanel.IsVisible = false;
            var titleText = this.FindControl<TextBlock>("TitleText");
            if (titleText != null) titleText.Text = $"⏳ Ricerca alternativa per: '{_query}'...";
            _ = PerformSearchOffThreadAsync();
        }

        private async Task LoadThumbnailsAsync(List<YouTubeResultItem> results, ListBox listBox, CancellationToken ct)
        {
            try
            {
                var tasks = results.Select(item => item.LoadImageAsync(ct)).ToArray();
                await Task.WhenAll(tasks).ConfigureAwait(false);

                if (_isClosed || ct.IsCancellationRequested)
                    return;

                Dispatcher.UIThread.Post(() =>
                {
                    if (_isClosed || ct.IsCancellationRequested)
                        return;

                    listBox.ItemsSource = null;
                    listBox.ItemsSource = results;
                    _salaWindow?.UpdateResults(_query, results);
                });
            }
            catch (OperationCanceledException)
            {
            }
        }

        public void OnSelectClick(object sender, RoutedEventArgs e)
        {
            string url = "";

            if (sender is Button btn && btn.CommandParameter is string btnUrl)
                url = btnUrl;
            else
            {
                var listBox = this.FindControl<ListBox>("ResultsList");
                if (listBox?.SelectedItem is YouTubeResultItem selected) url = selected.Url;
            }

            if (!string.IsNullOrEmpty(url))
            {
                SelectedUrl = url;
                _onSelectCallback?.Invoke(url);
                this.Close();
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            _isClosed = true;
            try { _lifecycleCts.Cancel(); } catch { }

            var listBox = this.FindControl<ListBox>("ResultsList");
            if (listBox != null) listBox.ItemsSource = null;

            _salaWindow?.ClearResults();
            _salaWindow?.Close();
            _salaWindow = null;

            // Dispose sicuro delle bitmap solo dopo aver staccato entrambe le viste (LIFE-01)
            foreach (var item in _loadedItems)
                item.Dispose();
            _loadedItems.Clear();

            _lifecycleCts.Dispose();
            base.OnClosed(e);
        }
    }
}
