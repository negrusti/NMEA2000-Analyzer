using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;

namespace NMEA2000Analyzer;

public partial class SshCaptureWindow : Window
{
    private CancellationTokenSource? _connecting;
    private bool _closeWhenFinished;
    private bool _accepted;
    internal SshCandumpCapture? Capture { get; private set; }
    internal SshCaptureOptions? Options { get; private set; }

    public SshCaptureWindow()
    {
        InitializeComponent();
        if (SshCaptureOptions.Load() is { } options)
        {
            HostBox.Text = options.Host;
            PortBox.Text = options.Port.ToString(CultureInfo.InvariantCulture);
            UsernameBox.Text = options.Username;
            InterfaceBox.Text = options.Interface;
            LimitBox.Text = options.FrameLimit.ToString(CultureInfo.InvariantCulture);
        }
        Loaded += (_, _) => HostBox.Focus();
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        SshCandumpCapture? capture = null;
        try
        {
            if (!int.TryParse(PortBox.Text.Trim(), out var port))
                throw new ArgumentException("Enter a valid SSH port.");
            if (!int.TryParse(LimitBox.Text.Trim(), NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var limit))
                throw new ArgumentException("Enter a valid frame limit.");
            var options = new SshCaptureOptions(HostBox.Text.Trim(), port, UsernameBox.Text.Trim(), InterfaceBox.Text.Trim(), limit);
            options.Validate();
            if (PasswordBox.Password.Length == 0)
                throw new ArgumentException("Enter the SSH password.");

            // Save the entered connection values even if this connection attempt fails.
            options.Save();

            _connecting = new CancellationTokenSource();
            SetConnecting(true);
            StatusText.Text = "Connecting…";
            capture = new SshCandumpCapture(options);
            // SSH.NET retains credentials for this connection; the UI and saved options never store them.
            var start = capture.StartAsync(PasswordBox.Password,
                fingerprint => Dispatcher.Invoke(() => TrustHost(options, fingerprint)), _connecting.Token);
            PasswordBox.Clear();
            await start;
            if (_closeWhenFinished)
            {
                await capture.DisposeAsync();
                Close();
                return;
            }
            Capture = capture;
            Options = options;
            _accepted = true;
            DialogResult = true;
        }
        catch (Exception ex)
        {
            if (capture != null) await capture.DisposeAsync();
            StatusText.Text = ex is OperationCanceledException ? "Connection canceled." : ex.Message;
        }
        finally
        {
            _connecting?.Dispose();
            _connecting = null;
            SetConnecting(false);
            if (_closeWhenFinished && !_accepted) Close();
        }
    }

    private bool TrustHost(SshCaptureOptions options, string fingerprint)
    {
        if (_closeWhenFinished) return false;
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NMEA2000Analyzer", "ssh-known-hosts.json");
        Dictionary<string, string> hosts;
        try
        {
            hosts = File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new()
                : new();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not read SSH host fingerprints: {ex.Message}";
            return false;
        }
        var key = $"{options.Host.ToLowerInvariant()}:{options.Port}";
        if (hosts.TryGetValue(key, out var known))
        {
            if (known == fingerprint) return true;
            MessageBox.Show(this, $"The SSH host fingerprint for {key} has changed. Connection refused.\n\nExpected: {known}\nReceived: {fingerprint}",
                "SSH host changed", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        if (MessageBox.Show(this, $"Connect to {key} and remember this SSH host fingerprint?\n\n{fingerprint}",
                "SSH host fingerprint", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return false;
        hosts[key] = fingerprint;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(hosts, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not remember SSH host fingerprint: {ex.Message}";
            return false;
        }
        return true;
    }

    private void SetConnecting(bool value)
    {
        ConnectButton.IsEnabled = !value;
        foreach (var control in new System.Windows.Controls.Control[] { HostBox, PortBox, UsernameBox, PasswordBox, InterfaceBox, LimitBox })
            control.IsEnabled = !value;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_connecting != null && !_accepted)
        {
            e.Cancel = true;
            _closeWhenFinished = true;
            StatusText.Text = "Canceling connection…";
            _connecting.Cancel();
        }
        if (!e.Cancel && int.TryParse(PortBox.Text.Trim(), out var port) &&
            int.TryParse(LimitBox.Text.Trim(), NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var limit))
        {
            try
            {
                new SshCaptureOptions(HostBox.Text.Trim(), port, UsernameBox.Text.Trim(), InterfaceBox.Text.Trim(), limit).Save();
            }
            catch (Exception) { /* Keep the last valid settings if the dialog contains incomplete values. */ }
        }
        PasswordBox.Clear();
    }
}
