using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Security.Cryptography;
using Renci.SshNet;

namespace NMEA2000Analyzer;

internal sealed class SshCandumpCapture : IAsyncDisposable
{
    private readonly SshCaptureOptions _options;
    private readonly ConcurrentQueue<MainWindow.Nmea2000Record> _pending = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private SshClient? _client;
    private SshCommand? _captureCommand;
    private Task _completion = Task.CompletedTask;
    private Task? _stopTask;
    private int _capturedCount;
    private int _ignoredLines;
    private volatile bool _stopping;
    private bool _useSudo;
    private byte[]? _sudoInput;
    private string? _disconnectReason;
    private Exception? _transportFailure;

    public SshCandumpCapture(SshCaptureOptions options)
    {
        options.Validate();
        _options = options;
        Discovery = new SshDeviceDiscovery(SendFrameAsync);
    }

    public SshDeviceDiscovery Discovery { get; }
    public string? Error { get; private set; }
    public bool LimitReached { get; private set; }
    public int CapturedCount => Volatile.Read(ref _capturedCount);
    public int IgnoredLines => Volatile.Read(ref _ignoredLines);
    public Task Completion => _completion;
    public bool TryDequeue(out MainWindow.Nmea2000Record record) => _pending.TryDequeue(out record!);

    public async Task StartAsync(string password, Func<string, bool> trustHostKey, CancellationToken cancellationToken)
    {
        if (_client != null)
            throw new InvalidOperationException("This capture has already been started.");

        var authentication = new PasswordAuthenticationMethod(_options.Username, password);
        var connection = new ConnectionInfo(_options.Host, _options.Port, _options.Username, authentication)
        {
            Timeout = TimeSpan.FromSeconds(15),
            LoggerFactory = new SshDisconnectDiagnostics(reason => Interlocked.CompareExchange(ref _disconnectReason, reason, null))
        };
        _client = new SshClient(connection) { KeepAliveInterval = TimeSpan.FromSeconds(10) };
        _client.ErrorOccurred += (_, args) => Interlocked.CompareExchange(ref _transportFailure, args.Exception, null);
        _client.HostKeyReceived += (_, args) => args.CanTrust = trustHostKey("SHA256:" + args.FingerPrintSHA256);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _client.ConnectAsync(linked.Token).ConfigureAwait(false);

        using (var identity = _client.CreateCommand("id -u"))
        {
            identity.CommandTimeout = TimeSpan.FromSeconds(5);
            await Task.Run(async () => await identity.ExecuteAsync(linked.Token).ConfigureAwait(false), linked.Token).ConfigureAwait(false);
            if (identity.ExitStatus != 0 || !uint.TryParse(identity.Result.Trim(), out var uid))
                throw new IOException("Could not determine the remote user ID with id -u.");
            _useSudo = uid != 0;
        }
        if (_useSudo)
        {
            if (password.Contains('\n') || password.Contains('\r'))
                throw new ArgumentException("sudo cannot read a password containing line breaks.");
            _sudoInput = Encoding.UTF8.GetBytes(password + "\n");
        }

        // A separate exec channel remains available for cansend. No PTY, shell prompts, or log files.
        _captureCommand = _client.CreateCommand(RemoteCommand($"candump -L '{_options.Interface}'"));
        var execution = await Task.Run(() => SshCommandExecution.Start(_captureCommand, _sudoInput, CancellationToken.None), linked.Token).ConfigureAwait(false);
        _completion = ReadCaptureAsync(execution);
    }

    private string RemoteCommand(string command) => _useSudo
        ? $"exec sudo -S -p '{SshCommandExecution.PasswordPrompt}' -- {command}"
        : $"exec {command}";

    private async Task ReadCaptureAsync(SshCommandExecution execution)
    {
        var command = _captureCommand!;
        var stdout = Task.Run(() => ReadFrames(command.OutputStream));
        var maintenance = MaintainAddressAsync(_lifetime.Token);
        try
        {
            await execution.Completion.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!_stopping)
                Error = _disconnectReason ?? $"SSH capture disconnected: {(_transportFailure ?? ex).Message}";
        }
        finally
        {
            // SSH.NET completes its output streams on channel close. Drain both before reporting completion.
            try { await stdout.ConfigureAwait(false); }
            catch (Exception ex) { if (!_stopping) Error ??= ex.Message; }
            _lifetime.Cancel();
            try { await maintenance.ConfigureAwait(false); }
            catch (OperationCanceledException) { }

            if (!_stopping && !LimitReached)
            {
                var details = execution.Error;
                Error ??= details.Length > 0
                    ? $"candump stopped: {details}"
                    : command.ExitStatus is > 0
                        ? $"candump exited with status {command.ExitStatus}."
                        : "The remote capture ended.";
            }
        }
    }

    private void ReadFrames(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, leaveOpen: true);
        var buffer = new char[4096];
        var line = new StringBuilder(128);
        bool tooLong = false;
        int length;
        while ((length = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (int i = 0; i < length; i++)
            {
                char value = buffer[i];
                if (value == '\n')
                {
                    if (!tooLong)
                        AcceptLine(line.ToString());
                    else
                        Interlocked.Increment(ref _ignoredLines);
                    line.Clear();
                    tooLong = false;
                }
                else if (line.Length < 512)
                    line.Append(value);
                else
                    tooLong = true;
            }
        }
        if (line.Length > 0 && !tooLong)
            AcceptLine(line.ToString());
    }

    private void AcceptLine(string line)
    {
        if (CapturedCount >= _options.FrameLimit)
            return;
        if (!CandumpStreamParser.TryParse(line, out var record))
        {
            if (!string.IsNullOrWhiteSpace(line)) Interlocked.Increment(ref _ignoredLines);
            return;
        }
        Discovery.Observe(record);
        record.LogSequenceNumber = CapturedCount;
        _pending.Enqueue(record);
        if (Interlocked.Increment(ref _capturedCount) >= _options.FrameLimit)
        {
            LimitReached = true;
            _ = StopAsync();
        }
    }

    private async Task MaintainAddressAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(200, token).ConfigureAwait(false);
            try { await Discovery.MaintainAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex) { Discovery.ReportError(ex.Message); }
        }
    }

    public async Task RequestDeviceInfoAsync()
    {
        if (_stopping || _completion.IsCompleted)
            throw new InvalidOperationException("The SSH capture is no longer running.");
        await Discovery.RequestAsync(_lifetime.Token).ConfigureAwait(false);
    }

    private async Task SendFrameAsync(uint canId, byte[] data, CancellationToken token)
    {
        await _sendLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_client?.IsConnected != true || _stopping)
                throw new InvalidOperationException("The SSH connection is closed.");
            using var command = _client.CreateCommand(RemoteCommand(
                $"cansend '{_options.Interface}' {canId.ToString("X8", CultureInfo.InvariantCulture)}#{Convert.ToHexString(data)}"));
            command.CommandTimeout = TimeSpan.FromSeconds(5);
            var execution = await Task.Run(() => SshCommandExecution.Start(command, _sudoInput, token), token).ConfigureAwait(false);
            await execution.Completion.ConfigureAwait(false);
            if (command.ExitStatus != 0)
                throw new IOException($"cansend failed: {execution.Error} (exit {command.ExitStatus}).");
        }
        catch (Exception ex) when (_disconnectReason != null)
        {
            throw new IOException(_disconnectReason, ex);
        }
        finally { _sendLock.Release(); }
    }

    public Task StopAsync()
    {
        lock (_pending)
            return _stopTask ??= Task.Run(async () =>
            {
                _stopping = true;
                _lifetime.Cancel();
                try { _captureCommand?.CancelAsync(forceKill: false, millisecondsTimeout: 1000); }
                catch (Exception) { /* A lost connection may already have closed the channel. */ }
                try { await _completion.ConfigureAwait(false); }
                finally
                {
                    try { _client?.Disconnect(); }
                    catch (Exception) { /* The connection may already have been lost. */ }
                }
            });
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _captureCommand?.Dispose();
        _client?.Dispose();
        if (_sudoInput != null)
        {
            CryptographicOperations.ZeroMemory(_sudoInput);
            _sudoInput = null;
        }
        _lifetime.Dispose();
    }
}
