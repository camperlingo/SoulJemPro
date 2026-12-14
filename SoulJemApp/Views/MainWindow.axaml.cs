using Avalonia;
using Avalonia.VisualTree;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Input;
using Avalonia.Threading;
using System;
using System.IO;
using System.Diagnostics;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using SoulJem.Ytdlp.Contracts;
using SoulJemApp.Models;
using SoulJemApp.Plugins;
using SoulJemApp.Services;
using SoulJemApp.Controls;

namespace SoulJemApp.Views
{
    public partial class MainWindow : Window
    {
        private enum WindowShutdownState
        {
            Running = 0,
            Stopping = 1,
            Closed = 2
        }

        private sealed class SingerJobState
        {
            public long Generation { get; set; }
            public CancellationTokenSource? Cts { get; set; }
            public Task? ActiveTask { get; set; }
            public string OriginalSourceUrl { get; set; } = "";
        }

        public ObservableCollection<string> ArchiveFiles { get; set; } = new ObservableCollection<string>();
        public ObservableCollection<SingerItem> SingersQueue { get; set; } = new ObservableCollection<SingerItem>();
        public ObservableCollection<HistoryItem> NightHistory { get; set; } = new ObservableCollection<HistoryItem>();
        private SingerItem? _currentSinger = null;
        public Dictionary<string, string> WebRadios { get; set; } = new Dictionary<string, string>();

        private string _radiosFilePath = "";
        private string _historyFilePath = "";
        private List<string> _allFiles = new List<string>();
        private string _currentPath = "";

        private bool _isDraggingBase = false;
        private bool _isDraggingRadio = false;
        private bool _isRadioWebStream = false;
        private string? _currentBackgroundImage = null;
        private bool _uiFullscreen = false;
        private WindowState _previousState;
        private int _currentLivePitch = 0;

        private bool _isPreviewPaused = false;
        private bool _isRadioPaused = false;
        private string _logoSettingsPath = "";
        private string _vizSettingsPath = "";
        private string _assetsPath = "";
        private bool _isVizOn = false;
        private string? _currentVizPath = null;

        private volatile bool _isSalaActive = false;

        private MpvPlugin _mpvEngine = null!;
        private MpvLiteEngine? _liteEngine;
        private OutputWindow? _outputWindow;

        private PreviewControl? _publicScreen;
        private DispatcherTimer _uiTimer = null!;

        private MidiMixerWindow? _mixerWindow = null;
        private MidiPlugin _midiEngine = null!;
        private DuckingService _ducking = null!;
        private FFmpegPlugin _ffmpegEngine = null!;
        private WebServerService _webServer = null!;
        private QrCodeWindow? _qrWindow = null;

        // Sottosistema YouTube v5.6 (istanza unica iniettata da App.axaml.cs)
        private readonly YtdlpPluginProxy? _ytdlpProxy;
        private readonly Dictionary<SingerItem, SingerJobState> _singerJobs = new();
        private readonly object _jobsLock = new();
        private readonly HashSet<string> _activeProtectedFiles = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<Window> _trackedChildWindows = new();
        private readonly SemaphoreSlim _pluginMenuGate = new(1, 1);

        private string? _currentlyPlayingFilePath;
        private long _globalJobSeq;
        private WindowShutdownState _shutdownState = WindowShutdownState.Running;

        internal YtdlpPluginProxy YtdlpProxy =>
            _ytdlpProxy ?? throw new InvalidOperationException("YtdlpPluginProxy non inizializzato (modalità designer).");

        public bool IsShutdownCompleted => _shutdownState == WindowShutdownState.Closed;

        // Costruttore dedicato al designer Avalonia (non istanzia plugin reali: LIFE-01)
        public MainWindow()
        {
            InitializeComponent();
            RefreshSearchCookiesMenuHeader();
        }

        public MainWindow(YtdlpPluginProxy ytdlpProxy)
        {
            _ytdlpProxy = ytdlpProxy ?? throw new ArgumentNullException(nameof(ytdlpProxy));

            SoulJemApp.Plugins.MpvLiteEngine.WarmUp();

            InitializeComponent();

            _mpvEngine = new MpvPlugin();
            _midiEngine = new MidiPlugin();
            _ffmpegEngine = new FFmpegPlugin();
            _webServer = new WebServerService();
            _ducking = new DuckingService(_mpvEngine);

            string userRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "SoulJem_v5");
            _radiosFilePath = Path.Combine(userRoot, "radios.json");
            LoadRadios();

            _historyFilePath = Path.Combine(userRoot, "history.json");
            LoadHistory();

            _logoSettingsPath = Path.Combine(userRoot, "last_logo.txt");
            _vizSettingsPath = Path.Combine(userRoot, "last_viz.txt");
            _assetsPath = Path.Combine(userRoot, "assets");
            if (!Directory.Exists(_assetsPath)) Directory.CreateDirectory(_assetsPath);

            _currentPath = Path.Combine(userRoot, "Basi_karaoke");

            var archiveListControl = this.FindControl<ListBox>("ArchiveList");
            if (archiveListControl != null) archiveListControl.ItemsSource = ArchiveFiles;

            var singerGridControl = this.FindControl<DataGrid>("SingerGrid");
            if (singerGridControl != null) singerGridControl.ItemsSource = SingersQueue;

            var searchBox = this.FindControl<TextBox>("ArchiveSearchBox");
            if (searchBox != null) searchBox.TextChanged += (s, e) => { FilterArchive(searchBox.Text); };

            var baseSlider = this.FindControl<Slider>("BaseProgressSlider");
            if (baseSlider != null)
            {
                baseSlider.AddHandler(InputElement.PointerPressedEvent, OnBaseSliderPressed, RoutingStrategies.Tunnel);
                baseSlider.AddHandler(InputElement.PointerReleasedEvent, OnBaseSliderReleased, RoutingStrategies.Tunnel);
            }

            var radioSlider = this.FindControl<Slider>("RadioProgressSlider");
            if (radioSlider != null)
            {
                radioSlider.AddHandler(InputElement.PointerPressedEvent, OnRadioSliderPressed, RoutingStrategies.Tunnel);
                radioSlider.AddHandler(InputElement.PointerReleasedEvent, OnRadioSliderReleased, RoutingStrategies.Tunnel);
            }

            _mpvEngine.OnRadioProgressChanged = (percent) => UpdateSlider("RadioProgressSlider", percent);

            _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _uiTimer.Tick += OnUiTimerTick;

            _webServer.OnSongRequested = (nome, canzone, note) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    string titoloCompleto = string.IsNullOrEmpty(note) ? canzone : $"{canzone} [{note}]";
                    SingersQueue.Add(new SingerItem
                    {
                        Name = nome,
                        SongTitle = titoloCompleto,
                        SongPath = "DA CERCARE",
                        Status = "🔴 DA CERCARE",
                        ProgressColor = Avalonia.Media.Brushes.Crimson,
                        ProgressValue = 100
                    });
                    Console.ForegroundColor = ConsoleColor.Magenta;
                    Console.WriteLine($"[SMARTPHONE] Nuova richiesta ricevuta dal tavolo! {nome} vuole cantare {canzone}");
                    Console.ResetColor();
                });
            };
            _webServer.Start(8080);

            CleanupOldWebDownloads();
            LoadArchive(_currentPath);
            LoadLastLogo();
            CheckPitchUnlockStatus();
            Console.WriteLine("[SISTEMA] Interfaccia v5.6 caricata e pronta (avvio offline-safe)!");
        }

        private void TrackChildWindow(Window win)
        {
            _trackedChildWindows.Add(win);
            win.Closed += (_, _) => _trackedChildWindows.Remove(win);
        }

        private void OnUiTimerTick(object? sender, EventArgs e)
        {
            if (_liteEngine != null && !_isPreviewPaused && !_isDraggingBase)
            {
                double duration = _liteEngine.TotalDuration;
                double current = _liteEngine.CurrentTime;

                if (duration > 1.0)
                {
                    double percent = (current / duration) * 100;
                    UpdateSlider("BaseProgressSlider", (int)percent);

                    if (current >= duration - 0.2)
                    {
                        _uiTimer.Stop();
                        Dispatcher.UIThread.Post(() =>
                        {
                            UpdateSlider("BaseProgressSlider", 0);
                            OnPreviewStopClick(this, new RoutedEventArgs());
                            Console.WriteLine("[SISTEMA] Base terminata (EOF)! Ripristino la Radio...");
                        });
                    }
                }
                else
                {
                    UpdateSlider("BaseProgressSlider", 0);
                }

                var previewScreen = this.FindControl<PreviewControl>("VideoSurface");
                if (previewScreen != null)
                {
                    previewScreen.CurrentTime = current;
                    previewScreen.InvalidateVisual();
                }
                if (_publicScreen != null)
                {
                    _publicScreen.CurrentTime = current;
                    _publicScreen.InvalidateVisual();
                }
            }
        }

        public void OnQrCodeClick(object sender, RoutedEventArgs e)
        {
            if (_qrWindow != null && _qrWindow.IsVisible)
            {
                _qrWindow.Close();
                _qrWindow = null;
                return;
            }

            Task.Run(async () =>
            {
                string scriptPath = Path.Combine(Path.GetTempPath(), "souljem_firewall.sh");
                string scriptContent = "#!/bin/bash\n" +
                                       "echo \"GESTIONE FIREWALL SOULJEM\"\n" +
                                       "echo \"--------------------------\"\n" +
                                       "echo \"1) APRI (Abilita prenotazioni smartphone)\"\n" +
                                       "echo \"2) CHIUDI (Massima sicurezza PC)\"\n" +
                                       "echo \"3) SALTA (Mostra solo il QR Code attuale)\"\n" +
                                       "read -p \"Scegli opzione: \" scelta\n" +
                                       "if [ \"$scelta\" == \"1\" ]; then\n" +
                                       "  sudo ufw allow 8080/tcp\n" +
                                       "  echo \"PORTA 8080 APERTA. Servizio attivo.\"\n" +
                                       "elif [ \"$scelta\" == \"2\" ]; then\n" +
                                       "  sudo ufw deny 8080/tcp\n" +
                                       "  echo \"PORTA 8080 CHIUSA. Servizio disabilitato.\"\n" +
                                       "fi\n" +
                                       "sleep 1\n";

                File.WriteAllText(scriptPath, scriptContent);
                Process.Start(new ProcessStartInfo { FileName = "chmod", Arguments = $"+x {scriptPath}", UseShellExecute = false })?.WaitForExit();
                var p = Process.Start(new ProcessStartInfo { FileName = "x-terminal-emulator", Arguments = $"-e \"{scriptPath}\"", UseShellExecute = false });

                if (p != null) await Task.Run(() => p.WaitForExit());

                Dispatcher.UIThread.Post(() =>
                {
                    string myIp = GetLocalIPAddress();
                    string webAppUrl = $"http://{myIp}:8080";
                    _qrWindow = new QrCodeWindow(webAppUrl);
                    _qrWindow.Show();
                });
            });
        }

        private async void LoadLastLogo()
        {
            if (File.Exists(_logoSettingsPath))
            {
                string savedPath = File.ReadAllText(_logoSettingsPath).Trim();
                if (File.Exists(savedPath))
                {
                    _currentBackgroundImage = savedPath;
                    await Task.Delay(2000);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!string.IsNullOrEmpty(_currentBackgroundImage) && !_isVizOn && _shutdownState == WindowShutdownState.Running)
                            StartPreviewEmbedded(_currentBackgroundImage, false, false);
                    });
                }
            }
        }

        private void LoadRadios()
        {
            WebRadios.Clear();
            if (File.Exists(_radiosFilePath))
            {
                try
                {
                    string json = File.ReadAllText(_radiosFilePath);
                    var list = JsonSerializer.Deserialize<ObservableCollection<RadioItem>>(json);
                    if (list != null) { foreach (var r in list) WebRadios[r.Name] = r.Url; }
                }
                catch { }
            }
            if (WebRadios.Count == 0)
            {
                WebRadios.Add("RTL 102.5", "https://shoutcast.rtl.it/stream1");
                WebRadios.Add("RDS", "https://icstream.rds.radio/rds");
            }
            UpdateRadioComboBox();
        }

        private void UpdateRadioComboBox()
        {
            var combo = this.FindControl<ComboBox>("RadioStationsCombo");
            if (combo != null)
            {
                var currentSelection = combo.SelectedItem as string;
                combo.ItemsSource = WebRadios.Keys.ToList();
                if (currentSelection != null && WebRadios.ContainsKey(currentSelection)) combo.SelectedItem = currentSelection;
                else combo.SelectedIndex = 0;
            }
        }

        public void RadioCombo_Opened(object sender, EventArgs e) => LoadRadios();

        public void OpenRadioManager_Click(object sender, RoutedEventArgs e)
        {
            var win = new RadioManagerWindow();
            win.Show();
        }

        private void UpdateSlider(string sliderName, int percent)
        {
            if (sliderName == "BaseProgressSlider" && _isDraggingBase) return;
            if (sliderName == "RadioProgressSlider" && _isDraggingRadio) return;
            if (sliderName == "RadioProgressSlider" && _isRadioWebStream) percent = 0;

            Dispatcher.UIThread.Post(() =>
            {
                var slider = this.FindControl<Slider>(sliderName);
                if (slider != null) slider.Value = percent;
            });
        }

        private void LoadArchive(string path)
        {
            if (!Directory.Exists(path)) return;
            _currentPath = path;
            _allFiles.Clear();
            try
            {
                var dirs = Directory.GetDirectories(path).Select(d => "📁 " + Path.GetFileName(d)).OrderBy(d => d);
                foreach (var d in dirs) _allFiles.Add(d);
            }
            catch { }

            var extensions = new[] {
                ".mp4", ".mkv", ".avi", ".webm", ".mov", ".flv", ".wmv", ".m4v", ".mpg", ".mpeg",
                ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a", ".opus", ".wma",
                ".cdg", ".mid", ".midi", ".kar"
            };
            try
            {
                var files = Directory.GetFiles(path).Where(f => extensions.Contains(Path.GetExtension(f).ToLower())).Select(Path.GetFileName).OrderBy(f => f);
                foreach (var file in files) { if (file != null) _allFiles.Add(file); }
                FilterArchive("");
            }
            catch { }
        }

        private void FilterArchive(string? searchText)
        {
            ArchiveFiles.Clear();
            var filtered = string.IsNullOrWhiteSpace(searchText) ? _allFiles : _allFiles.Where(f => f.Contains(searchText, StringComparison.OrdinalIgnoreCase));
            foreach (var file in filtered) ArchiveFiles.Add(file);
        }

        public async void OnChangeArchiveDirClick(object sender, RoutedEventArgs e)
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Seleziona Cartella Basi", AllowMultiple = false });
            if (folders != null && folders.Count > 0) LoadArchive(folders[0].Path.LocalPath);
        }

        public void OnDirUpClick(object sender, RoutedEventArgs e)
        {
            var parent = Directory.GetParent(_currentPath);
            if (parent != null) LoadArchive(parent.FullName);
        }

        public void OnArchiveDoubleTapped(object sender, TappedEventArgs e)
        {
            var listBox = sender as ListBox;
            if (listBox?.SelectedItem is string selectedItem)
            {
                if (selectedItem.StartsWith("📁 "))
                {
                    string folderName = selectedItem.Substring(3);
                    LoadArchive(Path.Combine(_currentPath, folderName));
                }
                else
                {
                    string fullPath = Path.Combine(_currentPath, selectedItem);
                    var addWin = new AddSingerWindow(fullPath, YtdlpProxy, this);
                    addWin.Show();
                }
            }
        }

        public void OnAddSingerClick(object sender, RoutedEventArgs e)
        {
            var addWin = new AddSingerWindow("", YtdlpProxy, this);
            addWin.Show();
        }

        public void OnMoveUpClick(object sender, RoutedEventArgs e)
        {
            var grid = this.FindControl<DataGrid>("SingerGrid");
            if (grid?.SelectedItem is SingerItem selectedItem)
            {
                int index = SingersQueue.IndexOf(selectedItem);
                if (index > 0)
                {
                    SingersQueue.RemoveAt(index);
                    SingersQueue.Insert(index - 1, selectedItem);
                    grid.SelectedItem = selectedItem;
                }
            }
        }

        public void OnMoveDownClick(object sender, RoutedEventArgs e)
        {
            var grid = this.FindControl<DataGrid>("SingerGrid");
            if (grid?.SelectedItem is SingerItem selectedItem)
            {
                int index = SingersQueue.IndexOf(selectedItem);
                if (index >= 0 && index < SingersQueue.Count - 1)
                {
                    SingersQueue.RemoveAt(index);
                    SingersQueue.Insert(index + 1, selectedItem);
                    grid.SelectedItem = selectedItem;
                }
            }
        }

        public void OnSingerDoubleTapped(object sender, TappedEventArgs e)
        {
            var grid = sender as DataGrid;
            if (grid?.SelectedItem is SingerItem selectedSinger)
            {
                var editWin = new AddSingerWindow(selectedSinger, YtdlpProxy, this);
                editWin.Show();
            }
        }

        public void OnEliminaClick(object sender, RoutedEventArgs e)
        {
            var grid = this.FindControl<DataGrid>("SingerGrid");
            if (grid?.SelectedItem is SingerItem selectedItem)
            {
                CancelSingerJob(selectedItem);
                SingersQueue.Remove(selectedItem);
            }
        }

        public void OnArchiviaClick(object sender, RoutedEventArgs e) => Console.WriteLine("[SISTEMA] Coda salvata nello storico!");

        public void OnStoricoClick(object sender, RoutedEventArgs e)
        {
            var historyWin = new HistoryWindow(NightHistory, this, YtdlpProxy);
            historyWin.Show();
        }

        // ======================================================================
        // JOB FENCING & ELABORAZIONE SUPERVISIONATA CODA CANTANTI (C01-C04 / C09)
        // ======================================================================

        public void CancelSingerJob(SingerItem item)
        {
            CancellationTokenSource? oldCts = null;
            lock (_jobsLock)
            {
                if (_singerJobs.TryGetValue(item, out var state))
                {
                    oldCts = state.Cts;
                    state.Cts = null;
                    state.Generation = Interlocked.Increment(ref _globalJobSeq);
                    _singerJobs.Remove(item);
                }
            }

            try { oldCts?.Cancel(); } catch { }
            try { oldCts?.Dispose(); } catch { }
        }

        private bool IsCurrentSingerGeneration(SingerItem item, long generation)
        {
            lock (_jobsLock)
            {
                return _singerJobs.TryGetValue(item, out var state) && state.Generation == generation;
            }
        }

        public Task ProcessSingerBackground(SingerItem item)
        {
            if (_shutdownState != WindowShutdownState.Running || _ytdlpProxy is null)
                return Task.CompletedTask;

            // Snapshot immutabile dei parametri del job (C03)
            string snapshotSource = item.SongPath ?? "";
            int snapshotPitch = item.Pitch;

            long myGen = Interlocked.Increment(ref _globalJobSeq);
            var myCts = new CancellationTokenSource();
            CancellationTokenSource? prevCts = null;

            lock (_jobsLock)
            {
                if (_singerJobs.TryGetValue(item, out var existing))
                {
                    prevCts = existing.Cts;
                    existing.Generation = myGen;
                    existing.Cts = myCts;
                    if (snapshotSource.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                        snapshotSource.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    {
                        existing.OriginalSourceUrl = snapshotSource;
                    }
                }
                else
                {
                    _singerJobs[item] = new SingerJobState
                    {
                        Generation = myGen,
                        Cts = myCts,
                        OriginalSourceUrl = snapshotSource.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? snapshotSource : ""
                    };
                }
            }

            try { prevCts?.Cancel(); } catch { }
            try { prevCts?.Dispose(); } catch { }

            Task jobTask = RunSingerJobCoreAsync(item, snapshotSource, snapshotPitch, myGen, myCts);

            lock (_jobsLock)
            {
                if (_singerJobs.TryGetValue(item, out var state) && state.Generation == myGen)
                    state.ActiveTask = jobTask;
            }

            return jobTask;
        }

        private async Task RunSingerJobCoreAsync(
            SingerItem item,
            string snapshotSource,
            int snapshotPitch,
            long myGen,
            CancellationTokenSource myCts)
        {
            var ct = myCts.Token;

            void PostIfCurrent(Action uiAction)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_shutdownState != WindowShutdownState.Running) return;
                    if (!IsCurrentSingerGeneration(item, myGen)) return;
                    if (!SingersQueue.Contains(item) && !ReferenceEquals(_currentSinger, item)) return;
                    uiAction();
                });
            }

            try
            {
                string currentPath = snapshotSource;
                PostIfCurrent(() => item.ProgressValue = 0);

                if (currentPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    currentPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    PostIfCurrent(() =>
                    {
                        item.Status = "SCARICAMENTO";
                        item.ProgressColor = Avalonia.Media.Brushes.DeepSkyBlue;
                        item.ProgressValue = 0;
                    });

                    var progress = new Progress<YtdlpProgress>(p =>
                    {
                        if (!IsCurrentSingerGeneration(item, myGen))
                            return;

                        PostIfCurrent(() =>
                        {
                            switch (p.Stage)
                            {
                                case YtdlpStage.Preparing:
                                case YtdlpStage.Downloading:
                                    item.Status = "SCARICAMENTO";
                                    item.ProgressColor = Avalonia.Media.Brushes.DeepSkyBlue;
                                    if (p.Percent.HasValue) item.ProgressValue = p.Percent.Value;
                                    break;
                                case YtdlpStage.WaitingForUpdate:
                                    item.Status = "ATTENDO AGGIORNAMENTO";
                                    item.ProgressColor = Avalonia.Media.Brushes.Gold;
                                    break;
                                case YtdlpStage.UpdatingYtdlp:
                                    item.Status = "AGGIORNO YT-DLP...";
                                    item.ProgressColor = Avalonia.Media.Brushes.Gold;
                                    if (p.Percent.HasValue) item.ProgressValue = p.Percent.Value;
                                    break;
                                case YtdlpStage.UpdatingJsRuntime:
                                    item.Status = "AGGIORNO RUNTIME JS...";
                                    item.ProgressColor = Avalonia.Media.Brushes.Gold;
                                    if (p.Percent.HasValue) item.ProgressValue = p.Percent.Value;
                                    break;
                                case YtdlpStage.VerifyingBinaries:
                                    item.Status = "VERIFICA AGGIORNAMENTO";
                                    item.ProgressColor = Avalonia.Media.Brushes.Gold;
                                    if (p.Percent.HasValue) item.ProgressValue = p.Percent.Value;
                                    break;
                                case YtdlpStage.Retrying:
                                    item.Status = "NUOVO TENTATIVO";
                                    item.ProgressColor = Avalonia.Media.Brushes.DeepSkyBlue;
                                    item.ProgressValue = p.Percent ?? 0;
                                    break;
                                case YtdlpStage.PostProcessing:
                                    item.Status = "ELABORAZIONE";
                                    item.ProgressColor = Avalonia.Media.Brushes.Orange;
                                    break;
                            }
                        });
                    });

                    var downloadResult = await YtdlpProxy.DownloadOrSearchAsync(
                        currentPath,
                        "",
                        progress: progress,
                        onlyAudio: false,
                        cancellationToken: ct).ConfigureAwait(false);

                    ct.ThrowIfCancellationRequested();
                    if (!IsCurrentSingerGeneration(item, myGen))
                        return;

                    if (!downloadResult.Success || string.IsNullOrWhiteSpace(downloadResult.Value))
                    {
                        var err = downloadResult.Error;
                        string failLabel = MapErrorCodeToQueueStatus(err?.Code ?? YtdlpErrorCode.Unknown);
                        YtdlpProxy.Logger.Error("CODA", $"Download fallito per '{item.Name}': [{err?.Code}] {err?.Message}");

                        PostIfCurrent(() =>
                        {
                            item.Status = failLabel;
                            item.ProgressColor = Avalonia.Media.Brushes.Red;
                        });
                        return;
                    }

                    currentPath = downloadResult.Value;
                    lock (_jobsLock)
                    {
                        _activeProtectedFiles.Add(currentPath);
                    }

                    PostIfCurrent(() => item.SongPath = currentPath);
                }

                ct.ThrowIfCancellationRequested();
                if (!IsCurrentSingerGeneration(item, myGen))
                    return;

                string ext = Path.GetExtension(currentPath).ToLowerInvariant();
                bool isMidi = ext == ".mid" || ext == ".midi" || ext == ".kar";

                if (snapshotPitch != 0 && !isMidi)
                {
                    PostIfCurrent(() =>
                    {
                        item.ProgressValue = 0;
                        item.Status = "PITCHING";
                        item.ProgressColor = Avalonia.Media.Brushes.Orange;
                    });

                    TimeSpan duration = await _ffmpegEngine.GetDurationAsync(currentPath).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();

                    string pitched = await _ffmpegEngine.ProcessPitchAsync(currentPath, snapshotPitch, duration, (percent) =>
                    {
                        PostIfCurrent(() => item.ProgressValue = percent);
                    }).ConfigureAwait(false);

                    ct.ThrowIfCancellationRequested();
                    if (!IsCurrentSingerGeneration(item, myGen))
                        return;

                    currentPath = pitched;
                    lock (_jobsLock)
                    {
                        _activeProtectedFiles.Add(currentPath);
                    }

                    PostIfCurrent(() => item.SongPath = currentPath);
                }

                PostIfCurrent(() =>
                {
                    item.Status = "PRONTA";
                    item.ProgressColor = Avalonia.Media.Brushes.LimeGreen;
                    item.ProgressValue = 100;
                });
            }
            catch (OperationCanceledException)
            {
                PostIfCurrent(() =>
                {
                    item.Status = "ANNULLATO";
                    item.ProgressColor = Avalonia.Media.Brushes.Gray;
                });
            }
            catch (Exception ex)
            {
                _ytdlpProxy?.Logger.Error("CODA", $"Errore imprevisto elaborazione cantante: {ex.Message}");
                PostIfCurrent(() =>
                {
                    item.Status = "ERRORE WEB";
                    item.ProgressColor = Avalonia.Media.Brushes.Red;
                });
            }
        }

        private static string MapErrorCodeToQueueStatus(YtdlpErrorCode code) => code switch
        {
            YtdlpErrorCode.Cancelled => "ANNULLATO",
            YtdlpErrorCode.DiskFull => "DISCO PIENO",
            YtdlpErrorCode.PermissionDenied => "ERRORE PERMESSI",
            YtdlpErrorCode.FfmpegUnavailable => "FFMPEG MANCANTE",
            YtdlpErrorCode.VideoUnavailable => "VIDEO NON DISP.",
            YtdlpErrorCode.RateLimited => "LIMITE YOUTUBE",
            _ => "ERRORE WEB"
        };

        /// <summary>
        /// Piano Bar immediato URL-aware (Gate C09):
        /// Mantiene precedenza in testa alla coda, ma se è un URL web prepara prima il file tramite proxy.
        /// </summary>
        public async Task StartPianoBarInstantAsync(SingerItem instantSinger)
        {
            if (_shutdownState != WindowShutdownState.Running)
                return;

            bool isWebUrl = instantSinger.SongPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                            instantSinger.SongPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            bool needsPrepare = isWebUrl || instantSinger.Pitch != 0;

            if (!needsPrepare)
            {
                instantSinger.Status = "PRONTA";
                instantSinger.ProgressColor = Avalonia.Media.Brushes.LimeGreen;
                instantSinger.ProgressValue = 100;
                SingersQueue.Insert(0, instantSinger);
                var grid = this.FindControl<DataGrid>("SingerGrid");
                if (grid != null) grid.SelectedItem = instantSinger;
                OnAvviaBranoClick(this, new RoutedEventArgs());
                return;
            }

            instantSinger.Status = isWebUrl ? "SCARICAMENTO" : "PITCHING";
            instantSinger.ProgressColor = isWebUrl ? Avalonia.Media.Brushes.DeepSkyBlue : Avalonia.Media.Brushes.Orange;
            instantSinger.ProgressValue = 0;
            SingersQueue.Insert(0, instantSinger);

            await ProcessSingerBackground(instantSinger);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_shutdownState != WindowShutdownState.Running) return;
                if (!SingersQueue.Contains(instantSinger)) return;
                if (!string.Equals(instantSinger.Status, "PRONTA", StringComparison.Ordinal)) return;

                var grid = this.FindControl<DataGrid>("SingerGrid");
                if (grid != null) grid.SelectedItem = instantSinger;
                OnAvviaBranoClick(this, new RoutedEventArgs());
            });
        }

        // RIGENERAZIONE SICURA DELLA FINESTRA
        private void EnsureOutputWindowExists()
        {
            if (_outputWindow == null)
            {
                _outputWindow = new OutputWindow();

                _outputWindow.Closed += (s, e) =>
                {
                    _isSalaActive = false;
                    _outputWindow = null;
                    _publicScreen = null;
                    Dispatcher.UIThread.Post(() =>
                    {
                        var rightToggle = this.FindControl<Avalonia.Controls.Primitives.ToggleButton>("SalaToggle");
                        var bottomToggle = this.FindControl<Avalonia.Controls.Primitives.ToggleButton>("SalaBottomToggle");
                        var colorOff = Avalonia.Media.SolidColorBrush.Parse("#37474F");

                        if (rightToggle != null) { rightToggle.IsChecked = false; rightToggle.Content = "SALA OFF"; rightToggle.Background = colorOff; }
                        if (bottomToggle != null) { bottomToggle.IsChecked = false; bottomToggle.Content = "SALA OFF"; bottomToggle.Background = colorOff; }
                    });
                };

                _publicScreen = _outputWindow.GetPublicScreen();

                int screens = 1;
                try { screens = this.Screens.All.Count; } catch { }

                if (screens > 1)
                {
                    var screen = this.Screens.All[1];
                    _outputWindow.Position = screen.WorkingArea.Position;
                    _outputWindow.WindowState = WindowState.FullScreen;
                    _outputWindow.SystemDecorations = SystemDecorations.None;
                }
                else
                {
                    _outputWindow.WindowState = WindowState.Normal;
                    _outputWindow.SystemDecorations = SystemDecorations.Full;
                    _outputWindow.Width = 800;
                    _outputWindow.Height = 450;
                }
            }
        }

        private void StartPreviewEmbedded(string file, bool isLoop = false, bool startPaused = false)
        {
            if (_liteEngine != null)
            {
                _liteEngine.Dispose();
                _liteEngine = null;
            }

            _currentlyPlayingFilePath = file;

            var rightToggle = this.FindControl<Avalonia.Controls.Primitives.ToggleButton>("SalaToggle");
            _isSalaActive = rightToggle?.IsChecked ?? false;

            EnsureOutputWindowExists();

            if (_isSalaActive) _outputWindow?.Show();
            else _outputWindow?.Hide();

            var previewScreen = this.FindControl<PreviewControl>("VideoSurface");

            _liteEngine = new MpvLiteEngine();

            int frameSkip = 0;

            _liteEngine.OnFrameReady += (pixels, width, height) =>
            {
                if (_isSalaActive && _publicScreen != null)
                {
                    _publicScreen.PushFrame(pixels, width, height);
                    frameSkip++;
                    if (frameSkip == 1 || frameSkip % 2 == 0)
                    {
                        previewScreen?.PushFrame(pixels, width, height);
                    }
                }
                else
                {
                    previewScreen?.PushFrame(pixels, width, height);
                }
            };

            _liteEngine.Open(file);
            _liteEngine.Start();

            if (previewScreen != null) previewScreen.SyltEvents = _liteEngine.SyltEvents;
            if (_publicScreen != null) _publicScreen.SyltEvents = _liteEngine.SyltEvents;

            var volSlider = this.FindControl<Slider>("BaseVolumeSlider");
            if (volSlider != null) _liteEngine.SetVolume((float)(volSlider.Value / 100.0));

            _uiTimer.Start();

            if (startPaused)
            {
                _liteEngine.TogglePause();
                SetPlayPauseState(true);
            }
            else
            {
                SetPlayPauseState(false);
            }

            ApplyLivePitch();

            Console.WriteLine("[REGIA] Nuovo MpvLiteEngine in esecuzione (Condivisione Buffer Diretta + Testo Nativo).");
        }

        public async void OnAvviaBranoClick(object sender, RoutedEventArgs e)
        {
            var grid = this.FindControl<DataGrid>("SingerGrid");
            if (grid?.SelectedItem is SingerItem selectedItem)
            {
                // Impedisci avvio se il file web non è ancora pronto
                if (selectedItem.SongPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    selectedItem.SongPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("[REGIA] Attendi il completamento del download prima di avviare il brano.");
                    return;
                }

                _currentSinger = selectedItem;
                selectedItem.Status = "IN ESECUZIONE";

                await _ducking.DuckAsync();

                string ext = Path.GetExtension(selectedItem.SongPath).ToLower();
                if (ext == ".mid" || ext == ".midi" || ext == ".kar")
                {
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine($"[SEMAFORO] File MIDI rilevato ({ext})! Avvio motore FluidSynth...");
                    Console.ResetColor();

                    if (_liteEngine != null) { _liteEngine.Dispose(); _liteEngine = null; }
                    this.FindControl<PreviewControl>("VideoSurface")?.ClearScreen();
                    _outputWindow?.GetPublicScreen()?.ClearScreen();

                    _midiEngine.PitchShift = selectedItem.Pitch;
                    _midiEngine.PlayMidi(selectedItem.SongPath);
                    _midiEngine.IsPaused = true;
                    SetPlayPauseState(true);

                    if (_mixerWindow != null) _mixerWindow.Close();
                    _mixerWindow = new MidiMixerWindow(_midiEngine);
                    _mixerWindow.Show(this);
                }
                else
                {
                    Console.WriteLine($"[SEMAFORO] File Video/Audio rilevato ({ext}). Messa in canna in attesa di Play...");
                    _midiEngine.StopPlayback();
                    if (_mixerWindow != null) { _mixerWindow.Close(); _mixerWindow = null; }

                    StartPreviewEmbedded(selectedItem.SongPath, false, true);
                }

                SingersQueue.Remove(selectedItem);
            }

            _currentLivePitch = 0;
            var display = this.FindControl<TextBlock>("PitchValueDisplay");
            if (display != null) display.Text = "0";
        }

        public void OnPreviewPlayPauseClick(object sender, RoutedEventArgs e)
        {
            if (_liteEngine == null) return;

            _isPreviewPaused = !_isPreviewPaused;
            _liteEngine.TogglePause();
            SetPlayPauseState(_isPreviewPaused);
        }

        private void SetPlayPauseState(bool isPaused)
        {
            _isPreviewPaused = isPaused;
            var btn = this.FindControl<Button>("PreviewPlayPauseButton");
            if (btn != null)
            {
                btn.Content = isPaused ? "▶ PLAY" : "⏸ PAUSA";
                btn.Background = Avalonia.Media.SolidColorBrush.Parse(isPaused ? "#2E7D32" : "#F57C00");
            }
        }

        public async void OnPreviewStopClick(object sender, RoutedEventArgs e)
        {
            if (_mixerWindow != null)
            {
                _mixerWindow.Close();
                _mixerWindow = null;
            }

            _midiEngine.StopPlayback();

            _uiTimer.Stop();
            if (_liteEngine != null) { _liteEngine.Dispose(); _liteEngine = null; }
            _currentlyPlayingFilePath = null;
            this.FindControl<PreviewControl>("VideoSurface")?.ClearScreen();
            _publicScreen?.ClearScreen();

            UpdateSlider("BaseProgressSlider", 0);

            SetPlayPauseState(true);

            if (_currentSinger != null)
            {
                string ext = Path.GetExtension(_currentSinger.SongPath).ToLower();
                string baseTitle = _currentSinger.SongTitle;

                if (!baseTitle.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) baseTitle += ext;
                string finalTitle = baseTitle;

                if (_currentSinger.Pitch != 0)
                {
                    string sign = _currentSinger.Pitch > 0 ? "+" : "";
                    string pitchStr = $"({sign}{_currentSinger.Pitch})";

                    string nameOnly = Path.GetFileNameWithoutExtension(baseTitle);
                    string extensionOnly = Path.GetExtension(baseTitle);

                    var regex = new System.Text.RegularExpressions.Regex(@"\([+-]?\d+\)");
                    if (regex.IsMatch(nameOnly)) nameOnly = regex.Replace(nameOnly, pitchStr);
                    else nameOnly += $" {pitchStr}";

                    finalTitle = nameOnly + extensionOnly;
                }

                NightHistory.Add(new HistoryItem
                {
                    Time = DateTime.Now.ToString("HH:mm"),
                    SingerName = _currentSinger.Name,
                    SongTitle = finalTitle,
                    SongPath = _currentSinger.SongPath,
                    DateAdded = DateTime.Now
                });
                SaveHistory();
                _currentSinger = null;
            }

            await _ducking.RestoreAsync();
            await Task.Delay(300);

            if (_shutdownState != WindowShutdownState.Running)
                return;

            if (_isVizOn)
            {
                string baseViz = !string.IsNullOrEmpty(_currentVizPath) && File.Exists(_currentVizPath)
                    ? _currentVizPath
                    : (File.Exists(_vizSettingsPath) ? File.ReadAllText(_vizSettingsPath).Trim() : "");

                if (File.Exists(baseViz))
                {
                    var lockCheck = this.FindControl<CheckBox>("VizLockCheck");
                    bool isLocked = lockCheck?.IsChecked ?? false;

                    string videoToPlay = baseViz;

                    if (isLocked)
                    {
                        Console.WriteLine($"[REGIA] Visualizer Bloccato (Loop Singolo): -> {Path.GetFileName(baseViz)}");
                    }
                    else
                    {
                        videoToPlay = GetNextVizPath(baseViz);
                        _currentVizPath = videoToPlay;
                        Console.WriteLine($"[REGIA] Cambio Visualizer automatico: -> {Path.GetFileName(videoToPlay)}");
                    }

                    StartPreviewEmbedded(videoToPlay, true, false);
                }
            }
            else if (!string.IsNullOrEmpty(_currentBackgroundImage))
            {
                StartPreviewEmbedded(_currentBackgroundImage, false, false);
            }
        }

        public void ToggleAvaloniaFullscreen()
        {
            var leftPanel = this.FindControl<StackPanel>("LeftPanel");
            var rightPanels = this.FindControl<Grid>("RightPanels");
            var topMenu = this.FindControl<Border>("TopMenu");
            var controlPanel = this.FindControl<Grid>("ControlPanel");

            if (!_uiFullscreen)
            {
                _previousState = this.WindowState;
                if (leftPanel != null) leftPanel.IsVisible = false;
                if (rightPanels != null) rightPanels.IsVisible = false;
                if (topMenu != null) topMenu.IsVisible = false;
                if (controlPanel != null) controlPanel.IsVisible = false;
                this.WindowState = WindowState.FullScreen;
                _uiFullscreen = true;
            }
            else
            {
                if (leftPanel != null) leftPanel.IsVisible = true;
                if (rightPanels != null) rightPanels.IsVisible = true;
                if (topMenu != null) topMenu.IsVisible = true;
                if (controlPanel != null) controlPanel.IsVisible = true;
                this.WindowState = _previousState;
                _uiFullscreen = false;
            }
        }

        public void PreviewFullscreen_Click(object sender, RoutedEventArgs e) => ToggleAvaloniaFullscreen();
        public void Preview_DoubleClick(object sender, TappedEventArgs e) { if (_uiFullscreen) ToggleAvaloniaFullscreen(); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.Escape && _uiFullscreen) { ToggleAvaloniaFullscreen(); e.Handled = true; return; }
            base.OnKeyDown(e);
        }

        public async void OnOmniFolderClick(object sender, RoutedEventArgs e)
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Seleziona File o Base", AllowMultiple = false });
            if (files != null && files.Count > 0)
            {
                var omniBar = this.FindControl<TextBox>("OmniBar");
                if (omniBar != null) omniBar.Text = files[0].Path.LocalPath;
            }
        }

        public void OnOmniCloudClick(object sender, RoutedEventArgs e)
        {
            var omniBar = this.FindControl<TextBox>("OmniBar");
            string text = omniBar?.Text ?? "";

            if (string.IsNullOrWhiteSpace(text)) return;

            if (File.Exists(text) || text.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                var addWin = new AddSingerWindow(text, YtdlpProxy, this);
                addWin.Show();
            }
            else
            {
                string prefix = "ytsearch";
                bool showOnTv = (_currentSinger == null);

                var searchWin = new YouTubeSearchWindow(text, prefix, YtdlpProxy, showOnTv, (selectedUrl) =>
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!string.IsNullOrEmpty(selectedUrl) && _shutdownState == WindowShutdownState.Running)
                        {
                            var addWin = new AddSingerWindow(selectedUrl, YtdlpProxy, this, text);
                            addWin.Show();
                        }
                    });
                });

                TrackChildWindow(searchWin);
                searchWin.Show();
            }
        }

        public void OnOmniBarKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) OnOmniCloudClick(sender, e); }

        public void OnBaseVolumeChanged(object sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            _liteEngine?.SetVolume((float)(e.NewValue / 100.0));
        }

        public void OnRadioVolumeChanged(object sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            int newVol = (int)e.NewValue;
            _mpvEngine?.SetRadioVolume(newVol);
            if (_ducking != null) _ducking.NormalVolume = newVol;
        }

        public void OnCaricaRadioClick(object sender, RoutedEventArgs e)
        {
            string targetUrl = "https://shoutcast.rtl.it/stream1";
            var combo = this.FindControl<ComboBox>("RadioStationsCombo");
            if (combo != null && combo.SelectedItem is string selectedName && WebRadios.ContainsKey(selectedName)) targetUrl = WebRadios[selectedName];

            var volSlider = this.FindControl<Slider>("RadioVolumeSlider");
            int currentVol = volSlider != null ? (int)volSlider.Value : 100;

            _isRadioWebStream = targetUrl.StartsWith("http");

            _mpvEngine.PlayRadio(targetUrl, currentVol);
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine($"[SISTEMA] RADIO Sintonizzata su: {targetUrl}");
            Console.ResetColor();

            SetRadioPlayPauseState(false);
        }

        public void OnRadioPlayPauseClick(object sender, RoutedEventArgs e)
        {
            _isRadioPaused = !_isRadioPaused;
            _mpvEngine.TogglePauseRadio(_isRadioPaused);
            SetRadioPlayPauseState(_isRadioPaused);
        }

        private void SetRadioPlayPauseState(bool isPaused)
        {
            _isRadioPaused = isPaused;
            var btn = this.FindControl<Button>("RadioPlayPauseButton");
            if (btn != null)
            {
                btn.Content = isPaused ? "▶ PLAY RADIO" : "⏸ PAUSA RADIO";
                btn.Background = Avalonia.Media.SolidColorBrush.Parse(isPaused ? "#2E7D32" : "#F57C00");
            }
        }

        public void OnRadioPrevClick(object sender, RoutedEventArgs e) => _mpvEngine.RadioPrev();
        public void OnRadioNextClick(object sender, RoutedEventArgs e) => _mpvEngine.RadioNext();

        public async void OnCaricaCartellaRadioClick(object sender, RoutedEventArgs e)
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Scegli il PRIMO brano da avviare (il resto andrà in Shuffle)",
                AllowMultiple = false
            });

            if (files != null && files.Count > 0)
            {
                _isRadioWebStream = false;
                var volSlider = this.FindControl<Slider>("RadioVolumeSlider");
                int vol = volSlider != null ? (int)volSlider.Value : 100;

                string filePath = files[0].Path.LocalPath;
                _mpvEngine.PlayRadioFileWithFolder(filePath, vol);
                SetRadioPlayPauseState(false);
            }
        }

        public async void OnCaricaCartellaRightClick(object? sender, PointerPressedEventArgs e)
        {
            if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
            {
                var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = "Seleziona un'intera Cartella Musicale (Shuffle)",
                    AllowMultiple = false
                });

                if (folders != null && folders.Count > 0)
                {
                    _isRadioWebStream = false;
                    var volSlider = this.FindControl<Slider>("RadioVolumeSlider");
                    int vol = volSlider != null ? (int)volSlider.Value : 100;

                    _mpvEngine.PlayRadioDirectory(folders[0].Path.LocalPath, vol);
                    SetRadioPlayPauseState(false);
                }
            }
        }

        public void OnSalaToggleClick(object sender, RoutedEventArgs e)
        {
            var btn = sender as Avalonia.Controls.Primitives.ToggleButton;
            bool isSalaOn = btn?.IsChecked ?? false;

            _isSalaActive = isSalaOn;

            var rightToggle = this.FindControl<Avalonia.Controls.Primitives.ToggleButton>("SalaToggle");
            var bottomToggle = this.FindControl<Avalonia.Controls.Primitives.ToggleButton>("SalaBottomToggle");

            var colorOn = Avalonia.Media.SolidColorBrush.Parse("#2E7D32");
            var colorOff = Avalonia.Media.SolidColorBrush.Parse("#37474F");

            if (rightToggle != null) { rightToggle.IsChecked = isSalaOn; rightToggle.Content = isSalaOn ? "SALA ON" : "SALA OFF"; rightToggle.Background = isSalaOn ? colorOn : colorOff; }
            if (bottomToggle != null) { bottomToggle.IsChecked = isSalaOn; bottomToggle.Content = isSalaOn ? "SALA ON" : "SALA OFF"; bottomToggle.Background = isSalaOn ? colorOn : colorOff; }

            EnsureOutputWindowExists();

            if (isSalaOn)
            {
                _outputWindow?.Show();
                if (_liteEngine != null && _publicScreen != null)
                {
                    _publicScreen.SyltEvents = _liteEngine.SyltEvents;
                }
            }
            else
            {
                _outputWindow?.Hide();
            }
        }

        public async void OnVizClick(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;

            if (_isVizOn)
            {
                _isVizOn = false;
                Console.WriteLine("[SISTEMA] Disattivazione VIZ: Torno al Logo Standard.");
                if (_currentSinger == null && File.Exists(_logoSettingsPath))
                {
                    string savedPath = File.ReadAllText(_logoSettingsPath).Trim();
                    if (File.Exists(savedPath)) StartPreviewEmbedded(savedPath, false, false);
                }
                if (btn != null) btn.Background = Avalonia.Media.SolidColorBrush.Parse("#4A148C");
                return;
            }

            _isVizOn = true;
            string vizPath = "";
            if (File.Exists(_vizSettingsPath)) vizPath = File.ReadAllText(_vizSettingsPath).Trim();

            if (!File.Exists(vizPath))
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Seleziona Video Loop Background (MP4)",
                    AllowMultiple = false
                });
                if (files != null && files.Count > 0)
                {
                    vizPath = files[0].Path.LocalPath;
                    File.WriteAllText(_vizSettingsPath, vizPath);
                }
                else
                {
                    _isVizOn = false;
                    return;
                }
            }

            Console.WriteLine($"[SISTEMA] Attivazione VIZ (Video Loop): {Path.GetFileName(vizPath)}");
            if (btn != null) btn.Background = Avalonia.Media.SolidColorBrush.Parse("#D50000");

            _currentVizPath = vizPath;
            if (_currentSinger == null) StartPreviewEmbedded(vizPath, true, false);
        }

        public async void OnVizRightClick(object? sender, PointerPressedEventArgs e)
        {
            if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
            {
                var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = "Seleziona Cartella Visualizer (Loop Alternato)",
                    AllowMultiple = false
                });

                if (folders != null && folders.Count > 0)
                {
                    string folderPath = folders[0].Path.LocalPath;
                    var extensions = new[] { ".mp4", ".mkv", ".avi", ".webm", ".mov" };

                    try
                    {
                        var firstVideo = Directory.GetFiles(folderPath)
                                                  .Where(f => extensions.Contains(Path.GetExtension(f).ToLower()))
                                                  .OrderBy(f => f)
                                                  .FirstOrDefault();

                        if (firstVideo != null)
                        {
                            File.WriteAllText(_vizSettingsPath, firstVideo);
                            _currentVizPath = firstVideo;
                            _isVizOn = true;

                            var btn = sender as Button;
                            if (btn != null) btn.Background = Avalonia.Media.SolidColorBrush.Parse("#D50000");

                            Console.ForegroundColor = ConsoleColor.Cyan;
                            Console.WriteLine($"[SISTEMA] Nuova cartella VIZ impostata. Partenza da: {Path.GetFileName(firstVideo)}");
                            Console.ResetColor();

                            if (_currentSinger == null) StartPreviewEmbedded(firstVideo, true, false);
                        }
                        else
                        {
                            Console.WriteLine("[SISTEMA] Nessun video compatibile trovato in questa cartella.");
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[ERRORE] Impossibile leggere la cartella VIZ: {ex.Message}");
                    }
                }
            }
        }

        public async void OnImgClick(object sender, RoutedEventArgs e)
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Seleziona Logo o Sfondo (JPG/PNG)",
                AllowMultiple = false,
                FileTypeFilter = new[] { FilePickerFileTypes.ImageAll }
            });

            if (files != null && files.Count > 0)
            {
                string sourcePath = files[0].Path.LocalPath;
                string fileName = Path.GetFileName(sourcePath);
                string destPath = Path.Combine(_assetsPath, fileName);

                if (sourcePath != destPath)
                {
                    try { File.Copy(sourcePath, destPath, true); } catch { destPath = sourcePath; }
                }

                _currentBackgroundImage = destPath;
                File.WriteAllText(_logoSettingsPath, destPath);

                _isVizOn = false;
                var vizBtn = this.FindControl<Button>("VizButton");
                if (vizBtn != null) vizBtn.Background = Avalonia.Media.SolidColorBrush.Parse("#4A148C");

                StartPreviewEmbedded(_currentBackgroundImage, false, false);
            }
        }

        public void OnBaseSliderPressed(object? sender, PointerPressedEventArgs e) => _isDraggingBase = true;
        public void OnRadioSliderPressed(object? sender, PointerPressedEventArgs e) => _isDraggingRadio = true;

        public void OnBaseSliderReleased(object? sender, PointerReleasedEventArgs e)
        {
            _isDraggingBase = false;
            if (sender is Slider s && _liteEngine != null)
            {
                double targetSec = (s.Value / 100.0) * _liteEngine.TotalDuration;
                _liteEngine.Seek(targetSec);
            }
        }

        public void OnRadioSliderReleased(object? sender, PointerReleasedEventArgs e)
        {
            _isDraggingRadio = false;
            if (sender is Slider s) _mpvEngine.SeekRadio((int)s.Value);
        }

        public void AddSingerToQueue(string name, string title, string path) =>
            SingersQueue.Add(new SingerItem { Name = name, SongTitle = title, SongPath = path, Status = "PRONTA" });

        // ======================================================================
        // SHUTDOWN CONTROLLATO (Running -> Stopping -> Closed: LIFE-01 / C08)
        // ======================================================================
        protected override void OnClosing(WindowClosingEventArgs e)
        {
            if (_shutdownState == WindowShutdownState.Closed)
            {
                base.OnClosing(e);
                return;
            }

            e.Cancel = true;

            if (_shutdownState == WindowShutdownState.Running)
            {
                _ = RequestControlledShutdownAsync();
            }
        }

        public async Task RequestControlledShutdownAsync()
        {
            if (_shutdownState != WindowShutdownState.Running)
                return;

            _shutdownState = WindowShutdownState.Stopping;
            _ytdlpProxy?.Logger.Info("SHUTDOWN", "Avvio chiusura controllata SoulJem Pro v5.6...");

            // 1. Annulla tutti i job cantanti e chiudi le finestre figlie YouTube
            List<CancellationTokenSource> toCancel = new();
            lock (_jobsLock)
            {
                foreach (var st in _singerJobs.Values)
                {
                    if (st.Cts is not null) toCancel.Add(st.Cts);
                }
                _singerJobs.Clear();
            }

            foreach (var cts in toCancel)
            {
                try { cts.Cancel(); } catch { }
                try { cts.Dispose(); } catch { }
            }

            foreach (var child in _trackedChildWindows.ToArray())
            {
                try { child.Close(); } catch { }
            }

            // 2. Shutdown coordinato proxy YouTube off-UI thread con deadline unico (4s)
            if (_ytdlpProxy is not null)
            {
                try
                {
                    await Task.Run(() => _ytdlpProxy.ShutdownAsync(TimeSpan.FromSeconds(4))).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _ytdlpProxy.Logger.Warn("SHUTDOWN", $"Shutdown proxy completato con avvisi: {ex.Message}");
                }
            }

            // 3. Arresto motori locali e chiusura definitiva sul thread UI (nessun Environment.Exit(0))
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                try { _uiTimer?.Stop(); } catch { }
                try { _midiEngine?.StopEngine(); } catch { }
                try { _liteEngine?.Dispose(); _liteEngine = null; } catch { }
                try { _outputWindow?.Close(); } catch { }
                try { _mpvEngine?.StopRadio(); } catch { }
                try { _webServer?.Stop(); } catch { }
                try { _qrWindow?.Close(); } catch { }

                _shutdownState = WindowShutdownState.Closed;
                this.Close();

                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                {
                    desktop.Shutdown(0);
                }
            });
        }

        public void OnPitchUpClick(object sender, RoutedEventArgs e)
        {
            _currentLivePitch++;
            ApplyLivePitch();
        }

        public void OnPitchDownClick(object sender, RoutedEventArgs e)
        {
            _currentLivePitch--;
            ApplyLivePitch();
        }

        public void OnPitchResetClick(object sender, RoutedEventArgs e)
        {
            _currentLivePitch = 0;
            ApplyLivePitch();
        }

        private void ApplyLivePitch()
        {
            var display = this.FindControl<TextBlock>("PitchValueDisplay");
            if (display != null) display.Text = _currentLivePitch > 0 ? $"+{_currentLivePitch}" : _currentLivePitch.ToString();

            _liteEngine?.SetPitch(_currentLivePitch);
        }

        private HashSet<string> GetProtectedFilePathsSnapshot()
        {
            var protectedSet = new HashSet<string>(
                RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

            if (!string.IsNullOrWhiteSpace(_currentlyPlayingFilePath))
                protectedSet.Add(Path.GetFullPath(_currentlyPlayingFilePath));

            if (_currentSinger is not null && File.Exists(_currentSinger.SongPath))
                protectedSet.Add(Path.GetFullPath(_currentSinger.SongPath));

            foreach (var s in SingersQueue)
            {
                if (!string.IsNullOrWhiteSpace(s.SongPath) && File.Exists(s.SongPath))
                    protectedSet.Add(Path.GetFullPath(s.SongPath));
            }

            lock (_jobsLock)
            {
                foreach (var p in _activeProtectedFiles)
                {
                    if (!string.IsNullOrWhiteSpace(p))
                        protectedSet.Add(Path.GetFullPath(p));
                }
            }

            return protectedSet;
        }

        private void CleanupOldWebDownloads()
        {
            if (_ytdlpProxy is null) return;
            string dlPath = _ytdlpProxy.DefaultDownloadFolder;
            if (!Directory.Exists(dlPath)) return;

            var protectedFiles = GetProtectedFilePathsSnapshot();
            foreach (var file in Directory.GetFiles(dlPath))
            {
                string full = Path.GetFullPath(file);
                if (protectedFiles.Contains(full)) continue;
                if (File.GetLastWriteTimeUtc(full) < DateTime.UtcNow.AddHours(-8))
                {
                    try { File.Delete(full); } catch { }
                }
            }
        }

        private void LoadHistory()
        {
            NightHistory.Clear();
            if (File.Exists(_historyFilePath))
            {
                try
                {
                    string json = File.ReadAllText(_historyFilePath);
                    var list = JsonSerializer.Deserialize<ObservableCollection<HistoryItem>>(json);

                    if (list != null)
                    {
                        bool isFileChanged = false;
                        foreach (var item in list.ToList())
                        {
                            if (item.DateAdded < DateTime.Now.AddHours(-8))
                            {
                                list.Remove(item);
                                isFileChanged = true;
                            }
                            else
                            {
                                NightHistory.Add(item);
                            }
                        }

                        if (isFileChanged) SaveHistory();
                    }
                }
                catch { }
            }
        }

        private void SaveHistory()
        {
            try
            {
                string json = JsonSerializer.Serialize(NightHistory);
                File.WriteAllText(_historyFilePath, json);
            }
            catch { }
        }

        public void OnClearHistoryClick(object sender, RoutedEventArgs e)
        {
            NightHistory.Clear();
            SaveHistory();
            Console.WriteLine("[SISTEMA] Storico della serata azzerato manualmente.");
        }

        public async void OnNormalizeClick(object sender, RoutedEventArgs e)
        {
            var grid = this.FindControl<DataGrid>("SingerGrid");
            if (grid?.SelectedItem is SingerItem selectedItem)
            {
                selectedItem.Status = "🔊 ELABORAZIONE...";
                selectedItem.ProgressColor = Avalonia.Media.Brushes.Orange;

                await Task.Run(async () =>
                {
                    try
                    {
                        string normalizedPath = await _ffmpegEngine.NormalizeAudioAsync(selectedItem.SongPath);

                        Dispatcher.UIThread.Post(() =>
                        {
                            selectedItem.SongPath = normalizedPath;
                            if (!selectedItem.SongTitle.Contains("🔊"))
                            {
                                selectedItem.SongTitle = $"{selectedItem.SongTitle} 🔊";
                            }
                            selectedItem.Status = "PRONTA";
                            selectedItem.ProgressColor = Avalonia.Media.Brushes.LimeGreen;
                            Console.WriteLine($"[SISTEMA] Audio normalizzato e pompato con successo: {normalizedPath}");
                        });
                    }
                    catch (Exception ex)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            selectedItem.Status = "ERRORE NORM";
                            selectedItem.ProgressColor = Avalonia.Media.Brushes.Red;
                            Console.WriteLine($"[ERRORE] Normalizzazione fallita: {ex.Message}");
                        });
                    }
                });
            }
            else
            {
                Console.WriteLine("[SISTEMA] Seleziona prima un brano dalla Coda Cantanti per potenziarne l'audio!");
            }
        }

        public void OnRewindClick(object sender, RoutedEventArgs e)
        {
            _liteEngine?.Seek(0);
            Console.WriteLine("[SISTEMA] REWIND: Basi riavviate da capo.");
        }

        public void OnClearQueueClick(object sender, RoutedEventArgs e)
        {
            foreach (var singer in SingersQueue.ToArray())
            {
                CancelSingerJob(singer);
            }
            SingersQueue.Clear();
            Console.WriteLine("[SISTEMA] Coda cantanti svuotata (job attivi annullati).");
        }

        public void OnExitClick(object sender, RoutedEventArgs e) => _ = RequestControlledShutdownAsync();

        // ======================================================================
        // MENU PLUGIN: FORZA AGGIORNAMENTO YT-DLP & UPGRADE PLUGIN DLL A CALDO
        // ======================================================================
        public async void OnUpdateYtdlpClick(object sender, RoutedEventArgs e)
        {
            if (_ytdlpProxy is null) return;
            if (!await _pluginMenuGate.WaitAsync(0))
            {
                _ytdlpProxy.Logger.Warn("SISTEMA", "Operazione plugin/aggiornamento già in corso.");
                return;
            }

            try
            {
                _ytdlpProxy.Logger.Info("SOULJEM", "Aggiornamento manuale YouTube (yt-dlp + runtime JS) avviato...");

                var progress = new Progress<YtdlpProgress>(p =>
                {
                    if (!string.IsNullOrWhiteSpace(p.Message))
                        _ytdlpProxy.Logger.Info("YT-DLP", p.Message);
                });

                var res = await _ytdlpProxy.UpdateYtdlpAsync(force: true, progress: progress);

                if (res.Success)
                {
                    string statusTxt = res.Changed ? "Aggiornamento completato" : "Versione già corrente";
                    _ytdlpProxy.Logger.Success("SUCCESSO",
                        $"{statusTxt} | yt-dlp: {res.YtdlpVersion ?? "N/D"} | JS: {res.JsRuntimeName ?? "N/D"} {res.JsRuntimeVersion ?? ""}");
                }
                else
                {
                    _ytdlpProxy.Logger.Error("ERRORE",
                        $"Aggiornamento fallito [{res.Error?.Code}]: {res.Error?.Message} (versione attiva preservata: {res.YtdlpVersion ?? "N/D"}).");
                }
            }
            catch (Exception ex)
            {
                _ytdlpProxy.Logger.Error("ERRORE", $"Eccezione durante aggiornamento manuale: {ex.Message}");
            }
            finally
            {
                _pluginMenuGate.Release();
            }
        }

        private string GetYouTubeSearchBrowserPrefPath()
            => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "SoulJem_v5", "yt_search_browser.txt");

        private void RefreshSearchCookiesMenuHeader()
        {
            try
            {
                string path = GetYouTubeSearchBrowserPrefPath();
                string pref = System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path).Trim().ToLowerInvariant() : "auto";
                string label = pref switch
                {
                    "chrome" => "Chrome",
                    "firefox" => "Firefox",
                    "chromium" => "Chromium",
                    "brave" => "Brave",
                    "edge" => "Edge",
                    "none" => "Anonimo",
                    _ => "Auto"
                };
                var item = this.FindControl<MenuItem>("SearchCookiesMenu");
                if (item != null) item.Header = $"🍪 Cookie Ricerca YouTube ({label})";
            }
            catch { }
        }

        public void OnSetYouTubeSearchBrowserClick(object? sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem mi || mi.Tag is not string browser) return;
            try
            {
                string path = GetYouTubeSearchBrowserPrefPath();
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                System.IO.File.WriteAllText(path, browser.Trim().ToLowerInvariant());
                RefreshSearchCookiesMenuHeader();
                _ytdlpProxy?.Logger.Info("SEARCH", $"Modalità cookie ricerca YouTube impostata su: {browser}");
            }
            catch (Exception ex)
            {
                _ytdlpProxy?.Logger.Error("SEARCH", $"Errore salvataggio preferenza browser: {ex.Message}");
            }
        }

        public async void OnUpgradeYtdlpPluginClick(object sender, RoutedEventArgs e)
        {
            if (_ytdlpProxy is null) return;
            if (!await _pluginMenuGate.WaitAsync(0))
            {
                _ytdlpProxy.Logger.Warn("PLUGIN", "Un altro upgrade o aggiornamento è già in corso.");
                return;
            }

            try
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Seleziona Micro-DLL Plugin YouTube (SoulJem.YtdlpPlugin.dll)",
                    AllowMultiple = false,
                    FileTypeFilter = new[]
                    {
                        new FilePickerFileType("SoulJem Plugin DLL") { Patterns = new[] { "*.dll" } }
                    }
                });

                if (files == null || files.Count == 0)
                    return; // Annullato dall'utente: nessuna modifica

                var selectedFile = files[0];
                _ytdlpProxy.Logger.Info("PLUGIN", $"Importazione plugin selezionato: {selectedFile.Name}...");

                // Lettura portal-safe via IStorageFile.OpenReadAsync (compatibile XDG desktop portal Linux e Windows)
                await using var stream = await selectedFile.OpenReadAsync();
                var result = await _ytdlpProxy.ImportPluginAsync(stream);

                if (result.Success)
                {
                    _ytdlpProxy.Logger.Success("PLUGIN",
                        $"Plugin yt-dlp aggiornato a caldo senza riavvio! Versione attiva: {result.Value}");
                }
                else
                {
                    _ytdlpProxy.Logger.Error("PLUGIN",
                        $"Upgrade plugin rifiutato [{result.Error?.Code}]: {result.Error?.Message}. Plugin precedente preservato ({_ytdlpProxy.PluginVersion}).");
                }
            }
            catch (Exception ex)
            {
                _ytdlpProxy.Logger.Error("PLUGIN", $"Errore durante UpGrade Plugin yt-dlp: {ex.Message}");
            }
            finally
            {
                _pluginMenuGate.Release();
            }
        }

        public void OnUpdateSystemEnginesClick(object sender, RoutedEventArgs e)
        {
            Console.WriteLine("[SISTEMA] Lancio aggiornamento di sistema e installazione dipendenze...");
            try
            {
                string scriptPath = Path.Combine(Path.GetTempPath(), "souljem_update.sh");
                string scriptContent = "#!/bin/bash\n" +
                                       "echo \"Installazione/Aggiornamento Motori SoulJem (MPV, MIDI, Node.js, wmctrl)...\"\n" +
                                       "sudo apt update && sudo apt install -y mpv fluidsynth timidity nodejs wmctrl\n" +
                                       "echo \"\"\n" +
                                       "echo \"Fatto! Motori al 100%. Premi INVIO per chiudere questa finestra.\"\n" +
                                       "read\n";

                File.WriteAllText(scriptPath, scriptContent);
                Process.Start(new ProcessStartInfo { FileName = "chmod", Arguments = $"+x {scriptPath}", UseShellExecute = false })?.WaitForExit();
                Process.Start(new ProcessStartInfo { FileName = "x-terminal-emulator", Arguments = $"-e \"{scriptPath}\"", UseShellExecute = false });
            }
            catch (Exception ex) { Console.WriteLine($"Errore avvio terminale: {ex.Message}"); }
        }

        public void OnOpenDownloadsFolderClick(object sender, RoutedEventArgs e)
        {
            string dlPath = _ytdlpProxy?.DefaultDownloadFolder
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "SoulJem_v5", "Downloads", "yt-v56");

            if (!Directory.Exists(dlPath))
                Directory.CreateDirectory(dlPath);

            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{dlPath}\"", UseShellExecute = true });
                else
                    Process.Start(new ProcessStartInfo { FileName = "xdg-open", Arguments = $"\"{dlPath}\"", UseShellExecute = true });
            }
            catch { }
        }

        private string GetLocalIPAddress()
        {
            try
            {
                using (System.Net.Sockets.Socket socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, 0))
                {
                    socket.Connect("8.8.8.8", 65530);
                    var endPoint = socket.LocalEndPoint as System.Net.IPEndPoint;
                    return endPoint?.Address.ToString() ?? "127.0.0.1";
                }
            }
            catch { return "127.0.0.1"; }
        }

        public void OnForceCleanupClick(object sender, RoutedEventArgs e)
        {
            if (_ytdlpProxy is null) return;
            string dlPath = _ytdlpProxy.DefaultDownloadFolder;
            if (!Directory.Exists(dlPath)) return;

            var protectedFiles = GetProtectedFilePathsSnapshot();
            int deleted = 0;
            int skipped = 0;

            foreach (var file in Directory.GetFiles(dlPath))
            {
                string full = Path.GetFullPath(file);
                if (protectedFiles.Contains(full))
                {
                    skipped++;
                    continue;
                }
                try { File.Delete(full); deleted++; } catch { skipped++; }
            }

            Console.WriteLine($"[SISTEMA] Pulizia Cache v5.6 completata: eliminati {deleted} file temporanei ({skipped} file attivi preservati).");
        }

        public void OnInfoClick(object sender, RoutedEventArgs e)
        {
            var infoWin = new InfoWindow();
            infoWin.Show();
        }

        public void OnFirewallOpenClick(object sender, RoutedEventArgs e)
        {
            try
            {
                string scriptPath = Path.Combine(Path.GetTempPath(), "firewall_open.sh");
                string scriptContent = "#!/bin/bash\n" +
                                       "echo \"ATTIVAZIONE ACCESSO SMARTPHONE...\"\n" +
                                       "sudo ufw allow 8080/tcp\n" +
                                       "echo \"\"\n" +
                                       "echo \"🔓 FIREWALL APERTO (Porta 8080).\"\n" +
                                       "echo \"Gli smartphone possono ora collegarsi.\"\n" +
                                       "sleep 3\n";

                File.WriteAllText(scriptPath, scriptContent);
                Process.Start(new ProcessStartInfo { FileName = "chmod", Arguments = $"+x {scriptPath}", UseShellExecute = false })?.WaitForExit();
                Process.Start(new ProcessStartInfo { FileName = "x-terminal-emulator", Arguments = $"-e \"{scriptPath}\"", UseShellExecute = false });
            }
            catch (Exception ex) { Console.WriteLine($"Errore: {ex.Message}"); }
        }

        public void OnFirewallCloseClick(object sender, RoutedEventArgs e)
        {
            try
            {
                string scriptPath = Path.Combine(Path.GetTempPath(), "firewall_close.sh");
                string scriptContent = "#!/bin/bash\n" +
                                       "echo \"DISATTIVAZIONE ACCESSO SMARTPHONE...\"\n" +
                                       "sudo ufw deny 8080/tcp\n" +
                                       "echo \"\"\n" +
                                       "echo \"🔒 FIREWALL CHIUSO (Porta 8080).\"\n" +
                                       "echo \"Massima sicurezza ripristinata.\"\n" +
                                       "sleep 3\n";

                File.WriteAllText(scriptPath, scriptContent);
                Process.Start(new ProcessStartInfo { FileName = "chmod", Arguments = $"+x {scriptPath}", UseShellExecute = false })?.WaitForExit();
                Process.Start(new ProcessStartInfo { FileName = "x-terminal-emulator", Arguments = $"-e \"{scriptPath}\"", UseShellExecute = false });
            }
            catch (Exception ex) { Console.WriteLine($"Errore: {ex.Message}"); }
        }

        public async void OnMliveDecodeClick(object sender, RoutedEventArgs e)
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Seleziona singolo file MIDI M-Live da sbloccare",
                AllowMultiple = false,
                FileTypeFilter = new[] { new FilePickerFileType("MIDI Files") { Patterns = new[] { "*.mid", "*.kar" } } }
            });

            if (files != null && files.Count >= 1)
            {
                string filePath = files[0].Path.LocalPath;
                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.WriteLine($"[M-LIVE DECODER] Preparazione decodifica singolo file: {filePath}");
                Console.ResetColor();

                try
                {
                    string outPath = await MLiveDecoder.UnlockFileAsync(filePath);
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine($"[SUCCESSO] File sbloccato e convertito in formato universale: {Path.GetFileName(outPath)}");
                    Console.ResetColor();
                }
                catch (Exception ex) { Console.WriteLine($"[ERRORE] Decodifica fallita: {ex.Message}"); }
            }
        }

        public async void OnMliveDecodeRightClick(object? sender, PointerPressedEventArgs e)
        {
            if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
            {
                var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = "Seleziona cartella M-Live da bonificare (Decodifica Batch)",
                    AllowMultiple = false
                });

                if (folders != null && folders.Count > 0)
                {
                    string folderPath = folders[0].Path.LocalPath;
                    Console.ForegroundColor = ConsoleColor.Cyan;
                    Console.WriteLine($"[M-LIVE DECODER] Bonifica massiva avviata per la cartella: {folderPath}");
                    Console.ResetColor();

                    var midiFiles = Directory.GetFiles(folderPath, "*.*", SearchOption.TopDirectoryOnly)
                                             .Where(s => s.EndsWith(".mid", StringComparison.OrdinalIgnoreCase) || s.EndsWith(".midi", StringComparison.OrdinalIgnoreCase)).ToList();

                    int completati = 0;
                    foreach (var file in midiFiles)
                    {
                        try
                        {
                            await MLiveDecoder.UnlockFileAsync(file);
                            completati++;
                            Console.WriteLine($"[M-LIVE DECODER] Sbloccato: {Path.GetFileName(file)}");
                        }
                        catch { }
                    }

                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine($"[SUCCESSO] Bonifica completata! {completati} basi M-Live liberate.");
                    Console.ResetColor();
                }
            }
        }

        public void OnOpenStudioDownloaderClick(object sender, RoutedEventArgs e)
        {
            var studioWin = new StudioDownloaderWindow(YtdlpProxy);
            TrackChildWindow(studioWin);
            studioWin.Show();
        }

        private void CheckPitchUnlockStatus()
        {
            string statusPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "SoulJem_v5", "pitch_status.txt");
            if (File.Exists(statusPath) && File.ReadAllText(statusPath).Trim() == "PASS")
            {
                Dispatcher.UIThread.Post(() =>
                {
                    var pUp = this.FindControl<Button>("PitchUpBtn");
                    var pDown = this.FindControl<Button>("PitchDownBtn");
                    var pRes = this.FindControl<Button>("PitchResetBtn");
                    var pBorder = this.FindControl<Border>("PitchDisplayBorder");
                    var pDisp = this.FindControl<TextBlock>("PitchValueDisplay");

                    if (pUp != null) { pUp.IsEnabled = true; pUp.Opacity = 1.0; }
                    if (pDown != null) { pDown.IsEnabled = true; pDown.Opacity = 1.0; }
                    if (pRes != null) { pRes.IsEnabled = true; }
                    if (pBorder != null) { pBorder.Opacity = 1.0; pBorder.Background = Avalonia.Media.SolidColorBrush.Parse("Black"); }
                    if (pDisp != null) { pDisp.Text = "0"; pDisp.Foreground = Avalonia.Media.SolidColorBrush.Parse("#ffcc00"); pDisp.FontSize = 16; }
                });
            }
        }

        public async void OnBenchmarkClick(object sender, RoutedEventArgs e)
        {
            try
            {
                string scriptPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "SoulJem_v5", "SoulJemApp", "benchmark.sh");
                string tempResultPath = "/tmp/sj_current_test.txt";

                if (!File.Exists(scriptPath))
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine("[ERRORE] Script benchmark.sh non trovato nella cartella del progetto.");
                    Console.ResetColor();
                    return;
                }

                if (File.Exists(tempResultPath)) File.Delete(tempResultPath);

                Console.WriteLine("[SISTEMA] Avvio Test Hardware in corso...");

                var p = Process.Start(new ProcessStartInfo { FileName = "x-terminal-emulator", Arguments = $"-e \"{scriptPath}\"", UseShellExecute = false });

                if (p != null) await Task.Run(() => p.WaitForExit());

                if (File.Exists(tempResultPath))
                {
                    string result = File.ReadAllText(tempResultPath).Trim();
                    if (result == "PASS")
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            var pUp = this.FindControl<Button>("PitchUpBtn");
                            var pDown = this.FindControl<Button>("PitchDownBtn");
                            var pRes = this.FindControl<Button>("PitchResetBtn");
                            var pBorder = this.FindControl<Border>("PitchDisplayBorder");
                            var pDisp = this.FindControl<TextBlock>("PitchValueDisplay");

                            if (pUp != null) { pUp.IsEnabled = true; pUp.Opacity = 1.0; }
                            if (pDown != null) { pDown.IsEnabled = true; pDown.Opacity = 1.0; }
                            if (pRes != null) { pRes.IsEnabled = true; }
                            if (pBorder != null) { pBorder.Opacity = 1.0; pBorder.Background = Avalonia.Media.SolidColorBrush.Parse("Black"); }
                            if (pDisp != null) { pDisp.Text = "0"; pDisp.Foreground = Avalonia.Media.SolidColorBrush.Parse("#ffcc00"); pDisp.FontSize = 16; }

                            Console.ForegroundColor = ConsoleColor.Green;
                            Console.WriteLine("[SISTEMA] PITCH LIVE SBLOCCATO! (Accesso Sessione).");
                            Console.ResetColor();
                        });
                    }
                    else
                    {
                        Console.ForegroundColor = ConsoleColor.Red;
                        Console.WriteLine("[SISTEMA] Benchmark Fallito. Hardware non idoneo. Pitch disabilitato per sicurezza.");
                        Console.ResetColor();
                    }
                }
                else
                {
                    Console.WriteLine("[SISTEMA] Test Benchmark annullato dall'utente.");
                }
            }
            catch (Exception ex) { Console.WriteLine($"[ERRORE] {ex.Message}"); }
        }

        private string GetNextVizPath(string currentPath)
        {
            try
            {
                string? dir = Path.GetDirectoryName(currentPath);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return currentPath;

                var extensions = new[] { ".mp4", ".mkv", ".avi", ".webm", ".mov" };
                var files = Directory.GetFiles(dir)
                                    .Where(f => extensions.Contains(Path.GetExtension(f).ToLower()))
                                    .OrderBy(f => f)
                                    .ToList();

                if (files.Count <= 1) return currentPath;

                int currentIndex = files.FindIndex(f => f.Equals(currentPath, StringComparison.OrdinalIgnoreCase));
                if (currentIndex == -1) return files[0];

                int nextIndex = (currentIndex + 1) % files.Count;
                return files[nextIndex];
            }
            catch
            {
                return currentPath;
            }
        }
    }
}
