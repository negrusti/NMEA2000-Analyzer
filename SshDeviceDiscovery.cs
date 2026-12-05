using System.Buffers.Binary;
using System.Security.Cryptography;

namespace NMEA2000Analyzer;

// Owns an address only after the user requests device information. All transmission is serialized.
internal sealed class SshDeviceDiscovery
{
    private readonly Func<uint, byte[], CancellationToken, Task> _send;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private readonly HashSet<byte> _occupied = new();
    private readonly byte[] _name;
    private byte? _address;
    private bool _claimSettled;
    private bool _announce;
    private bool _lostAddress;
    private string? _error;

    public SshDeviceDiscovery(Func<uint, byte[], CancellationToken, Task> send)
    {
        _send = send;
        _name = new byte[8];
        // Arbitrary-address-capable marine PC gateway, unspecified manufacturer, session-unique identity.
        ulong name = 0xC0328200FFE00000UL | (uint)RandomNumberGenerator.GetInt32(1, 0x200000);
        BinaryPrimitives.WriteUInt64LittleEndian(_name, name);
    }

    public string Status
    {
        get
        {
            lock (_sync)
                return _error ?? (_address.HasValue && _claimSettled ? $"Requester address: {_address.Value}" : "");
        }
    }

    public void ReportError(string message) { lock (_sync) _error = message; }

    public void Observe(MainWindow.Nmea2000Record record)
    {
        if (!byte.TryParse(record.Source, out var source)) return;
        lock (_sync)
        {
            _occupied.Add(source);
            if (_address == source && record.PGN == "60928" && record.PayloadBytes.Length == 8 &&
                !record.PayloadBytes.AsSpan().SequenceEqual(_name))
            {
                // Yield even if our NAME would win, so an existing device keeps its address.
                _address = null;
                _claimSettled = false;
                _lostAddress = true;
            }
            if (_address.HasValue && record.PGN == "59904" && record.PayloadBytes.AsSpan().SequenceEqual(new byte[] { 0, 0xEE, 0 }) &&
                (record.Destination == "255" || record.Destination == _address.Value.ToString()))
                _announce = true;
        }
    }

    public async Task RequestAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (_sync) _error = null;
            await SendRequestAsync(60928, 254, token).ConfigureAwait(false);
            await Task.Delay(1000, token).ConfigureAwait(false);
            await EnsureAddressAsync(token).ConfigureAwait(false);
            foreach (uint pgn in new uint[] { 126996, 126998, 126464 })
            {
                byte source;
                lock (_sync)
                    source = _claimSettled && _address.HasValue ? _address.Value
                        : throw new InvalidOperationException("Requester address changed. Request device info again.");
                await SendRequestAsync(pgn, source, token).ConfigureAwait(false);
                await Task.Delay(250, token).ConfigureAwait(false);
            }
        }
        finally { _gate.Release(); }
    }

    public async Task MaintainAsync(CancellationToken token)
    {
        if (!await _gate.WaitAsync(0, token).ConfigureAwait(false)) return;
        try
        {
            bool lost, announce;
            byte? source;
            lock (_sync)
            {
                lost = _lostAddress;
                _lostAddress = false;
                announce = _announce;
                _announce = false;
                source = _address;
            }
            if (lost)
            {
                await _send(CanBusUtilities.BuildCanId(60928, 255, 254, 6), _name, token).ConfigureAwait(false);
                await EnsureAddressAsync(token).ConfigureAwait(false);
            }
            else if (announce && source.HasValue)
                await SendClaimAsync(source.Value, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task EnsureAddressAsync(CancellationToken token)
    {
        for (int attempt = 0; attempt < 124; attempt++)
        {
            byte candidate;
            lock (_sync)
            {
                if (_address.HasValue && _claimSettled) return;
                var free = Enumerable.Range(128, 124).Concat(Enumerable.Range(0, 128))
                    .FirstOrDefault(value => !_occupied.Contains((byte)value), -1);
                if (free < 0) throw new InvalidOperationException("No free source address is available for device-info requests.");
                candidate = (byte)free;
                _occupied.Add(candidate);
                _address = candidate;
                _claimSettled = false;
            }
            try { await SendClaimAsync(candidate, token).ConfigureAwait(false); }
            catch
            {
                lock (_sync) { _address = null; _claimSettled = false; }
                throw;
            }
            await Task.Delay(300, token).ConfigureAwait(false);
            lock (_sync)
            {
                if (_address == candidate)
                {
                    _claimSettled = true;
                    _lostAddress = false;
                    _error = null;
                    return;
                }
            }
        }
        throw new InvalidOperationException("Could not claim a source address. Try requesting device info again.");
    }

    private Task SendClaimAsync(byte source, CancellationToken token) =>
        _send(CanBusUtilities.BuildCanId(60928, 255, source, 6), _name, token);

    private Task SendRequestAsync(uint pgn, byte source, CancellationToken token) =>
        _send(CanBusUtilities.BuildCanId(59904, 255, source, 6),
            new[] { (byte)pgn, (byte)(pgn >> 8), (byte)(pgn >> 16) }, token);
}
