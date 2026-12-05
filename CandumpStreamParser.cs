using System.Globalization;
using System.Text.RegularExpressions;

namespace NMEA2000Analyzer;

internal static partial class CandumpStreamParser
{
    // candump -L: Unix seconds, interface, eight-digit extended CAN ID, classical CAN data.
    [GeneratedRegex(@"^\s*\((?<seconds>\d+)\.(?<fraction>\d{1,9})\)\s+\S+\s+(?<id>[0-9A-Fa-f]{8})#(?<data>(?:[0-9A-Fa-f]{2}){0,8})\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex FramePattern();

    public static bool TryParse(string line, out MainWindow.Nmea2000Record record)
    {
        record = null!;
        var match = FramePattern().Match(line);
        if (!match.Success ||
            !long.TryParse(match.Groups["seconds"].Value, CultureInfo.InvariantCulture, out var seconds) ||
            !uint.TryParse(match.Groups["id"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var canId) ||
            canId > 0x1FFFFFFF)
            return false;

        try
        {
            // Use integer ticks so microseconds are not lost to floating-point rounding.
            var fraction = match.Groups["fraction"].Value.PadRight(7, '0')[..7];
            var timestamp = DateTimeOffset.FromUnixTimeSeconds(seconds)
                .AddTicks(long.Parse(fraction, CultureInfo.InvariantCulture));
            record = FileFormats.CreateRecordFromCanFrame(timestamp.ToString("o", CultureInfo.InvariantCulture),
                (int)canId, Convert.FromHexString(match.Groups["data"].Value));
            record.IsRawCanFrame = true;
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }
}
