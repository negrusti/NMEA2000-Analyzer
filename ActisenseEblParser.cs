using System.Globalization;
using System.IO;

namespace NMEA2000Analyzer
{
    internal sealed record CaptureImportIssue(long FileOffset, string Message);

    internal enum ActisenseEblDirection
    {
        Received,
        Transmitted
    }

    internal sealed record ActisenseEblFrame
    {
        public DateTime Timestamp { get; init; }
        public ActisenseEblDirection Direction { get; init; }
        public bool IsRawCanFrame { get; init; }
        public byte Priority { get; init; }
        public uint Pgn { get; init; }
        public byte Destination { get; init; }
        public byte Source { get; init; }
        public uint RelativeTimestampMs { get; init; }
        public byte[] Data { get; init; } = Array.Empty<byte>();
    }

    internal static class ActisenseEblParser
    {
        private const byte Esc = 0x1B;
        private const byte EscStart = 0x01;
        private const byte EscEnd = 0x0A;

        private const byte Dle = 0x10;
        private const byte Stx = 0x02;
        private const byte Etx = 0x03;

        private const byte CmdRx = 0x93;
        private const byte CmdTx = 0x94;
        private const byte EblTimeUtc = 0x03;
        private const byte EblRawCanFrame = 0x07;

        private sealed class EblRecordBuffer
        {
            public required int FileOffset { get; init; }
            public List<byte> Bytes { get; } = new(24);
        }

        private sealed class N2kStreamState
        {
            public List<byte> Message { get; } = new(32);
            public bool InMessage;
            public bool DlePending;
        }

        private static bool CanResumeBstRecord(List<byte> bytes)
        {
            return bytes.Count == 0 || bytes[0] == EblRawCanFrame &&
                (bytes.Count == 1 || bytes[1] == 0x95 &&
                 (bytes.Count == 2 || bytes[2] is >= 7 and <= 14 && bytes.Count <= bytes[2] + 3));
        }

        public static List<ActisenseEblFrame> ParseFile(string path)
        {
            return Parse(File.ReadAllBytes(path));
        }

        public static List<ActisenseEblFrame> ParseFile(string path, out List<CaptureImportIssue> issues)
        {
            return Parse(File.ReadAllBytes(path), out issues);
        }

        public static List<ActisenseEblFrame> Parse(byte[] raw)
        {
            return Parse(raw, out _);
        }

        public static List<ActisenseEblFrame> Parse(byte[] raw, out List<CaptureImportIssue> issues)
        {
            issues = new List<CaptureImportIssue>();
            var output = new List<ActisenseEblFrame>();
            var decoded = new byte[raw.Length];
            var segments = new List<(int Start, int Length, bool IsEbl, byte EblType)>();

            var writePosition = 0;
            var segmentStart = 0;
            var escapePending = false;
            var records = new Stack<EblRecordBuffer>();

            for (var i = 0; i < raw.Length; i++)
            {
                var value = raw[i];

                if (escapePending)
                {
                    escapePending = false;
                    switch (value)
                    {
                        case Esc:
                            if (records.Count > 0)
                                records.Peek().Bytes.Add(Esc);
                            else
                                decoded[writePosition++] = Esc;
                            break;

                        case EscStart:
                            if (records.Count > 0)
                            {
                                // EBL metadata can interrupt a length-delimited BST-95
                                // frame. Suspend it until the metadata record ends.
                                if (records.Count >= 2 || !CanResumeBstRecord(records.Peek().Bytes))
                                {
                                    issues.Add(new CaptureImportIssue(records.Last().FileOffset,
                                        "Incomplete EBL record interrupted by another record; skipped."));
                                    records.Clear();
                                }
                            }
                            else
                            {
                                var nonEblLength = writePosition - segmentStart;
                                if (nonEblLength > 0)
                                {
                                    segments.Add((segmentStart, nonEblLength, false, 0));
                                }

                            }
                            segmentStart = writePosition;
                            records.Push(new EblRecordBuffer { FileOffset = i - 1 });
                            break;

                        case EscEnd:
                            if (records.Count > 0)
                            {
                                var record = records.Pop();
                                var recordLength = record.Bytes.Count;
                                var recordType = recordLength > 0 ? record.Bytes[0] : (byte)0;
                                if (records.Count > 0 &&
                                    !((recordType == 1 && recordLength == 5) ||
                                      (recordType == EblTimeUtc && recordLength == 9)))
                                {
                                    issues.Add(new CaptureImportIssue(records.Last().FileOffset,
                                        "Unexpected record inside an incomplete BST frame; incomplete frame skipped."));
                                    records.Clear();
                                }
                                var validBst = recordType != EblRawCanFrame || recordLength == 1 ||
                                    (recordLength >= 10 && CanResumeBstRecord(record.Bytes) &&
                                     recordLength == record.Bytes[2] + 3 &&
                                     ReadUInt32LittleEndian(record.Bytes.ToArray(), 5) <= 0x1FFFFFFF);
                                var validUtc = recordType != EblTimeUtc || recordLength == 9 &&
                                    ReadUInt64LittleEndian(record.Bytes.ToArray(), 1) <=
                                    (ulong)(DateTime.MaxValue.Ticks - DateTime.FromFileTimeUtc(0).Ticks);
                                if (!validUtc)
                                    issues.Add(new CaptureImportIssue(record.FileOffset,
                                        "Invalid UTC timestamp record in EBL capture; timestamp ignored."));
                                else if (!validBst)
                                    issues.Add(new CaptureImportIssue(record.FileOffset,
                                        "Invalid BST-95 command, length or CAN identifier; skipped."));
                                else
                                {
                                    record.Bytes.CopyTo(decoded, writePosition);
                                    segments.Add((writePosition, recordLength, true, recordType));
                                    writePosition += recordLength;
                                }
                                segmentStart = writePosition;
                            }
                            break;
                        default:
                            if (records.Count > 0)
                            {
                                issues.Add(new CaptureImportIssue(records.Last().FileOffset,
                                    $"Invalid EBL escape at file offset {i - 1}; incomplete record skipped."));
                                records.Clear();
                            }
                            break;
                    }
                }
                else if (value == Esc)
                {
                    escapePending = true;
                }
                else
                {
                    if (records.Count > 0)
                        records.Peek().Bytes.Add(value);
                    else
                        decoded[writePosition++] = value;
                }
            }

            var tailLength = writePosition - segmentStart;
            if (records.Count > 0)
                issues.Add(new CaptureImportIssue(records.Last().FileOffset, "Unterminated EBL record at end of capture; skipped."));
            if (tailLength > 0)
            {
                segments.Add((segmentStart, tailLength, false, 0));
            }

            var hasAnchor = false;
            var anchorUtc = DateTime.MinValue;
            uint anchorRelativeMs = 0;
            var anchorRelativeSet = false;
            var n2kState = new N2kStreamState();
            var bstClockSet = false;
            var bstClockUtc = DateTime.MinValue;
            ushort bstPreviousTick = 0;
            long bstElapsedMs = 0;

            foreach (var segment in segments)
            {
                if (segment.IsEbl)
                {
                    if (segment.EblType == EblTimeUtc && segment.Length >= 9)
                    {
                        var fileTime = ReadUInt64LittleEndian(decoded, segment.Start + 1);
                        anchorUtc = DateTime.FromFileTimeUtc((long)fileTime);
                        hasAnchor = true;
                        anchorRelativeSet = false;
                    }
                    else if (segment.EblType == EblRawCanFrame)
                    {
                        if (segment.Length == 1)
                            continue;
                        var frame = DecodeRawCanFrame(
                            decoded,
                            segment.Start,
                            segment.Length,
                            DateTime.MinValue);

                        if (frame != null)
                        {
                            var tick = (ushort)frame.RelativeTimestampMs;
                            if (!bstClockSet)
                            {
                                bstClockSet = true;
                                bstClockUtc = hasAnchor ? anchorUtc : DateTime.MinValue;
                            }
                            else
                                bstElapsedMs += (ushort)(tick - bstPreviousTick);
                            bstPreviousTick = tick;
                            var timestamp = bstClockUtc == DateTime.MinValue ? DateTime.MinValue : bstClockUtc.AddMilliseconds(bstElapsedMs);

                            frame = frame with { Timestamp = timestamp };
                            output.Add(frame);
                        }
                    }

                    continue;
                }

                ParseN2kSegment(
                    decoded,
                    segment.Start,
                    segment.Length,
                    hasAnchor,
                    anchorUtc,
                    ref anchorRelativeMs,
                    ref anchorRelativeSet,
                    output,
                    n2kState);
            }

            return output;
        }

        private static void ParseN2kSegment(
            byte[] decoded,
            int start,
            int length,
            bool hasAnchor,
            DateTime anchorUtc,
            ref uint anchorRelativeMs,
            ref bool anchorRelativeSet,
            List<ActisenseEblFrame> output,
            N2kStreamState state)
        {
            var end = start + length;
            for (var position = start; position < end; position++)
            {
                var value = decoded[position];
                var complete = false;
                if (state.DlePending)
                {
                    state.DlePending = false;
                    if (value == Stx)
                    {
                        state.Message.Clear();
                        state.InMessage = true;
                    }
                    else if (value == Dle && state.InMessage)
                        state.Message.Add(Dle);
                    else
                    {
                        complete = value == Etx && state.InMessage;
                        state.InMessage = false;
                    }
                }
                else if (value == Dle)
                    state.DlePending = true;
                else if (state.InMessage)
                    state.Message.Add(value);
                if (state.Message.Count > 258)
                {
                    state.InMessage = false;
                    state.Message.Clear();
                }
                var message = state.Message;
                if (!complete || message.Count < 3 || !VerifyChecksum(message))
                {
                    continue;
                }

                var declaredLength = message[1];
                if (message.Count != 2 + declaredLength + 1)
                {
                    continue;
                }

                if (message[0] == CmdRx)
                {
                    var frame = DecodeRxFrame(message);
                    if (frame == null)
                    {
                        continue;
                    }

                    DateTime timestamp;
                    if (!hasAnchor)
                    {
                        timestamp = DateTime.MinValue;
                    }
                    else
                    {
                        if (!anchorRelativeSet)
                        {
                            anchorRelativeMs = frame.RelativeTimestampMs;
                            anchorRelativeSet = true;
                        }

                        timestamp = anchorUtc.AddMilliseconds(unchecked((int)(frame.RelativeTimestampMs - anchorRelativeMs)));
                    }

                    output.Add(frame with { Timestamp = timestamp });
                }
                else if (message[0] == CmdTx)
                {
                    var frame = DecodeTxFrame(message);
                    if (frame != null)
                    {
                        output.Add(frame with { Timestamp = hasAnchor ? anchorUtc : DateTime.MinValue });
                    }
                }
            }
        }

        private static ActisenseEblFrame? DecodeRawCanFrame(byte[] decoded, int start, int length, DateTime timestamp)
        {
            if (length < 10 || decoded[start] != EblRawCanFrame || decoded[start + 1] != 0x95 ||
                decoded[start + 2] is < 7 or > 14 || length != decoded[start + 2] + 3)
            {
                return null;
            }

            // BST-95 is command, byte count, uint16 milliseconds, CAN ID, data.
            var relativeTimestamp = (uint)(decoded[start + 3] | (decoded[start + 4] << 8));
            var canId = ReadUInt32LittleEndian(decoded, start + 5);
            var dataLength = length - 9;
            var data = new byte[dataLength];
            Array.Copy(decoded, start + 9, data, 0, dataLength);

            var priority = (byte)((canId >> 26) & 0x7);
            var source = (byte)(canId & 0xFF);
            var pgn = (canId >> 8) & 0x3FFFF;
            var destination = (byte)0xFF;
            var pf = (pgn >> 8) & 0xFF;
            if (pf < 0xF0)
            {
                destination = (byte)(pgn & 0xFF);
                pgn &= 0x3FF00;
            }

            return new ActisenseEblFrame
            {
                Timestamp = timestamp,
                Direction = ActisenseEblDirection.Received,
                IsRawCanFrame = true,
                Priority = priority,
                Pgn = pgn,
                Destination = destination,
                Source = source,
                RelativeTimestampMs = relativeTimestamp,
                Data = data
            };
        }

        private static ActisenseEblFrame? DecodeRxFrame(List<byte> message)
        {
            if (message.Count < 14)
            {
                return null;
            }

            var dataLength = message[12];
            var dataEnd = 13 + dataLength;
            if (dataEnd != message.Count - 1)
            {
                return null;
            }

            var data = new byte[dataLength];
            for (var i = 0; i < dataLength; i++)
            {
                data[i] = message[13 + i];
            }

            return new ActisenseEblFrame
            {
                Timestamp = DateTime.MinValue,
                Direction = ActisenseEblDirection.Received,
                IsRawCanFrame = false,
                Priority = message[2],
                Pgn = (uint)(message[3] | (message[4] << 8) | (message[5] << 16)),
                Destination = message[6],
                Source = message[7],
                RelativeTimestampMs = (uint)(message[8] | (message[9] << 8) | (message[10] << 16) | (message[11] << 24)),
                Data = data
            };
        }

        private static ActisenseEblFrame? DecodeTxFrame(List<byte> message)
        {
            if (message.Count < 9)
            {
                return null;
            }

            var dataLength = message.Count - 9;
            var data = new byte[Math.Max(0, dataLength)];
            for (var i = 0; i < dataLength; i++)
            {
                data[i] = message[8 + i];
            }

            return new ActisenseEblFrame
            {
                Timestamp = DateTime.MinValue,
                Direction = ActisenseEblDirection.Transmitted,
                IsRawCanFrame = false,
                Priority = message[2],
                Pgn = (uint)(message[3] | (message[4] << 8) | (message[5] << 16)),
                Destination = message[6],
                Source = message[7],
                RelativeTimestampMs = 0,
                Data = data
            };
        }

        private static bool VerifyChecksum(List<byte> message)
        {
            byte checksum = 0;
            foreach (var value in message)
            {
                checksum += value;
            }

            return checksum == 0;
        }

        private static uint ReadUInt32LittleEndian(byte[] buffer, int offset)
        {
            if (offset + 4 > buffer.Length)
            {
                return 0;
            }

            return (uint)buffer[offset]
                | ((uint)buffer[offset + 1] << 8)
                | ((uint)buffer[offset + 2] << 16)
                | ((uint)buffer[offset + 3] << 24);
        }

        private static ulong ReadUInt64LittleEndian(byte[] buffer, int offset)
        {
            if (offset + 8 > buffer.Length)
            {
                return 0;
            }

            return (ulong)buffer[offset]
                | ((ulong)buffer[offset + 1] << 8)
                | ((ulong)buffer[offset + 2] << 16)
                | ((ulong)buffer[offset + 3] << 24)
                | ((ulong)buffer[offset + 4] << 32)
                | ((ulong)buffer[offset + 5] << 40)
                | ((ulong)buffer[offset + 6] << 48)
                | ((ulong)buffer[offset + 7] << 56);
        }

        public static string? FormatTimestamp(DateTime timestamp)
        {
            return timestamp == DateTime.MinValue
                ? null
                : timestamp.ToString("o", CultureInfo.InvariantCulture);
        }
    }
}
