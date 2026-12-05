using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NMEA2000Analyzer;
using Record = NMEA2000Analyzer.MainWindow.Nmea2000Record;

internal static class Program
{
    private sealed class TestApp : App
    {
        protected override void OnStartup(StartupEventArgs e) { }
        protected override void OnExit(ExitEventArgs e) { }
    }
    private static int _checks;
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        _checks++;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            var root = new Canboat.Rootobject { PGNs = new()
            {
                new() { PGN = 126996, Type = "Fast", Description = "Product Information", Fields = Array.Empty<Canboat.Field>() },
                new() { PGN = 127250, Type = "Single", Description = "Vessel Heading", Fields = Array.Empty<Canboat.Field>() }
            }};
            _ = new TestApp { ShutdownMode = ShutdownMode.OnExplicitShutdown, CanboatRoot = root };
            Globals.UniquePGNs = root.PGNs.ToDictionary(pgn => pgn.PGN);
            PgnDefinitions.ComputeMatchValueAndBitmask(root.PGNs);
            ParserAndAssembly();
            DiscoveryAsync().GetAwaiter().GetResult();
            if (!args.Contains("--unit-only"))
            {
                IntegrationAsync().GetAwaiter().GetResult();
                RunDispatcherChecks();
            }
            Console.WriteLine($"PASS: {_checks} SSH streaming checks");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static Record Frame(string data, string id = "09F01423")
    {
        if (!CandumpStreamParser.TryParse($"(1770000000.123456) vecan1 {id}#{data}", out var record))
            throw new Exception("Fixture was not parsed");
        return record;
    }

    private static void ParserAndAssembly()
    {
        var heading = Frame("0102030405060708", "09F11223");
        Check(heading.PGN == "127250" && heading.Source == "35" && heading.Destination == "255", "CAN identity extraction");
        Check(DateTimeOffset.Parse(heading.Timestamp!, CultureInfo.InvariantCulture).Ticks % TimeSpan.TicksPerSecond == 1234560, "Exact Unix microseconds");
        Check(Frame("14F001", "18EA2380").Destination == "35", "Directed PDU1 destination");
        Check(CandumpStreamParser.TryParse("(0.000001) can0 00000001#", out var empty) && empty.PayloadBytes.Length == 0, "Empty classical frame");
        foreach (var bad in new[] { "(1.0) can0 123#AA", "(1.0) can0 20000001#AA", "(1.0) can0 09F11223##1AA",
            "(1.0) can0 09F11223#R", "(1.0) can0 09F11223#A", "(1.0) can0 09F11223#010203040506070809", "banner" })
            Check(!CandumpStreamParser.TryParse(bad, out _), "Invalid/error/FD/RTR frames rejected: " + bad);

        var start = Frame("000A010203040506");
        var end = Frame("010708090AFFFFFF");
        start.LogSequenceNumber = 10; end.LogSequenceNumber = 12; heading.LogSequenceNumber = 11;
        var incremental = new MainWindow.IncrementalFrameAssembler(separateRows: true);
        Check(incremental.Append(new[] { start }).Count == 0, "Incomplete fast packet retained between batches");
        var singles = incremental.Append(new[] { heading });
        var complete = incremental.Append(new[] { end });
        Check(complete.Single().PayloadBytes.SequenceEqual(Enumerable.Range(1, 10).Select(n => (byte)n)), "Cross-batch payload assembled");
        Check(complete[0].SourceRecords!.SequenceEqual(new[] { start, end }), "Original raw frames retained for export");
        Check(heading.LogSequenceNumber == 11 && singles[0].LogSequenceNumber == 0 && complete[0].LogSequenceNumber == 1,
            "Stable independent raw and assembled row numbers");
        var fileRecords = new List<Record> { Frame("000A010203040506"), Frame("0102030405060708", "09F11223"), Frame("010708090AFFFFFF") };
        var fileResult = MainWindow.AssembleFrames(fileRecords);
        Check(fileResult.Select(r => r.Data).SequenceEqual(singles.Concat(complete).Select(r => r.Data)), "File and stream assembly agree");
        var missing = new MainWindow.IncrementalFrameAssembler(true);
        Check(missing.Append(new[] { Frame("0014010203040506"), Frame("020E0F1011121314") }).Count == 0, "Missing middle fragment is not assembled");
        var conflicting = new MainWindow.IncrementalFrameAssembler(true);
        Check(conflicting.Append(new[] { Frame("0014010203040506"), Frame("010708090A0B0C0D"), Frame("01FF08090A0B0C0D"),
            Frame("020E0F1011121314") }).Count == 0, "Conflicting duplicate invalidates message");

        var options = new SshCaptureOptions("example.local", 2222, "capturer", "vecan1", 250000);
        var json = JsonSerializer.Serialize(options);
        Check(JsonSerializer.Deserialize<SshCaptureOptions>(json) == options, "Connection values round trip as JSON");
        Check(!json.Contains("Password", StringComparison.OrdinalIgnoreCase) && !json.Contains("Label"), "Settings schema has no password or derived fields");
        foreach (var iface in new[] { "can0; id", "$(id)", "can0,123:7FF", "-L", "any", "can0\nwhoami" })
        {
            bool rejected = false;
            try { (options with { Interface = iface }).Validate(); } catch (ArgumentException) { rejected = true; }
            Check(rejected, "Interface validation: " + iface);
        }
    }

    private static async Task DiscoveryAsync()
    {
        var sent = new List<(uint Id, byte[] Data)>();
        var discovery = new SshDeviceDiscovery((id, data, _) => { sent.Add((id, data.ToArray())); return Task.CompletedTask; });
        discovery.Observe(Frame("00", "09F11280")); // Address 128 is occupied.
        await discovery.RequestAsync(CancellationToken.None);
        Check(sent[0].Id == 0x18EAFFFE && Convert.ToHexString(sent[0].Data) == "00EE00", "Address discovery from null source");
        var claim = sent.Single(frame => ((frame.Id >> 16) & 255) == 0xEE);
        Check((claim.Id & 255) == 129 && claim.Data.Length == 8, "Claim skips occupied addresses");
        Check(sent.Where(frame => ((frame.Id >> 16) & 255) == 0xEA).Select(frame => Convert.ToHexString(frame.Data))
            .SequenceEqual(new[] { "00EE00", "14F001", "16F001", "00EE01" }), "Three-byte ISO discovery requests");

        sent.Clear();
        discovery.Observe(Frame("00EE00", "18EAFF23"));
        await discovery.MaintainAsync(CancellationToken.None);
        Check(sent.Count == 1 && sent[0].Data.SequenceEqual(claim.Data), "Responds to address-claim requests while capturing");
        sent.Clear();
        discovery.Observe(Frame("0100000000000000", "18EEFF81"));
        await discovery.MaintainAsync(CancellationToken.None);
        Check(sent.Count == 2 && (sent[0].Id & 255) == 254 && (sent[1].Id & 255) == 130, "Conflict yields and claims a different source");
        sent.Clear();
        await discovery.MaintainAsync(CancellationToken.None);
        Check(sent.Count == 0, "Settled claim does not repeat unsolicited traffic");
    }

    private static async Task UntilAsync(Func<bool> condition, string message, int timeout = 6000)
    {
        var timer = Stopwatch.StartNew();
        while (!condition() && timer.ElapsedMilliseconds < timeout) await Task.Delay(20);
        Check(condition(), message);
    }

    private static async Task IntegrationAsync()
    {
        var start = new ProcessStartInfo("python") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "mock_ssh_server.py"));
        using var server = Process.Start(start)!;
        try
        {
            var line = await server.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            if (!int.TryParse(line, out var port)) throw new Exception("Mock server failed: " + line + await server.StandardError.ReadToEndAsync());
            var stderr = server.StandardError.ReadToEndAsync();
            SshCandumpCapture Capture(string iface, int limit = 250000) => new(new("127.0.0.1", port, "tester", iface, limit));

            await using (var rejected = Capture("stream0"))
            {
                bool failed = false;
                try { await rejected.StartAsync("test-password", _ => false, CancellationToken.None); } catch { failed = true; }
                Check(failed, "Untrusted host is rejected");
            }
            await using (var rejected = Capture("stream0"))
            {
                bool failed = false;
                try { await rejected.StartAsync("wrong-password", _ => true, CancellationToken.None); } catch { failed = true; }
                Check(failed, "Wrong password is rejected");
            }
            await using (var capture = Capture("stream0"))
            {
                await capture.StartAsync("test-password", _ => true, CancellationToken.None);
                await UntilAsync(() => capture.CapturedCount >= 3, "Frames arrive before capture exits");
                Check(!capture.Completion.IsCompleted, "Capture remains streaming");
                await capture.RequestDeviceInfoAsync();
                Check(capture.Discovery.Status.Contains("128"), "cansend channel claims an address while candump is running");
                await capture.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
                var frames = new List<Record>();
                while (capture.TryDequeue(out var record)) frames.Add(record);
                Check(frames.Count == capture.CapturedCount, "Stop drains every accepted frame");
                Check(frames[0].PGN == "127250" && frames[1].PGN == "126996", "Split and coalesced network reads retain frame boundaries");
                Check(frames[0].Timestamp!.Contains(".123456"), "Remote timestamp survives SSH");
                Check(capture.Error == null, "User stop does not report a connection error");
            }
            foreach (string iface in new[] { "quiet0", "slow0" })
            {
                await using var capture = Capture(iface);
                await capture.StartAsync("test-password", _ => true, CancellationToken.None);
                if (iface == "slow0") await UntilAsync(() => capture.CapturedCount == 1, "A single frame is delivered immediately on a quiet bus");
                await capture.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Check(capture.Completion.IsCompleted, "Idle capture stops: " + iface);
            }
            foreach (string iface in new[] { "missing0", "invalid0" })
            {
                await using var capture = Capture(iface);
                await capture.StartAsync("test-password", _ => true, CancellationToken.None);
                await capture.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                Check(capture.Error?.Contains(iface == "missing0" ? "not found" : "No such device") == true, "Remote stderr is reported: " + iface);
            }
            await using (var capture = Capture("finite0"))
            {
                await capture.StartAsync("test-password", _ => true, CancellationToken.None);
                await capture.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                Check(capture.CapturedCount == 3, "Final frame without newline is retained");
            }
            await using (var capture = Capture("drop0"))
            {
                await capture.StartAsync("test-password", _ => true, CancellationToken.None);
                await capture.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                Check(capture.CapturedCount >= 1 && capture.Error != null, "Disconnect retains frames and reports error");
            }
            await using (var capture = Capture("bulk0", 1000))
            {
                await capture.StartAsync("test-password", _ => true, CancellationToken.None);
                await UntilAsync(() => capture.LimitReached, "Frame limit stops capture");
                await capture.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
                var count = 0;
                while (capture.TryDequeue(out _)) count++;
                Check(count == 1000 && capture.CapturedCount == 1000, "Frame limit retains exactly the configured number");
            }
            await using (var capture = Capture("nosend0"))
            {
                await capture.StartAsync("test-password", _ => true, CancellationToken.None);
                bool failed = false;
                try { await capture.RequestDeviceInfoAsync(); } catch (IOException) { failed = true; }
                Check(failed && !capture.Completion.IsCompleted, "cansend failure leaves capture running");
            }
            foreach (var username in new[] { "sudoer", "nopasswd" })
            {
                await using var capture = new SshCandumpCapture(new("127.0.0.1", port, username, "stream0", 250000));
                await capture.StartAsync("test-password", _ => true, CancellationToken.None);
                await UntilAsync(() => capture.CapturedCount >= 3, "Non-root capture uses sudo: " + username);
                await capture.RequestDeviceInfoAsync();
                Check(capture.Discovery.Status.Contains("128"), "Non-root cansend uses sudo while capture continues: " + username);
            }
            await using (var capture = new SshCandumpCapture(new("127.0.0.1", port, "sudofail", "stream0", 250000)))
            {
                await capture.StartAsync("test-password", _ => true, CancellationToken.None);
                await capture.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                Check(capture.Error?.Contains("sudoers") == true, "sudo permission errors reach the user");
            }
            foreach (string iface in new[] { "long0", "rekey0" })
            {
                await using var capture = Capture(iface);
                await capture.StartAsync("test-password", _ => true, CancellationToken.None);
                await capture.Completion.WaitAsync(TimeSpan.FromSeconds(45));
                Check(capture.CapturedCount == 120003, $"Long stream crosses receive windows and key exchanges ({iface}): {capture.CapturedCount} frames; {capture.Error}");
            }
            foreach (var username in new[] { "sudoer", "nopasswd" })
            {
                await using var capture = new SshCandumpCapture(new("127.0.0.1", port, username, "requests0", 250000));
                await capture.StartAsync("test-password", _ => true, CancellationToken.None);
                await UntilAsync(() => capture.CapturedCount > 2000, "Request stress passes original packet cutoff: " + username);
                for (int round = 0; round < 3; round++)
                {
                    int before = capture.CapturedCount;
                    await capture.RequestDeviceInfoAsync();
                    Check(!capture.Completion.IsCompleted && capture.CapturedCount > before,
                        $"Capture continues through repeated device-info requests ({username}, round {round + 1})");
                }
                await capture.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Check(capture.Error == null && capture.CapturedCount > 10000, "Request stress retains more than 10,000 frames: " + username);
            }
            await using (var capture = new SshCandumpCapture(new("127.0.0.1", port, "sudoreject", "stream0", 250000)))
            {
                await capture.StartAsync("test-password", _ => true, CancellationToken.None);
                await capture.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                Check(capture.CapturedCount == 0 && capture.Error?.Contains("incorrect password") == true &&
                    !capture.Error.Contains(SshCommandExecution.PasswordPrompt), "A rejected sudo password exits with readable stderr and no retry loop");
            }
            await using (var capture = Capture("protocol0"))
            {
                await capture.StartAsync("test-password", _ => true, CancellationToken.None);
                try { await capture.RequestDeviceInfoAsync(); } catch (IOException) { }
                await capture.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                Check(capture.Error?.Contains("Test server command-channel protocol rejection") == true,
                    "Server disconnect reason survives SSH.NET's generic command exception");
            }
        }
        finally
        {
            if (!server.HasExited) server.Kill(entireProcessTree: true);
            await server.WaitForExitAsync();
        }
    }

    private static void RunDispatcherChecks()
    {
        var frame = new DispatcherFrame();
        Exception? failure = null;
        Dispatcher.CurrentDispatcher.BeginInvoke(async () =>
        {
            try { await UiIntegrationAsync(); }
            catch (Exception ex) { failure = ex; }
            finally { frame.Continue = false; }
        });
        Dispatcher.PushFrame(frame);
        if (failure != null) throw failure;
    }

    private static async Task UiIntegrationAsync()
    {
        var start = new ProcessStartInfo("python") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "mock_ssh_server.py"));
        using var server = Process.Start(start)!;
        var window = new MainWindow();
        try
        {
            var port = int.Parse((await server.StandardOutput.ReadLineAsync())!, CultureInfo.InvariantCulture);
            var stderr = server.StandardError.ReadToEndAsync();
            var options = new SshCaptureOptions("127.0.0.1", port, "tester", "stream0", 250000);
            var capture = new SshCandumpCapture(options);
            await capture.StartAsync("test-password", _ => true, CancellationToken.None);
            window.BeginSshCapture(capture, options);
            var grid = (DataGrid)window.FindName("DataGrid");
            await UntilAsync(() => grid.Items.Count >= 4, "Grid updates while receiving SSH frames");
            var initial = await Task.Run(ActiveDataSessionService.GetCurrent);
            Check(initial?.Format == "SSH candump" && initial.RawRecords.Count > initial.AssembledRecords.Count,
                "MCP sees live raw and assembled snapshots");
            int initialCount = initial!.RawRecords.Count;
            await UntilAsync(() => ActiveDataSessionService.GetCurrent()!.RawRecords.Count > initialCount, "Live session advances on demand");
            Check(initial.RawRecords.Count == initialCount, "An acquired session snapshot keeps stable collection counts");

            ((TextBox)window.FindName("IncludePGNTextBox")).Text = "126996";
            await UntilAsync(() => grid.Items.Count == 1, "Live PGN filter applies");
            Check(grid.Items.Cast<Record>().All(record => record.PGN == "126996"), "Filtered grid shows only matching PGNs");
            ((MenuItem)window.FindName("UnassembledViewMenuItem")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(grid.Items.Count == 2, "Unassembled view contains both fast-packet fragments");
            ((TextBox)window.FindName("IncludePGNTextBox")).Text = "";
            await UntilAsync(() => grid.Items.Count > 3, "Clearing a live filter restores captured rows");
            var selection = grid.Items.Cast<Record>().First();
            grid.SelectedItem = selection;
            await Task.Delay(400);
            Check(ReferenceEquals(grid.SelectedItem, selection), "Appending frames preserves selection");
            await window.StopSshCaptureAsync();
            var stopped = ActiveDataSessionService.GetCurrent()!;
            Check(stopped.RawRecords.Count == capture.CapturedCount && grid.Items.Count == capture.CapturedCount,
                "UI stop drains all queued frames and publishes a final session");
            await window.StopSshCaptureAsync(); // No stale completed stop task may block the next capture.
            var second = new SshCandumpCapture(options with { Interface = "slow0" });
            await second.StartAsync("test-password", _ => true, CancellationToken.None);
            window.BeginSshCapture(second, options with { Interface = "slow0" });
            await UntilAsync(() => grid.Items.Count == 1, "Capture restarts with fresh rows and a running update timer");
            await window.StopSshCaptureAsync();
            Check(ActiveDataSessionService.GetCurrent()!.RawRecords.Count == 1, "Restart replaces the previous session");
        }
        finally
        {
            await window.StopSshCaptureAsync();
            window.Close();
            if (!server.HasExited) server.Kill(entireProcessTree: true);
            await server.WaitForExitAsync();
        }
    }
}
