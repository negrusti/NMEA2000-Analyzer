using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using static NMEA2000Analyzer.MainWindow;

namespace NMEA2000Analyzer
{
    class FileFormats
    {
        private const int LoadPercentStart = 5;
        private const int LoadPercentEnd = 75;

        public enum FileFormat
        {
            Unknown,
            TwoCanCsv,
            Actisense,
            ActisenseEbl,
            CanDump1,
            CanDump2,
            YDWG,
            YDBinary,
            YDCsv,
            PCANView
        }

        public static FileFormat DetectFileFormat(string filePath)
        {
            try
            {
                if (IsActisenseEblFormat(filePath))
                {
                    Debug.WriteLine("Actisense EBL format detected");
                    return FileFormat.ActisenseEbl;
                }

                /*
                if (IsBinaryYDFormat(filePath))
                {
                    Debug.WriteLine("Binary CAN format detected");
                    return FileFormat.YDBinary;
                }
                */

                var lines = File.ReadLines(filePath).Take(10).ToList(); // Read the first few lines

                foreach (var line in lines)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    if (line.Contains(","))
                    {
                        // CSV: Look for a header or typical CSV structure
                        if (line.StartsWith("Source,Destination,PGN,Priority,"))
                        {
                            Debug.WriteLine("TwoCanCSV format detected");
                            return FileFormat.TwoCanCsv;
                        }

                        if (line.StartsWith("Time,CAN,Dir,Bit,ID(hex),DLC"))
                        {
                            Debug.WriteLine("Yacht Devices CSV format detected");
                            return FileFormat.YDCsv;
                        }

                        // Actisense: Look for timestamp and structured data
                        if (DateTime.TryParse(line.Split(',')[0], out _))
                        {
                            Debug.WriteLine("Actisense format detected");
                            return FileFormat.Actisense;
                        }
                    }
                    else if (Regex.IsMatch(line, @"^\(\d+\.\d+\)\s+\S+\s+\w+#\w+"))
                    {
                        // SocketCAN interfaces can have custom names, such as vecan1.
                        Debug.WriteLine("CanDump format detected");
                        return FileFormat.CanDump1;
                    }
                    else if (Regex.IsMatch(line, @"^\d{2}:\d{2}:\d{2}\.\d{3}\s+[RT]\s+\w{8}\s+"))
                    {
                        // YDWG: Look for timestamp and raw CAN ID
                        Debug.WriteLine("YDWG format detected");
                        return FileFormat.YDWG;
                    }
                    else if (line.StartsWith(";$FILEVERSION=") || line.StartsWith(";$STARTTIME="))
                    {
                        // PCAN-View: Look for PCAN-View header or message format
                        Debug.WriteLine("PCAN-View format detected");
                        return FileFormat.PCANView;
                    }
                    else if (Regex.IsMatch(line, @"^\s*(\((?<timestamp>[\d.]+)\)\s+)?\S+\s+[0-9A-F]+\s+\[\d+\]\s+([0-9A-F]{2}\s*)+$"))
                    {
                        // candump log format: optional timestamp + interface + CAN ID + [length] + data bytes
                        Debug.WriteLine("CanDump spaced-byte format detected");
                        return FileFormat.CanDump2;
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to detect file format: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }

            return FileFormat.Unknown; // Default to unknown format
        }

        public static bool ContainsPreassembledPgnPayloads(FileFormat format, IReadOnlyList<Nmea2000Record>? records = null)
        {
            if (format != FileFormat.ActisenseEbl)
            {
                return false;
            }

            return records?.Any(record => !record.IsRawCanFrame) == true;
        }

        public static List<Nmea2000Record> LoadTwoCanCsv(string filePath, IProgress<FileLoadProgress>? progress = null)
        {
            var records = new List<Nmea2000Record>(EstimateRecordCapacity(filePath, 56));

            using (var reader = new StreamReader(filePath))
            {
                var fileLength = reader.BaseStream.Length;
                var lastReportedPercent = -1;
                string? headerLine = reader.ReadLine(); // Read the header
                if (headerLine == null) throw new Exception("File is empty.");

                // Validate header format
                var headers = headerLine.Split(',').Select(h => h.Trim()).ToArray();
                if (!headers.Contains("Source") || !headers.Contains("Destination") || !headers.Contains("PGN") || !headers.Contains("Priority"))
                {
                    throw new Exception("Invalid CSV format. Required columns: Source, Destination, PGN, Priority, D1-D8.");
                }

                // Read and parse the rest of the file
                while (!reader.EndOfStream)
                {
                    var line = reader.ReadLine();
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    ReportReadProgress(progress, "Loading TwoCan CSV records...", reader.BaseStream.Position, fileLength, ref lastReportedPercent);

                    var values = line.Split(',').Select(v => v.Trim()).ToArray();
                    if (values.Length < 12) continue; // Ensure there are enough columns (D1-D8)

                    records.Add(CreateRecord(
                        timestamp: null,
                        priority: values[3],
                        pgn: values[2],
                        source: values[0],
                        destination: values[1],
                        payloadBytes: values.Skip(4).Take(8).Select(ParseHexByte).ToArray()));
                }
            }

            return records;
        }

        public static List<Nmea2000Record> LoadCanDump1(string filePath, IProgress<FileLoadProgress>? progress = null)
        {
            var records = new List<Nmea2000Record>(EstimateRecordCapacity(filePath, 36));

            // Regular expression to match the log format
            var regex = new Regex(@"\((?<timestamp>[\d.]+)\)\s+(?<interface>\S+)\s+(?<canId>[0-9A-F]+)#(?<data>[0-9A-F]*)");

            using var reader = new StreamReader(filePath);
            var fileLength = reader.BaseStream.Length;
            var lastReportedPercent = -1;

            while (!reader.EndOfStream)
            {
                var line = reader.ReadLine();
                if (line == null)
                {
                    break;
                }

                ReportReadProgress(progress, "Loading candump records...", reader.BaseStream.Position, fileLength, ref lastReportedPercent);
                // Some saved captures contain adjacent records without a newline.
                // Each timestamp/interface/identifier prefix establishes a new frame.
                foreach (Match match in regex.Matches(line))
                {
                    try
                    {
                        var timestamp = double.Parse(match.Groups["timestamp"].Value, CultureInfo.InvariantCulture);
                        var datetime = DateTimeOffset.FromUnixTimeSeconds((long)timestamp)
                            .AddMilliseconds((timestamp % 1) * 1000);

                        var canId = int.Parse(match.Groups["canId"].Value, NumberStyles.HexNumber);
                        var data = ParseCompactHexPayload(match.Groups["data"].Value);

                        records.Add(CreateRecordFromCanFrame(datetime.ToString("o"), canId, data));
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Failed to parse line: {line}. Error: {ex.Message}");
                    }
                }
            }

            return records;
        }

        public static List<Nmea2000Record> LoadCanDump2(string filePath, IProgress<FileLoadProgress>? progress = null)
        {
            var records = new List<Nmea2000Record>(EstimateRecordCapacity(filePath, 52));

            // candump log format with spaced bytes, with or without a leading timestamp.
            var regex = new Regex(@"^\s*(\((?<timestamp>[\d.]+)\)\s+)?(?<interface>\S+)\s+(?<canId>[0-9A-F]+)\s+\[(?<length>\d+)\]\s+(?<data>([0-9A-F]{2}\s*)+)$");

            using var reader = new StreamReader(filePath);
            var fileLength = reader.BaseStream.Length;
            var lastReportedPercent = -1;

            while (!reader.EndOfStream)
            {
                var line = reader.ReadLine();
                if (line == null)
                {
                    break;
                }

                ReportReadProgress(progress, "Loading candump records...", reader.BaseStream.Position, fileLength, ref lastReportedPercent);
                var match = regex.Match(line);
                if (!match.Success) continue;

                try
                {
                    string? formattedTimestamp = null;
                    if (match.Groups["timestamp"].Success)
                    {
                        var timestamp = double.Parse(match.Groups["timestamp"].Value, CultureInfo.InvariantCulture);
                        var datetime = DateTimeOffset.FromUnixTimeSeconds((long)timestamp)
                            .AddMilliseconds((timestamp % 1) * 1000);
                        formattedTimestamp = datetime.ToString("o");
                    }

                    var canId = int.Parse(match.Groups["canId"].Value, NumberStyles.HexNumber);
                    var data = match.Groups["data"].Value
                        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Select(ParseHexByte)
                        .ToArray();

                    records.Add(CreateRecordFromCanFrame(formattedTimestamp, canId, data));
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Failed to parse line: {line}. Error: {ex.Message}");
                }
            }

            return records;
        }

        public static List<Nmea2000Record> LoadActisense(string filePath, IProgress<FileLoadProgress>? progress = null)
        {
            var records = new List<Nmea2000Record>(EstimateRecordCapacity(filePath, 52));
            // TwoCan's timestamped frame export has five metadata columns and
            // eight data bytes. Standard Actisense text adds a decimal length.
            // Use evidence from the file rather than interpreting its first
            // byte as a length independently on each row.
            var sample = File.ReadLines(filePath)
                .Where(line => !string.IsNullOrWhiteSpace(line))
                .Take(1000)
                .Select(line => line.Split(',').Select(value => value.Trim()).ToArray())
                .ToArray();
            var rawFrameExport = sample.Length > 0 &&
                sample.All(values => values.Length == 13 &&
                    values.Skip(5).All(value => Regex.IsMatch(value, @"^(?:0[xX])?[0-9a-fA-F]{2}$"))) &&
                sample.Any(values => !int.TryParse(values[5], NumberStyles.None, CultureInfo.InvariantCulture, out var length) || length > 223);

            using (var reader = new StreamReader(filePath))
            {
                var fileLength = reader.BaseStream.Length;
                var lastReportedPercent = -1;
                var lineNumber = 0;
                while (!reader.EndOfStream)
                {
                    var line = reader.ReadLine();
                    lineNumber++;
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    ReportReadProgress(progress, "Loading Actisense records...", reader.BaseStream.Position, fileLength, ref lastReportedPercent);

                    var values = line.Split(',').Select(v => v.Trim()).ToArray();
                    if (values.Length < 6)
                        throw new InvalidDataException($"Actisense text line {lineNumber} is missing metadata or data columns.");
                    var payloadOffset = rawFrameExport ? 5 : 6;
                    if (rawFrameExport)
                    {
                        if (values.Length != 13)
                            throw new InvalidDataException($"Actisense frame-export line {lineNumber} must contain eight data bytes.");
                    }
                    else if (!int.TryParse(values[5], NumberStyles.None, CultureInfo.InvariantCulture, out var declaredLength) ||
                             declaredLength < 0 || declaredLength > 223 || values.Length - payloadOffset != declaredLength)
                        throw new InvalidDataException($"Actisense text line {lineNumber} has an invalid byte count or a truncated payload.");

                    // Parse the record
                    var record = CreateRecord(
                        timestamp: values[0],
                        priority: values[1],
                        pgn: values[2],
                        source: values[3],
                        destination: values[4],
                        payloadBytes: values.Skip(payloadOffset).Select(ParseHexByte).ToArray());
                    record.IsRawCanFrame = rawFrameExport;
                    records.Add(record);
                }
            }

            return records;
        }

        public static List<Nmea2000Record> LoadActisenseEbl(string filePath, IProgress<FileLoadProgress>? progress = null,
            ICollection<CaptureImportIssue>? importIssues = null)
        {
            progress?.Report(new FileLoadProgress
            {
                Stage = "Reading File",
                Message = "Loading Actisense EBL records...",
                Percent = 10
            });

            var frames = ActisenseEblParser.ParseFile(filePath, out var issues);
            foreach (var issue in issues)
                importIssues?.Add(issue);
            var records = new List<Nmea2000Record>(frames.Count);

            foreach (var frame in frames)
            {
                var record = CreateRecord(
                    timestamp: ActisenseEblParser.FormatTimestamp(frame.Timestamp),
                    priority: frame.Priority.ToString(CultureInfo.InvariantCulture),
                    pgn: frame.Pgn.ToString(CultureInfo.InvariantCulture),
                    source: frame.Source.ToString(CultureInfo.InvariantCulture),
                    destination: frame.Destination.ToString(CultureInfo.InvariantCulture),
                    payloadBytes: frame.Data);
                record.IsRawCanFrame = frame.IsRawCanFrame;
                records.Add(record);
            }

            progress?.Report(new FileLoadProgress
            {
                Stage = "Reading File",
                Message = $"{records.Count:N0} Actisense EBL records parsed",
                Percent = 75
            });

            return records;
        }

        public static List<Nmea2000Record> LoadYDWGLog(string filePath, IProgress<FileLoadProgress>? progress = null)
        {
            var records = new List<Nmea2000Record>(EstimateRecordCapacity(filePath, 44));

            using (var reader = new StreamReader(filePath))
            {
                var fileLength = reader.BaseStream.Length;
                var lastReportedPercent = -1;
                while (!reader.EndOfStream)
                {
                    var line = reader.ReadLine();
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    ReportReadProgress(progress, "Loading YDWG records...", reader.BaseStream.Position, fileLength, ref lastReportedPercent);

                    try
                    {
                        // Parse YDWG log line
                        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length < 3) throw new Exception("Invalid YDWG log format.");

                        string timestamp = parts[0];
                        int canId = int.Parse(parts[2], NumberStyles.HexNumber);
                        var dataBytes = parts.Skip(3).Select(ParseHexByte).ToArray();

                        records.Add(CreateRecordFromCanFrame(timestamp, canId, dataBytes));
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Failed to parse line: {line}. Error: {ex.Message}");
                    }
                }
            }

            return records;
        }
        public static List<Nmea2000Record> LoadPCANView(string filePath, IProgress<FileLoadProgress>? progress = null)
        {
            var records = new List<Nmea2000Record>(EstimateRecordCapacity(filePath, 56));
            DateTime? captureStart = null;

            using (var reader = new StreamReader(filePath))
            {
                var fileLength = reader.BaseStream.Length;
                var lastReportedPercent = -1;
                var regex = new Regex(@"^\s*(?<index>\d+)\)\s+(?<timeOffset>[\d.]+)\s+(?<direction>Rx|Tx)\s+(?<canId>[0-9A-F]{8})\s+(?<dlc>\d)\s+(?<data>.+)$");
                while (!reader.EndOfStream)
                {
                    var line = reader.ReadLine();
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    ReportReadProgress(progress, "Loading PCAN-View records...", reader.BaseStream.Position, fileLength, ref lastReportedPercent);

                    try
                    {
                        // Match log lines with PCAN-View format
                        var match = regex.Match(line);

                        if (!match.Success)
                        {
                            const string startMarker = ";$STARTTIME=";
                            if (line.StartsWith(startMarker, StringComparison.Ordinal) &&
                                double.TryParse(line[startMarker.Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out var serialDate))
                                captureStart = DateTime.FromOADate(serialDate);
                            continue;
                        }

                        // Extract data
                        var offsetMilliseconds = decimal.Parse(match.Groups["timeOffset"].Value, CultureInfo.InvariantCulture);
                        var offsetTicks = checked((long)(offsetMilliseconds * TimeSpan.TicksPerMillisecond));
                        // The header's OLE date is the recorded local clock, with no
                        // timezone supplied. Keep that clock unzoned and add milliseconds.
                        string timeOffset = captureStart.HasValue
                            ? captureStart.Value.AddTicks(offsetTicks).ToString("o", CultureInfo.InvariantCulture)
                            : ((decimal)offsetTicks / TimeSpan.TicksPerSecond).ToString("0.#######", CultureInfo.InvariantCulture);
                        string canIdHex = match.Groups["canId"].Value;
                        int dlc = int.Parse(match.Groups["dlc"].Value);
                        var dataBytes = match.Groups["data"].Value
                            .Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
                            .Take(dlc)
                            .Select(ParseHexByte)
                            .ToArray();

                        int canId = int.Parse(canIdHex, NumberStyles.HexNumber);
                        var record = CreateRecordFromCanFrame(timeOffset, canId, dataBytes);
                        record.TimestampIsRelative = !captureStart.HasValue;
                        records.Add(record);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Failed to parse line: {line}. Error: {ex.Message}");
                    }
                }
            }

            return records;
        }

        private static bool IsBinaryYDFormat(string filePath)
        {
            try
            {
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read))
                using (var reader = new BinaryReader(fs))
                {
                    if (fs.Length < 16) return false; // File must be at least one record (16 bytes) long

                    byte[] firstRecord = reader.ReadBytes(16);

                    if (firstRecord.Length < 16) return false;

                    // Check if position 4-7 (Message Identifier) is 0xFFFFFFFF (Service Record)
                    uint messageId = BitConverter.ToUInt32(firstRecord, 4);
                    if (messageId != 0xFFFFFFFF)
                        return false;

                    // Check if data field (position 8-15) contains "YDVR v05"
                    string dataString = Encoding.ASCII.GetString(firstRecord, 8, 8).TrimEnd('\0');
                    return dataString.StartsWith("YDVR v05");
                }
            }
            catch
            {
                return false;
            }
        }

        public static List<Nmea2000Record> LoadYDBinary(string filePath, IProgress<FileLoadProgress>? progress = null)
        {
            var records = new List<Nmea2000Record>(EstimateBinaryRecordCapacity(filePath, 16));

            try
            {
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read))
                using (var reader = new BinaryReader(fs))
                {
                    var lastReportedPercent = -1;
                    while (reader.BaseStream.Position < reader.BaseStream.Length)
                    {
                        ReportReadProgress(progress, "Loading Yacht Devices binary records...", reader.BaseStream.Position, reader.BaseStream.Length, ref lastReportedPercent);
                        byte[] recordBytes = reader.ReadBytes(16);
                        if (recordBytes.Length < 16) break; // Ensure full record read

                        // Extract fields from the binary record
                        ushort header = BitConverter.ToUInt16(recordBytes, 0);
                        ushort timeInMs = BitConverter.ToUInt16(recordBytes, 2);
                        uint messageId = BitConverter.ToUInt32(recordBytes, 4);
                        byte[] data = recordBytes.Skip(8).Take(8).ToArray();

                        // Decode header fields
                        bool is11BitId = (header & 0x8000) != 0;
                        bool isTx = (header & 0x4000) != 0;
                        int dataLength = ((header >> 12) & 0x07) + 1; // Values 0-7 map to 1-8 bytes
                        int interfaceId = (header & 0x0800) != 0 ? 1 : 0;
                        int timestampMinutes = header & 0x03FF; // 10-bit timestamp in minutes

                        // Convert timestamp
                        string timestamp = $"{timestampMinutes:D4}:{timeInMs:D5}"; // Example format: "0345:01234"

                        // Extract PGN, Source, Destination
                        uint pgn;
                        int source, destination, priority;

                        if (is11BitId)
                        {
                            // 11-bit identifier case (usually not PGN-based)
                            pgn = messageId & 0x07FF;
                            source = -1;
                            destination = -1;
                            priority = -1;
                        }
                        else
                        {
                            // 29-bit identifier
                            priority = (int)((messageId >> 26) & 0x07);
                            pgn = (messageId >> 8) & 0x3FFFF; // Extract PGN (18 bits, including data page)
                            destination = (int)((messageId >> 8) & 0xFF);
                            source = (int)(messageId & 0xFF);

                            var pf = (int)((pgn >> 8) & 0xFF);
                            if (pf < 0xF0)
                            {
                                pgn &= 0x3FF00;
                            }
                        }

                        if (pgn == 126996)
                            Debug.WriteLine($"Data Length: {dataLength}");
                        
                        // Format data bytes as a space-separated hex string
                        records.Add(CreateRecord(
                            timestamp: timestamp,
                            priority: priority.ToString(),
                            pgn: pgn.ToString(),
                            source: source.ToString(),
                            destination: destination.ToString(),
                            payloadBytes: data.Take(dataLength).ToArray()));
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to load binary CAN file: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }

            return records;
        }

        public static List<Nmea2000Record> LoadYDCsv(string filePath, IProgress<FileLoadProgress>? progress = null)
        {
            var records = new List<Nmea2000Record>(EstimateRecordCapacity(filePath, 64));

            using (var reader = new StreamReader(filePath))
            {
                var fileLength = reader.BaseStream.Length;
                var lastReportedPercent = -1;
                string? headerLine = reader.ReadLine(); // Read the header
                if (headerLine == null) throw new Exception("File is empty.");

                // Validate header format
                var headers = headerLine.Split(',').Select(h => h.Trim()).ToArray();
                if (!headers.SequenceEqual(new[] { "Time", "CAN", "Dir", "Bit", "ID(hex)", "DLC", "D0", "D1", "D2", "D3", "D4", "D5", "D6", "D7" }))
                {
                    throw new Exception("Invalid CSV format. Expected columns: Time, CAN, Dir, Bit, ID(hex), DLC, D0-D7.");
                }

                // Read and parse the rest of the file
                while (!reader.EndOfStream)
                {
                    var line = reader.ReadLine();
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    ReportReadProgress(progress, "Loading Yacht Devices CSV records...", reader.BaseStream.Position, fileLength, ref lastReportedPercent);

                    var values = line.Split(',').Select(v => v.Trim()).ToArray();
                    if (values.Length < 7) continue; // Ensure there are enough columns

                    // Extract fields
                    string timestamp = values[0];
                    string canInterface = values[1];
                    string direction = values[2];
                    int bitType = int.Parse(values[3]); // 11-bit or 29-bit identifier
                    uint canId = uint.Parse(values[4], System.Globalization.NumberStyles.HexNumber);
                    int dlc = int.Parse(values[5]);

                    // Ensure DLC is within valid range (1-8)
                    if (dlc < 1 || dlc > 8) continue;

                    // Extract data bytes
                    var payloadBytes = values.Skip(6).Take(dlc).Select(ParseHexByte).ToArray();

                    if (bitType == 29)
                    {
                        records.Add(CreateRecordFromCanFrame(timestamp, unchecked((int)canId), payloadBytes));
                    }
                    else
                    {
                        records.Add(CreateRecord(
                            timestamp: timestamp,
                            priority: "-",
                            pgn: canId.ToString(),
                            source: "-",
                            destination: "-",
                            payloadBytes: payloadBytes));
                    }
                }
            }
            return records;
        }

        private static bool IsActisenseEblFormat(string filePath)
        {
            if (!string.Equals(Path.GetExtension(filePath), ".ebl", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            try
            {
                Span<byte> header = stackalloc byte[32];
                using var stream = File.OpenRead(filePath);
                var bytesRead = stream.Read(header);
                var end = Math.Min(bytesRead - 1, header.Length - 1);

                for (var i = 0; i < end; i++)
                {
                    if (header[i] == 0x1B && header[i + 1] == 0x01)
                    {
                        return true;
                    }
                }
            }
            catch
            {
                return false;
            }

            return false;
        }

        private static Nmea2000Record CreateRecord(string? timestamp, string priority, string pgn, string source, string destination, byte[] payloadBytes)
        {
            return new Nmea2000Record
            {
                Timestamp = timestamp,
                Priority = priority,
                PGN = pgn,
                Source = source,
                Destination = destination,
                PayloadBytes = payloadBytes,
                Description = "Unknown PGN",
                Type = "Unknown"
            };
        }

        internal static Nmea2000Record CreateRecordFromCanFrame(string? timestamp, int canId, byte[] payloadBytes)
        {
            var priority = (canId >> 26) & 0x7;
            var source = canId & 0xFF;
            var pgn = (canId >> 8) & 0x3FFFF;
            var destination = 255;

            var pf = (pgn >> 8) & 0xFF;
            if (pf < 0xF0)
            {
                destination = pgn & 0xFF;
                pgn &= 0x3FF00;
            }

            return CreateRecord(
                timestamp,
                priority.ToString(CultureInfo.InvariantCulture),
                pgn.ToString(CultureInfo.InvariantCulture),
                source.ToString(CultureInfo.InvariantCulture),
                destination.ToString(CultureInfo.InvariantCulture),
                payloadBytes);
        }

        private static byte ParseHexByte(string hex)
        {
            var span = hex.AsSpan();
            if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                span = span[2..];
            }

            return ParseHexByte(span);
        }

        private static byte[] ParseCompactHexPayload(string hexPayload)
        {
            if (string.IsNullOrWhiteSpace(hexPayload))
            {
                return Array.Empty<byte>();
            }

            var span = hexPayload.AsSpan().Trim();
            var bytes = new byte[span.Length / 2];
            for (var i = 0; i < bytes.Length; i++)
            {
                bytes[i] = ParseHexByte(span.Slice(i * 2, 2));
            }

            return bytes;
        }

        private static byte ParseHexByte(ReadOnlySpan<char> hex)
        {
            return byte.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        private static int EstimateRecordCapacity(string filePath, int averageBytesPerRecord)
        {
            if (averageBytesPerRecord <= 0)
            {
                return 256;
            }

            try
            {
                var fileLength = new FileInfo(filePath).Length;
                return (int)Math.Clamp(fileLength / averageBytesPerRecord, 256, int.MaxValue);
            }
            catch
            {
                return 256;
            }
        }

        private static int EstimateBinaryRecordCapacity(string filePath, int bytesPerRecord)
        {
            if (bytesPerRecord <= 0)
            {
                return 256;
            }

            try
            {
                var fileLength = new FileInfo(filePath).Length;
                return (int)Math.Clamp(fileLength / bytesPerRecord, 256, int.MaxValue);
            }
            catch
            {
                return 256;
            }
        }

        private static void ReportReadProgress(
            IProgress<FileLoadProgress>? progress,
            string message,
            long position,
            long length,
            ref int lastReportedPercent)
        {
            if (progress == null || length <= 0)
            {
                return;
            }

            var filePercent = (int)Math.Clamp(position * 100L / length, 0, 100);
            if (filePercent <= lastReportedPercent)
            {
                return;
            }

            lastReportedPercent = filePercent;
            var scaledPercent = LoadPercentStart + ((LoadPercentEnd - LoadPercentStart) * filePercent / 100.0);
            progress.Report(new FileLoadProgress
            {
                Stage = "Reading File",
                Message = message,
                Percent = scaledPercent
            });
        }
    }
}
