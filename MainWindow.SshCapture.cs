using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using static NMEA2000Analyzer.PgnDefinitions;

namespace NMEA2000Analyzer;

public partial class MainWindow
{
    private SshCandumpCapture? _sshCapture;
    private DispatcherTimer? _sshUiTimer;
    private IncrementalFrameAssembler? _sshAssembler;
    private ObservableCollection<Nmea2000Record>? _sshVisible;
    private readonly Dictionary<(string Source, string Pgn), Nmea2000Record> _sshIdentities = new();
    private string _sshLabel = "";
    private DateTimeOffset? _sshFirstTimestamp, _sshLastTimestamp;
    private Task? _sshStopTask;
    private bool _sshOpening;
    private bool _sshRequesting;
    private string _sshRequestStatus = "";

    private async void SshCaptureMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_sshOpening) return;
        _sshOpening = true;
        try
        {
            var dialog = new SshCaptureWindow { Owner = this };
            if (dialog.ShowDialog() != true || dialog.Capture == null || dialog.Options == null) return;
            if (_sshCapture != null) await StopSshCaptureAsync();
            try { BeginSshCapture(dialog.Capture, dialog.Options); }
            catch { await dialog.Capture.DisposeAsync(); throw; }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "SSH capture", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { _sshOpening = false; }
    }

    internal void BeginSshCapture(SshCandumpCapture capture, SshCaptureOptions options)
    {
        if (_sshCapture != null) throw new InvalidOperationException("Stop the current SSH capture first.");
        ClearData();
        _Data = new List<Nmea2000Record>();
        _assembledData = new List<Nmea2000Record>();
        _sshCapture = capture;
        _sshLabel = options.Label;
        _sshAssembler = new IncrementalFrameAssembler(separateRows: true);
        _sshIdentities.Clear();
        _sshFirstTimestamp = _sshLastTimestamp = null;
        _sshRequestStatus = "";
        _sshRequesting = false;
        SshCaptureBar.Visibility = Visibility.Visible;
        SshStopButton.IsEnabled = true;
        SshRequestInfoButton.IsEnabled = true;
        SetWindowTitle(_sshLabel, "SSH candump");
        RefreshSshFilterView();
        SetSshLiveSource();
        _sshUiTimer ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
        _sshUiTimer.Tick -= SshUiTimer_Tick;
        _sshUiTimer.Tick += SshUiTimer_Tick;
        _sshUiTimer.Start();
        UpdateSshStatus();
    }

    private async void SshUiTimer_Tick(object? sender, EventArgs e)
    {
        if (_sshCapture == null || _sshStopTask != null) return;
        try
        {
            DrainSshFrames(2000);
            UpdateSshStatus();
            if (_sshCapture.Completion.IsCompleted) await StopSshCaptureAsync();
        }
        catch (Exception ex)
        {
            await StopSshCaptureAsync();
            SshCaptureStatus.Text = $"Capture stopped: {ex.Message}. Received frames are available to save.";
        }
    }

    private void DrainSshFrames(int maximum)
    {
        if (_sshCapture == null || _Data == null || _assembledData == null || _sshAssembler == null) return;
        var batch = new List<Nmea2000Record>();
        while (batch.Count < maximum && _sshCapture.TryDequeue(out var record)) batch.Add(record);
        if (batch.Count == 0) return;

        EnrichUnassembledRecords(batch);
        for (int i = 0; i < batch.Count; i++) batch[i].LogSequenceNumber = _Data.Count + i;
        _Data.AddRange(batch);
        var assembled = _sshAssembler.Append(batch);
        _assembledData.AddRange(assembled);
        ApplyHighlights(batch);
        ApplyHighlights(assembled);

        bool identityChanged = false;
        foreach (var record in assembled.Where(record => record.PGN is "60928" or "126996"))
        {
            var key = (record.Source, record.PGN);
            if (_sshIdentities.TryGetValue(key, out var previous) && previous.PayloadBytes.AsSpan().SequenceEqual(record.PayloadBytes))
                continue;
            if (previous != null && record.PGN == "60928")
                _sshIdentities.Remove((record.Source, "126996"));
            _sshIdentities[key] = record;
            identityChanged = true;
        }
        if (identityChanged)
        {
            // Keep both identity PGNs so a new address claim does not discard known product details.
            GenerateDeviceInfo(_sshIdentities.Values.ToList());
            UpdateSrcDevices(_Data);
            UpdateSrcDevices(_assembledData);
        }
        else
        {
            UpdateSrcDevices(batch);
            UpdateSrcDevices(assembled);
        }

        foreach (var record in _currentPacketView == PacketViewMode.Assembled ? assembled : batch)
            if (SshRecordIsVisible(record)) _sshVisible?.Add(record);

        var (first, last) = CaptureLoadService.GetTimestampBounds(batch);
        if (first.HasValue && (!_sshFirstTimestamp.HasValue || first < _sshFirstTimestamp)) _sshFirstTimestamp = first;
        if (last.HasValue && (!_sshLastTimestamp.HasValue || last > _sshLastTimestamp)) _sshLastTimestamp = last;
        UpdateTimestampRange(_sshFirstTimestamp, _sshLastTimestamp);
        UpdateRowCountText();
        if (identityChanged) DataGrid.Items.Refresh();
    }

    private void RefreshSshFilterView()
    {
        _includePGNs = ParseList(IncludePGNTextBox.Text);
        _includeAddresses = ParseList(IncludeAddressTextBox.Text);
        _excludePGNs = ParseList(ExcludePGNTextBox.Text);
        _distinctFilterEnabled = DistinctFilterCheckBox.IsChecked == true;
        _distinctDataSeen.Clear();
        var selected = DataGrid.SelectedItem as Nmea2000Record;
        _sshVisible = new ObservableCollection<Nmea2000Record>(
            (GetActiveBaseData() ?? new List<Nmea2000Record>()).Where(SshRecordIsVisible));
        DataGrid.ItemsSource = _sshVisible;
        _dataGridView = CollectionViewSource.GetDefaultView(_sshVisible);
        if (selected != null && _sshVisible.Contains(selected)) DataGrid.SelectedItem = selected;
        UpdateRowCountText();
    }

    private bool SshRecordIsVisible(Nmea2000Record record)
    {
        if (_includePGNs.Count > 0 && !_includePGNs.Contains(record.PGN)) return false;
        if (_excludePGNs.Contains(record.PGN)) return false;
        if (_includeAddresses.Count > 0 && !_includeAddresses.Contains(record.Source) && !_includeAddresses.Contains(record.Destination)) return false;
        return !_distinctFilterEnabled || _distinctDataSeen.Add(record.Data);
    }

    private List<Nmea2000Record> RebuildSshAssembly()
    {
        _sshAssembler = new IncrementalFrameAssembler(separateRows: true);
        return _sshAssembler.Append(_Data ?? new());
    }

    private void SetSshLiveSource()
    {
        var capture = _sshCapture;
        ActiveDataSessionService.SetLiveSource(() => Dispatcher.HasShutdownStarted ? null : Dispatcher.Invoke(() =>
            _sshCapture == capture ? CreateSshSnapshot() : ActiveDataSessionService.GetCurrent()));
    }

    private ActiveDataSession CreateSshSnapshot() => new()
    {
        Name = _sshLabel,
        Format = "SSH candump",
        RawRecords = (_Data ?? new List<Nmea2000Record>()).ToArray(),
        AssembledRecords = (_assembledData ?? new List<Nmea2000Record>()).ToArray(),
        FirstTimestamp = _sshFirstTimestamp,
        LastTimestamp = _sshLastTimestamp,
        UpdatedAt = DateTimeOffset.Now
    };

    private void UpdateSshStatus()
    {
        if (_sshCapture == null) return;
        var status = $"{_sshLabel} — {_sshCapture.CapturedCount:N0} frames";
        if (_sshCapture.IgnoredLines > 0) status += $"; {_sshCapture.IgnoredLines:N0} non-NMEA frames/lines skipped";
        if (_sshRequestStatus.Length > 0) status += $". {_sshRequestStatus}";
        if (_sshCapture.Discovery.Status.Length > 0) status += $". {_sshCapture.Discovery.Status}";
        SshCaptureStatus.Text = status;
    }

    private async void SshRequestInfoButton_Click(object sender, RoutedEventArgs e)
    {
        var capture = _sshCapture;
        if (capture == null || _sshRequesting) return;
        _sshRequesting = true;
        SshRequestInfoButton.IsEnabled = false;
        _sshRequestStatus = "Requesting device information…";
        UpdateSshStatus();
        string result;
        try
        {
            await capture.RequestDeviceInfoAsync();
            result = "Device-info requests sent; replies appear in the packet stream.";
        }
        catch (OperationCanceledException) { result = "Device-info request stopped."; }
        catch (Exception ex) { result = ex.Message; }
        if (_sshCapture == capture)
        {
            _sshRequestStatus = result;
            _sshRequesting = false;
            SshRequestInfoButton.IsEnabled = _sshStopTask == null;
            UpdateSshStatus();
        }
    }

    private async void SshStopButton_Click(object sender, RoutedEventArgs e) => await StopSshCaptureAsync();

    internal Task StopSshCaptureAsync()
    {
        if (_sshStopTask != null) return _sshStopTask;
        if (_sshCapture == null) return Task.CompletedTask;
        return _sshStopTask = StopSshCaptureCoreAsync();
    }

    private async Task StopSshCaptureCoreAsync()
    {
        var capture = _sshCapture;
        if (capture == null) return;
        _sshUiTimer?.Stop();
        SshStopButton.IsEnabled = SshRequestInfoButton.IsEnabled = false;
        try
        {
            await capture.StopAsync();
            // Process bounded batches, allowing painting/input between them while draining the final queue.
            do
            {
                int before = _Data?.Count ?? 0;
                DrainSshFrames(2000);
                if ((_Data?.Count ?? 0) == before) break;
                await Dispatcher.Yield(DispatcherPriority.Background);
            } while (true);
            ActiveDataSessionService.SetCurrent(_sshLabel, "SSH candump", _Data ?? new(), _assembledData ?? new(),
                _sshFirstTimestamp, _sshLastTimestamp);
            var reason = capture.LimitReached ? "Frame limit reached" : capture.Error ?? "Capture stopped";
            SshCaptureStatus.Text = $"{reason}. {_Data?.Count ?? 0:N0} frames retained in memory; use File → Save to keep them.";
        }
        catch (Exception ex)
        {
            SshCaptureStatus.Text = $"Capture stopped: {ex.Message}. Received frames remain in memory.";
        }
        finally
        {
            _sshCapture = null;
            _sshAssembler = null;
            _sshVisible = null;
            _sshIdentities.Clear();
            _indexedDataSource = null;
            _filterIndexes = null;
            RefreshFilterView();
            await capture.DisposeAsync();
            _sshStopTask = null;
        }
    }
}
