using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;

namespace NMEA2000Analyzer
{
    public static partial class PgnDefinitions
    {
        // Read layouts whose physical offsets depend on conditions, referenced lengths,
        // or two consecutive repeated sets. References are field orders, never names.
        private static JsonObject DecodeSequentialCanboatLayout(byte[] data, Canboat.Pgn definition)
        {
            ArgumentNullException.ThrowIfNull(data);
            var result = new JsonObject
            {
                ["PGN"] = definition.PGN, ["Description"] = definition.Description,
                ["Type"] = definition.Type, ["Fields"] = new JsonArray()
            };
            var warnings = new JsonArray();
            AddPayloadLengthWarning(data, definition, warnings);
            var raw = new Dictionary<int, ulong>();
            var cursor = 0;
            var stop = false;
            var repeatedSeen = false;
            Canboat.Field? dynamicKey = null;
            Canboat.Pgn? target = null;
            int? parameter = null;

            bool Included(Canboat.Field field)
            {
                if (string.IsNullOrEmpty(field.Condition)) return true;
                if (field.Condition != "PGNIsProprietary")
                    throw new NotSupportedException($"Unsupported condition '{field.Condition}'.");
                var pgnField = definition.Fields.FirstOrDefault(f => f.FieldType == "PGN");
                if (pgnField == null || !raw.TryGetValue(pgnField.Order, out var pgn))
                    throw new ArgumentException("PGNIsProprietary requires a preceding PGN field.");
                var pf = (pgn >> 8) & 255;
                return pf is 0xEF or 0xFF;
            }

            object? Read(Canboat.Field field, bool repeating)
            {
                var start = cursor;
                var bits = field.BitLength;
                if (field.BitLengthField > 0)
                {
                    if (!raw.TryGetValue(field.BitLengthField, out var count) || count > int.MaxValue)
                        throw new ArgumentException("BitLengthField must reference an available preceding bit count.");
                    bits = (int)count;
                }
                object? value;
                if (field.FieldType is "STRING_LAU" or "STRING_LZ")
                {
                    var decoded = DecodeVariableStringField(data, cursor, field, consumeTrailingTerminator: false);
                    bits = decoded.BitsConsumed;
                    value = decoded.Value;
                }
                else if (field.FieldType is "STRING_FIX" or "BINARY")
                {
                    if (field.BitLengthVariable && field.BitLengthField == 0)
                    {
                        if (repeating || field != definition.Fields.Last())
                            throw new NotSupportedException("An unbounded field must be the final field outside a repeated set.");
                        bits = checked(data.Length * 8 - cursor);
                    }
                    if (field.FieldType == "BINARY") value = DecodeBinaryField(data, cursor, bits);
                    else
                    {
                        if (cursor % 8 != 0 || bits < 0 || bits % 8 != 0 || cursor + (long)bits > data.Length * 8L)
                            throw new ArgumentException("Fixed string exceeds the payload or is not byte aligned.");
                        value = Encoding.ASCII.GetString(data, cursor / 8, bits / 8).TrimEnd('\0', '\u00ff', '@', ' ');
                    }
                }
                else if (field.FieldType == "VARIABLE")
                {
                    if (parameter == null || target == null || parameter <= 0 || parameter > target.Fields.Length || cursor % 8 != 0)
                        throw new NotSupportedException("VARIABLE requires a resolved target PGN and preceding FIELD_INDEX.");
                    var byteCursor = cursor / 8;
                    value = DecodeGroupFunctionParameterValue(data, ref byteCursor, target.Fields[parameter.Value - 1]);
                    bits = byteCursor * 8 - cursor;
                }
                else if (field.FieldType == "DYNAMIC_FIELD_VALUE")
                {
                    if (dynamicKey == null || !raw.TryGetValue(dynamicKey.Order, out var key))
                        throw new ArgumentException("No preceding dynamic key is available.");
                    var type = LookupFieldTypeDefinition(dynamicKey.LookupFieldTypeEnumeration, checked((int)key));
                    var lengthField = definition.Fields.LastOrDefault(f => f.Order > dynamicKey.Order && f.Order < field.Order && f.FieldType == "DYNAMIC_FIELD_LENGTH");
                    int? declared = lengthField != null && raw.TryGetValue(lengthField.Order, out var length)
                        ? checked((int)length * 8) : null;
                    if (type?.FieldType is "STRING_LAU" or "STRING_LZ")
                    {
                        var synthetic = CreateDynamicValueField(field, type, 0);
                        var decoded = DecodeVariableStringField(data, cursor, synthetic, consumeTrailingTerminator: false);
                        bits = declared ?? decoded.BitsConsumed;
                        if (bits != decoded.BitsConsumed) throw new ArgumentException("Dynamic string length disagrees with its declared extent.");
                        value = decoded.Value;
                    }
                    else
                    {
                        var knownBits = type != null && int.TryParse(type.Bits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var width) ? width : 0;
                        bits = declared ?? knownBits;
                        if (bits <= 0) throw new NotSupportedException($"Dynamic key {key} has no established extent.");
                        if (type == null || type.FieldType == "BINARY" || knownBits != bits || bits > 64)
                            value = DecodeBinaryField(data, cursor, bits);
                        else
                        {
                            var synthetic = CreateDynamicValueField(field, type, bits);
                            var decoded = DecodeFieldValue(ReadRaw(bits), synthetic);
                            value = decoded == null ? null : ApplyUnitConversion(decoded, synthetic);
                        }
                    }
                }
                else
                {
                    var number = ReadRaw(bits);
                    raw[field.Order] = number;
                    if (field.FieldType == "RESERVED" || field.FieldType == "SPARE") value = null;
                    else if (field.FieldType == "INDIRECT_LOOKUP")
                    {
                        if (!raw.TryGetValue(field.LookupIndirectEnumerationFieldOrder, out var selector))
                            throw new ArgumentException("Indirect lookup selector is unavailable.");
                        value = LookupIndirect(field.LookupIndirectEnumeration, checked((int)selector), checked((int)number));
                    }
                    else
                    {
                        var decoded = DecodeFieldValue(number, field, data, definition);
                        value = decoded is double numeric &&
                            ((field.RangeMin.HasValue && numeric < field.RangeMin) || (field.RangeMax.HasValue && numeric > field.RangeMax))
                            ? null : decoded == null ? null : ApplyUnitConversion(decoded, field);
                    }
                    if (field.FieldType == "DYNAMIC_FIELD_KEY") dynamicKey = field;
                    if (field.FieldType == "FIELD_INDEX") parameter = checked((int)number);
                }
                cursor = checked(start + bits);
                return value;

                ulong ReadRaw(int width)
                {
                    if (width is <= 0 or > 64 || cursor < 0 || cursor + (long)width > data.Length * 8L)
                        throw new ArgumentException("Numeric field exceeds its supported width or the payload length.");
                    return ExtractBits(data, cursor / 8, cursor % 8, width);
                }
            }

            for (var i = 0; i < definition.Fields.Length && !stop; i++)
            {
                var field = definition.Fields[i];
                var set = field.Order == definition.RepeatingFieldSet1StartField && definition.RepeatingFieldSet1Size > 0 ? 1 :
                    field.Order == definition.RepeatingFieldSet2StartField && definition.RepeatingFieldSet2Size > 0 ? 2 : 0;
                try
                {
                    if (set == 0)
                    {
                        if (!Included(field)) { raw.Remove(field.Order); continue; }
                        // A conditional or variable prefix invalidates subsequent template offsets.
                        if (!repeatedSeen && field.HasExplicitBitOffset && !definition.Fields.Take(i).Any(f => !string.IsNullOrEmpty(f.Condition) ||
                            f.BitLengthVariable || f.BitLengthField > 0 || f.FieldType is "STRING_LAU" or "STRING_LZ"))
                            cursor = field.BitOffset;
                        var value = Read(field, false);
                        if (field.FieldType is not ("RESERVED" or "SPARE"))
                            result["Fields"]!.AsArray().Add(new JsonObject { [field.Name] = CreateJsonNode(value) });
                        continue;
                    }
                    var size = set == 1 ? definition.RepeatingFieldSet1Size : definition.RepeatingFieldSet2Size;
                    repeatedSeen = true;
                    var countOrder = set == 1 ? definition.RepeatingFieldSet1CountField : definition.RepeatingFieldSet2CountField;
                    if (size <= 0 || i + size > definition.Fields.Length) throw new ArgumentException("Invalid repeated field range.");
                    ulong? count = null;
                    if (countOrder > 0)
                    {
                        if (!raw.TryGetValue(countOrder, out var wireCount)) throw new ArgumentException("Repeated count field is unavailable.");
                        var countField = definition.Fields.First(f => f.Order == countOrder);
                        count = IsUnavailableRepeatCount(wireCount, countField) ? 0 : wireCount;
                    }
                    var template = definition.Fields.Skip(i).Take(size).ToArray();
                    var items = new JsonArray();
                    result[set == 1 ? "RepeatedFields" : "RepeatedFields2"] = items;
                    if (template.Any(f => f.FieldType == "VARIABLE"))
                    {
                        var pgnField = definition.Fields.FirstOrDefault(f => f.FieldType == "PGN");
                        if (target == null && count > 0 && pgnField != null && raw.TryGetValue(pgnField.Order, out var pgn) && cursor % 8 == 0)
                            target = ResolveGroupFunctionTargetDefinition(checked((int)pgn), data, cursor / 8, checked((int)count.Value));
                    }
                    for (ulong n = 0; count.HasValue ? n < count.Value : cursor < data.Length * 8L; n++)
                    {
                        var start = cursor;
                        dynamicKey = null;
                        parameter = null;
                        foreach (var repeated in template) raw.Remove(repeated.Order);
                        var item = new JsonObject();
                        try
                        {
                            foreach (var repeated in template)
                            {
                                if (!Included(repeated)) continue;
                                var value = Read(repeated, true);
                                if (repeated.FieldType is not ("RESERVED" or "SPARE"))
                                {
                                    var name = repeated.FieldType == "VARIABLE" && target != null && parameter.HasValue
                                        ? target.Fields[parameter.Value - 1].Name : repeated.Name;
                                    item[name] = CreateJsonNode(value);
                                }
                            }
                            if (cursor <= start) throw new ArgumentException("Repeated field set consumed no bits.");
                            items.Add(item);
                        }
                        catch (Exception ex)
                        {
                            AddDecodeWarning(warnings, $"Repeated set {set} stopped after {items.Count} complete items: {ex.Message}");
                            if (cursor < data.Length * 8L)
                                result["Undecoded"] = DecodeBinaryField(data, start, data.Length * 8 - start);
                            stop = true;
                            break;
                        }
                    }
                    i += size - 1;
                }
                catch (Exception ex)
                {
                    AddDecodeWarning(warnings, $"Field '{field.Name}' stopped decoding: {ex.Message}");
                    if (cursor >= 0 && cursor < data.Length * 8L)
                        result["Undecoded"] = DecodeBinaryField(data, cursor, data.Length * 8 - cursor);
                    stop = true;
                }
            }
            AddVictronRegisterDecode(result, definition, data);
            ValidateNavicoFeatureUnlockReply(definition, data, warnings);
            if (warnings.Count > 0) result["Warnings"] = warnings;
            return result;
        }

        private static JsonArray DecodeBitLookup(ulong value, Canboat.Field field)
        {
            var lookup = ((App)Application.Current).CanboatRoot.LookupBitEnumerations?
                .LastOrDefault(e => e.Name == field.LookupBitEnumeration);
            var labels = new JsonArray();
            for (var bit = 0; bit < Math.Min(field.BitLength, 64); bit++)
            {
                if ((value & (1UL << bit)) == 0) continue;
                var label = lookup?.EnumBitValues?.FirstOrDefault(e => e.Bit == bit)?.Name;
                labels.Add(label ?? $"Unknown (bit {bit})");
            }
            return labels;
        }

        private static void AddPayloadLengthWarning(byte[] data, Canboat.Pgn definition, JsonArray warnings)
        {
            // canboat Length/MinLength are byte counts. Fallback Length describes the
            // transport's maximum opaque body, rather than a minimum required packet.
            var required = definition.MinLength ?? (definition.Fallback == true ? null : definition.Length);
            if (required.HasValue && data.Length < required.Value)
                AddDecodeWarning(warnings, $"Payload has {data.Length} bytes; the definition requires at least {required.Value}.");
        }
    }
}
