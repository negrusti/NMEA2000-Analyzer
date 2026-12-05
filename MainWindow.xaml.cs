using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Media;
using Newtonsoft.Json.Linq;
using static NMEA2000Analyzer.PgnDefinitions;
using Application = System.Windows.Application;
using LiveChartsCore.Defaults;

namespace NMEA2000Analyzer
{
    public partial class MainWindow : Window
    {
        private const long ProgressDialogThresholdBytes = 32L * 1024 * 1024;

        private List<Nmea2000Record>? _Data;
        private List<Nmea2000Record>? _assembledData;
        private ICollectionView? _dataGridView;
        private PacketViewMode _currentPacketView = PacketViewMode.Assembled;
        private readonly DispatcherTimer _filterDebounceTimer;
        private readonly DispatcherTimer _definitionsReloadDebounceTimer;
        private readonly HashSet<string> _distinctDataSeen = new HashSet<string>();
        private HashSet<string> _includePGNs = new HashSet<string>();
        private HashSet<string> _includeAddresses = new HashSet<string>();
        private HashSet<string> _excludePGNs = new HashSet<string>();
        private HashSet<Nmea2000Record>? _visibleRecords;
        private List<Nmea2000Record>? _indexedDataSource;
        private FilterIndexes? _filterIndexes;
        private readonly List<DeviceEmulationWindow> _deviceEmulationWindows = new();
        private FileSystemWatcher? _localDefinitionsWatcher;
        private string _lastLocalDefinitionsSnapshot = string.Empty;
        private bool _definitionsReloadInProgress;
        private bool _pendingDefinitionsReload;
        private bool _distinctFilterEnabled;
        private readonly Dictionary<string, Brush> _highlightBackgroundsByPgn = new(StringComparer.Ordinal);
        private const string HeadingPgn = "127250";
        private const double HeadingJumpThresholdDegrees = 10.0;

        private enum PacketViewMode
        {
            Assembled,
            Unassembled
        }
        
        public MainWindow()
        {
            InitializeComponent();
            _filterDebounceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(200)
            };
            _filterDebounceTimer.Tick += FilterDebounceTimer_Tick;
            _definitionsReloadDebounceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };
            _definitionsReloadDebounceTimer.Tick += DefinitionsReloadDebounceTimer_Tick;
            Loaded += (s, e) => {
                PopulatePresetsMenu();
                PopulateRecentFilesMenu();
            };
            this.Loaded += MainWindow_Loaded;
            Closed += MainWindow_Closed;
            LoadHighlights();
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            if (((App)Application.Current).CanboatRoot == null)
            {
                ((App)Application.Current).CanboatRoot = await LoadPgnDefinitionsAsync();
            }

            _lastLocalDefinitionsSnapshot = GetLocalDefinitionsSnapshot();
            EnsureLocalDefinitionsWatcher();
        }

        private void MainWindow_Closed(object? sender, EventArgs e)
        {
            _sshUiTimer?.Stop();
            if (_sshCapture != null) _ = _sshCapture.StopAsync();
            _filterDebounceTimer.Stop();
            _definitionsReloadDebounceTimer.Stop();

            if (_localDefinitionsWatcher != null)
            {
                _localDefinitionsWatcher.EnableRaisingEvents = false;
                _localDefinitionsWatcher.Dispose();
                _localDefinitionsWatcher = null;
            }

            foreach (var window in _deviceEmulationWindows.ToArray())
            {
                window.RequestApplicationShutdown();
            }

            foreach (Window ownedWindow in OwnedWindows.Cast<Window>().ToArray())
            {
                try
                {
                    ownedWindow.Close();
                }
                catch
                {
                }
            }

            RuntimeCleanup.StopLiveServices();
        }

        // Class to hold parsed data for the DataGrid
        public class Nmea2000Record
        {
            private byte[] _payloadBytes = Array.Empty<byte>();
            private string? _data;
            private string? _asciiData;

            public int LogSequenceNumber { get; set; }
            public string? Timestamp { get; set; }
            public bool TimestampIsRelative { get; set; }
            public string Source { get; set; }
            public string Destination { get; set; }
            public string PGN { get; set; }
            public string Type { get; set; }
            public string Priority { get; set; }
            public string Description { get; set; } = ""; // Placeholder if not provided
            public string Data
            {
                get => _data ??= FormatPayloadBytes(_payloadBytes);
                set
                {
                    _payloadBytes = ParseHexData(value);
                    _data = null;
                    _asciiData = null;
                }
            }
            public byte[] PayloadBytes
            {
                get => _payloadBytes;
                set
                {
                    _payloadBytes = value ?? Array.Empty<byte>();
                    _data = null;
                    _asciiData = null;
                }
            }
            public string? DeviceInfo { get; set; }
            public int? PGNListIndex { get; set; }
            public bool IsRawCanFrame { get; set; }
            public IReadOnlyList<Nmea2000Record>? SourceRecords { get; set; }
            public string DestinationDisplay => Destination == "255" ? "Bcast" : Destination;
            public Brush HighlightBackground { get; set; } = Brushes.Transparent;

            public string AsciiData => _asciiData ??= ConvertBytesToAscii(_payloadBytes);

            private static string FormatPayloadBytes(byte[] payloadBytes)
            {
                return string.Join(" ", payloadBytes.Select(b => $"0x{b:X2}"));
            }

            private static byte[] ParseHexData(string? hexString)
            {
                if (string.IsNullOrWhiteSpace(hexString))
                {
                    return Array.Empty<byte>();
                }

                return hexString
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Select(hex => Convert.ToByte(hex, 16))
                    .ToArray();
            }

            private static string ConvertBytesToAscii(byte[] payloadBytes)
            {
                if (payloadBytes.Length == 0)
                {
                    return string.Empty;
                }

                var asciiChars = new char[payloadBytes.Length];

                for (var i = 0; i < payloadBytes.Length; i++)
                {
                    asciiChars[i] = payloadBytes[i] is >= 32 and <= 126 ? (char)payloadBytes[i] : '.';
                }

                return new string(asciiChars);
            }
        }

        private class FastPacketMessage
        {
            public int TotalBytes { get; set; }
            public Dictionary<int, byte[]> Frames { get; set; } = new Dictionary<int, byte[]>();
            public Dictionary<int, Nmea2000Record> SourceRecordsBySequence { get; set; } = new Dictionary<int, Nmea2000Record>();
            public string? Timestamp { get; set; }
            public bool TimestampIsRelative { get; set; }
            public string Source { get; set; }
            public string Destination { get; set; }
            public string PGN { get; set; }
            public string Priority { get; set; }
        }

        public class Preset
        {
            public string Name { get; set; }
            public string IncludePGNs { get; set; }
            public string ExcludePGNs { get; set; }
        }

        public class Device
        {
            public int Address { get; set; }
            public double? ProductCode { get; set; }            // From Product Information PGN
            public string? ModelID { get; set; }                // From Product Information PGN
            public string? SoftwareVersionCode { get; set; }    // From Product Information PGN
            public string? ModelVersion { get; set; }           // From Product Information PGN
            public string? ModelSerialCode { get; set; }        // From Product Information PGN
            public string? MfgCode { get; set; }                // From Address Claim PGN
            public string? DeviceClass { get; set; }            // From Address Claim PGN
            public string? DeviceFunction { get; set; }         // From Address Claim PGN


        }

        private sealed class FilterIndexes
        {
            public Dictionary<string, List<Nmea2000Record>> ByPgn { get; } = new(StringComparer.Ordinal);
            public Dictionary<string, List<Nmea2000Record>> BySource { get; } = new(StringComparer.Ordinal);
            public Dictionary<string, List<Nmea2000Record>> ByDestination { get; } = new(StringComparer.Ordinal);
        }

        private readonly record struct FastPacketKey(string Source, string Destination, string Pgn, int MessageSequence);

        private void SetWindowTitle(string? name = null, string? formatLabel = null)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                Title = "NMEA2000 Analyzer";
                return;
            }

            Title = string.IsNullOrWhiteSpace(formatLabel)
                ? $"NMEA2000 Analyzer - {name}"
                : $"NMEA2000 Analyzer - {name} ({formatLabel})";
        }

        private static string? GetActiveWindowTitleSuffix()
        {
            var session = ActiveDataSessionService.GetCurrent();
            if (session == null || string.IsNullOrWhiteSpace(session.Name))
            {
                return null;
            }

            return string.IsNullOrWhiteSpace(session.Format)
                ? session.Name
                : $"{session.Name} ({session.Format})";
        }


        public Task LoadFileFromCommandLineAsync(string filePath)
        {
            return LoadFileAsync(filePath);
        }

        public Task LoadFileFromMcpAsync(string filePath)
        {
            return LoadFileAsync(filePath);
        }

        public JsonObject HighlightPacketsFromMcp(IEnumerable<int> sequences, bool assembled)
        {
            var requestedSequences = sequences
                .Distinct()
                .ToList();

            if (requestedSequences.Count == 0)
            {
                return new JsonObject
                {
                    ["assembled"] = assembled,
                    ["requestedCount"] = 0,
                    ["matchedCount"] = 0
                };
            }

            SetPacketView(assembled ? PacketViewMode.Assembled : PacketViewMode.Unassembled);

            var sourceData = GetCurrentSourceData();
            if (sourceData == null || sourceData.Count == 0)
            {
                return new JsonObject
                {
                    ["assembled"] = assembled,
                    ["requestedCount"] = requestedSequences.Count,
                    ["matchedCount"] = 0,
                    ["missingSeqs"] = new JsonArray(requestedSequences.Select(value => JsonValue.Create(value)).ToArray())
                };
            }

            DataGrid.UnselectAll();

            var matchedRecords = sourceData
                .Where(record => requestedSequences.Contains(record.LogSequenceNumber))
                .OrderBy(record => requestedSequences.IndexOf(record.LogSequenceNumber))
                .ToList();

            foreach (var record in matchedRecords)
            {
                DataGrid.SelectedItems.Add(record);
            }

            if (matchedRecords.Count > 0)
            {
                var firstRecord = matchedRecords[0];
                DataGrid.SelectedItem = firstRecord;

                if (DataGrid.Columns.Count > 0)
                {
                    DataGrid.CurrentCell = new DataGridCellInfo(firstRecord, DataGrid.Columns[0]);
                }

                DataGrid.ScrollIntoView(firstRecord);
                DataGrid.Focus();
                Activate();
            }

            var matchedSeqs = matchedRecords
                .Select(record => record.LogSequenceNumber)
                .ToHashSet();

            var missingSeqs = requestedSequences
                .Where(seq => !matchedSeqs.Contains(seq))
                .ToList();

            return new JsonObject
            {
                ["assembled"] = assembled,
                ["requestedCount"] = requestedSequences.Count,
                ["matchedCount"] = matchedRecords.Count,
                ["selectedSeqs"] = new JsonArray(matchedRecords.Select(record => JsonValue.Create(record.LogSequenceNumber)).ToArray()),
                ["missingSeqs"] = new JsonArray(missingSeqs.Select(value => JsonValue.Create(value)).ToArray())
            };
        }

        public List<Nmea2000Record> GetSelectedPacketsForMcp()
        {
            return DataGrid.SelectedItems
                .OfType<Nmea2000Record>()
                .ToList();
        }

        public Nmea2000Record? GetCurrentPacketForMcp()
        {
            return DataGrid.SelectedItem as Nmea2000Record;
        }

        public JsonObject SetPgnFiltersFromMcp(IEnumerable<string> includePgns, IEnumerable<string> excludePgns)
        {
            IncludePGNTextBox.Text = string.Join(", ",
                includePgns
                    .Where(pgn => !string.IsNullOrWhiteSpace(pgn))
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(pgn => pgn, StringComparer.Ordinal));

            ExcludePGNTextBox.Text = string.Join(", ",
                excludePgns
                    .Where(pgn => !string.IsNullOrWhiteSpace(pgn))
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(pgn => pgn, StringComparer.Ordinal));

            RefreshFilterView();

            return new JsonObject
            {
                ["includePgns"] = IncludePGNTextBox.Text,
                ["excludePgns"] = ExcludePGNTextBox.Text
            };
        }

        public JsonObject ClearFiltersFromMcp()
        {
            IncludePGNTextBox.Text = string.Empty;
            ExcludePGNTextBox.Text = string.Empty;
            IncludeAddressTextBox.Text = string.Empty;
            DistinctFilterCheckBox.IsChecked = false;
            RefreshFilterView();

            return new JsonObject
            {
                ["cleared"] = true
            };
        }

        public JsonObject ShowAlarmsWindowFromMcp()
        {
            if (_assembledData == null || !_assembledData.Any())
            {
                throw new InvalidOperationException("No assembled alarm data available.");
            }

            var entries = BuildAlarmHistory(_assembledData);
            if (entries.Count > 0)
            {
                OpenAlarmsWindow(entries);
            }

            return new JsonObject
            {
                ["opened"] = entries.Count > 0,
                ["entryCount"] = entries.Count
            };
        }

        public JsonObject GetFilterStateForMcp()
        {
            return new JsonObject
            {
                ["includePgns"] = new JsonArray(ParseList(IncludePGNTextBox.Text).OrderBy(value => value, StringComparer.Ordinal).Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
                ["excludePgns"] = new JsonArray(ParseList(ExcludePGNTextBox.Text).OrderBy(value => value, StringComparer.Ordinal).Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
                ["includeAddresses"] = new JsonArray(ParseList(IncludeAddressTextBox.Text).OrderBy(value => value, StringComparer.Ordinal).Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
                ["distinctDataOnly"] = DistinctFilterCheckBox.IsChecked == true,
                ["view"] = _currentPacketView == PacketViewMode.Assembled ? "assembled" : "unassembled"
            };
        }

        private async Task LoadFileAsync(string filePath)
        {
            if (_sshCapture != null) await StopSshCaptureAsync();
            ClearData();
            LoadingProgressWindow? progressWindow = null;

            try
            {
                var progress = CreateLoadProgress(filePath, out progressWindow);
                var result = await CaptureLoadService.LoadAsync(filePath, progress);
                _Data = result.RawRecords;
                _assembledData = result.AssembledRecords;
                ApplyHighlights(_Data);
                ApplyHighlights(_assembledData);
                SetWindowTitle(
                    Path.GetFileName(filePath),
                    Enum.GetName(typeof(FileFormats.FileFormat), result.Format));

                ActiveDataSessionService.SetCurrent(
                    Path.GetFileName(filePath),
                    result.Format.ToString(),
                    _Data,
                    _assembledData,
                    result.FirstTimestamp,
                    result.LastTimestamp,
                    filePath,
                    result.ImportIssues);

                ImportIssuesText.Text = result.ImportIssues.Count == 0 ? "" : $"{result.ImportIssues.Count:N0} capture import issues. Hover for details.";
                ImportIssuesText.ToolTip = string.Join(Environment.NewLine, result.ImportIssues.Select(issue => $"Offset {issue.FileOffset}: {issue.Message}"));
                ImportIssuesText.Visibility = result.ImportIssues.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

                UpdateTimestampRange(result.FirstTimestamp, result.LastTimestamp);
                RefreshGridView();

                RecentFilesManager.RegisterFileOpen(filePath);
                PopulateRecentFilesMenu();
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Error",
                                MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                progressWindow?.Close();
            }
        }

        private IProgress<FileLoadProgress>? CreateLoadProgress(string filePath, out LoadingProgressWindow? progressWindow)
        {
            progressWindow = null;

            if (!ShouldShowLoadProgress(filePath))
            {
                return null;
            }

            progressWindow = new LoadingProgressWindow
            {
                Owner = this
            };

            progressWindow.UpdateProgress(
                Path.GetFileName(filePath),
                new FileLoadProgress
                {
                    Stage = "Preparing",
                    Message = "Starting load...",
                    Percent = 0
                });
            progressWindow.Show();

            var window = progressWindow;
            return new Progress<FileLoadProgress>(progress =>
                window.UpdateProgress(Path.GetFileName(filePath), progress));
        }

        private static bool ShouldShowLoadProgress(string filePath)
        {
            try
            {
                return new FileInfo(filePath).Length >= ProgressDialogThresholdBytes;
            }
            catch
            {
                return false;
            }
        }


        private async void OpenMenuItem_ClickAsync(object sender, RoutedEventArgs e)
        {
            var openFileDialog = new OpenFileDialog
            {
                Filter = "NMEA logs (*.csv, *.log, *.txt, *.dump, *.trc, *.ebl)|*.csv;*.log;*.txt;*.dump;*.trc;*.ebl|All Files (*.*)|*.*",
                Title = "Open File"
            };

            if (openFileDialog.ShowDialog() == true)
            {
                string filePath = openFileDialog.FileName;
                await LoadFileAsync(filePath);
            }
        }

        private void SaveAsCandumpMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (_Data == null || _Data.Count == 0)
            {
                MessageBox.Show("No unassembled data available to export.", "Save", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            SaveRecordsAsCandump(_Data, "Save");
        }

        private void SaveSelectedAsCandumpMenuItem_Click(object sender, RoutedEventArgs e)
        {
            var selectedRecords = DataGrid.SelectedItems
                .OfType<Nmea2000Record>()
                .SelectMany(GetRecordsForCandumpExport)
                .Distinct()
                .OrderBy(record => record.LogSequenceNumber)
                .ToList();

            if (selectedRecords.Count == 0)
            {
                MessageBox.Show("No selected rows available to export.", "Save Selected", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            SaveRecordsAsCandump(selectedRecords, "Save Selected");
        }

        private void SaveRecordsAsCandump(IReadOnlyList<Nmea2000Record> records, string dialogTitle)
        {
            if (records.Count == 0)
            {
                return;
            }

            var saveFileDialog = new SaveFileDialog
            {
                Filter = "candump files (*.log)|*.log|Text files (*.txt)|*.txt|All files (*.*)|*.*",
                DefaultExt = ".log",
                FileName = "export.log",
                Title = dialogTitle
            };

            if (saveFileDialog.ShowDialog() != true)
            {
                return;
            }

            try
            {
                using var writer = new StreamWriter(saveFileDialog.FileName);

                for (var exportIndex = 0; exportIndex < records.Count; exportIndex++)
                {
                    var record = records[exportIndex];
                    var data = ParseRecordData(record);
                    if (data.Length == 0)
                    {
                        continue;
                    }

                    var timestamp = GetCandumpTimestamp(record, exportIndex);
                    var canId = BuildCanId(record);
                    writer.WriteLine(FormatCandumpLine(timestamp, canId, data));
                }

                SetWindowTitle(Path.GetFileName(saveFileDialog.FileName), "CanDump");
                RecentFilesManager.RegisterFileOpen(saveFileDialog.FileName);
                PopulateRecentFilesMenu();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to save candump file: {ex.Message}", dialogTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private IEnumerable<Nmea2000Record> GetRecordsForCandumpExport(Nmea2000Record record)
        {
            if (_currentPacketView == PacketViewMode.Assembled &&
                record.SourceRecords is { Count: > 0 } sourceRecords)
            {
                return sourceRecords;
            }

            return new[] { record };
        }

        internal async Task<JsonObject> ReloadDefinitionsFromMcpAsync()
        {
            return await ReloadDefinitionsAsync();
        }

        private async Task<JsonObject> ReloadDefinitionsAsync()
        {
            ((App)Application.Current).CanboatRoot = await LoadPgnDefinitionsAsync();
            EnrichUnassembledRecords(_Data);

            if (_Data != null)
            {
                ApplyHighlights(_Data);
                _assembledData = _sshCapture != null ? RebuildSshAssembly() : AssembleFrames(_Data);
                ApplyHighlights(_assembledData);
                GenerateDeviceInfo(_assembledData);
                UpdateSrcDevices(_Data);
                UpdateSrcDevices(_assembledData);
            }
            else
            {
                RefreshAssembledRecordDefinitions(_assembledData);
            }

            _indexedDataSource = null;
            _filterIndexes = null;
            RefreshActiveDataSessionAfterDefinitionReload();
            RefreshGridView();
            RefreshSelectedRecordDecode();

            return new JsonObject
            {
                ["ok"] = true,
                ["rawCount"] = _Data?.Count ?? 0,
                ["assembledCount"] = _assembledData?.Count ?? 0
            };
        }

        private void RefreshActiveDataSessionAfterDefinitionReload()
        {
            if (_sshCapture != null)
            {
                SetSshLiveSource();
                return;
            }
            var session = ActiveDataSessionService.GetCurrent();
            if (session == null)
            {
                return;
            }

            ActiveDataSessionService.SetCurrent(
                session.Name,
                session.Format,
                _Data ?? session.RawRecords,
                _assembledData ?? session.AssembledRecords,
                session.FirstTimestamp,
                session.LastTimestamp,
                session.SourcePath,
                session.ImportIssues);
        }

        private void EnsureLocalDefinitionsWatcher()
        {
            if (_localDefinitionsWatcher != null)
            {
                return;
            }

            var localDefinitionsPath = GetLocalDefinitionsPath();
            var directory = Path.GetDirectoryName(localDefinitionsPath);
            var fileName = Path.GetFileName(localDefinitionsPath);
            if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(fileName))
            {
                return;
            }

            _localDefinitionsWatcher = new FileSystemWatcher(directory, fileName)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true
            };

            _localDefinitionsWatcher.Changed += LocalDefinitionsWatcher_Changed;
            _localDefinitionsWatcher.Created += LocalDefinitionsWatcher_Changed;
            _localDefinitionsWatcher.Deleted += LocalDefinitionsWatcher_Changed;
            _localDefinitionsWatcher.Renamed += LocalDefinitionsWatcher_Renamed;
        }

        private void LocalDefinitionsWatcher_Changed(object sender, FileSystemEventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                _definitionsReloadDebounceTimer.Stop();
                _definitionsReloadDebounceTimer.Start();
            });
        }

        private void LocalDefinitionsWatcher_Renamed(object sender, RenamedEventArgs e)
        {
            LocalDefinitionsWatcher_Changed(sender, e);
        }

        private async void DefinitionsReloadDebounceTimer_Tick(object? sender, EventArgs e)
        {
            _definitionsReloadDebounceTimer.Stop();

            var snapshot = GetLocalDefinitionsSnapshot();
            if (string.Equals(snapshot, _lastLocalDefinitionsSnapshot, StringComparison.Ordinal))
            {
                return;
            }

            if (_definitionsReloadInProgress)
            {
                _pendingDefinitionsReload = true;
                return;
            }

            _definitionsReloadInProgress = true;
            try
            {
                await ReloadDefinitionsAsync();
                _lastLocalDefinitionsSnapshot = snapshot;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to reload PGN definitions after local.json changed: {ex.Message}", "Reload Definitions", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                _definitionsReloadInProgress = false;
            }

            if (_pendingDefinitionsReload)
            {
                _pendingDefinitionsReload = false;
                _definitionsReloadDebounceTimer.Start();
            }
        }

        private static string GetLocalDefinitionsSnapshot()
        {
            var path = GetLocalDefinitionsPath();
            if (!File.Exists(path))
            {
                return "missing";
            }

            var fileInfo = new FileInfo(path);
            return $"{fileInfo.Length}:{fileInfo.LastWriteTimeUtc.Ticks}";
        }

        private static string GetLocalDefinitionsPath()
        {
#if DEBUG
            return Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\..\..\local.json"));
#else
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "local.json");
#endif
        }

        private void PopulateRecentFilesMenu()
        {
            var recentFiles = RecentFilesManager.Load();

            // Find the index of the anchor separator
            int sepIndex = FileMenu.Items.IndexOf(RecentFilesSeparator);
            if (sepIndex < 0)
                return; // nothing to do if separator not found

            // Remove any items AFTER the separator (previous recent items)
            for (int i = FileMenu.Items.Count - 1; i > sepIndex; i--)
            {
                FileMenu.Items.RemoveAt(i);
            }

            if (recentFiles.Count == 0)
            {
                // No recent files → hide the separator
                RecentFilesSeparator.Visibility = Visibility.Collapsed;
                return;
            }

            // We have recent files → ensure separator is visible
            RecentFilesSeparator.Visibility = Visibility.Visible;

            foreach (var entry in recentFiles)
            {
                var mi = new MenuItem
                {
                    Header = System.IO.Path.GetFileName(entry.FilePath),
                    Tag = entry.FilePath,
                    ToolTip = entry.FilePath
                };
                mi.Click += RecentFileMenuItem_Click;
                FileMenu.Items.Add(mi);
            }
        }

        private async void RecentFileMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem mi && mi.Tag is string path)
            {
                await LoadFileAsync(path);
            }
        }

        private async void RecordMenuItem_ClickAsync(object sender, RoutedEventArgs e)
        {
            if (_sshCapture != null) await StopSshCaptureAsync();
            if (PCAN.StartCapture())
            {
                ClearData();
                SetWindowTitle("PCAN Capture", "PCAN");

                var captureWindow = new CaptureProgressWindow
                {
                    Owner = this
                };
                captureWindow.ShowDialog();

                PCAN.StopCapture();
                
                _Data = PCAN.LoadCapture();
                var (firstTimestamp, lastTimestamp) = CaptureLoadService.GetTimestampBounds(_Data);
                UpdateTimestampRange(firstTimestamp, lastTimestamp);
                EnrichUnassembledRecords(_Data);
                ApplyHighlights(_Data);

                _assembledData = AssembleFrames(_Data);
                ApplyHighlights(_assembledData);

                GenerateDeviceInfo(_assembledData);
                UpdateSrcDevices(_Data);
                UpdateSrcDevices(_assembledData);
                ActiveDataSessionService.SetCurrent(
                    "PCAN Capture",
                    "PCAN",
                    _Data,
                    _assembledData,
                    firstTimestamp,
                    lastTimestamp);
                RefreshGridView();

            }
            else 
            {
                System.Windows.MessageBox.Show(
                                "PCAN dongle not plugged in or driver not installed",
                                "Error:",
                                MessageBoxButton.OK,
                                MessageBoxImage.Error
                                );
            }

        }

        private async void ActisenseCaptureMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (_sshCapture != null) await StopSshCaptureAsync();
            var detectedPort = ActisenseSerialCapture.AutoDetectPort();
            if (string.IsNullOrWhiteSpace(detectedPort))
            {
                MessageBox.Show(
                    this,
                    "No Actisense COM port was detected.",
                    "Actisense Capture",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            if (!ActisenseSerialCapture.StartCapture(detectedPort))
            {
                MessageBox.Show(
                    this,
                    $"Failed to start Actisense capture on {detectedPort}.",
                    "Actisense Capture",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            ClearData();
            SetWindowTitle("Actisense Capture", $"Actisense {detectedPort}");

            var captureWindow = new CaptureProgressWindow(
                () => ActisenseSerialCapture.GetCapturedCount(),
                $"Detected COM port: {detectedPort}",
                canRequestDeviceInfo: false)
            {
                Owner = this,
                Title = "Actisense Capture"
            };
            captureWindow.ShowDialog();

            ActisenseSerialCapture.StopCapture();

            _Data = ActisenseSerialCapture.LoadCapture();
            var (firstTimestamp, lastTimestamp) = CaptureLoadService.GetTimestampBounds(_Data);
            UpdateTimestampRange(firstTimestamp, lastTimestamp);
            EnrichUnassembledRecords(_Data);
            ApplyHighlights(_Data);

            _assembledData = AssembleFrames(_Data);
            ApplyHighlights(_assembledData);

            GenerateDeviceInfo(_assembledData);
            UpdateSrcDevices(_Data);
            UpdateSrcDevices(_assembledData);
            ActiveDataSessionService.SetCurrent(
                "Actisense Capture",
                $"Actisense {detectedPort}",
                _Data,
                _assembledData,
                firstTimestamp,
                lastTimestamp);
            RefreshGridView();
        }

        private async void ActisenseDllCaptureMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (_sshCapture != null) await StopSshCaptureAsync();
            if (!ActisenseDllCapture.IsAvailable())
            {
                MessageBox.Show(
                    this,
                    $"Actisense DLL was not found at:{Environment.NewLine}{ActisenseDllCapture.DefaultDllPath}",
                    "Actisense Capture",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            if (!ActisenseDllCapture.StartCapture(out var sourceLabel, out var errorMessage))
            {
                MessageBox.Show(
                    this,
                    errorMessage,
                    "Actisense Capture",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            ClearData();
            SetWindowTitle("Actisense Capture", "Actisense DLL");

            var captureWindow = new CaptureProgressWindow(
                () => ActisenseDllCapture.GetCapturedCount(),
                sourceLabel,
                canRequestDeviceInfo: false)
            {
                Owner = this,
                Title = "Actisense Capture"
            };
            captureWindow.ShowDialog();

            ActisenseDllCapture.StopCapture();

            _Data = ActisenseDllCapture.LoadCapture();
            var (firstTimestamp, lastTimestamp) = CaptureLoadService.GetTimestampBounds(_Data);
            UpdateTimestampRange(firstTimestamp, lastTimestamp);
            EnrichUnassembledRecords(_Data);
            ApplyHighlights(_Data);

            _assembledData = AssembleFrames(_Data);
            ApplyHighlights(_assembledData);

            GenerateDeviceInfo(_assembledData);
            UpdateSrcDevices(_Data);
            UpdateSrcDevices(_assembledData);
            ActiveDataSessionService.SetCurrent(
                "Actisense Capture",
                "Actisense DLL",
                _Data,
                _assembledData,
                firstTimestamp,
                lastTimestamp);
            RefreshGridView();
        }

        private async void MastervoltCaptureMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (_sshCapture != null) await StopSshCaptureAsync();
            var detectedDevicePath = MastervoltHidCapture.AutoDetectDevicePath();
            if (string.IsNullOrWhiteSpace(detectedDevicePath))
            {
                MessageBox.Show(
                    this,
                    "No Mastervolt HID gateway was detected.",
                    "Mastervolt Capture",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            if (!MastervoltHidCapture.StartCapture(detectedDevicePath))
            {
                MessageBox.Show(
                    this,
                    "Failed to start Mastervolt HID capture.",
                    "Mastervolt Capture",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            ClearData();
            SetWindowTitle("Mastervolt Capture", "Mastervolt HID");

            var captureWindow = new CaptureProgressWindow(
                () => MastervoltHidCapture.GetCapturedCount(),
                "Detected Mastervolt HID gateway",
                canRequestDeviceInfo: true,
                requestDeviceInfo: MastervoltHidCapture.RequestProductInformationBroadcast,
                requestDeviceInfoTitle: "Mastervolt Capture")
            {
                Owner = this,
                Title = "Mastervolt Capture"
            };
            captureWindow.ShowDialog();

            MastervoltHidCapture.StopCapture();

            _Data = MastervoltHidCapture.LoadCapture();
            var (firstTimestamp, lastTimestamp) = CaptureLoadService.GetTimestampBounds(_Data);
            UpdateTimestampRange(firstTimestamp, lastTimestamp);
            EnrichUnassembledRecords(_Data);
            ApplyHighlights(_Data);

            _assembledData = AssembleFrames(_Data);
            ApplyHighlights(_assembledData);

            GenerateDeviceInfo(_assembledData);
            UpdateSrcDevices(_Data);
            UpdateSrcDevices(_assembledData);
            ActiveDataSessionService.SetCurrent(
                "Mastervolt Capture",
                "Mastervolt HID",
                _Data,
                _assembledData,
                firstTimestamp,
                lastTimestamp);
            RefreshGridView();
        }

        private void FilterTextBoxes_TextChanged(object sender, TextChangedEventArgs e)
        {
            ScheduleFilterRefresh();
        }

        private void FilterDebounceTimer_Tick(object? sender, EventArgs e)
        {
            _filterDebounceTimer.Stop();
            RefreshFilterView();
        }

        private void ScheduleFilterRefresh()
        {
            _filterDebounceTimer.Stop();
            _filterDebounceTimer.Start();
        }

        private void RefreshFilterView()
        {
            if (_sshCapture != null)
            {
                RefreshSshFilterView();
                return;
            }
            var sourceData = GetActiveBaseData();
            if (sourceData == null)
            {
                UpdateRowCountText();
                return;
            }

            if (!ReferenceEquals(DataGrid.ItemsSource, sourceData))
            {
                DataGrid.ItemsSource = sourceData;
                _dataGridView = CollectionViewSource.GetDefaultView(sourceData);
                if (_dataGridView != null)
                {
                    _dataGridView.Filter = FilterRecord;
                }
            }

            if (_dataGridView == null)
            {
                return;
            }

            _includePGNs = ParseList(IncludePGNTextBox.Text);
            _includeAddresses = ParseList(IncludeAddressTextBox.Text);
            _excludePGNs = ParseList(ExcludePGNTextBox.Text);
            _distinctFilterEnabled = DistinctFilterCheckBox.IsChecked == true;
            EnsureFilterIndexes(sourceData);
            _visibleRecords = BuildVisibleRecordSet(sourceData);
            _distinctDataSeen.Clear();
            _dataGridView.Refresh();
            UpdateRowCountText();
        }

        private bool FilterRecord(object obj)
        {
            if (obj is not Nmea2000Record record)
            {
                return false;
            }

            if (_visibleRecords != null && !_visibleRecords.Contains(record))
            {
                return false;
            }

            if (_distinctFilterEnabled)
            {
                return _distinctDataSeen.Add(record.Data);
            }

            return true;
        }

        private HashSet<string> ParseList(string input)
        {
            // Split comma-separated PGNs and normalize (trim whitespace)
            return input.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(pgn => pgn.Trim())
                        .ToHashSet();
        }

        private void EnsureFilterIndexes(List<Nmea2000Record> sourceData)
        {
            if (ReferenceEquals(_indexedDataSource, sourceData) && _filterIndexes != null)
            {
                return;
            }

            _filterIndexes = BuildFilterIndexes(sourceData);
            _indexedDataSource = sourceData;
        }

        private static FilterIndexes BuildFilterIndexes(List<Nmea2000Record> records)
        {
            var indexes = new FilterIndexes();

            foreach (var record in records)
            {
                AddIndexedRecord(indexes.ByPgn, record.PGN, record);
                AddIndexedRecord(indexes.BySource, record.Source, record);
                AddIndexedRecord(indexes.ByDestination, record.Destination, record);
            }

            return indexes;
        }

        private static void AddIndexedRecord(
            Dictionary<string, List<Nmea2000Record>> index,
            string key,
            Nmea2000Record record)
        {
            if (!index.TryGetValue(key, out var records))
            {
                records = new List<Nmea2000Record>();
                index[key] = records;
            }

            records.Add(record);
        }

        private HashSet<Nmea2000Record>? BuildVisibleRecordSet(List<Nmea2000Record> sourceData)
        {
            if (_filterIndexes == null)
            {
                return null;
            }

            HashSet<Nmea2000Record>? visibleRecords = null;

            if (_includePGNs.Count > 0)
            {
                visibleRecords = UnionMatches(_filterIndexes.ByPgn, _includePGNs);
            }

            if (_includeAddresses.Count > 0)
            {
                var addressMatches = UnionMatches(_filterIndexes.BySource, _includeAddresses);
                UnionInto(addressMatches, _filterIndexes.ByDestination, _includeAddresses);
                visibleRecords = visibleRecords == null
                    ? addressMatches
                    : IntersectMatches(visibleRecords, addressMatches);
            }

            if (_excludePGNs.Count > 0)
            {
                if (visibleRecords == null)
                {
                    visibleRecords = new HashSet<Nmea2000Record>(sourceData);
                }

                RemoveMatches(visibleRecords, _filterIndexes.ByPgn, _excludePGNs);
            }

            return visibleRecords;
        }

        private static HashSet<Nmea2000Record> UnionMatches(
            Dictionary<string, List<Nmea2000Record>> index,
            HashSet<string> keys)
        {
            var matches = new HashSet<Nmea2000Record>();
            UnionInto(matches, index, keys);
            return matches;
        }

        private static void UnionInto(
            HashSet<Nmea2000Record> target,
            Dictionary<string, List<Nmea2000Record>> index,
            HashSet<string> keys)
        {
            foreach (var key in keys)
            {
                if (!index.TryGetValue(key, out var records))
                {
                    continue;
                }

                foreach (var record in records)
                {
                    target.Add(record);
                }
            }
        }

        private static HashSet<Nmea2000Record> IntersectMatches(
            HashSet<Nmea2000Record> left,
            HashSet<Nmea2000Record> right)
        {
            left.IntersectWith(right);
            return left;
        }

        private static void RemoveMatches(
            HashSet<Nmea2000Record> target,
            Dictionary<string, List<Nmea2000Record>> index,
            HashSet<string> keys)
        {
            foreach (var key in keys)
            {
                if (!index.TryGetValue(key, out var records))
                {
                    continue;
                }

                foreach (var record in records)
                {
                    target.Remove(record);
                }
            }
        }

        internal static void RefreshAssembledRecordDefinitions(List<Nmea2000Record>? records)
        {
            if (records == null)
            {
                return;
            }

            foreach (var record in records)
            {
                RefreshRecordDefinition(record);
            }
        }

        private static void RefreshRecordDefinition(Nmea2000Record record)
        {
            record.PGNListIndex = null;

            if (!int.TryParse(record.PGN, out var pgn) ||
                !Globals.UniquePGNs.TryGetValue(pgn, out var pgnDefinition))
            {
                record.Description = "Unknown PGN";
                record.Type = "Unknown";
                return;
            }

            record.Type = pgnDefinition.Type;

            var defIndex = MatchDataAgainstLookup(record.PayloadBytes, pgn);
            if (defIndex != null)
            {
                // Same precedence as DecodeRecord: an embedded Seatalk1 datagram is named by
                // the Seatalk1 decoder unless the matched definition is marked to win over it.
                // Otherwise commands without their own definition (e.g. 0x9C) took the generic
                // 0x1EF00 fallback's description while the decode showed the Seatalk1 command.
                var definition = ((App)Application.Current).CanboatRoot.PGNs[defIndex.Value];
                record.Description = (pgn != 126720 || definition.PreferOverSeatalk1Decoder
                        ? null
                        : Seatalk1Parser.TryGetEmbeddedSeatalk1Description(record.PayloadBytes))
                    ?? definition.Description;
                record.PGNListIndex = defIndex;
            }
            else if (Globals.PGNListLookup.Contains(pgn))
            {
                record.Description = Seatalk1Parser.TryGetEmbeddedSeatalk1Description(record.PayloadBytes) ?? "No pattern match";
            }
            else
            {
                record.Description = pgnDefinition.Description;
            }
        }
        
        internal static List<Nmea2000Record> AssembleFrames(List<Nmea2000Record> records)
        {
            var assembler = new IncrementalFrameAssembler();
            return assembler.Append(records);
        }

        internal sealed class IncrementalFrameAssembler
        {
            private readonly Dictionary<FastPacketKey, FastPacketMessage> _activeMessages = new();
            private readonly bool _separateRows;
            private int _nextRow;

            public IncrementalFrameAssembler(bool separateRows = false) => _separateRows = separateRows;

            public List<Nmea2000Record> Append(IEnumerable<Nmea2000Record> records)
            {
                var assembledRecords = new List<Nmea2000Record>();
                foreach (var raw in records)
                {
                    int pgn = Convert.ToInt32(raw.PGN);
                    Nmea2000Record? record;
                    if (Globals.UniquePGNs.TryGetValue(pgn, out var definition) && definition.Type == "Fast")
                    {
                        var key = new FastPacketKey(raw.Source, raw.Destination, raw.PGN,
                            raw.PayloadBytes.Length == 0 ? 0 : raw.PayloadBytes[0] >> 5);
                        record = ProcessFastPacketFrame(key, raw, _activeMessages);
                    }
                    else
                    {
                        // Live raw rows keep their own stable sequence numbers.
                        record = _separateRows ? new Nmea2000Record
                        {
                            Timestamp = raw.Timestamp, TimestampIsRelative = raw.TimestampIsRelative, Source = raw.Source, Destination = raw.Destination,
                            PGN = raw.PGN, Priority = raw.Priority, PayloadBytes = raw.PayloadBytes,
                            IsRawCanFrame = raw.IsRawCanFrame, SourceRecords = new[] { raw }
                        } : raw;
                    }
                    if (record == null) continue;
                    record.LogSequenceNumber = _nextRow++;
                    RefreshRecordDefinition(record);
                    assembledRecords.Add(record);
                }
                return assembledRecords;
            }
        }


        private static Nmea2000Record? ProcessFastPacketFrame(
            FastPacketKey messageKey,
            Nmea2000Record frame,
            Dictionary<FastPacketKey, FastPacketMessage> activeMessages)
        {
            var frameData = frame.PayloadBytes;
            if (frameData.Length == 0 || frameData.Length > 8)
            {
                return null;
            }

            int frameIndex = frameData[0] & 0x1F;
            if (frameIndex == 0)
            {
                // A sequence number wraps after eight messages. Always replace its old,
                // possibly incomplete state when a new start frame arrives.
                activeMessages.Remove(messageKey);
                if (frameData.Length < 2 || frameData[1] == 0 || frameData[1] > 223)
                    return null;
                activeMessages[messageKey] = new FastPacketMessage
                {
                    TotalBytes = frameData[1],
                    Source = frame.Source,
                    Destination = frame.Destination,
                    PGN = frame.PGN,
                    Priority = frame.Priority,
                    Timestamp = frame.Timestamp,
                    TimestampIsRelative = frame.TimestampIsRelative
                };
            }

            if (!activeMessages.TryGetValue(messageKey, out var message))
                return null;

            int payloadOffset = frameIndex == 0 ? 0 : 6 + (frameIndex - 1) * 7;
            int headerLength = frameIndex == 0 ? 2 : 1;
            int requiredBytes = Math.Min(frameIndex == 0 ? 6 : 7, message.TotalBytes - payloadOffset);
            if (requiredBytes <= 0 || frameData.Length - headerLength < requiredBytes)
            {
                activeMessages.Remove(messageKey);
                return null;
            }

            var framePayload = frameData.AsSpan(headerLength, requiredBytes).ToArray();
            if (message.Frames.TryGetValue(frameIndex, out var previous))
            {
                // Identical retransmissions are harmless; conflicting fragments cannot
                // establish a unique payload and must not silently select either value.
                if (!previous.AsSpan().SequenceEqual(framePayload))
                    activeMessages.Remove(messageKey);
                return null;
            }

            message.Frames[frameIndex] = framePayload;
            message.SourceRecordsBySequence[frameIndex] = frame;
            int lastIndex = message.TotalBytes <= 6 ? 0 : (message.TotalBytes - 6 + 6) / 7;

            // Every index has an exact wire position. Byte totals alone can appear
            // complete even when an intermediate fragment is missing.
            if (message.Frames.Count == lastIndex + 1)
            {
                var fullMessage = message.Frames.OrderBy(f => f.Key)
                    .SelectMany(f => f.Value).ToArray();
                activeMessages.Remove(messageKey);
                return new Nmea2000Record
                {
                    Source = message.Source,
                    Destination = message.Destination,
                    PGN = message.PGN,
                    Priority = message.Priority,
                    PayloadBytes = fullMessage,
                    SourceRecords = message.SourceRecordsBySequence
                        .OrderBy(item => item.Key)
                        .Select(item => item.Value)
                        .ToList(),
                    Type = "Fast",
                    Timestamp = message.Timestamp,
                    TimestampIsRelative = message.TimestampIsRelative
                };
            }
            return null;
        }

        private void PgnStatisticsMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (_assembledData == null || !_assembledData.Any())
            {
                MessageBox.Show("No PGN data available to display statistics.", "PGN Statistics", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // Group PGNs by their count and include descriptions
              var pgnCounts = _assembledData
                  .GroupBy(record => record.PGN)
                  .Select(group =>
                  {
                      var firstRecord = group.First();
                      return new PgnStatisticsEntry
                      {
                          PGN = group.Key,
                          Count = group.Count(),
                          Description = firstRecord.Description ?? "Unknown",
                          SourceAddresses = string.Join(", ",
                              group.Select(record => record.Source)
                                   .Where(source => !string.IsNullOrWhiteSpace(source))
                                   .Distinct(StringComparer.Ordinal)
                                   .OrderBy(source => int.TryParse(source, out var address) ? address : int.MaxValue)
                                   .ThenBy(source => source, StringComparer.Ordinal))
                       };
                   })
                .OrderByDescending(entry => entry.Count)
                .ToList();

            // Open the statistics window
            var statsWindow = new PgnStatistics(pgnCounts, ShowPgnGraph, GetActiveWindowTitleSuffix())
            {
                Owner = this
            };
            statsWindow.Show();
        }

        public void IncludePgns(IEnumerable<string> pgns)
        {
            var mergedPgns = ParseList(IncludePGNTextBox.Text);
            mergedPgns.UnionWith(pgns.Where(pgn => !string.IsNullOrWhiteSpace(pgn)));

            IncludePGNTextBox.Text = string.Join(", ", mergedPgns.OrderBy(pgn => pgn, StringComparer.Ordinal));
            RefreshFilterView();
        }

        public void ExcludePgns(IEnumerable<string> pgns)
        {
            var mergedPgns = ParseList(ExcludePGNTextBox.Text);
            mergedPgns.UnionWith(pgns.Where(pgn => !string.IsNullOrWhiteSpace(pgn)));

            ExcludePGNTextBox.Text = string.Join(", ", mergedPgns.OrderBy(pgn => pgn, StringComparer.Ordinal));
            RefreshFilterView();
        }

        public void IncludeAddresses(IEnumerable<string> addresses)
        {
            var mergedAddresses = ParseList(IncludeAddressTextBox.Text);
            mergedAddresses.UnionWith(addresses.Where(address => !string.IsNullOrWhiteSpace(address)));

            IncludeAddressTextBox.Text = string.Join(", ", mergedAddresses.OrderBy(address => address, StringComparer.Ordinal));
            RefreshFilterView();
        }

        private void DevicesMenuItem_Click(object sender, RoutedEventArgs e)
        {
            var observedAddresses = (_Data ?? Enumerable.Empty<Nmea2000Record>())
                .Concat(_assembledData ?? Enumerable.Empty<Nmea2000Record>())
                .Select(record => record.Source)
                .Where(source => int.TryParse(source, out _))
                .Select(source => int.Parse(source, CultureInfo.InvariantCulture))
                .Distinct()
                .OrderBy(address => address)
                .ToList();

            if ((Globals.Devices == null || !Globals.Devices.Any()) && observedAddresses.Count == 0)
            {
                MessageBox.Show("No device data available.", "Device Statistics", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var unassembledCounts = (_Data ?? Enumerable.Empty<Nmea2000Record>())
                .GroupBy(record => record.Source)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

            var assembledCounts = (_assembledData ?? Enumerable.Empty<Nmea2000Record>())
                .GroupBy(record => record.Source)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

            var throughputBySource = (_assembledData ?? Enumerable.Empty<Nmea2000Record>())
                .GroupBy(record => record.Source)
                .ToDictionary(group => group.Key, CalculateThroughput, StringComparer.Ordinal);

            var addresses = observedAddresses
                .Concat(Globals.Devices?.Keys.Select(key => (int)key) ?? Enumerable.Empty<int>())
                .Distinct()
                .OrderBy(address => address);

            var statistics = addresses
                .Select(address =>
                {
                    var sourceKey = address.ToString(CultureInfo.InvariantCulture);
                    throughputBySource.TryGetValue(sourceKey, out var throughput);
                    Globals.Devices.TryGetValue((byte)address, out var deviceInfo);
                    return new DeviceStatisticsEntry
                    {
                        Address = deviceInfo?.Address ?? address,
                        ProductCode = deviceInfo?.ProductCode,
                        ModelID = deviceInfo?.ModelID,
                        SoftwareVersionCode = deviceInfo?.SoftwareVersionCode,
                        ModelVersion = deviceInfo?.ModelVersion,
                        ModelSerialCode = deviceInfo?.ModelSerialCode,
                        MfgCode = deviceInfo?.MfgCode,
                        DeviceClass = deviceInfo?.DeviceClass,
                        DeviceFunction = deviceInfo?.DeviceFunction,
                        UnassembledCount = unassembledCounts.GetValueOrDefault(sourceKey),
                        AssembledCount = assembledCounts.GetValueOrDefault(sourceKey),
                        AvgBpsValue = throughput.AverageBytesPerSecond ?? 0,
                        PeakBpsValue = throughput.PeakBytesPerSecond ?? 0,
                        AvgBps = FormatBps(throughput.AverageBytesPerSecond),
                        PeakBps = FormatBps(throughput.PeakBytesPerSecond)
                    };
                })
                .ToList();

              // Open the statistics window
                var devicesWindow = new Devices(statistics, IncludeDeviceInFilter, ShowDeviceGraph, ShowSupportedPgns, PrepareDeviceEmulation, BuildDeviceEmulatorScaffold, GetActiveWindowTitleSuffix())
                {
                    Owner = this
                };
                devicesWindow.Show();
            }

        private void IncludeDeviceInFilter(IReadOnlyCollection<DeviceStatisticsEntry> entries)
        {
            if (entries == null || entries.Count == 0)
            {
                return;
            }

            IncludeAddresses(entries.Select(entry => entry.Address.ToString(CultureInfo.InvariantCulture)));
        }

        private void AlarmsMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (_assembledData == null || !_assembledData.Any())
            {
                MessageBox.Show("No assembled alarm data available.", "Alarms", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            List<AlarmHistoryEntry> entries;
            try
            {
                entries = BuildAlarmHistory(_assembledData);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                MessageBox.Show(ex.Message, "Alarms", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (entries.Count == 0)
            {
                MessageBox.Show("No alarm or alert history was found in the loaded capture.", "Alarms", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            OpenAlarmsWindow(entries);
        }

        private void OpenAlarmsWindow(List<AlarmHistoryEntry> entries)
        {
            var window = new AlarmsWindow(entries, ShowAlarmPacket, GetActiveWindowTitleSuffix())
            {
                Owner = this
            };
            window.Show();
        }

        private void AnomaliesMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (_assembledData == null || !_assembledData.Any())
            {
                MessageBox.Show("No assembled heading data available.", "Anomalies", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var entries = BuildHeadingAnomalies(_assembledData);
            if (entries.Count == 0)
            {
                MessageBox.Show("No heading jump anomalies were found in the loaded capture.", "Anomalies", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var window = new AnomaliesWindow(entries, ShowAnomalyPacket, GetActiveWindowTitleSuffix())
            {
                Owner = this
            };
            window.Show();
        }

        private void ShowAlarmPacket(AlarmHistoryEntry entry)
        {
            if (_assembledData == null || _assembledData.Count == 0)
            {
                return;
            }

            var record = _assembledData.FirstOrDefault(item => item.LogSequenceNumber == entry.SequenceNumber);
            if (record == null)
            {
                MessageBox.Show("The corresponding packet is no longer available.", "Alarms", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            NavigateToAssembledRecord(record);
        }

        private void ShowAnomalyPacket(AnomalyEntry entry)
        {
            if (_assembledData == null || _assembledData.Count == 0)
            {
                return;
            }

            var record = _assembledData.FirstOrDefault(item => item.LogSequenceNumber == entry.SequenceNumber);
            if (record == null)
            {
                MessageBox.Show("The corresponding packet is no longer available.", "Anomalies", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            NavigateToAssembledRecord(record);
        }

        private void NavigateToAssembledRecord(Nmea2000Record record)
        {
            if (_currentPacketView != PacketViewMode.Assembled)
            {
                SetPacketView(PacketViewMode.Assembled);
            }

            EnsureRecordVisible(record);

            Dispatcher.BeginInvoke(
                new Action(() => SelectAndScrollToRecord(record)),
                DispatcherPriority.Background);
        }

        private void SelectAndScrollToRecord(Nmea2000Record record)
        {
            DataGrid.UnselectAll();
            DataGrid.SelectedItem = record;
            DataGrid.SelectedItems.Add(record);

            if (DataGrid.Columns.Count > 0)
            {
                DataGrid.CurrentCell = new DataGridCellInfo(record, DataGrid.Columns[0]);
            }

            DataGrid.ScrollIntoView(record);
            DataGrid.Focus();
            Activate();
        }

        private void EnsureRecordVisible(Nmea2000Record record)
        {
            if (!AreFiltersActive() || IsRecordVisible(record))
            {
                return;
            }

            IncludePGNTextBox.Text = string.Empty;
            ExcludePGNTextBox.Text = string.Empty;
            IncludeAddressTextBox.Text = string.Empty;
            DistinctFilterCheckBox.IsChecked = false;
            _filterDebounceTimer.Stop();
            RefreshFilterView();
        }

        private bool AreFiltersActive()
        {
            return !string.IsNullOrWhiteSpace(IncludePGNTextBox.Text) ||
                !string.IsNullOrWhiteSpace(ExcludePGNTextBox.Text) ||
                !string.IsNullOrWhiteSpace(IncludeAddressTextBox.Text) ||
                DistinctFilterCheckBox.IsChecked == true;
        }

        private bool IsRecordVisible(Nmea2000Record record)
        {
            if (DistinctFilterCheckBox.IsChecked == true)
            {
                return _dataGridView?.Contains(record) != false;
            }

            return _visibleRecords == null || _visibleRecords.Contains(record);
        }

        private void ShowDeviceGraph(DeviceStatisticsEntry entry)
        {
            var records = GetTimestampedAssembledRecords(record =>
                string.Equals(record.Source, entry.Address.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));

            if (records.Count == 0)
            {
                MessageBox.Show("No timestamped assembled packets are available for this device.", "Traffic Graph", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var deviceName = string.IsNullOrWhiteSpace(entry.ModelID) ? entry.MfgCode ?? string.Empty : entry.ModelID;
            ShowTrafficGraph(
                $"Device {entry.Address}",
                $"Device {entry.Address}",
                deviceName,
                records);
        }

        private void ShowSupportedPgns(DeviceStatisticsEntry entry)
        {
            if (!TryGetSupportedPgnLists(entry.Address, out var transmitPgns, out var receivePgns))
            {
                MessageBox.Show("No supported PGN list is available for this device.", "Supported PGNs", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var deviceName = string.IsNullOrWhiteSpace(entry.ModelID) ? entry.MfgCode ?? string.Empty : entry.ModelID;
            var deviceLabel = string.IsNullOrWhiteSpace(deviceName)
                ? $"Device {entry.Address}"
                : $"Device {entry.Address} - {deviceName}";

            var window = new SupportedPgnsWindow(
                deviceLabel,
                transmitPgns.Select(FormatSupportedPgnEntry),
                receivePgns.Select(FormatSupportedPgnEntry))
            {
                Owner = this
            };
            window.Show();
        }

        private async void PrepareDeviceEmulation(DeviceStatisticsEntry entry)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(entry.ModelID))
                {
                    MessageBox.Show("This row does not contain a Model ID, so device emulation is unavailable for it.", "Device Emulation", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                var plan = DeviceEmulationPlanBuilder.Build(entry, _Data, _assembledData);
                if (plan == null)
                {
                    MessageBox.Show("No suitable identity or routine packets were found for this device in the loaded log.", "Device Emulation", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                var availableBusDevices = await DiscoverBusDevicesWithDialogAsync(plan.DeviceLabel);
                if (availableBusDevices == null)
                {
                    return;
                }

                var window = new DeviceEmulationWindow(plan, availableBusDevices)
                {
                    Owner = this
                };
                window.Closed += DeviceEmulationWindow_Closed;
                _deviceEmulationWindows.Add(window);
                window.Show();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to open device emulation: {ex.Message}", "Device Emulation", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BuildDeviceEmulatorScaffold(DeviceStatisticsEntry entry)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(entry.ModelID))
                {
                    MessageBox.Show("This row does not contain a Model ID, so scaffold generation is unavailable for it.", "Build Device Emulator", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                var dialog = new OpenFolderDialog
                {
                    Title = "Select destination for device emulator scaffold"
                };

                if (dialog.ShowDialog(this) != true)
                {
                    return;
                }

                var result = DeviceEmulatorScaffoldGenerator.Generate(entry, _Data, _assembledData, dialog.FolderName);
                MessageBox.Show(
                    $"Created {result.ProjectName} in:\n{result.ProjectDirectory}\n\nTransmitted PGNs: {result.TransmittedPgnCount}\nReceived PGNs: {result.ReceivedPgnCount}",
                    "Build Device Emulator",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to build device emulator scaffold: {ex.Message}", "Build Device Emulator", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async Task<IReadOnlyList<DeviceBusAddressOption>?> DiscoverBusDevicesWithDialogAsync(string deviceLabel)
        {
            while (true)
            {
                var completionSource = new TaskCompletionSource<IReadOnlyList<DeviceBusAddressOption>>(
                    TaskCreationOptions.RunContinuationsAsynchronously);

                var progressWindow = new LoadingProgressWindow
                {
                    Owner = this,
                    Title = "Scanning Bus"
                };
                progressWindow.UpdateProgress(
                    deviceLabel,
                    new FileLoadProgress
                    {
                        Stage = "Scanning Bus",
                        Message = "Collecting live device information from the current bus...",
                        Percent = null
                    });

                var progress = new Progress<FileLoadProgress>(report =>
                    progressWindow.UpdateProgress("Current PCAN Bus", report));

                RoutedEventHandler? loadedHandler = null;
                loadedHandler = async (_, _) =>
                {
                    progressWindow.Loaded -= loadedHandler;

                    try
                    {
                        var result = await BusDeviceDiscoveryService.DiscoverAsync(progress);
                        completionSource.TrySetResult(result);
                    }
                    catch (Exception ex)
                    {
                        completionSource.TrySetException(ex);
                    }
                    finally
                    {
                        progressWindow.Close();
                    }
                };

                progressWindow.Loaded += loadedHandler;
                progressWindow.ShowDialog();

                try
                {
                    return await completionSource.Task;
                }
                catch (Exception ex)
                {
                    if (!PCAN.IsDeviceUnavailableError(ex.Message))
                    {
                        throw;
                    }

                    var result = MessageBox.Show(
                        "Attach the PCAN device, then click OK to try again.",
                        "Device Emulation",
                        MessageBoxButton.OKCancel,
                        MessageBoxImage.Information);

                    if (result != MessageBoxResult.OK)
                    {
                        return null;
                    }
                }
            }
        }

        private void DeviceEmulationWindow_Closed(object? sender, EventArgs e)
        {
            if (sender is DeviceEmulationWindow window)
            {
                window.Closed -= DeviceEmulationWindow_Closed;
                _deviceEmulationWindows.Remove(window);
            }
        }

        private List<AlarmHistoryEntry> BuildAlarmHistory(IEnumerable<Nmea2000Record> records)
        {
            return AlarmHistory.Build(records, AlarmHistory.LoadConfig());
        }

        private List<AnomalyEntry> BuildHeadingAnomalies(IEnumerable<Nmea2000Record> records)
        {
            var entries = new List<AnomalyEntry>();
            var lastHeadingBySource = new Dictionary<string, (Nmea2000Record Record, double HeadingDegrees)>(StringComparer.Ordinal);

            foreach (var record in records
                .Where(record => string.Equals(record.PGN, HeadingPgn, StringComparison.Ordinal))
                .OrderBy(record => record.LogSequenceNumber))
            {
                if (!TryGetHeadingDegrees(record, out var currentHeadingDegrees))
                {
                    continue;
                }

                var sourceKey = record.Source ?? string.Empty;
                if (lastHeadingBySource.TryGetValue(sourceKey, out var previous))
                {
                    var deltaDegrees = GetAngularDifferenceDegrees(previous.HeadingDegrees, currentHeadingDegrees);
                    if (deltaDegrees > HeadingJumpThresholdDegrees)
                    {
                        entries.Add(new AnomalyEntry
                        {
                            SequenceNumber = record.LogSequenceNumber,
                            PreviousSequenceNumber = previous.Record.LogSequenceNumber,
                            Timestamp = record.Timestamp ?? string.Empty,
                            Source = record.Source ?? string.Empty,
                            Device = record.DeviceInfo ?? string.Empty,
                            Pgn = record.PGN ?? string.Empty,
                            Anomaly = "Heading jump",
                            PreviousValue = $"{previous.HeadingDegrees:F1} deg",
                            CurrentValue = $"{currentHeadingDegrees:F1} deg",
                            Delta = $"{deltaDegrees:F1} deg",
                            Details = $"Jump from row {previous.Record.LogSequenceNumber} to {record.LogSequenceNumber}."
                        });
                    }
                }

                lastHeadingBySource[sourceKey] = (record, currentHeadingDegrees);
            }

            return entries;
        }

        private bool TryGetSupportedPgnLists(int address, out IReadOnlyList<int> transmitPgns, out IReadOnlyList<int> receivePgns)
        {
            var transmit = new SortedSet<int>();
            var receive = new SortedSet<int>();

            if (_assembledData == null)
            {
                transmitPgns = Array.Empty<int>();
                receivePgns = Array.Empty<int>();
                return false;
            }

            var sourceText = address.ToString(CultureInfo.InvariantCulture);
            foreach (var record in _assembledData)
            {
                if (!string.Equals(record.Source, sourceText, StringComparison.Ordinal) ||
                    !string.Equals(record.PGN, "126464", StringComparison.Ordinal))
                {
                    continue;
                }

                PopulateSupportedPgnSet(record.PayloadBytes, transmit, receive);
            }

            transmitPgns = transmit.ToList();
            receivePgns = receive.ToList();
            return transmitPgns.Count > 0 || receivePgns.Count > 0;
        }

        private static void PopulateSupportedPgnSet(byte[] payloadBytes, ISet<int> transmitPgns, ISet<int> receivePgns)
        {
            if (payloadBytes == null || payloadBytes.Length < 4)
            {
                return;
            }

            var targetSet = payloadBytes[0] switch
            {
                0 => transmitPgns,
                1 => receivePgns,
                _ => null
            };

            if (targetSet == null)
            {
                return;
            }

            for (var offset = 1; offset + 2 < payloadBytes.Length; offset += 3)
            {
                var pgn = payloadBytes[offset]
                          | (payloadBytes[offset + 1] << 8)
                          | (payloadBytes[offset + 2] << 16);
                targetSet.Add(pgn);
            }
        }

        private static string FormatSupportedPgnEntry(int pgn)
        {
            var canboatRoot = ((App)Application.Current).CanboatRoot;
            if (canboatRoot == null)
            {
                return pgn.ToString(CultureInfo.InvariantCulture);
            }

            var descriptions = canboatRoot.PGNs
                .Where(definition => definition.PGN == pgn && !string.IsNullOrWhiteSpace(definition.Description))
                .Select(definition => definition.Description.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();

            return descriptions.Count == 1
                ? $"{pgn} - {descriptions[0]}"
                : pgn.ToString(CultureInfo.InvariantCulture);
        }

        private JsonObject? TryDecodeRecord(Nmea2000Record record)
        {
            return PgnDefinitions.DecodeRecord(record);
        }

        private Canboat.Pgn? ResolveDefinitionForRecord(Nmea2000Record record)
        {
            return PgnDefinitions.ResolveRecordDefinition(record);
        }

        private static PgnDefinitionEditorWindow.MatchSuggestion? CreateMatchSuggestion(Nmea2000Record record)
        {
            if (record.PayloadBytes == null || record.PayloadBytes.Length < 2)
            {
                return null;
            }

            var header = (ushort)(record.PayloadBytes[0] | (record.PayloadBytes[1] << 8));
            var manufacturerCode = header & 0x07FF;
            var industryCode = (header >> 13) & 0x0007;

            return new PgnDefinitionEditorWindow.MatchSuggestion
            {
                ManufacturerCode = manufacturerCode,
                ManufacturerDescription = Lookup("MANUFACTURER_CODE", manufacturerCode),
                IndustryCode = industryCode,
                IndustryDescription = Lookup("INDUSTRY_CODE", industryCode)
            };
        }

        internal static Dictionary<string, string> ExtractDecodedFields(JsonObject decoded)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            ExtractFieldArray(result, decoded["Fields"] as JsonArray);
            ExtractFieldArray(result, decoded["RepeatedFields"] as JsonArray);
            return result;
        }

        private static void ExtractFieldArray(Dictionary<string, string> target, JsonArray? fields)
        {
            if (fields == null)
            {
                return;
            }

            foreach (var item in fields)
            {
                if (item is not JsonObject fieldObject)
                {
                    continue;
                }

                foreach (var property in fieldObject)
                {
                    var stringValue = property.Value switch
                    {
                        null => string.Empty,
                        JsonValue jsonValue when jsonValue.TryGetValue<string>(out var textValue) => textValue ?? string.Empty,
                        _ => property.Value?.ToJsonString() ?? string.Empty
                    };

                    if (!string.IsNullOrWhiteSpace(stringValue) || !target.ContainsKey(property.Key))
                    {
                        target[property.Key] = stringValue;
                    }
                }
            }
        }

        private static string GetField(IReadOnlyDictionary<string, string> fields, string fieldName)
        {
            return fields.TryGetValue(fieldName, out var value) ? value : string.Empty;
        }

        private static string FirstNonEmpty(params string[] values)
        {
            return values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
        }

        private static string JoinNonEmpty(string separator, params string[] values)
        {
            return string.Join(separator, values.Where(value => !string.IsNullOrWhiteSpace(value)));
        }

        private static string ValueWithLabel(string label, string value)
        {
            return string.IsNullOrWhiteSpace(value) ? string.Empty : $"{label}: {value}";
        }

        private static bool TryGetHeadingDegrees(Nmea2000Record record, out double headingDegrees)
        {
            headingDegrees = 0;
            var payloadBytes = record.PayloadBytes;
            if (payloadBytes == null || payloadBytes.Length < 3)
            {
                return false;
            }

            ushort rawHeading = (ushort)(payloadBytes[1] | (payloadBytes[2] << 8));
            if (rawHeading == ushort.MaxValue)
            {
                return false;
            }

            headingDegrees = rawHeading * 0.0001d * (180d / Math.PI);
            headingDegrees %= 360d;
            if (headingDegrees < 0)
            {
                headingDegrees += 360d;
            }

            return true;
        }

        private static double GetAngularDifferenceDegrees(double firstDegrees, double secondDegrees)
        {
            var delta = Math.Abs(secondDegrees - firstDegrees) % 360d;
            return delta > 180d ? 360d - delta : delta;
        }

        private void ShowPgnGraph(PgnStatisticsEntry entry)
        {
            if (string.IsNullOrWhiteSpace(entry.PGN))
            {
                return;
            }

            var records = GetTimestampedAssembledRecords(record =>
                string.Equals(record.PGN, entry.PGN, StringComparison.Ordinal));

            if (records.Count == 0)
            {
                MessageBox.Show("No timestamped assembled packets are available for this PGN.", "Traffic Graph", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            ShowTrafficGraph(
                $"PGN {entry.PGN}",
                $"PGN {entry.PGN}",
                entry.Description ?? string.Empty,
                records);
        }

        private List<DateTimeOffset> GetTimestampedAssembledRecords(Func<Nmea2000Record, bool> predicate)
        {
            return (_assembledData ?? Enumerable.Empty<Nmea2000Record>())
                .Where(predicate)
                .Select(record => new
                {
                    Timestamp = TryGetRecordTimestamp(record)
                })
                .Where(item => item.Timestamp.HasValue)
                .Select(item => item.Timestamp!.Value)
                .OrderBy(timestamp => timestamp)
                .ToList();
        }

        private void ShowTrafficGraph(
            string graphTitle,
            string graphSeriesName,
            string graphSubtitle,
            IReadOnlyList<DateTimeOffset> records)
        {
            var graphStart = records.First().UtcDateTime;
            var graphEnd = records.Last().UtcDateTime;
            if (graphEnd <= graphStart)
            {
                graphEnd = graphStart.AddSeconds(1);
            }

            var graphWindow = new TrafficGraphWindow(
                graphTitle,
                graphSeriesName,
                graphSubtitle,
                records,
                new DateTimeOffset(graphStart, TimeSpan.Zero),
                new DateTimeOffset(graphEnd, TimeSpan.Zero))
            {
                Owner = this
            };
            graphWindow.Show();
        }

        private static (double? AverageBytesPerSecond, double? PeakBytesPerSecond) CalculateThroughput(
            IEnumerable<Nmea2000Record> records)
        {
            var timestampedRecords = records
                .Select(record => new
                {
                    Timestamp = TryGetRecordTimestamp(record),
                    PayloadLength = record.PayloadBytes.Length
                })
                .Where(item => item.Timestamp.HasValue)
                .Select(item => new
                {
                    Timestamp = item.Timestamp!.Value,
                    item.PayloadLength
                })
                .ToList();

            if (timestampedRecords.Count == 0)
            {
                return (null, null);
            }

            var totalBytes = timestampedRecords.Sum(item => item.PayloadLength);
            var firstTimestamp = timestampedRecords.Min(item => item.Timestamp);
            var lastTimestamp = timestampedRecords.Max(item => item.Timestamp);
            var durationSeconds = (lastTimestamp - firstTimestamp).TotalSeconds;
            double? averageBytesPerSecond = durationSeconds > 0 ? totalBytes / durationSeconds : null;

            var peakBytesPerSecond = timestampedRecords
                .GroupBy(item => item.Timestamp.ToUnixTimeSeconds())
                .Select(group => (double)group.Sum(item => item.PayloadLength))
                .DefaultIfEmpty(0)
                .Max();

            return (averageBytesPerSecond, peakBytesPerSecond > 0 ? peakBytesPerSecond : null);
        }

        private static DateTimeOffset? TryGetRecordTimestamp(Nmea2000Record record)
        {
            return CaptureTimestamp.ForComparison(record.Timestamp);
        }

        private static string FormatBps(double? bytesPerSecond)
        {
            return bytesPerSecond.HasValue
                ? bytesPerSecond.Value.ToString("0.##", CultureInfo.InvariantCulture)
                : string.Empty;
        }

        private void ClearData()
        {
            SshCaptureBar.Visibility = Visibility.Collapsed;
            ImportIssuesText.Text = "";
            ImportIssuesText.ToolTip = null;
            ImportIssuesText.Visibility = Visibility.Collapsed;
            // Clear data collections
            _Data?.Clear();
            _assembledData?.Clear();
            _filterDebounceTimer.Stop();
            _dataGridView = null;
            _distinctDataSeen.Clear();
            _visibleRecords = null;
            _indexedDataSource = null;
            _filterIndexes = null;
            _includePGNs.Clear();
            _includeAddresses.Clear();
            _excludePGNs.Clear();
            _distinctFilterEnabled = false;
            Globals.Devices.Clear();
            ActiveDataSessionService.Clear();

            // Reset the DataGrid and data view
            DataGrid.ItemsSource = null;
            JsonViewerTextBox.Text = null;

            IncludePGNTextBox.Text = string.Empty;
            ExcludePGNTextBox.Text = string.Empty;
            IncludeAddressTextBox.Text = string.Empty;
            UpdateRowCountText();
        }

        private void LoadHighlights()
        {
            _highlightBackgroundsByPgn.Clear();

            var highlightPath = Path.Combine(AppContext.BaseDirectory, "highlight.json");
            if (!File.Exists(highlightPath))
            {
                return;
            }

            try
            {
                var json = File.ReadAllText(highlightPath);
                var entries = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                if (entries == null)
                {
                    return;
                }

                foreach (var entry in entries)
                {
                    if (string.IsNullOrWhiteSpace(entry.Key) ||
                        string.IsNullOrWhiteSpace(entry.Value) ||
                        !TryParseBrush(entry.Value, out var brush))
                    {
                        continue;
                    }

                    _highlightBackgroundsByPgn[entry.Key.Trim()] = brush;
                }
            }
            catch
            {
                // Ignore malformed highlight.json and continue with default styling.
            }
        }

        private static bool TryParseBrush(string colorValue, out Brush brush)
        {
            brush = Brushes.Black;

            try
            {
                var converted = ColorConverter.ConvertFromString(colorValue);
                if (converted is Color color)
                {
                    var solidBrush = new SolidColorBrush(color);
                    solidBrush.Freeze();
                    brush = solidBrush;
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private void ApplyHighlights(IEnumerable<Nmea2000Record>? records)
        {
            if (records == null)
            {
                return;
            }

            foreach (var record in records)
            {
                if (record.PGN != null && _highlightBackgroundsByPgn.TryGetValue(record.PGN, out var brush))
                {
                    record.HighlightBackground = brush;
                }
                else
                {
                    record.HighlightBackground = Brushes.Transparent;
                }
            }
        }

        private List<Nmea2000Record>? GetActiveBaseData()
        {
            return _currentPacketView == PacketViewMode.Assembled ? _assembledData : _Data;
        }

        private static byte[] ParseRecordData(Nmea2000Record record)
        {
            return record.PayloadBytes;
        }

        private static uint BuildCanId(Nmea2000Record record)
        {
            return CanBusUtilities.BuildCanId(record);
        }

        private static double GetCandumpTimestamp(Nmea2000Record record, int exportIndex)
        {
            var timestamp = CaptureTimestamp.ForComparison(record.Timestamp);
            return timestamp.HasValue
                ? (timestamp.Value - DateTimeOffset.UnixEpoch).TotalSeconds
                : exportIndex * 0.001;
        }

        private static string FormatCandumpLine(double timestamp, uint canId, IEnumerable<byte> payload)
        {
            var data = string.Concat(payload.Select(value => $"{value:X2}"));
            return $"({timestamp:F6}) can0 {canId:X8}#{data}";
        }

        internal static void EnrichUnassembledRecords(List<Nmea2000Record>? records)
        {
            if (records == null)
            {
                return;
            }

            var rowNumber = 0;
            foreach (var record in records)
            {
                record.LogSequenceNumber = rowNumber++;

                if (!int.TryParse(record.PGN, out var pgn) ||
                    !Globals.UniquePGNs.TryGetValue(pgn, out var pgnDefinition))
                {
                    record.Description = "Unknown PGN";
                    record.Type = "Unknown";
                    continue;
                }

                record.Type = pgnDefinition.Type;
                record.Description = pgnDefinition.Description;
                record.PGNListIndex = null;
            }
        }

        private void RefreshGridView()
        {
            RefreshFilterView();
        }

        private List<Nmea2000Record>? GetCurrentSourceData()
        {
            return _currentPacketView == PacketViewMode.Assembled ? _assembledData : _Data;
        }

        private void SetPacketView(PacketViewMode packetViewMode)
        {
            _currentPacketView = packetViewMode;
            AssembledViewMenuItem.IsChecked = packetViewMode == PacketViewMode.Assembled;
            UnassembledViewMenuItem.IsChecked = packetViewMode == PacketViewMode.Unassembled;
            RefreshGridView();
        }

        private void AssembledViewMenuItem_Click(object sender, RoutedEventArgs e)
        {
            SetPacketView(PacketViewMode.Assembled);
        }

        private void UnassembledViewMenuItem_Click(object sender, RoutedEventArgs e)
        {
            SetPacketView(PacketViewMode.Unassembled);
        }

        private List<Preset> LoadPresets()
        {
            const string presetsFilePath = "presets.json";

            if (!File.Exists(presetsFilePath))
            {
                MessageBox.Show("Presets file not found.", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return new List<Preset>();
            }

            try
            {
                var jsonContent = File.ReadAllText(presetsFilePath);
                return JsonSerializer.Deserialize<List<Preset>>(jsonContent);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to load presets: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return new List<Preset>();
            }
        }

        private void PresetsItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem menuItem &&
                menuItem.Tag is ValueTuple<string, string> tag)
            {
                var (includePGNs, excludePGNs) = tag;

                IncludePGNTextBox.Text = includePGNs ?? string.Empty;
                ExcludePGNTextBox.Text = excludePGNs ?? string.Empty;
                RefreshFilterView();
            }
            else
            {
                Debug.WriteLine("Invalid menuItem");
            }
        }

        private void PopulatePresetsMenu()
        {
            var presets = LoadPresets();

            // Sort presets alphabetically by Name
            var sortedPresets = presets.OrderBy(p => p.Name).ToList();

            foreach (var preset in sortedPresets)
            {
                var menuItem = new MenuItem
                {
                    Header = preset.Name,
                    Tag = (preset.IncludePGNs, preset.ExcludePGNs) // Store the PGN list in the Tag property
                };
                menuItem.Click += PresetsItem_Click;
                Presets.Items.Add(menuItem); // Add the menu item to the PresetsMenu
            }
        }

        private void IncludePgnMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem menuItem && menuItem.CommandParameter is Nmea2000Record selectedRow)
            {
                var pgns = GetRecordsForContextAction(selectedRow)
                    .Select(record => record.PGN)
                    .Where(pgn => !string.IsNullOrWhiteSpace(pgn))
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(pgn => int.TryParse(pgn, out var value) ? value : int.MaxValue)
                    .ThenBy(pgn => pgn, StringComparer.Ordinal);

                IncludePGNTextBox.Text = string.Join(", ", pgns);

                RefreshFilterView();
            }
        }

        private void IncludeAddressMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem menuItem && menuItem.CommandParameter is Nmea2000Record selectedRow)
            {
                var addresses = GetRecordsForContextAction(selectedRow)
                    .Select(record => record.Source)
                    .Where(address => !string.IsNullOrWhiteSpace(address))
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(address => int.TryParse(address, out var value) ? value : int.MaxValue)
                    .ThenBy(address => address, StringComparer.Ordinal);

                IncludeAddressTextBox.Text = string.Join(", ", addresses);

                RefreshFilterView();
            }
        }

        private void ReferencePgnMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (DataGrid.SelectedItems.Count != 1)
            {
                return;
            }

            if (sender is MenuItem menuItem && menuItem.CommandParameter is Nmea2000Record selectedRow)
            {
                try
                {
                    // Construct the URL
                    var url = $"https://canboat.github.io/canboat/canboat.html#pgn-{selectedRow.PGN}";

                    // Open the URL in the default browser
                    System.Diagnostics.Process.Start(new ProcessStartInfo
                    {
                        FileName = url,
                        UseShellExecute = true
                    });
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Failed to open reference URL for PGN {selectedRow.PGN}: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        private void GoogleDeviceMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (DataGrid.SelectedItems.Count != 1)
            {
                return;
            }

            if (sender is MenuItem menuItem && menuItem.CommandParameter is Nmea2000Record selectedRow)
            {
                try
                {
                    // Construct the URL
                    var url = $"https://www.google.com/search?q={selectedRow.DeviceInfo}";

                    // Open the URL in the default browser
                    System.Diagnostics.Process.Start(new ProcessStartInfo
                    {
                        FileName = url,
                        UseShellExecute = true
                    });
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Failed to open the browser: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        private async void EditDefinitionMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (DataGrid.SelectedItems.Count != 1 ||
                sender is not MenuItem menuItem ||
                menuItem.CommandParameter is not Nmea2000Record selectedRow)
            {
                return;
            }

            if (!int.TryParse(selectedRow.PGN, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pgn))
            {
                MessageBox.Show($"PGN '{selectedRow.PGN}' is not a valid integer.", "Edit Definition", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                var currentDefinition = ResolveDefinitionForRecord(selectedRow);
                var editableDefinition = PrepareEditablePgnDefinition(pgn, currentDefinition, selectedRow.PayloadBytes);
                var editorWindow = new PgnDefinitionEditorWindow(
                    pgn,
                    editableDefinition.Json,
                    editableDefinition.ExistsInLocal,
                    editableDefinition.ExistsInCanboat,
                    CreateMatchSuggestion(selectedRow),
                    selectedRow.PayloadBytes)
                {
                    Owner = this
                };

                if (editorWindow.ShowDialog() != true)
                {
                    return;
                }

                if (editorWindow.ClearRequested)
                {
                    RemoveEditablePgnDefinition(pgn, currentDefinition, selectedRow.PayloadBytes);
                }
                else
                {
                    SaveEditablePgnDefinition(pgn, editorWindow.DefinitionJson, currentDefinition, selectedRow.PayloadBytes);
                }

                await ReloadDefinitionsAsync();
                _lastLocalDefinitionsSnapshot = GetLocalDefinitionsSnapshot();
            }
            catch (Newtonsoft.Json.JsonException ex)
            {
                MessageBox.Show($"Failed to save PGN definition JSON: {ex.Message}", "Edit Definition", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to edit PGN definition: {ex.Message}", "Edit Definition", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void RowContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            if (sender is not ContextMenu contextMenu)
            {
                return;
            }

            var singleSelection = DataGrid.SelectedItems.Count == 1;
            foreach (var item in contextMenu.Items.OfType<MenuItem>())
            {
                if (item.Header is string header &&
                    (header == "Open PGN Reference" || header == "Google Device" || header == "Edit definition"))
                {
                    item.IsEnabled = singleSelection;
                }
            }
        }

        private void DataGridRow_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not DataGridRow row)
            {
                return;
            }

            if (!row.IsSelected)
            {
                DataGrid.SelectedItems.Clear();
                row.IsSelected = true;
            }

            row.Focus();
        }

        // Timestamp range in the footer bar 
        private void UpdateTimestampRange(DateTimeOffset? firstTimestamp, DateTimeOffset? lastTimestamp)
        {
            if (firstTimestamp.HasValue && lastTimestamp.HasValue)
            {
                TimestampRangeText.Text = $"Timestamp Range: {firstTimestamp.Value:yyyy-MM-dd HH:mm:ss.fffffff} - {lastTimestamp.Value:yyyy-MM-dd HH:mm:ss.fffffff} ({(lastTimestamp.Value - firstTimestamp.Value):c})";
                return;
            }
            var bounds = CaptureTimestamp.GetBounds(_Data ?? Enumerable.Empty<Nmea2000Record>());
            TimestampRangeText.Text = bounds.First.HasValue && bounds.Last.HasValue
                ? $"Elapsed Range: {bounds.First.Value.Format()} - {bounds.Last.Value.Format()} ({(bounds.Last.Value.Value - bounds.First.Value.Value):c})"
                : _Data == null || !_Data.Any() ? "No data loaded" : "No valid timestamps found";
        }

        private void UpdateRowCountText()
        {
            var selectedCount = DataGrid?.SelectedItems.Count ?? 0;
            if (_sshCapture != null && _sshVisible != null)
            {
                RowCountText.Text = $"Rows: {_sshVisible.Count:N0} / Selected: {selectedCount:N0}";
                return;
            }
            if (_dataGridView == null)
            {
                RowCountText.Text = $"Rows: 0 / Selected: {selectedCount:N0}";
                return;
            }

            RowCountText.Text = $"Rows: {_dataGridView.Cast<object>().Count():N0} / Selected: {selectedCount:N0}";
        }
        private void AboutMenuItem_Click(object sender, RoutedEventArgs e)
        {
            var aboutWindow = new AboutWindow
            {
                Owner = this // Set the owner to the main window
            };
            aboutWindow.ShowDialog(); // Open the dialog as a modal
        }

        private void RaymarineI50CogSogSourceMenuItem_Click(object sender, RoutedEventArgs e)
        {
            var toolWindow = new Tools.Raymarine.RaymarineI50CogSogSourceWindow
            {
                Owner = this
            };
            toolWindow.Show();
        }

        private void DistinctCheckbox_Changed(object sender, RoutedEventArgs e)
        {
            RefreshFilterView();
        }

        private void DataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateRowCountText();
            RefreshSelectedRecordDecode();
        }

        private void RefreshSelectedRecordDecode()
        {
            if (DataGrid.SelectedItem is Nmea2000Record selectedRecord)
            {
                try
                {
                    var decodedJson = TryDecodeRecord(selectedRecord) ?? new JsonObject();

                    JsonViewerTextBox.Text = FormatSelectedRecordYaml(selectedRecord, decodedJson);
                }
                catch (Exception ex)
                {
                    // Retrieve the stack trace and get the line number
                    var stackTrace = new System.Diagnostics.StackTrace(ex, true);
                    var frame = stackTrace.GetFrame(0); // Get the first stack frame
                    var fileName = frame?.GetFileName(); // Get the file name
                    var lineNumber = frame?.GetFileLineNumber(); // Get the line number

                    JsonViewerTextBox.Text = $"Failed to decode PGN data:\n{ex.Message}\n({fileName}:{lineNumber})";
                }
            }
            else
            {
                JsonViewerTextBox.Clear();
            }
        }

        private static string FormatSelectedRecordYaml(Nmea2000Record record, JsonObject decodedJson)
        {
            return FormatDecodedYaml(BuildSelectedRecordJson(record, decodedJson));
        }

        private static JsonObject BuildSelectedRecordJson(Nmea2000Record record, JsonObject decodedJson)
        {
            var selectedRecordJson = new JsonObject
            {
                ["Packet"] = new JsonObject
                {
                    ["Seq"] = record.LogSequenceNumber,
                    ["Timestamp"] = record.Timestamp ?? string.Empty,
                    ["PGN"] = record.PGN ?? string.Empty,
                    ["Description"] = record.Description ?? string.Empty,
                    ["Type"] = record.Type ?? string.Empty,
                    ["Priority"] = record.Priority ?? string.Empty,
                    ["Source"] = record.Source ?? string.Empty,
                    ["Device"] = record.DeviceInfo ?? string.Empty,
                    ["Destination"] = record.DestinationDisplay,
                    ["Raw"] = record.Data ?? string.Empty,
                    ["ASCII"] = record.AsciiData
                }
            };

            var summary = BuildSelectedRecordSummary(record, decodedJson);
            if (!string.IsNullOrWhiteSpace(summary))
            {
                selectedRecordJson["Summary"] = summary;
            }

            selectedRecordJson["Decoded"] = BuildSelectedRecordDecodedJson(decodedJson);
            return selectedRecordJson;
        }

        private static JsonObject BuildSelectedRecordDecodedJson(JsonObject decodedJson)
        {
            var decodedClone = decodedJson.DeepClone() as JsonObject ?? new JsonObject();
            decodedClone.Remove("PGN");
            decodedClone.Remove("Description");
            decodedClone.Remove("Type");
            return decodedClone;
        }

        private static string BuildSelectedRecordSummary(Nmea2000Record record, JsonObject decodedJson)
        {
            var fields = ExtractDecodedFields(decodedJson);

            return record.PGN switch
            {
                "126988" => BuildAlertValueSummary(fields),
                _ => AlarmHistory.BuildSelectedRecordSummary(record, decodedJson)
            };
        }

        private static string BuildAlertValueSummary(IReadOnlyDictionary<string, string> fields)
        {
            var alert = JoinNonEmpty(" / ",
                GetField(fields, "Alert Type"),
                GetField(fields, "Alert Category"),
                JoinNonEmpty(".",
                    GetField(fields, "Alert System"),
                    GetField(fields, "Alert Sub-System"),
                    GetField(fields, "Alert ID")));
            var value = JoinNonEmpty(" = ",
                ValueWithLabel("Parameter", GetField(fields, "Value Parameter Number")),
                GetField(fields, "Value Data"));

            return JoinNonEmpty(" | ", alert, value);
        }

        private static string FormatDecodedYaml(JsonObject? decodedJson)
        {
            if (decodedJson == null)
            {
                return string.Empty;
            }

            var builder = new StringBuilder();

            foreach (var property in decodedJson)
            {
                AppendYamlProperty(builder, property.Key, property.Value, 0);
            }

            return builder.ToString().TrimEnd();
        }

        private static void AppendYamlProperty(StringBuilder builder, string key, JsonNode? value, int indentLevel)
        {
            var indent = new string(' ', indentLevel * 2);

            switch (value)
            {
                case null:
                    builder.AppendLine($"{indent}{key}: null");
                    break;
                case JsonValue jsonValue:
                    builder.AppendLine($"{indent}{key}: {FormatYamlScalar(jsonValue)}");
                    break;
                case JsonObject jsonObject:
                    builder.AppendLine($"{indent}{key}:");
                    foreach (var property in jsonObject)
                    {
                        AppendYamlProperty(builder, property.Key, property.Value, indentLevel + 1);
                    }
                    break;
                case JsonArray jsonArray:
                    AppendYamlArray(builder, key, jsonArray, indentLevel);
                    break;
            }
        }

        private static void AppendYamlArray(StringBuilder builder, string key, JsonArray jsonArray, int indentLevel)
        {
            var indent = new string(' ', indentLevel * 2);

            if (jsonArray.Count == 0)
            {
                builder.AppendLine($"{indent}{key}: []");
                return;
            }

            if (IsSinglePropertyObjectArray(jsonArray))
            {
                builder.AppendLine($"{indent}{key}:");
                foreach (var item in jsonArray.OfType<JsonObject>())
                {
                    var property = item.First();
                    AppendYamlProperty(builder, property.Key, property.Value, indentLevel + 1);
                }
                return;
            }

            builder.AppendLine($"{indent}{key}:");
            foreach (var item in jsonArray)
            {
                AppendYamlArrayItem(builder, item, indentLevel + 1);
            }
        }

        private static void AppendYamlArrayItem(StringBuilder builder, JsonNode? item, int indentLevel)
        {
            var indent = new string(' ', indentLevel * 2);

            switch (item)
            {
                case null:
                    builder.AppendLine($"{indent}- null");
                    break;
                case JsonValue jsonValue:
                    builder.AppendLine($"{indent}- {FormatYamlScalar(jsonValue)}");
                    break;
                case JsonObject jsonObject:
                    var properties = jsonObject.ToList();
                    if (properties.Count == 0)
                    {
                        builder.AppendLine($"{indent}- {{}}");
                        return;
                    }

                    builder.AppendLine($"{indent}- {properties[0].Key}: {FormatYamlNodeInline(properties[0].Value)}");
                    for (var i = 1; i < properties.Count; i++)
                    {
                        AppendYamlProperty(builder, properties[i].Key, properties[i].Value, indentLevel + 1);
                    }
                    break;
                case JsonArray jsonArray:
                    builder.AppendLine($"{indent}-");
                    foreach (var child in jsonArray)
                    {
                        AppendYamlArrayItem(builder, child, indentLevel + 1);
                    }
                    break;
            }
        }

        private static bool IsSinglePropertyObjectArray(JsonArray jsonArray)
        {
            foreach (var item in jsonArray)
            {
                if (item is not JsonObject jsonObject || jsonObject.Count != 1)
                {
                    return false;
                }
            }

            return true;
        }

        private static string FormatYamlNodeInline(JsonNode? value)
        {
            return value switch
            {
                null => "null",
                JsonValue jsonValue => FormatYamlScalar(jsonValue),
                JsonObject or JsonArray => JsonSerializer.Serialize(value),
                _ => string.Empty
            };
        }

        private static string FormatYamlScalar(JsonValue value)
        {
            if (value.TryGetValue<string>(out var stringValue))
            {
                return NeedsYamlQuotes(stringValue)
                    ? $"\"{stringValue.Replace("\"", "\\\"")}\""
                    : stringValue;
            }

            return value.ToJsonString();
        }

        private static bool NeedsYamlQuotes(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return true;
            }

            if (value.Equals("null", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return value.Any(ch => char.IsWhiteSpace(ch) || ch is ':' or '#' or '-' or '"' or '\'' or '[' or ']' or '{' or '}');
        }

        private int _currentSearchIndex = -1;

        private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            // Perform the first search
            SearchInDataGrid(forward: true);
        }

        private void SearchBackButton_Click(object sender, RoutedEventArgs e)
        {
            SearchInDataGrid(forward: false);
        }

        private void SearchForwardButton_Click(object sender, RoutedEventArgs e)
        {
            SearchInDataGrid(forward: true);
        }

        private void ClearFiltersButton_Click(object sender, RoutedEventArgs e)
        {
            IncludePGNTextBox.Text = string.Empty;
            ExcludePGNTextBox.Text = string.Empty;
            IncludeAddressTextBox.Text = string.Empty;
            DistinctFilterCheckBox.IsChecked = false;
        }

        private void SearchInDataGrid(bool forward)
        {
            var visibleRecords = DataGrid.Items
                .OfType<Nmea2000Record>()
                .ToList();

            if (visibleRecords.Count == 0 ||
                !Regex.IsMatch(PgnSearchTextBox.Text ?? string.Empty, @"^\d{5,6}$"))
            {
                return;
            }

            string searchText = PgnSearchTextBox.Text.Trim();
            var currentSelectedRecord = DataGrid.SelectedItem as Nmea2000Record;
            var currentVisibleIndex = currentSelectedRecord == null
                ? _currentSearchIndex
                : visibleRecords.IndexOf(currentSelectedRecord);

            int startIndex = forward ? currentVisibleIndex + 1 : currentVisibleIndex - 1;

            // Wrap-around behavior
            if (startIndex >= visibleRecords.Count)
                startIndex = 0;
            else if (startIndex < 0)
                startIndex = visibleRecords.Count - 1;

            for (int i = 0; i < visibleRecords.Count; i++)
            {
                int index = (startIndex + (forward ? i : -i + visibleRecords.Count)) % visibleRecords.Count;
                var matchedRecord = visibleRecords[index];
                if (matchedRecord.PGN != null && matchedRecord.PGN.Contains(searchText))
                {
                    _currentSearchIndex = index;

                    DataGrid.UnselectAll();
                    DataGrid.SelectedItem = matchedRecord;

                    if (DataGrid.Columns.Count > 0)
                    {
                        DataGrid.CurrentCell = new DataGridCellInfo(matchedRecord, DataGrid.Columns[0]);
                    }

                    DataGrid.ScrollIntoView(matchedRecord);
                    DataGrid.Focus();

                    return;
                }
            }

            // If no match found
            MessageBox.Show("No matching PGN found.", "Search Result", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        // Enriches DataGrid with device information if available
        internal static void UpdateSrcDevices(List<Nmea2000Record> data)
        {
            foreach (var record in data)
            {
                if (!byte.TryParse(record.Source, CultureInfo.InvariantCulture, out var source) ||
                    !Globals.Devices.TryGetValue(source, out var result))
                {
                    continue;
                }

                record.DeviceInfo = GetDeviceDisplayName(result);
            }
        }

        private static string? GetDeviceDisplayName(Device device)
        {
            // Raymarine product codes are not really informative, use ModelVersion instead.
            if (!string.IsNullOrWhiteSpace(device.ModelID) && Regex.IsMatch(device.ModelID, @"^[A-Z]\d{5}$"))
            {
                return FirstNonEmpty(device.ModelVersion ?? string.Empty, device.ModelID);
            }

            var addressClaimName = JoinNonEmpty(" ", device.MfgCode ?? string.Empty, device.DeviceFunction ?? string.Empty);
            return FirstNonEmpty(
                device.ModelID ?? string.Empty,
                device.ModelVersion ?? string.Empty,
                addressClaimName,
                device.DeviceClass ?? string.Empty,
                device.MfgCode ?? string.Empty);
        }

        private void CopyDataMenuItem_Click(object sender, RoutedEventArgs e)
        {
            // Find the DataGrid that triggered the context menu
            if (sender is MenuItem menuItem &&
                menuItem.DataContext is Nmea2000Record selectedItem)
            {
                // Get the value of the "Data" property
                string? dataValue = selectedItem.Data;

                if (!string.IsNullOrEmpty(dataValue))
                {
                    // Copy the value to the clipboard
                    Clipboard.SetText(dataValue);
                }
            }
        }

        private void CopyRowAsCsvMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem menuItem && menuItem.DataContext is Nmea2000Record selectedItem)
            {
                var recordsToExport = GetRecordsForCsvExport(selectedItem);
                var csvRows = recordsToExport.Select(BuildCsvRow);
                Clipboard.SetText(string.Join(Environment.NewLine, csvRows));
            }
        }

        private void CopyRowsAsJsonMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem menuItem || menuItem.DataContext is not Nmea2000Record selectedItem)
            {
                return;
            }

            var recordsToExport = GetRecordsForContextAction(selectedItem);
            var jsonRows = new JsonArray(
                recordsToExport
                    .Select(record => (JsonNode)BuildSelectedRecordJson(record, TryDecodeRecord(record) ?? new JsonObject()))
                    .ToArray());

            Clipboard.SetText(jsonRows.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }

        private IEnumerable<Nmea2000Record> GetRecordsForCsvExport(Nmea2000Record clickedRecord)
        {
            return GetRecordsForContextAction(clickedRecord);
        }

        private IEnumerable<Nmea2000Record> GetRecordsForContextAction(Nmea2000Record clickedRecord)
        {
            var selectedRecords = DataGrid.SelectedItems
                .OfType<Nmea2000Record>()
                .ToList();

            if (selectedRecords.Count > 1 && selectedRecords.Contains(clickedRecord))
            {
                return selectedRecords
                    .OrderBy(record => record.LogSequenceNumber)
                    .ToList();
            }

            return new[] { clickedRecord };
        }

        private static string BuildCsvRow(Nmea2000Record record)
        {
            var csvValues = new[]
            {
                record.LogSequenceNumber.ToString(CultureInfo.InvariantCulture),
                record.Timestamp ?? string.Empty,
                record.Source ?? string.Empty,
                record.DeviceInfo ?? string.Empty,
                record.Destination ?? string.Empty,
                record.PGN ?? string.Empty,
                record.Type ?? string.Empty,
                record.Priority ?? string.Empty,
                record.Description ?? string.Empty,
                record.Data ?? string.Empty
            };

            return string.Join(",", csvValues.Select(EscapeCsvValue));
        }

        private static string EscapeCsvValue(string value)
        {
            if (value.Contains('"'))
            {
                value = value.Replace("\"", "\"\"");
            }

            return value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0
                ? $"\"{value}\""
                : value;
        }
    }

}
