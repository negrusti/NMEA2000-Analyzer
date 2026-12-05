using System.Globalization;

namespace NMEA2000Analyzer
{
    internal static class CaptureTimestamp
    {
        internal enum ClockKind { Absolute, Unspecified, Elapsed }
        internal readonly record struct Parsed(DateTimeOffset Value, ClockKind Kind)
        {
            public string Format() => Kind switch
            {
                ClockKind.Elapsed => ((decimal)(Value - DateTimeOffset.UnixEpoch).Ticks / TimeSpan.TicksPerSecond).ToString("0.#######", CultureInfo.InvariantCulture),
                ClockKind.Unspecified => DateTime.SpecifyKind(Value.UtcDateTime, DateTimeKind.Unspecified).ToString("o", CultureInfo.InvariantCulture),
                _ => Value.ToString("o", CultureInfo.InvariantCulture)
            };
        }

        // The epoch is only a comparison origin for elapsed values. It is never
        // presented as a recorded date. Unzoned capture clocks stay unzoned in output.
        internal static Parsed? Parse(string? text, bool isRelative = false)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            text = text.Trim();
            try
            {
                if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                    return new(DateTimeOffset.UnixEpoch.AddTicks(checked((long)(seconds * TimeSpan.TicksPerSecond))), isRelative ? ClockKind.Elapsed : ClockKind.Absolute);
                if (TimeSpan.TryParseExact(text, "c", CultureInfo.InvariantCulture, out var elapsed))
                    return new(DateTimeOffset.UnixEpoch.Add(elapsed), ClockKind.Elapsed);
                if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
                {
                    int timeStart = Math.Max(text.IndexOf('T'), text.IndexOf(' '));
                    bool hasZone = text.EndsWith("Z", StringComparison.OrdinalIgnoreCase) ||
                        (timeStart >= 0 && (text.LastIndexOf('+') > timeStart || text.LastIndexOf('-') > timeStart));
                    return new(date, hasZone ? ClockKind.Absolute : ClockKind.Unspecified);
                }
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException) { }
            return null;
        }

        internal static DateTimeOffset? ForComparison(string? text) => Parse(text)?.Value;

        internal static (Parsed? First, Parsed? Last) GetBounds(IEnumerable<MainWindow.Nmea2000Record> records)
        {
            Parsed? first = null, last = null;
            foreach (var record in records)
            {
                var parsed = Parse(record.Timestamp, record.TimestampIsRelative);
                if (!parsed.HasValue) continue;
                if (!first.HasValue || parsed.Value.Value < first.Value.Value) first = parsed;
                if (!last.HasValue || parsed.Value.Value > last.Value.Value) last = parsed;
            }
            return (first, last);
        }
    }
}
