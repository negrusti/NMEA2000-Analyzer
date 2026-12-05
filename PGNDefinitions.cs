using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using static NMEA2000Analyzer.MainWindow;

namespace NMEA2000Analyzer
{
    public static partial class PgnDefinitions
    {
        private const string CanboatJsonUrl = "https://raw.githubusercontent.com/canboat/canboat/master/docs/canboat.json";
        private static readonly string CanboatJsonPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "canboat.json");
#if DEBUG
        private static readonly string LocalJsonPath = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\..\..\local.json"));
#else
        private static readonly string LocalJsonPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "local.json");
#endif

        public sealed class EditablePgnDefinition
        {
            public required int Pgn { get; init; }
            public required string Json { get; init; }
            public bool ExistsInLocal { get; init; }
            public bool ExistsInCanboat { get; init; }
        }

        public static async Task<Canboat.Rootobject> LoadPgnDefinitionsAsync()
        {
            if (!File.Exists(CanboatJsonPath))
            {
                await DownloadCanboatJsonAsync();
            }

            try
            {
                var canboatJson = File.ReadAllText(CanboatJsonPath);

                // Parse JSON strings into JObject
                var canboatJObject = JObject.Parse(canboatJson);

                if (File.Exists(LocalJsonPath))
                {
                    var localJson = File.ReadAllText(LocalJsonPath);
                    var localJObject = JObject.Parse(localJson);

                    // Merge local definitions into the upstream data when present.
                    canboatJObject.Merge(localJObject, new JsonMergeSettings
                    {
                        MergeArrayHandling = MergeArrayHandling.Concat,
                        MergeNullValueHandling = MergeNullValueHandling.Ignore
                    });

                    ApplyLocalPgnOverrides(canboatJObject, localJObject);
                    ApplyLocalEnumerationOverrides(canboatJObject, localJObject);
                }

                // Serialize back to JSON string
                var mergedJSON = canboatJObject.ToString(Formatting.Indented);

                var canboatData = System.Text.Json.JsonSerializer.Deserialize<Canboat.Rootobject>(mergedJSON, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    Converters = { new JsonStringCoercionConverter() }
                });

                if (canboatData?.PGNs == null || !canboatData.PGNs.Any())
                {
                    throw new Exception("The JSON file does not contain valid PGN definitions.");
                }

                Globals.PGNsWithMfgCode = GetPgnsWithManufacturerCode(canboatData.PGNs);
                Globals.UniquePGNs = canboatData.PGNs
                    .GroupBy(item => item.PGN)  // Group by the PGN property
                    .ToDictionary(group => group.Key, group => group.First());

                ComputeMatchValueAndBitmask(canboatData.PGNs);


                return canboatData;
            }
            catch (Exception ex)
            {
                throw new Exception($"Failed to load PGN definitions: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// Downloads the canboat.json file from the default URL and saves it locally.
        /// </summary>
        private static async Task DownloadCanboatJsonAsync()
        {
            try
            {
                using var httpClient = new HttpClient();
                var jsonData = await httpClient.GetStringAsync(CanboatJsonUrl);

                // Save the file locally
                File.WriteAllText(CanboatJsonPath, jsonData);
            }
            catch (Exception ex)
            {
                throw new Exception($"Failed to download canboat.json from {CanboatJsonUrl}: {ex.Message}", ex);
            }
        }

        private static void ApplyLocalPgnOverrides(JObject mergedRoot, JObject localRoot)
        {
            if (mergedRoot["PGNs"] is not JArray merged || localRoot["PGNs"] is not JArray local)
                return;
            // A local definition with the same PGN and ID replaces that definition.
            // Other variants of a manufacturer-multiplexed PGN remain independent.
            foreach (var replacement in local.OfType<JObject>())
            {
                var id = replacement.Value<string>("Id");
                var pgn = replacement.Value<int?>("PGN");
                if (string.IsNullOrWhiteSpace(id) || !pgn.HasValue)
                    continue;
                var matches = merged.OfType<JObject>().Where(candidate =>
                    candidate.Value<int?>("PGN") == pgn && candidate.Value<string>("Id") == id).ToList();
                if (matches.Count <= 1)
                    continue;
                matches[0].Replace(replacement.DeepClone());
                foreach (var duplicate in matches.Skip(1))
                    duplicate.Remove();
            }
        }

        private static void ApplyLocalEnumerationOverrides(JObject mergedRoot, JObject localRoot)
        {
            MergeNamedEnumerationArray(mergedRoot, localRoot, "LookupEnumerations", "EnumValues", "Value");
            MergeNamedEnumerationArray(mergedRoot, localRoot, "LookupIndirectEnumerations", "EnumValues", "Value1", "Value2");
            MergeNamedEnumerationArray(mergedRoot, localRoot, "LookupBitEnumerations", "EnumBitValues", "Bit");
            MergeNamedEnumerationArray(mergedRoot, localRoot, "LookupFieldTypeEnumerations", "EnumFieldTypeValues", "value");
        }

        private static void MergeNamedEnumerationArray(
            JObject mergedRoot,
            JObject localRoot,
            string arrayName,
            string valuesPropertyName,
            params string[] valueKeyProperties)
        {
            if (mergedRoot[arrayName] is not JArray mergedArray ||
                localRoot[arrayName] is not JArray localArray)
            {
                return;
            }

            var localNames = localArray
                .OfType<JObject>()
                .Select(item => GetPropertyString(item, "Name"))
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            foreach (var localName in localNames)
            {
                var matchingEnumerations = mergedArray
                    .OfType<JObject>()
                    .Where(item => string.Equals(GetPropertyString(item, "Name"), localName, StringComparison.Ordinal))
                    .ToList();

                if (matchingEnumerations.Count <= 1)
                {
                    continue;
                }

                var mergedEnumeration = new JObject();
                var mergedValues = new JArray();

                foreach (var enumeration in matchingEnumerations)
                {
                    foreach (var property in enumeration.Properties())
                    {
                        if (!string.Equals(property.Name, valuesPropertyName, StringComparison.OrdinalIgnoreCase))
                        {
                            mergedEnumeration[property.Name] = property.Value.DeepClone();
                        }
                    }

                    if (GetPropertyValue(enumeration, valuesPropertyName) is JArray values)
                    {
                        MergeEnumerationValues(mergedValues, values, valueKeyProperties);
                    }
                }

                mergedEnumeration[valuesPropertyName] = mergedValues;

                var insertionIndex = mergedArray.IndexOf(matchingEnumerations[0]);
                foreach (var duplicate in matchingEnumerations)
                {
                    duplicate.Remove();
                }

                mergedArray.Insert(insertionIndex, mergedEnumeration);
            }
        }

        private static void MergeEnumerationValues(JArray mergedValues, JArray sourceValues, string[] keyProperties)
        {
            foreach (var sourceValue in sourceValues.OfType<JObject>())
            {
                var existingValue = mergedValues
                    .OfType<JObject>()
                    .FirstOrDefault(candidate => HaveSameKey(candidate, sourceValue, keyProperties));

                if (existingValue == null)
                {
                    mergedValues.Add(sourceValue.DeepClone());
                    continue;
                }

                existingValue.Replace(sourceValue.DeepClone());
            }
        }

        private static bool HaveSameKey(JObject left, JObject right, string[] keyProperties)
        {
            foreach (var keyProperty in keyProperties)
            {
                var leftValue = GetPropertyValue(left, keyProperty);
                var rightValue = GetPropertyValue(right, keyProperty);

                if (leftValue == null || rightValue == null ||
                    !JToken.DeepEquals(leftValue, rightValue))
                {
                    return false;
                }
            }

            return true;
        }

        private static string? GetPropertyString(JObject item, string propertyName)
        {
            return GetPropertyValue(item, propertyName)?.Value<string>();
        }

        private static JToken? GetPropertyValue(JObject item, string propertyName)
        {
            return item
                .Properties()
                .FirstOrDefault(property => string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                ?.Value;
        }

        public static EditablePgnDefinition PrepareEditablePgnDefinition(int pgn, Canboat.Pgn? currentDefinition, byte[]? payloadBytes)
        {
            var localRoot = LoadJsonRoot(LocalJsonPath, createIfMissing: true);
            var localPgns = GetOrCreatePgnArray(localRoot);
            var localDefinition = FindBestMatchingDefinition(localPgns, pgn, currentDefinition, payloadBytes);
            if (localDefinition != null)
            {
                return new EditablePgnDefinition
                {
                    Pgn = pgn,
                    Json = localDefinition.ToString(Formatting.Indented),
                    ExistsInLocal = true,
                    ExistsInCanboat = false
                };
            }

            if (File.Exists(CanboatJsonPath))
            {
                var canboatRoot = LoadJsonRoot(CanboatJsonPath, createIfMissing: false);
                var canboatPgns = GetOrCreatePgnArray(canboatRoot);
                var canboatDefinition = FindBestMatchingDefinition(canboatPgns, pgn, currentDefinition, payloadBytes);
                if (canboatDefinition != null)
                {
                    return new EditablePgnDefinition
                    {
                        Pgn = pgn,
                        Json = canboatDefinition.ToString(Formatting.Indented),
                        ExistsInLocal = false,
                        ExistsInCanboat = true
                    };
                }
            }

            return new EditablePgnDefinition
            {
                Pgn = pgn,
                Json = CreateMinimalDefinition(pgn).ToString(Formatting.Indented),
                ExistsInLocal = false,
                ExistsInCanboat = false
            };
        }

        public static void SaveEditablePgnDefinition(int pgn, string definitionJson, Canboat.Pgn? currentDefinition, byte[]? payloadBytes)
        {
            if (string.IsNullOrWhiteSpace(definitionJson))
            {
                throw new ArgumentException("Definition JSON must not be empty.", nameof(definitionJson));
            }

            var editedDefinition = JObject.Parse(definitionJson);
            editedDefinition["PGN"] = pgn;
            ValidateDefinitionMatchesSelectedPacket(editedDefinition, payloadBytes);

            var localRoot = LoadJsonRoot(LocalJsonPath, createIfMissing: true);
            var localPgns = GetOrCreatePgnArray(localRoot);
            var existingDefinition = FindBestMatchingDefinition(localPgns, pgn, currentDefinition, payloadBytes);

            if (existingDefinition != null)
            {
                existingDefinition.Replace(editedDefinition);
            }
            else
            {
                localPgns.Add(editedDefinition);
            }

            File.WriteAllText(LocalJsonPath, localRoot.ToString(Formatting.Indented), new UTF8Encoding(false));
        }

        public static void ValidateDefinitionMatchesSelectedPacket(JObject definition, byte[]? payloadBytes)
        {
            if (!TryValidateDefinitionMatchesSelectedPacket(definition, payloadBytes, out var failureReason))
            {
                throw new InvalidOperationException(failureReason ?? "The PGN definition matchers do not match the selected packet.");
            }
        }

        public static bool TryValidateDefinitionMatchesSelectedPacket(JObject definition, byte[]? payloadBytes, out string? failureReason)
        {
            failureReason = null;

            if (definition["Fields"] is not JArray fields)
            {
                return true;
            }

            var matchFields = fields
                .OfType<JObject>()
                .Where(field => GetPropertyValue(field, "Match") != null)
                .ToList();

            if (matchFields.Count == 0)
            {
                return true;
            }

            if (payloadBytes == null || payloadBytes.Length == 0)
            {
                failureReason = "Cannot validate PGN definition matchers because the selected packet has no payload bytes.";
                return false;
            }

            var mismatches = new List<string>();
            foreach (var field in matchFields)
            {
                var label = GetDefinitionFieldLabel(field);
                var matchValue = TryGetIntProperty(field, "Match");
                if (!matchValue.HasValue)
                {
                    failureReason = $"Field '{label}' has a Match value that is not a valid integer.";
                    return false;
                }

                var bitLength = TryGetIntProperty(field, "BitLength");
                if (!bitLength.HasValue || bitLength.Value <= 0)
                {
                    failureReason = $"Field '{label}' must define a positive BitLength to be used as a matcher.";
                    return false;
                }

                var bitOffset = TryGetIntProperty(field, "BitOffset");
                if (!bitOffset.HasValue || bitOffset.Value < 0)
                {
                    failureReason = $"Field '{label}' must define a non-negative BitOffset to be used as a matcher.";
                    return false;
                }

                var requiredBits = bitOffset.Value + bitLength.Value;
                if (requiredBits > payloadBytes.Length * 8)
                {
                    failureReason = $"Field '{label}' reads bits {bitOffset.Value}..{requiredBits - 1}, but the selected packet payload is only {payloadBytes.Length} bytes long.";
                    return false;
                }

                var rawValue = ExtractBits(payloadBytes, bitOffset.Value / 8, bitOffset.Value % 8, bitLength.Value);
                if (rawValue != (ulong)matchValue.Value)
                {
                    mismatches.Add($"'{label}' expected {matchValue.Value} but packet has {rawValue}");
                }
            }

            if (mismatches.Count == 0)
            {
                return true;
            }

            failureReason = "Definition matchers do not match the selected packet:\n" + string.Join("\n", mismatches);
            return false;
        }

        public static bool RemoveEditablePgnDefinition(int pgn, Canboat.Pgn? currentDefinition, byte[]? payloadBytes)
        {
            var localRoot = LoadJsonRoot(LocalJsonPath, createIfMissing: true);
            var localPgns = GetOrCreatePgnArray(localRoot);
            var existingDefinition = FindBestMatchingDefinition(localPgns, pgn, currentDefinition, payloadBytes);
            if (existingDefinition == null)
            {
                return false;
            }

            existingDefinition.Remove();
            File.WriteAllText(LocalJsonPath, localRoot.ToString(Formatting.Indented), new UTF8Encoding(false));
            return true;
        }

        private static JObject LoadJsonRoot(string path, bool createIfMissing)
        {
            if (!File.Exists(path))
            {
                if (createIfMissing)
                {
                    return new JObject
                    {
                        ["PGNs"] = new JArray()
                    };
                }

                throw new FileNotFoundException($"JSON file not found: {path}", path);
            }

            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new JObject
                {
                    ["PGNs"] = new JArray()
                };
            }

            return JObject.Parse(json);
        }

        private static JArray GetOrCreatePgnArray(JObject root)
        {
            if (root["PGNs"] is JArray pgns)
            {
                return pgns;
            }

            pgns = new JArray();
            root["PGNs"] = pgns;
            return pgns;
        }

        private static JObject? FindBestMatchingDefinition(
            JArray definitions,
            int pgn,
            Canboat.Pgn? currentDefinition,
            byte[]? payloadBytes)
        {
            var candidates = definitions
                .OfType<JObject>()
                .Where(candidate => TryGetIntProperty(candidate, "PGN") == pgn)
                .ToList();

            if (candidates.Count == 0)
            {
                return null;
            }

            if (payloadBytes is { Length: > 0 })
            {
                var matchedCandidate = FindMatchingDefinitionByPayload(candidates, payloadBytes);
                if (matchedCandidate != null)
                {
                    return matchedCandidate;
                }

                return FindGenericDefinition(candidates);
            }

            if (currentDefinition == null)
            {
                return candidates[0];
            }

            return candidates
                .OrderByDescending(candidate => GetDefinitionMatchScore(candidate, currentDefinition))
                .First();
        }

        private static JObject? FindGenericDefinition(IReadOnlyList<JObject> candidates)
        {
            JObject? genericCandidate = null;

            foreach (var candidate in candidates)
            {
                if (!DefinitionHasMatchFields(candidate))
                {
                    genericCandidate = candidate;
                }
            }

            return genericCandidate;
        }

        private static JObject? FindMatchingDefinitionByPayload(IReadOnlyList<JObject> candidates, byte[] payloadBytes)
        {
            JObject? matchedCandidate = null;

            foreach (var candidate in candidates)
            {
                if (!DefinitionMatchesPayload(candidate, payloadBytes))
                {
                    continue;
                }

                matchedCandidate = candidate;
            }

            return matchedCandidate;
        }

        private static bool DefinitionMatchesPayload(JObject definition, byte[] payloadBytes)
        {
            if (definition["Fields"] is not JArray fields)
            {
                return true;
            }

            var hasMatchFields = false;
            foreach (var field in fields.OfType<JObject>())
            {
                var matchValue = TryGetIntProperty(field, "Match");
                if (!matchValue.HasValue)
                {
                    continue;
                }

                var bitLength = TryGetIntProperty(field, "BitLength");
                var bitOffset = TryGetIntProperty(field, "BitOffset");
                if (!bitLength.HasValue || !bitOffset.HasValue || bitLength.Value <= 0)
                {
                    return false;
                }

                hasMatchFields = true;
                var rawValue = ExtractBits(payloadBytes, bitOffset.Value / 8, bitOffset.Value % 8, bitLength.Value);
                if (rawValue != (ulong)matchValue.Value)
                {
                    return false;
                }
            }

            return hasMatchFields;
        }

        private static bool DefinitionHasMatchFields(JObject definition)
        {
            if (definition["Fields"] is not JArray fields)
            {
                return false;
            }

            foreach (var field in fields.OfType<JObject>())
            {
                if (TryGetIntProperty(field, "Match").HasValue)
                {
                    return true;
                }
            }

            return false;
        }

        private static string GetDefinitionFieldLabel(JObject field)
        {
            var name = GetPropertyString(field, "Name");
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name;
            }

            var id = GetPropertyString(field, "Id");
            if (!string.IsNullOrWhiteSpace(id))
            {
                return id;
            }

            return "unnamed field";
        }

        private static int GetDefinitionMatchScore(JObject candidate, Canboat.Pgn reference)
        {
            var score = 0;

            if (PropertyMatches(candidate, "Id", reference.Id))
            {
                score += 1000;
            }

            if (PropertyMatches(candidate, "Description", reference.Description))
            {
                score += 200;
            }

            if (PropertyMatches(candidate, "Type", reference.Type))
            {
                score += 100;
            }

            if (PropertyMatches(candidate, "Length", reference.Length))
            {
                score += 50;
            }

            if (PropertyMatches(candidate, "MinLength", reference.MinLength))
            {
                score += 40;
            }

            if (PropertyMatches(candidate, "FieldCount", reference.FieldCount))
            {
                score += 30;
            }

            var referenceFieldIds = reference.Fields?
                .Select(field => field.Id)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToArray();

            if (referenceFieldIds is { Length: > 0 } &&
                candidate["Fields"] is JArray candidateFields)
            {
                var candidateFieldIds = candidateFields
                    .OfType<JObject>()
                    .Select(field => GetPropertyString(field, "Id"))
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .ToArray();

                if (candidateFieldIds.SequenceEqual(referenceFieldIds, StringComparer.Ordinal))
                {
                    score += 500;
                }
            }

            return score;
        }

        private static bool PropertyMatches(JObject candidate, string propertyName, object? expected)
        {
            if (expected == null)
            {
                return false;
            }

            var actual = GetPropertyValue(candidate, propertyName);
            if (actual == null)
            {
                return false;
            }

            return JToken.DeepEquals(actual, JToken.FromObject(expected));
        }

        private static int? TryGetIntProperty(JObject item, string propertyName)
        {
            var token = GetPropertyValue(item, propertyName);
            if (token == null)
            {
                return null;
            }

            if (token.Type == JTokenType.Integer)
            {
                return token.Value<int>();
            }

            return int.TryParse(token.Value<string>(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value
                : null;
        }

        private static JObject CreateMinimalDefinition(int pgn)
        {
            return new JObject
            {
                ["PGN"] = pgn,
                ["Id"] = $"custom{pgn}",
                ["Description"] = "Custom PGN",
                ["Type"] = "Single",
                ["Complete"] = false,
                ["FieldCount"] = 0,
                ["Fields"] = new JArray()
            };
        }

        public static JsonObject? DecodePgnData(byte[] pgnData, Canboat.Pgn pgnDefinition)
        {
            if (pgnDefinition == null)
                return null;

            if (pgnDefinition.RepeatingFieldSet2Size > 0 ||
                pgnDefinition.Fields?.Any(f => f.BitLengthField > 0 || !string.IsNullOrEmpty(f.Condition)) == true)
                return DecodeSequentialCanboatLayout(pgnData, pgnDefinition);

            ArgumentNullException.ThrowIfNull(pgnData);

            var jsonObject = new JsonObject
            {
                ["PGN"] = pgnDefinition.PGN,
                ["Description"] = pgnDefinition.Description,
                ["Type"] = pgnDefinition.Type,
                ["Fields"] = new JsonArray()
            };
            var warnings = new JsonArray();
            AddPayloadLengthWarning(pgnData, pgnDefinition, warnings);

            if (pgnDefinition.Fields == null || pgnDefinition.Fields.Length == 0)
                return jsonObject;

            // Determine repeated field set range
            int repeatedFieldStart = pgnDefinition.RepeatingFieldSet1StartField - 1;
            int repeatedFieldCount = pgnDefinition.RepeatingFieldSet1Size;
            var repeatedStrings = repeatedFieldStart >= 0 && repeatedFieldCount > 0 &&
                pgnDefinition.Fields.Skip(repeatedFieldStart).Take(repeatedFieldCount)
                    .Any(field => field.FieldType is "STRING_LAU" or "STRING_LZ");

            var currentBitCursor = 0;

            for (int i = 0; i < pgnDefinition.Fields.Length; i++)
            {
                var field = pgnDefinition.Fields[i];
                if (repeatedFieldStart >= 0 && i >= repeatedFieldStart && i < repeatedFieldStart + repeatedFieldCount)
                    continue;

                if (repeatedFieldCount > 0 && i == repeatedFieldStart + repeatedFieldCount &&
                    !field.HasExplicitBitOffset)
                {
                    try
                    {
                        currentBitCursor = AdvancePastCountedFixedRepeatedSet(pgnData, pgnDefinition, currentBitCursor);
                    }
                    catch (Exception ex)
                    {
                        AddDecodeWarning(warnings, $"Repeated field extent could not be determined: {ex.Message}");
                        currentBitCursor = pgnData.Length * 8;
                    }
                }

                object? finalValue = null;
                var effectiveBitOffset = GetEffectiveBitOffset(field, currentBitCursor);

                if (field.FieldType == "RESERVED")
                {
                    currentBitCursor = AdvanceBitCursor(currentBitCursor, effectiveBitOffset, field.BitLength);
                    continue; // Skip reserved fields
                }
                 
                try
                {
                    if (field.FieldType == "STRING_FIX")
                    {
                        var wireBits = field.BitLength;
                        if (field.BitLengthVariable)
                        {
                            if (i != pgnDefinition.Fields.Length - 1 || effectiveBitOffset % 8 != 0)
                                throw new ArgumentException("A packet-length string must be the final byte-aligned field.");
                            wireBits = pgnData.Length * 8 - effectiveBitOffset;
                        }
                        if (wireBits < 0 || wireBits % 8 != 0 || effectiveBitOffset < 0 ||
                            effectiveBitOffset + (long)wireBits > pgnData.Length * 8L)
                            throw new ArgumentException("String field exceeds the payload length.");
                        var rawBytes = pgnData.AsSpan(effectiveBitOffset / 8, wireBits / 8);
                        if (field.BitLengthVariable)
                        {
                            var terminator = rawBytes.IndexOf((byte)0);
                            finalValue = Encoding.ASCII.GetString(terminator < 0 ? rawBytes : rawBytes[..terminator]);
                        }
                        else
                        {
                            var filteredBytes = rawBytes.ToArray().Where(b => b != 0xFF && b != 0x00).ToArray();
                            finalValue = Encoding.ASCII.GetString(filteredBytes).TrimEnd('@', ' ');
                        }
                        currentBitCursor = AdvanceBitCursor(currentBitCursor, effectiveBitOffset, wireBits);
                    }
                    else if (field.FieldType == "STRING_LZ" || field.FieldType == "STRING_LAU")
                    {
                        var decodedString = DecodeVariableStringField(
                            pgnData,
                            effectiveBitOffset,
                            field,
                            consumeTrailingTerminator: !repeatedStrings);
                        finalValue = decodedString.Value;
                        currentBitCursor = AdvanceBitCursor(currentBitCursor, effectiveBitOffset, decodedString.BitsConsumed);
                    }
                    else if (field.FieldType == "BINARY")
                    {
                        var wireBits = field.BitLength;
                        if (pgnDefinition.Fallback == true && i == pgnDefinition.Fields.Length - 1 && effectiveBitOffset <= pgnData.Length * 8)
                            wireBits = Math.Min(wireBits, pgnData.Length * 8 - effectiveBitOffset);
                        if (field.BitLengthVariable)
                        {
                            if (i != pgnDefinition.Fields.Length - 1 || effectiveBitOffset % 8 != 0)
                                throw new ArgumentException("A packet-length binary field must be the final byte-aligned field.");
                            wireBits = checked(pgnData.Length * 8 - effectiveBitOffset);
                            if (wireBits < 0)
                                throw new ArgumentException("Binary field starts beyond the payload length.");
                        }
                        finalValue = DecodeBinaryField(pgnData, effectiveBitOffset, wireBits);
                        currentBitCursor = AdvanceBitCursor(currentBitCursor, effectiveBitOffset, wireBits);
                    }
                    else if (field.FieldType == "DYNAMIC_FIELD_KEY")
                    {
                        var rawValue = ExtractBits(pgnData, effectiveBitOffset / 8, effectiveBitOffset % 8, field.BitLength);
                        finalValue = DecodeDynamicFieldKey(rawValue, field);
                        currentBitCursor = AdvanceBitCursor(currentBitCursor, effectiveBitOffset, field.BitLength);
                    }
                    else if (field.FieldType == "DYNAMIC_FIELD_VALUE")
                    {
                        var decodedDynamicField = DecodeDynamicFieldValue(pgnData, effectiveBitOffset, field, pgnDefinition);
                        finalValue = decodedDynamicField.Value;
                        currentBitCursor = AdvanceBitCursor(currentBitCursor, effectiveBitOffset, decodedDynamicField.BitsConsumed);
                    }
                    else
                    {
                        // Extract the bits from the raw PGN data
                        ulong rawValue = ExtractFieldBits(pgnData, field, effectiveBitOffset);

                        // Decode the value
                        object? decodedValue = DecodeFieldValue(rawValue, field, pgnData, pgnDefinition);

                        if (decodedValue is double rangedValue &&
                            ((field.RangeMin != null && rangedValue < field.RangeMin) ||
                             (field.RangeMax != null && rangedValue > field.RangeMax)))
                            continue;

                        // Convert units if applicable
                        finalValue = decodedValue == null ? null : ApplyUnitConversion(decodedValue, field);
                        currentBitCursor = AdvanceBitCursor(currentBitCursor, effectiveBitOffset, GetFieldWireBitLength(field));
                    }
                }
                catch (Exception ex)
                {
                    AddDecodeWarning(warnings, $"Field '{field.Name}' skipped: {ex.Message}");
                    finalValue = "<decode error>";
                }

                // Add to JSON output
                var fieldJson = new JsonObject();
                fieldJson[field.Name] = CreateJsonNode(finalValue);
                jsonObject["Fields"]?.AsArray().Add(fieldJson);
            }

            // Handle repeated field sets
            if (repeatedFieldCount > 0 && repeatedFieldStart >= 0)
            {
                var repeatedFields = pgnDefinition.Fields
                    .Skip(repeatedFieldStart)
                    .Take(repeatedFieldCount)
                    .ToArray();

                if (TryDecodeAlertValueRepeatedFieldSet(pgnData, pgnDefinition, out var alertValueRepeatedFieldsArray, out var alertValueWarning))
                {
                    if (alertValueRepeatedFieldsArray.Count > 0)
                    {
                        jsonObject["RepeatedFields"] = alertValueRepeatedFieldsArray;
                    }

                    if (!string.IsNullOrWhiteSpace(alertValueWarning))
                    {
                        AddDecodeWarning(warnings, alertValueWarning);
                    }
                }
                else if (TryDecodeDynamicRepeatedFieldSet(pgnData, pgnDefinition, repeatedFields, currentBitCursor, out var dynamicRepeatedFields, out var dynamicWarning))
                {
                    if (dynamicRepeatedFields.Count > 0)
                        jsonObject["RepeatedFields"] = dynamicRepeatedFields;
                    if (!string.IsNullOrWhiteSpace(dynamicWarning))
                        AddDecodeWarning(warnings, dynamicWarning);
                }
                else if (TryDecodeStringRepeatedFieldSet(pgnData, pgnDefinition, repeatedFields, currentBitCursor, out var stringRepeatedFieldsArray, out var stringRepeatedWarning))
                {
                    if (stringRepeatedFieldsArray.Count > 0)
                        jsonObject["RepeatedFields"] = stringRepeatedFieldsArray;
                    if (!string.IsNullOrWhiteSpace(stringRepeatedWarning))
                        AddDecodeWarning(warnings, stringRepeatedWarning);
                }
                else if (TryDecodeVariableRepeatedFieldSet(pgnData, pgnDefinition, repeatedFields, out var variableRepeatedFieldsArray, out var variableRepeatedWarning))
                {
                    if (variableRepeatedFieldsArray.Count > 0)
                    {
                        jsonObject["RepeatedFields"] = variableRepeatedFieldsArray;
                    }

                    if (!string.IsNullOrWhiteSpace(variableRepeatedWarning))
                    {
                        AddDecodeWarning(warnings, variableRepeatedWarning);
                    }
                }
                else if (UsesUnsupportedRepeatedLayout(repeatedFields))
                {
                    AddDecodeWarning(warnings, "Repeated field set uses variable or unsupported field types; repeated values were not fully decoded.");
                }
                else
                {
                    var repeatedFieldsArray = new JsonArray();

                    try
                    {
                        ulong repetitionCount;
                        var repeatedSetBitLength = repeatedFields.Any(field => field.BitSegments is { Length: > 0 })
                            ? repeatedFields.Max(field => field.BitOffset + GetFieldWireBitLength(field)) - repeatedFields[0].BitOffset
                            : repeatedFields.Sum(field => field.BitLength);
                        if (pgnDefinition.RepeatingFieldSet1CountField > 0)
                        {
                            var countField = pgnDefinition.Fields[pgnDefinition.RepeatingFieldSet1CountField - 1];
                            int byteStart = countField.BitOffset / 8;
                            int bitStart = countField.BitOffset % 8;
                            int bitLength = countField.BitLength;

                            repetitionCount = ExtractBits(pgnData, byteStart, bitStart, bitLength);
                            if (IsUnavailableRepeatCount(repetitionCount, countField))
                            {
                                repetitionCount = 0;
                            }
                        }
                        else
                        {
                            var repeatedSetStartBitOffset = repeatedFields[0].BitOffset;
                            if (repeatedSetBitLength <= 0)
                            {
                                throw new ArgumentException("Repeated field set length must be positive.");
                            }

                            var remainingBits = Math.Max(0, (pgnData.Length * 8) - repeatedSetStartBitOffset);
                            repetitionCount = (ulong)(remainingBits / repeatedSetBitLength);
                        }

                        var maxPossibleRepetitions = 0UL;
                        if (repeatedFields.Length > 0)
                        {
                            var repeatedSetStartBitOffset = repeatedFields[0].BitOffset;
                            if (repeatedSetBitLength > 0)
                            {
                                var remainingBits = Math.Max(0, (pgnData.Length * 8) - repeatedSetStartBitOffset);
                                maxPossibleRepetitions = (ulong)(remainingBits / repeatedSetBitLength);
                            }
                        }

                        if (repetitionCount > maxPossibleRepetitions)
                        {
                            AddDecodeWarning(warnings, $"Repeated field set declares {repetitionCount} items but only {maxPossibleRepetitions} fit in the payload.");
                            repetitionCount = maxPossibleRepetitions;
                        }

                        for (int i = 0; i < (int)repetitionCount; i++)
                        {
                            var repeatedFieldSet = new JsonObject();

                            for (int j = 0; j < repeatedFieldCount; j++)
                            {
                                var field = pgnDefinition.Fields[repeatedFieldStart + j];

                                try
                                {
                                    var repeatedSetRelativeOffset = field.BitOffset - repeatedFields[0].BitOffset;
                                    int repeatBitOffset = repeatedFields[0].BitOffset + (i * repeatedSetBitLength) + repeatedSetRelativeOffset;
                                    int repeatBitLength = field.BitLength;

                                    ulong rawValue = ExtractFieldBits(pgnData, field, repeatBitOffset);
                                    object? decodedValue = field.FieldType == "BINARY"
                                        ? DecodeBinaryField(pgnData, repeatBitOffset, repeatBitLength)
                                        : DecodeFieldValue(rawValue, field, pgnData, pgnDefinition);

                                    if (decodedValue is double rangedValue &&
                                        ((field.RangeMin != null && rangedValue < field.RangeMin) ||
                                         (field.RangeMax != null && rangedValue > field.RangeMax)))
                                        continue;

                                    object? repeatedFinalValue = decodedValue == null ? null : ApplyUnitConversion(decodedValue, field);
                                    repeatedFieldSet[field.Name] = CreateJsonNode(repeatedFinalValue);
                                }
                                catch (Exception ex)
                                {
                                    AddDecodeWarning(warnings, $"Repeated field '{field.Name}' in item {i + 1} skipped: {ex.Message}");
                                    repeatedFieldSet[field.Name] = "<decode error>";
                                }
                            }

                            if (repeatedFieldSet.Count > 0)
                                repeatedFieldsArray.Add(repeatedFieldSet);
                        }
                    }
                    catch (Exception ex)
                    {
                        AddDecodeWarning(warnings, $"Repeated field set could not be decoded: {ex.Message}");
                    }

                    if (repeatedFieldsArray.Count > 0)
                    {
                        jsonObject["RepeatedFields"] = repeatedFieldsArray;
                    }
                }
            }

            AddVictronRegisterDecode(jsonObject, pgnDefinition, pgnData);
            ValidateNavicoFeatureUnlockReply(pgnDefinition, pgnData, warnings);

            if (warnings.Count > 0)
            {
                jsonObject["Warnings"] = warnings;
            }

            return jsonObject;
        }

        private static int AdvancePastCountedFixedRepeatedSet(byte[] data, Canboat.Pgn definition, int cursor)
        {
            if (definition.RepeatingFieldSet1CountField <= 0)
                throw new NotSupportedException("A trailing field requires a declared repetition count.");
            var repeated = definition.Fields.Skip(definition.RepeatingFieldSet1StartField - 1)
                .Take(definition.RepeatingFieldSet1Size).ToArray();
            if (repeated.Length == 0 || repeated.Any(f => f.BitLength <= 0 || f.BitLengthVariable ||
                f.FieldType is "STRING_LZ" or "STRING_LAU" or "VARIABLE" or "KEY_VALUE" or
                    "DYNAMIC_FIELD_KEY" or "DYNAMIC_FIELD_VALUE"))
                throw new NotSupportedException("Trailing fields after a variable repeated set are not supported.");
            var countField = definition.Fields[definition.RepeatingFieldSet1CountField - 1];
            var count = ExtractFieldBits(data, countField, countField.BitOffset);
            if (IsUnavailableRepeatCount(count, countField))
                count = 0;
            var stride = repeated.Any(f => f.BitSegments is { Length: > 0 })
                ? repeated.Max(f => f.BitOffset + GetFieldWireBitLength(f)) - repeated[0].BitOffset
                : repeated.Sum(f => f.BitLength);
            return Math.Max(cursor, checked(repeated[0].BitOffset + checked((int)count * stride)));
        }

        private static void ValidateNavicoFeatureUnlockReply(Canboat.Pgn definition, byte[] data, JsonArray warnings)
        {
            if (definition.Id != "navicoFeatureUnlockResponse")
                return;
            if (data.Length < 5)
            {
                AddDecodeWarning(warnings, "Feature unlock response header is incomplete.");
                return;
            }
            var count = data[4];
            if (count > 30)
                AddDecodeWarning(warnings, "Feature count exceeds the supported 30-record layout.");
            var expectedLength = 7 + count * 3;
            if (data.Length != expectedLength)
            {
                AddDecodeWarning(warnings, $"Feature unlock response needs {expectedLength} bytes for {count} records; received {data.Length}.");
                return;
            }

            // The checksum covers a fixed prefix, the token in network byte order,
            // the exact record bytes, and the count as its final byte.
            ushort crc = 0xFFFF;
            void Feed(byte value)
            {
                crc ^= value;
                for (int bit = 0; bit < 8; bit++)
                    crc = (ushort)((crc >> 1) ^ ((crc & 1) != 0 ? 0x8408 : 0));
            }
            foreach (var value in new byte[] { 0xE9, 0xB8, 0x6F, 0x5B, data[3], data[2] })
                Feed(value);
            for (int i = 5; i < expectedLength - 2; i++)
                Feed(data[i]);
            Feed(count);
            crc = (ushort)~crc;
            var transmitted = data[^2] | (data[^1] << 8);
            if (transmitted != crc)
                AddDecodeWarning(warnings, $"Feature unlock checksum mismatch: received 0x{transmitted:X4}, calculated 0x{crc:X4}.");
        }

        private static int GetEffectiveBitOffset(Canboat.Field field, int currentBitCursor)
        {
            if (field.BitLengthVariable || field.FieldType == "STRING_LZ" || field.FieldType == "STRING_LAU")
            {
                return field.BitOffset > 0 ? field.BitOffset : currentBitCursor;
            }

            return field.HasExplicitBitOffset ? field.BitOffset : currentBitCursor;
        }

        private static int AdvanceBitCursor(int currentBitCursor, int effectiveBitOffset, int bitsConsumed)
        {
            if (bitsConsumed <= 0)
            {
                return currentBitCursor;
            }

            return Math.Max(currentBitCursor, effectiveBitOffset + bitsConsumed);
        }

        private static void AddVictronRegisterDecode(JsonObject jsonObject, Canboat.Pgn pgnDefinition, byte[] pgnData)
        {
            if (pgnDefinition.PGN != 61184 || pgnData.Length < 8)
            {
                return;
            }

            var manufacturerCode = ExtractBits(pgnData, 0, 0, 11);
            var industryCode = ExtractBits(pgnData, 0, 13, 3);
            if (manufacturerCode != 358 || industryCode != 4)
            {
                return;
            }

            var registerId = (ushort)ExtractBits(pgnData, 2, 0, 16);
            var payload = (uint)ExtractBits(pgnData, 4, 0, 32);
            var decodedRegister = VictronRegisters.Decode(registerId, payload);
            if (decodedRegister == null)
            {
                return;
            }

            var fields = jsonObject["Fields"] as JsonArray;
            fields?.Add(new JsonObject
            {
                ["Register"] = decodedRegister
            });
        }

        private static bool TryDecodeAlertValueRepeatedFieldSet(
            byte[] pgnData,
            Canboat.Pgn pgnDefinition,
            out JsonArray repeatedFieldsArray,
            out string? warning)
        {
            repeatedFieldsArray = new JsonArray();
            warning = null;

            if (pgnDefinition.PGN != 126988 ||
                pgnDefinition.RepeatingFieldSet1CountField <= 0 ||
                pgnDefinition.RepeatingFieldSet1StartField <= 0 ||
                pgnDefinition.RepeatingFieldSet1Size != 3)
            {
                return false;
            }

            try
            {
                var countField = pgnDefinition.Fields[pgnDefinition.RepeatingFieldSet1CountField - 1];
                var repetitionCount = (int)ExtractBits(
                    pgnData,
                    countField.BitOffset / 8,
                    countField.BitOffset % 8,
                    countField.BitLength);

                if (IsUnavailableRepeatCount((ulong)repetitionCount, countField) || repetitionCount <= 0)
                {
                    return true;
                }

                var repeatedStartField = pgnDefinition.Fields[pgnDefinition.RepeatingFieldSet1StartField - 1];
                var formatField = pgnDefinition.Fields[pgnDefinition.RepeatingFieldSet1StartField];
                var cursor = repeatedStartField.BitOffset / 8;

                for (var i = 0; i < repetitionCount; i++)
                {
                    if (cursor + 2 > pgnData.Length)
                    {
                        warning = $"Alert Value repeated field set ended early after {i} items.";
                        break;
                    }

                    var parameterNumber = pgnData[cursor++];
                    var valueDataFormat = pgnData[cursor++];
                    var valueDataStart = cursor;
                    var repeatedFieldSet = new JsonObject
                    {
                        ["Value Parameter Number"] = parameterNumber,
                        ["Value Data Format"] = string.IsNullOrEmpty(formatField.LookupEnumeration)
                            ? JsonValue.Create(valueDataFormat)
                            : JsonValue.Create(Lookup(formatField.LookupEnumeration, valueDataFormat))
                    };
                    if (valueDataFormat != 0x32)
                    {
                        // Without a proven extent, another parameter boundary cannot be
                        // established. Keep all remaining bytes rather than inventing a
                        // uint64 value and advancing into a possible following item.
                        repeatedFieldSet["Value Data Raw"] = FormatPayloadSlice(pgnData, cursor, pgnData.Length - cursor);
                        repeatedFieldSet["Value Data"] = null;
                        repeatedFieldsArray.Add(repeatedFieldSet);
                        warning = $"Alert Value format {valueDataFormat} has no supported wire layout; remaining data is retained raw.";
                        return true;
                    }
                    object? value;
                    try
                    {
                        value = DecodeAlertValueData(pgnData, ref cursor);
                    }
                    catch (Exception ex)
                    {
                        repeatedFieldSet["Value Data"] = null;
                        repeatedFieldSet["Value Data Raw"] = FormatPayloadSlice(pgnData, valueDataStart, pgnData.Length - valueDataStart);
                        repeatedFieldSet["Incomplete"] = true;
                        repeatedFieldsArray.Add(repeatedFieldSet);
                        warning = $"Alert Value parameter {parameterNumber} could not be decoded: {ex.Message}";
                        return true;
                    }
                    var rawLength = Math.Max(0, cursor - valueDataStart);
                    repeatedFieldSet["Value Data"] = CreateJsonNode(value);

                    if (rawLength > 0)
                    {
                        repeatedFieldSet["Value Data Raw"] = FormatPayloadSlice(pgnData, valueDataStart, rawLength);
                    }

                    repeatedFieldsArray.Add(repeatedFieldSet);
                }

                if (cursor < pgnData.Length)
                {
                    var trailingBytes = pgnData.AsSpan(cursor).ToArray();
                    if (trailingBytes.Any(value => value != 0x00 && value != 0xFF))
                    {
                        var trailingWarning = $"Alert Value payload has {pgnData.Length - cursor} trailing byte(s): {FormatPayloadSlice(pgnData, cursor, pgnData.Length - cursor)}.";
                        warning = string.IsNullOrEmpty(warning) ? trailingWarning : warning + " " + trailingWarning;
                    }
                }
            }
            catch (Exception ex)
            {
                warning = $"Alert Value repeated field set could not be decoded: {ex.Message}";
            }

            return true;
        }

        private static object? DecodeAlertValueData(byte[] pgnData, ref int cursor)
        {
            if (cursor >= pgnData.Length)
            {
                throw new ArgumentException("STRING_LAU count is missing.");
            }

            var valueField = new Canboat.Field
            {
                Name = "Value Data",
                FieldType = "STRING_LAU",
                BitLengthVariable = true,
                BitOffset = cursor * 8
            };
            var decodedString = DecodeVariableStringField(pgnData, cursor * 8, valueField,
                consumeTrailingTerminator: false);
            cursor += decodedString.BitsConsumed / 8;
            return decodedString.Value;
        }

        private static string FormatPayloadSlice(byte[] data, int start, int length)
        {
            if (start >= data.Length || length <= 0)
            {
                return string.Empty;
            }

            var safeLength = Math.Min(length, data.Length - start);
            return string.Join(" ", data.Skip(start).Take(safeLength).Select(value => $"0x{value:X2}"));
        }

        private static bool TryDecodeDynamicRepeatedFieldSet(
            byte[] data, Canboat.Pgn definition, Canboat.Field[] fields, int headerEndBit,
            out JsonArray items, out string? warning)
        {
            items = new JsonArray();
            warning = null;
            if (fields.Length != 3 || fields[0].FieldType != "DYNAMIC_FIELD_KEY" ||
                fields[1].FieldType != "DYNAMIC_FIELD_LENGTH" || fields[2].FieldType != "DYNAMIC_FIELD_VALUE")
                return false;

            var messages = new List<string>();
            try
            {
                var keyField = fields[0];
                var lengthField = fields[1];
                var valueField = fields[2];
                if (keyField.BitLength is <= 0 or > 32 || lengthField.BitLength is <= 0 or > 32)
                    throw new NotSupportedException("Dynamic key and length fields must have widths from 1 to 32 bits.");
                var cursor = keyField.HasExplicitBitOffset ? keyField.BitOffset : headerEndBit;
                var headerBits = checked(keyField.BitLength + lengthField.BitLength);
                var payloadBits = checked(data.Length * 8);
                ulong? count = null;
                if (definition.RepeatingFieldSet1CountField > 0)
                {
                    var countField = definition.Fields[definition.RepeatingFieldSet1CountField - 1];
                    count = ExtractFieldBits(data, countField, countField.BitOffset);
                    if (IsUnavailableRepeatCount(count.Value, countField))
                        count = 0;
                }
                while (count.HasValue ? (ulong)items.Count < count.Value : cursor < payloadBits)
                {
                    if (cursor < 0 || (long)cursor + headerBits > payloadBits)
                        throw new ArgumentException($"Dynamic record {items.Count + 1} has an incomplete key/length header.");
                    var key = ExtractFieldBits(data, keyField, cursor);
                    var length = ExtractFieldBits(data, lengthField, cursor + keyField.BitLength);
                    cursor += headerBits;
                    var valueBits = checked((int)length * 8);
                    var availableBits = Math.Min(valueBits, payloadBits - cursor);
                    var rawText = DecodeBinaryField(data, cursor, availableBits);
                    var type = LookupFieldTypeDefinition(keyField.LookupFieldTypeEnumeration, (int)key);
                    var item = new JsonObject
                    {
                        [keyField.Name] = type?.name ?? $"Unknown ({key})",
                        [keyField.Name + " Code"] = key,
                        [lengthField.Name] = length,
                        ["Raw " + valueField.Name] = rawText
                    };
                    object? value = length == 0 ? null : rawText;
                    if (availableBits < valueBits)
                    {
                        item[valueField.Name] = null;
                        item["Incomplete"] = true;
                        items.Add(item);
                        throw new ArgumentException($"Dynamic record {items.Count} declares {length} value bytes, but only {(availableBits + 7) / 8} remain.");
                    }
                    if (length > 0 && type != null && type.FieldType != "BINARY")
                    {
                        var logicalBits = int.TryParse(type.Bits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bits) && bits > 0 ? bits : valueBits;
                        var supportedType = type.FieldType is "NUMBER" or "DURATION" or "TIME" or "DATE" or "LOOKUP" or "MMSI" or "PGN" or "DECIMAL";
                        var supportedLength = type.ValueByteLengths == null || type.ValueByteLengths.Contains((int)length);
                        if (supportedType && supportedLength && logicalBits <= 64 && valueBits <= logicalBits &&
                            (valueBits == logicalBits || type.ZeroExtendShortValues))
                        {
                            var rawValue = ExtractBits(data, cursor / 8, cursor % 8, valueBits);
                            var synthetic = CreateDynamicValueField(valueField, type, logicalBits);
                            var decoded = DecodeFieldValue(rawValue, synthetic);
                            value = decoded == null ? null : ApplyUnitConversion(decoded, synthetic);
                        }
                        else if (supportedType)
                            messages.Add($"Dynamic key {key} has {valueBits} value bits; its {logicalBits}-bit lookup cannot interpret that width. Raw value retained.");
                    }
                    item[valueField.Name] = CreateJsonNode(value);
                    items.Add(item);
                    cursor = checked(cursor + valueBits);
                }
                if (count.HasValue && cursor < payloadBits)
                    messages.Add($"Dynamic repeated field set has {(payloadBits - cursor + 7) / 8} unconsumed trailing bytes.");
            }
            catch (Exception ex)
            {
                messages.Add($"Dynamic repeated field set stopped after {items.Count} records: {ex.Message}");
            }
            warning = messages.Count == 0 ? null : string.Join(" ", messages.Distinct());
            return true;
        }

        private static bool TryDecodeStringRepeatedFieldSet(
            byte[] pgnData, Canboat.Pgn definition, Canboat.Field[] fields, int headerEndBit,
            out JsonArray items, out string? warning)
        {
            items = new JsonArray();
            warning = null;
            if (!fields.Any(field => field.FieldType is "STRING_LAU" or "STRING_LZ"))
                return false;

            try
            {
                if (definition.RepeatingFieldSet1CountField <= 0 ||
                    definition.RepeatingFieldSet1CountField > definition.Fields.Length)
                    throw new ArgumentException("Variable repeated strings require a declared count field.");
                var countField = definition.Fields[definition.RepeatingFieldSet1CountField - 1];
                var count = ExtractFieldBits(pgnData, countField, countField.BitOffset);
                if (IsUnavailableRepeatCount(count, countField))
                    return true;
                var cursor = fields[0].HasExplicitBitOffset && fields[0].BitOffset > 0
                    ? fields[0].BitOffset : headerEndBit;
                for (ulong i = 0; i < count; i++)
                {
                    var item = new JsonObject();
                    foreach (var field in fields)
                    {
                        if (field.FieldType is "STRING_LAU" or "STRING_LZ")
                        {
                            var value = DecodeVariableStringField(pgnData, cursor, field, consumeTrailingTerminator: false);
                            item[field.Name] = CreateJsonNode(value.Value);
                            cursor = checked(cursor + value.BitsConsumed);
                        }
                        else
                        {
                            if (field.BitLength <= 0 || field.BitLengthVariable ||
                                field.FieldType is "VARIABLE" or "KEY_VALUE" or "DYNAMIC_FIELD_VALUE")
                                throw new NotSupportedException($"Unsupported repeated field '{field.Name}'.");
                            if (cursor < 0 || (long)cursor + field.BitLength > (long)pgnData.Length * 8)
                                throw new ArgumentException($"Repeated item {i + 1}, field '{field.Name}' exceeds the payload length.");
                            if (field.FieldType != "RESERVED")
                            {
                                object? value;
                                if (field.FieldType == "BINARY")
                                    value = DecodeBinaryField(pgnData, cursor, field.BitLength);
                                else
                                {
                                    var decoded = DecodeFieldValue(ExtractFieldBits(pgnData, field, cursor), field, pgnData, definition);
                                    value = decoded == null ? null : ApplyUnitConversion(decoded, field);
                                }
                                item[field.Name] = CreateJsonNode(value);
                            }
                            cursor = checked(cursor + field.BitLength);
                        }
                    }
                    items.Add(item);
                }
                if (cursor < pgnData.Length * 8 &&
                    (cursor % 8 != 0 || pgnData.Skip(cursor / 8).Any(value => value != 0xFF)))
                    warning = $"Repeated field set has {(pgnData.Length * 8 - cursor + 7) / 8} unconsumed trailing bytes.";
            }
            catch (Exception ex)
            {
                warning = $"Repeated field set ended after {items.Count} complete items: {ex.Message}";
            }
            return true;
        }

        private static bool TryDecodeVariableRepeatedFieldSet(
            byte[] pgnData,
            Canboat.Pgn pgnDefinition,
            Canboat.Field[] repeatedFields,
            out JsonArray repeatedFieldsArray,
            out string? warning)
        {
            repeatedFieldsArray = new JsonArray();
            warning = null;

            if (repeatedFields.Length != 2 ||
                !string.Equals(repeatedFields[0].FieldType, "FIELD_INDEX", StringComparison.Ordinal) ||
                !string.Equals(repeatedFields[1].FieldType, "VARIABLE", StringComparison.Ordinal))
            {
                return false;
            }

            try
            {
                var countField = pgnDefinition.Fields[pgnDefinition.RepeatingFieldSet1CountField - 1];
                int repetitionCount = (int)ExtractBits(pgnData, countField.BitOffset / 8, countField.BitOffset % 8, countField.BitLength);
                if (IsUnavailableRepeatCount((ulong)repetitionCount, countField))
                {
                    return true;
                }
                if (repetitionCount <= 0)
                {
                    return true;
                }

                var targetPgnField = pgnDefinition.Fields.FirstOrDefault(field => string.Equals(field.FieldType, "PGN", StringComparison.Ordinal));
                if (targetPgnField == null)
                {
                    warning = "Repeated field set could not be decoded: target PGN field not found.";
                    return true;
                }

                int targetPgn = (int)ExtractBits(pgnData, targetPgnField.BitOffset / 8, targetPgnField.BitOffset % 8, targetPgnField.BitLength);
                var targetDefinition = ResolveGroupFunctionTargetDefinition(targetPgn, pgnData, repeatedFields[0].BitOffset / 8, repetitionCount);
                if (targetDefinition == null)
                {
                    warning = $"Repeated field set could not be decoded: no matching target definition for PGN {targetPgn}.";
                    return true;
                }

                var cursor = repeatedFields[0].BitOffset / 8;
                for (var i = 0; i < repetitionCount; i++)
                {
                    if (cursor >= pgnData.Length)
                    {
                        warning = $"Repeated field set ended early after {i} items.";
                        break;
                    }

                    var parameterIndex = pgnData[cursor++];
                    if (parameterIndex <= 0 || parameterIndex > targetDefinition.Fields.Length)
                    {
                        warning = $"Repeated field set contains invalid parameter index {parameterIndex}.";
                        break;
                    }

                    var targetField = targetDefinition.Fields[parameterIndex - 1];
                    var decodedItem = DecodeGroupFunctionParameterValue(pgnData, ref cursor, targetField);
                    var repeatedFieldSet = new JsonObject
                    {
                        [targetField.Name] = CreateJsonNode(decodedItem)
                    };

                    repeatedFieldsArray.Add(repeatedFieldSet);
                }
            }
            catch (Exception ex)
            {
                warning = $"Repeated field set could not be decoded: {ex.Message}";
            }

            return true;
        }

        private static JsonNode? CreateJsonNode(object? value)
        {
            return value switch
            {
                null => null,
                JsonNode jsonNode => jsonNode,
                _ => JsonValue.Create(value)
            };
        }

        private static Canboat.Pgn? ResolveGroupFunctionTargetDefinition(int targetPgn, byte[] pgnData, int startByteOffset, int repetitionCount)
        {
            var candidates = ((App)Application.Current).CanboatRoot.PGNs
                .Where(candidate => candidate.PGN == targetPgn && candidate.Fields != null && candidate.Fields.Length > 0)
                .ToList();

            Canboat.Pgn? bestCandidate = null;
            int bestScore = int.MinValue;

            foreach (var candidate in candidates)
            {
                if (TryScoreGroupFunctionTargetDefinition(candidate, pgnData, startByteOffset, repetitionCount, out var score) &&
                    score > bestScore)
                {
                    bestScore = score;
                    bestCandidate = candidate;
                }
            }

            return bestCandidate;
        }

        private static bool TryScoreGroupFunctionTargetDefinition(Canboat.Pgn candidate, byte[] pgnData, int startByteOffset, int repetitionCount, out int score)
        {
            score = 0;
            var cursor = startByteOffset;

            for (var i = 0; i < repetitionCount; i++)
            {
                if (cursor >= pgnData.Length)
                {
                    return false;
                }

                var parameterIndex = pgnData[cursor++];
                if (parameterIndex <= 0 || parameterIndex > candidate.Fields.Length)
                {
                    return false;
                }

                var field = candidate.Fields[parameterIndex - 1];
                if (!TryReadGroupFunctionRawValue(pgnData, ref cursor, field, out var rawValue))
                {
                    return false;
                }

                score++;
                if (field.Match.HasValue)
                {
                    score += (int)rawValue == field.Match.Value ? 10 : -5;
                }
            }

            return true;
        }

        private static object? DecodeGroupFunctionParameterValue(byte[] pgnData, ref int cursor, Canboat.Field field)
        {
            if (string.Equals(field.FieldType, "STRING_LZ", StringComparison.Ordinal) ||
                string.Equals(field.FieldType, "STRING_LAU", StringComparison.Ordinal))
            {
                var decodedString = DecodeVariableStringField(pgnData, cursor * 8, field);
                cursor += decodedString.BitsConsumed / 8;
                return decodedString.Value;
            }

            if (!TryReadGroupFunctionRawValue(pgnData, ref cursor, field, out var rawValue))
            {
                throw new ArgumentException($"Not enough bytes to decode field '{field.Name}'.");
            }

            if (string.Equals(field.FieldType, "BINARY", StringComparison.Ordinal))
            {
                return FormatBinaryGroupFunctionValue(rawValue, field);
            }

            var decodedValue = DecodeFieldValue(rawValue, field);
            return decodedValue == null ? null : ApplyUnitConversion(decodedValue, field);
        }

        private static bool TryReadGroupFunctionRawValue(byte[] pgnData, ref int cursor, Canboat.Field field, out ulong rawValue)
        {
            rawValue = 0;

            if (field.BitLength <= 0)
            {
                return false;
            }

            var byteCount = Math.Max(1, (field.BitLength + 7) / 8);
            if (cursor + byteCount > pgnData.Length)
            {
                return false;
            }

            rawValue = ExtractBits(pgnData, cursor, 0, field.BitLength);
            cursor += byteCount;
            return true;
        }

        private static string FormatBinaryGroupFunctionValue(ulong rawValue, Canboat.Field field)
        {
            var byteCount = Math.Max(1, (field.BitLength + 7) / 8);
            var bytes = new byte[byteCount];

            for (var i = 0; i < byteCount; i++)
            {
                bytes[i] = (byte)((rawValue >> (i * 8)) & 0xFF);
            }

            return string.Join(" ", bytes.Select(b => $"0x{b:X2}"));
        }

        private static bool IsUnavailableRepeatCount(ulong rawValue, Canboat.Field countField)
        {
            if (countField.RangeMax != null && rawValue > (ulong)countField.RangeMax.Value)
            {
                return true;
            }

            return false;
        }

        private static bool UsesUnsupportedRepeatedLayout(IEnumerable<Canboat.Field> repeatedFields)
        {
            foreach (var field in repeatedFields)
            {
                if (field.BitLength <= 0)
                {
                    return true;
                }

                switch (field.FieldType)
                {
                    case "VARIABLE":
                    case "KEY_VALUE":
                    case "STRING_LZ":
                    case "STRING_LAU":
                        return true;
                    case "BINARY" when field.BitLengthVariable:
                        return true;
                }
            }

            return false;
        }

        private static void AddDecodeWarning(JsonArray warnings, string warning)
        {
            if (!warnings.Any(node => string.Equals(node?.GetValue<string>(), warning, StringComparison.Ordinal)))
            {
                warnings.Add(warning);
            }
        }

        private static (string? Value, int BitsConsumed) DecodeVariableStringField(
            byte[] pgnData,
            int bitOffset,
            Canboat.Field field,
            bool consumeTrailingTerminator = true)
        {
            if (bitOffset % 8 != 0)
            {
                throw new NotSupportedException($"Field type '{field.FieldType}' requires byte-aligned data.");
            }

            var byteOffset = bitOffset / 8;
            if (byteOffset >= pgnData.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(bitOffset), "String field starts beyond the end of the PGN payload.");
            }

            return field.FieldType switch
            {
                "STRING_LZ" => DecodeStringLz(pgnData, byteOffset, consumeTrailingTerminator),
                "STRING_LAU" => DecodeStringLau(pgnData, byteOffset, consumeTrailingTerminator),
                _ => throw new NotSupportedException($"Field type '{field.FieldType}' is not supported by variable string decoder.")
            };
        }

        private static (string? Value, int BitsConsumed) DecodeStringLz(byte[] pgnData, int byteOffset, bool consumeTrailingTerminator)
        {
            var declaredLength = pgnData[byteOffset];
            if (declaredLength == byte.MaxValue)
            {
                return (null, 8);
            }

            var payloadStart = byteOffset + 1;
            if (payloadStart + declaredLength > pgnData.Length)
            {
                throw new ArgumentException("STRING_LZ length extends beyond the PGN payload.");
            }

            var payload = pgnData.AsSpan(payloadStart, declaredLength);
            var text = Encoding.UTF8.GetString(TrimTrailingZeros(payload));
            var totalBytes = 1 + declaredLength;

            if (consumeTrailingTerminator && payloadStart + declaredLength < pgnData.Length && pgnData[payloadStart + declaredLength] == 0x00)
            {
                totalBytes++;
            }

            return (text, totalBytes * 8);
        }

        private static (string? Value, int BitsConsumed) DecodeStringLau(byte[] pgnData, int byteOffset, bool consumeTrailingTerminator)
        {
            var declaredCount = pgnData[byteOffset];
            if (declaredCount == byte.MaxValue)
            {
                return (null, 8);
            }

            if (declaredCount < 2)
            {
                throw new ArgumentException("STRING_LAU count must be at least 2.");
            }

            var effectiveCount = declaredCount;

            if (byteOffset + declaredCount > pgnData.Length)
            {
                throw new ArgumentException("STRING_LAU length extends beyond the PGN payload.");
            }

            var encodingType = pgnData[byteOffset + 1];
            var payloadLength = effectiveCount - 2;
            var payloadStart = byteOffset + 2;
            var payload = pgnData.AsSpan(payloadStart, payloadLength);

            string value = encodingType switch
            {
                0 => DecodeUnicodeLau(payload),
                1 => Encoding.UTF8.GetString(TrimTrailingZeros(payload)),
                _ => throw new NotSupportedException($"Unsupported STRING_LAU encoding type '{encodingType}'.")
            };

            var totalBytes = effectiveCount;
            if (consumeTrailingTerminator && encodingType == 0)
            {
                if (payloadStart + payloadLength + 1 < pgnData.Length &&
                    pgnData[payloadStart + payloadLength] == 0x00 &&
                    pgnData[payloadStart + payloadLength + 1] == 0x00)
                {
                    totalBytes += 2;
                }
            }
            else if (consumeTrailingTerminator && payloadStart + payloadLength < pgnData.Length && pgnData[payloadStart + payloadLength] == 0x00)
            {
                totalBytes++;
            }

            return (value, totalBytes * 8);
        }

        private static string DecodeUnicodeLau(ReadOnlySpan<byte> payload)
        {
            if ((payload.Length & 1) != 0)
                throw new ArgumentException("STRING_LAU Unicode payload must contain complete two-byte characters.");
            var end = payload.Length;
            while (end >= 2 && payload[end - 2] == 0 && payload[end - 1] == 0)
                end -= 2;
            return Encoding.Unicode.GetString(payload[..end]);
        }

        private static byte[] TrimTrailingZeros(ReadOnlySpan<byte> payload)
        {
            var end = payload.Length;
            while (end > 0 && payload[end - 1] == 0x00)
            {
                end--;
            }

            return payload[..end].ToArray();
        }

        private static string DecodeDynamicFieldKey(ulong rawValue, Canboat.Field field)
        {
            var definition = LookupFieldTypeDefinition(field.LookupFieldTypeEnumeration, (int)rawValue);
            return definition?.name ?? $"Unknown ({rawValue})";
        }

        private static (object? Value, int BitsConsumed) DecodeDynamicFieldValue(
            byte[] pgnData,
            int bitOffset,
            Canboat.Field field,
            Canboat.Pgn pgnDefinition)
        {
            var keyField = FindPrecedingDynamicKeyField(pgnDefinition, field)
                ?? throw new InvalidOperationException("No preceding DYNAMIC_FIELD_KEY field was found.");

            var keyBitOffset = GetEffectiveBitOffset(keyField, 0);
            var keyRawValue = ExtractBits(pgnData, keyBitOffset / 8, keyBitOffset % 8, keyField.BitLength);
            var keyDefinition = LookupFieldTypeDefinition(keyField.LookupFieldTypeEnumeration, (int)keyRawValue);

            if (keyDefinition == null)
            {
                var fallbackBitLength = ResolveUnknownDynamicFieldBitLength(pgnData, bitOffset, pgnDefinition, field);
                var fallbackValue = DecodeUnknownDynamicFieldValue(pgnData, bitOffset, fallbackBitLength);
                return (fallbackValue, fallbackBitLength);
            }

            var bitLength = ResolveDynamicFieldBitLength(pgnData, keyDefinition, pgnDefinition, field);
            if (bitLength <= 0)
            {
                throw new InvalidOperationException($"Dynamic field '{field.Name}' has no valid bit length.");
            }

            var rawValue = ExtractBits(pgnData, bitOffset / 8, bitOffset % 8, bitLength);
            var syntheticField = CreateDynamicValueField(field, keyDefinition, bitLength);
            var decodedValue = DecodeFieldValue(rawValue, syntheticField, pgnData, pgnDefinition);
            var finalValue = decodedValue == null ? null : ApplyUnitConversion(decodedValue, syntheticField);

            return (finalValue, bitLength);
        }

        private static Canboat.Field? FindPrecedingDynamicKeyField(Canboat.Pgn pgnDefinition, Canboat.Field field)
        {
            return pgnDefinition.Fields
                .Where(candidate => candidate.Order < field.Order && string.Equals(candidate.FieldType, "DYNAMIC_FIELD_KEY", StringComparison.Ordinal))
                .OrderByDescending(candidate => candidate.Order)
                .FirstOrDefault();
        }

        private static Canboat.Enumfieldtypevalue? LookupFieldTypeDefinition(string enumeration, int value)
        {
            return ((App)Application.Current).CanboatRoot.LookupFieldTypeEnumerations
                .LastOrDefault(item => item.Name == enumeration)?
                .EnumFieldTypeValues
                .FirstOrDefault(item => item.value == value);
        }

        private static int ResolveUnknownDynamicFieldBitLength(
            byte[] pgnData,
            int bitOffset,
            Canboat.Pgn pgnDefinition,
            Canboat.Field valueField)
        {
            var remainingBits = Math.Max(0, (pgnData.Length * 8) - bitOffset);
            if (remainingBits <= 0)
            {
                return 0;
            }

            var candidateLengthField = pgnDefinition.Fields
                .Where(candidate =>
                    candidate.Order < valueField.Order &&
                    string.Equals(candidate.FieldType, "NUMBER", StringComparison.Ordinal) &&
                    (string.Equals(candidate.Id, "length", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(candidate.Id, "minlength", StringComparison.OrdinalIgnoreCase) ||
                     (!string.IsNullOrWhiteSpace(candidate.Name) && candidate.Name.Contains("length", StringComparison.OrdinalIgnoreCase))))
                .OrderByDescending(candidate => candidate.Order)
                .FirstOrDefault();

            if (candidateLengthField != null)
            {
                var lengthBitOffset = GetEffectiveBitOffset(candidateLengthField, 0);
                var rawLength = ExtractBits(pgnData, lengthBitOffset / 8, lengthBitOffset % 8, candidateLengthField.BitLength);
                if (rawLength > 0)
                {
                    var candidateBits = checked((int)Math.Min((ulong)remainingBits, rawLength * 8));
                    if (candidateBits > 0)
                    {
                        return candidateBits;
                    }
                }
            }

            return remainingBits;
        }

        private static object? DecodeUnknownDynamicFieldValue(byte[] pgnData, int bitOffset, int bitLength)
        {
            if (bitLength <= 0)
            {
                return null;
            }

            if (bitOffset % 8 != 0 || bitLength % 8 != 0)
            {
                var rawValue = ExtractBits(pgnData, bitOffset / 8, bitOffset % 8, bitLength);
                return rawValue;
            }

            var byteOffset = bitOffset / 8;
            var byteLength = bitLength / 8;
            if (byteOffset + byteLength > pgnData.Length)
            {
                byteLength = Math.Max(0, pgnData.Length - byteOffset);
            }

            if (byteLength <= 0)
            {
                return null;
            }

            if (byteLength == 1)
            {
                return pgnData[byteOffset];
            }

            var bytes = pgnData.AsSpan(byteOffset, byteLength).ToArray();
            return string.Join(" ", bytes.Select(b => $"0x{b:X2}"));
        }

        private static int ResolveDynamicFieldBitLength(
            byte[] pgnData,
            Canboat.Enumfieldtypevalue definition,
            Canboat.Pgn pgnDefinition,
            Canboat.Field valueField)
        {
            if (!string.IsNullOrWhiteSpace(definition.Bits) &&
                int.TryParse(definition.Bits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedBits) &&
                parsedBits > 0)
            {
                return parsedBits;
            }

            var lengthField = pgnDefinition.Fields
                .Where(candidate => candidate.Order < valueField.Order && string.Equals(candidate.FieldType, "DYNAMIC_FIELD_LENGTH", StringComparison.Ordinal))
                .OrderByDescending(candidate => candidate.Order)
                .FirstOrDefault();

            if (lengthField == null)
            {
                return 0;
            }

            var lengthBitOffset = GetEffectiveBitOffset(lengthField, 0);
            var rawLength = ExtractBits(pgnData, lengthBitOffset / 8, lengthBitOffset % 8, lengthField.BitLength);
            return rawLength > 0 && rawLength <= int.MaxValue / 8
                ? (int)rawLength * 8
                : 0;
        }

        private static Canboat.Field CreateDynamicValueField(Canboat.Field valueField, Canboat.Enumfieldtypevalue definition, int bitLength)
        {
            var syntheticField = new Canboat.Field
            {
                Name = string.IsNullOrWhiteSpace(definition.name) ? valueField.Name : definition.name,
                FieldType = definition.FieldType,
                BitLength = bitLength,
                BitOffset = valueField.BitOffset,
                BitStart = valueField.BitStart,
                Resolution = definition.Resolution == 0 ? 1 : definition.Resolution,
                Signed = definition.Signed,
                RawRangeMax = definition.RawRangeMax,
                SignedRawRangeMax = definition.SignedRawRangeMax,
                LookupEnumeration = definition.LookupEnumeration,
                LookupBitEnumeration = definition.LookupBitEnumeration,
                Unit = definition.Unit,
                Description = valueField.Description
            };

            return syntheticField;
        }

        private static int GetFieldWireBitLength(Canboat.Field field)
        {
            return field.BitSegments is { Length: > 0 }
                ? field.BitSegments.Max(segment => checked(segment.BitOffset + segment.BitLength)) - field.BitOffset
                : field.BitLength;
        }

        private static ulong ExtractFieldBits(byte[] data, Canboat.Field field, int effectiveBitOffset)
        {
            if (field.BitSegments is not { Length: > 0 })
            {
                if (effectiveBitOffset < 0 || field.BitLength < 0 ||
                    (long)effectiveBitOffset + field.BitLength > (long)data.Length * 8)
                    throw new ArgumentException("Numeric field exceeds the payload length.");

                return ExtractBits(data, effectiveBitOffset / 8, effectiveBitOffset % 8, field.BitLength);
            }

            if (field.BitLength is <= 0 or > 64)
                throw new ArgumentException("Segmented numeric fields must contain 1 to 64 value bits.");

            ulong value = 0, covered = 0;
            foreach (var segment in field.BitSegments)
            {
                if (segment.BitLength is <= 0 or > 64 || segment.ValueBitOffset < 0 ||
                    (long)segment.ValueBitOffset + segment.BitLength > field.BitLength)
                    throw new ArgumentException("Invalid numeric bit segment.");

                var bitOffset = (long)segment.BitOffset + effectiveBitOffset - field.BitOffset;
                if (bitOffset < 0 || bitOffset + segment.BitLength > (long)data.Length * 8)
                    throw new ArgumentException("Numeric bit segment exceeds the payload length.");

                var mask = segment.BitLength == 64 ? ulong.MaxValue : (1UL << segment.BitLength) - 1;
                mask <<= segment.ValueBitOffset;
                if ((covered & mask) != 0)
                    throw new ArgumentException("Numeric bit segments overlap in the decoded value.");

                covered |= mask;
                value |= ExtractBits(data, (int)bitOffset / 8, (int)bitOffset % 8, segment.BitLength) << segment.ValueBitOffset;
            }

            var expected = field.BitLength == 64 ? ulong.MaxValue : (1UL << field.BitLength) - 1;
            if (covered != expected)
                throw new ArgumentException("Numeric bit segments do not cover the decoded value.");
            return value;
        }

        private static string DecodeBinaryField(byte[] data, int bitOffset, int bitLength)
        {
            if (bitOffset < 0 || bitLength < 0 || (long)bitOffset + bitLength > (long)data.Length * 8)
            {
                throw new ArgumentException("Binary field exceeds the payload length.");
            }

            var bytes = new byte[(bitLength + 7) / 8];
            for (int i = 0; i < bytes.Length; i++)
            {
                var position = bitOffset + i * 8;
                bytes[i] = (byte)ExtractBits(data, position / 8, position % 8, Math.Min(8, bitLength - i * 8));
            }

            return string.Join(" ", bytes.Select(value => $"0x{value:X2}"));
        }

        // Function to extract bits from the data
        private static ulong ExtractBits(byte[] data, int byteStart, int bitStart, int bitLength)
        {
            ulong value = 0;

            for (int i = 0; i < bitLength; i++)
            {
                int byteIndex = byteStart + (bitStart + i) / 8;
                int bitIndex = (bitStart + i) % 8;

                if (byteIndex >= data.Length)
                    throw new ArgumentOutOfRangeException(nameof(bitStart), "Bit extraction exceeds the payload length.");

                if ((data[byteIndex] & (1 << bitIndex)) != 0)
                    value |= (1UL << i);
            }

            return value;
        }

        // Function to decode the field value based on the field properties
        private static object? DecodeFieldValue(
            ulong rawValue,
            Canboat.Field field,
            byte[]? pgnData = null,
            Canboat.Pgn? pgnDefinition = null)
        {
            // Some proprietary formats reserve the highest wire values as sentinels.
            // Compare integers before resolution/range rounding can hide that boundary.
            if (field.RawRangeMax is ulong rawRangeMax && rawValue > rawRangeMax)
            {
                return "Not available";
            }

            if (field.Signed && field.SignedRawRangeMax is long signedRawRangeMax &&
                DecodeSignedRawValue(rawValue, field.BitLength) > signedRawRangeMax)
            {
                return "Not available";
            }

            if (field.Signed && field.BitLength == 32 && rawValue == int.MaxValue &&
                field.PhysicalQuantity is "GEOGRAPHICAL_LATITUDE" or "GEOGRAPHICAL_LONGITUDE")
                return "Not available";

            switch (field.FieldType)
            {
                case "NUMBER":
                case "MMSI":
                case "TIME":
                case "DATE":
                case "PGN":
                case "DURATION":
                case "FIELD_INDEX":
                    double decodedNumberValue = DecodeSignedOrUnsignedNumber(rawValue, field);

                    return decodedNumberValue;

                case "FLOAT":
                    double floatingValue = field.BitLength switch
                    {
                        32 => BitConverter.Int32BitsToSingle(unchecked((int)rawValue)),
                        64 => BitConverter.Int64BitsToDouble(unchecked((long)rawValue)),
                        _ => throw new NotSupportedException("FLOAT fields require 32 or 64 bits.")
                    };
                    if (!double.IsFinite(floatingValue))
                        return "Not available";
                    if (field.Offset != 0)
                        floatingValue += field.Offset;
                    return floatingValue * field.Resolution;

                case "DECIMAL":
                    return DecodeSignedOrUnsignedNumber(rawValue, field);

                case "ISO_NAME":
                    return DecodeIsoName(rawValue);

                case "LOOKUP":
                    return DecodeLookupValue(rawValue, field);

                case "INDIRECT_LOOKUP":
                    return DecodeIndirectLookupValue(rawValue, field, pgnData, pgnDefinition);
                case "BITLOOKUP":
                    return DecodeBitLookup(rawValue, field);
                case "FIELDTYPE_LOOKUP":
                case "DYNAMIC_FIELD_KEY":
                    return DecodeDynamicFieldKey(rawValue, field);
                case "DYNAMIC_FIELD_LENGTH":
                    return rawValue;
                case "STRING_LZ":
                    break;
                case "STRING_LAU":
                    break;
                case "BINARY":
                    break;
                case "RESERVED":
                    break;
                case "SPARE":
                    break;
                case "VARIABLE":
                    break;
                case "KEY_VALUE":
                    break;
                default:
                    throw new NotSupportedException($"Field type '{field.FieldType}' is not supported.");
            }
            return null;

        }

        private static string DecodeLookupValue(ulong rawValue, Canboat.Field field)
        {
            var decoded = Lookup(field.LookupEnumeration, (int)rawValue);
            if (!decoded.StartsWith("Unknown", StringComparison.Ordinal))
            {
                return decoded;
            }

            return IsNotAvailableLookupValue(rawValue, field)
                ? "Not available"
                : decoded;
        }

        private static bool IsNotAvailableLookupValue(ulong rawValue, Canboat.Field field)
        {
            if (field.RawRangeMax is ulong rawRangeMax)
            {
                return rawValue > rawRangeMax;
            }

            if (field.BitLength is <= 0 or >= 64)
            {
                return false;
            }

            var allBitsSet = (1UL << field.BitLength) - 1;
            if (rawValue == allBitsSet)
            {
                return true;
            }

            if (!field.RangeMax.HasValue)
            {
                return false;
            }

            var rangeMax = (ulong)field.RangeMax.Value;
            return rawValue >= rangeMax;
        }

        private static JsonObject DecodeIsoName(ulong rawValue)
        {
            var deviceClass = (int)ExtractRawBits(rawValue, 49, 7);

            return new JsonObject
            {
                ["Unique Number"] = (double)ExtractRawBits(rawValue, 0, 21),
                ["Manufacturer Code"] = Lookup("MANUFACTURER_CODE", (int)ExtractRawBits(rawValue, 21, 11)),
                ["Device Instance Lower"] = (double)ExtractRawBits(rawValue, 32, 3),
                ["Device Instance Upper"] = (double)ExtractRawBits(rawValue, 35, 5),
                ["Device Function"] = LookupIndirect("DEVICE_FUNCTION", deviceClass, (int)ExtractRawBits(rawValue, 40, 8)),
                ["Device Class"] = Lookup("DEVICE_CLASS", deviceClass),
                ["System Instance"] = (double)ExtractRawBits(rawValue, 56, 4),
                ["Industry Group"] = Lookup("INDUSTRY_CODE", (int)ExtractRawBits(rawValue, 60, 3)),
                ["Arbitrary address capable"] = Lookup("YES_NO", (int)ExtractRawBits(rawValue, 63, 1))
            };
        }

        private static ulong ExtractRawBits(ulong value, int bitOffset, int bitLength)
        {
            if (bitLength <= 0)
            {
                return 0;
            }

            if (bitLength >= 64)
            {
                return value >> bitOffset;
            }

            return (value >> bitOffset) & ((1UL << bitLength) - 1);
        }

        private static double DecodeSignedOrUnsignedNumber(ulong rawValue, Canboat.Field field)
        {
            if (!field.Signed || field.BitLength <= 1)
            {
                return ((double)rawValue + field.Offset) * field.Resolution;
            }

            return ((double)DecodeSignedRawValue(rawValue, field.BitLength) + field.Offset) * field.Resolution;
        }

        private static long DecodeSignedRawValue(ulong rawValue, int bitLength)
        {
            if (bitLength >= 64 || bitLength <= 1)
            {
                return unchecked((long)rawValue);
            }

            var shift = 64 - bitLength;
            return unchecked((long)(rawValue << shift)) >> shift;
        }

        private static object DecodeIndirectLookupValue(
            ulong rawValue,
            Canboat.Field field,
            byte[]? pgnData,
            Canboat.Pgn? pgnDefinition)
        {
            if (pgnData == null || pgnDefinition?.Fields == null)
            {
                return $"Unknown ({rawValue})";
            }

            var fieldOrder = field.LookupIndirectEnumerationFieldOrder;
            if (fieldOrder <= 0 || fieldOrder > pgnDefinition.Fields.Length)
            {
                return $"Unknown ({rawValue})";
            }

            var indirectField = pgnDefinition.Fields[fieldOrder - 1];
            var indirectBitOffset = GetEffectiveBitOffset(indirectField, 0);
            var rawIndirectValue = ExtractBits(
                pgnData,
                indirectBitOffset / 8,
                indirectBitOffset % 8,
                indirectField.BitLength);

            return LookupIndirect(field.LookupIndirectEnumeration, (int)rawIndirectValue, (int)rawValue);
        }

        public static string Lookup(string enumeration, int value)
        {
            var lookupEnum = ((App)Application.Current).CanboatRoot.LookupEnumerations
                .LastOrDefault(le => le.Name == enumeration);

            if (lookupEnum != null)
            {
                // Find the matching value in the EnumValues
                var lookupValue = lookupEnum.EnumValues.FirstOrDefault(ev => ev.Value == value)?.Name;

                if (lookupValue != null)
                {
                    return lookupValue; // Return the string representation
                }

                return $"Unknown ({value})"; // No match found
            }

            return $"Unknown Enumeration ({enumeration})"; // LookupEnumeration not found

        }
        public static string LookupIndirect(string enumeration, int value1, int value2)
        {
            var lookupEnum = ((App)Application.Current).CanboatRoot.LookupIndirectEnumerations
                .LastOrDefault(le => le.Name == enumeration);

            if (lookupEnum != null)
            {

                var match = lookupEnum.EnumValues
                .FirstOrDefault(ev => ev.Value1 == value1 && ev.Value2 == value2);

                if (match != null)
                {
                    return match.Name;
                }

                // Return a default message if no match is found
                return $"Unknown ({value1} {value2})";
            }
            
            return $"Unknown Enumeration ({enumeration})"; // LookupEnumeration not found
        }

        private static object ApplyUnitConversion(object decodedValue, Canboat.Field field)
        {
            if (decodedValue is double numericValue)
            {
                numericValue = RoundByResolution(numericValue, field);

                if (field.Unit == "m/s")
                {
                    // Convert to knots
                    var valueInKnots = numericValue * 1.94384; // Conversion factor
                    return $"{valueInKnots:F2} kts"; // Format to 2 decimal places
                }
                else if (field.Unit == "rad")
                {
                    // Convert to degrees
                    var valueInDegrees = numericValue * (180.0 / Math.PI);
                    return $"{valueInDegrees:F1} deg"; // Format to 1 decimal place
                }
                else if (field.Unit == "rad/s")
                {
                    // Convert to degrees
                    var valueInDegrees = numericValue * (180.0 / Math.PI);
                    return $"{valueInDegrees:F1} deg/s"; // Format to 1 decimal place
                }
                else if (field.Unit == "K")
                {
                    // Convert to Celsius
                    var valueInCelsius = numericValue - 273.15;
                    return $"{valueInCelsius:F1} deg C"; // Format to 1 decimal place
                }
                else if (field.Unit == "s")
                {
                    // Convert seconds to H:M:S format
                    TimeSpan time = TimeSpan.FromSeconds(numericValue);
                    var sign = time.Ticks < 0 ? "-" : "";
                    var magnitude = time.Duration();
                    string hms = $"{sign}{(long)magnitude.TotalHours}:{magnitude.Minutes:D2}:{magnitude.Seconds:D2}";
                    return $"{hms}";
                }
                else if (field.Unit == "d")
                {
                    if (field.FieldType == "DATE" && numericValue <= 0)
                    {
                        return null;
                    }

                    return $"{DateTime.UnixEpoch.AddDays(numericValue):yyyy-MM-dd}";
                }
                else if (field.Unit == "deg")
                {
                    var absoluteDegrees = Math.Abs(numericValue);
                    var sign = numericValue < 0 ? "-" : "";
                    return $"{sign}{(int)absoluteDegrees} deg {(absoluteDegrees - (int)absoluteDegrees) * 60:F4} min";
                }

                else if (!string.IsNullOrEmpty(field.Unit))
                {
                    // If a unit exists but no special conversion is needed
                    return $"{numericValue.ToString(BuildFixedPointFormat(field), CultureInfo.InvariantCulture)} {field.Unit}";
                }

                return numericValue;
            }

            // If the value doesn't require conversion, return it as-is
            return decodedValue;
        }

        private static double RoundByResolution(double value, Canboat.Field field)
        {
            // IEEE floating-point precision is carried by the value, not Resolution.
            if (field.FieldType == "FLOAT")
                return value;

            int decimals = GetDisplayDecimals(field);
            if (decimals <= 0)
            {
                return Math.Round(value, 0, MidpointRounding.AwayFromZero);
            }

            return Math.Round(value, decimals, MidpointRounding.AwayFromZero);
        }

        private static string BuildFixedPointFormat(Canboat.Field field)
        {
            if (field.FieldType == "FLOAT")
                return field.BitLength == 32 ? "G9" : "G17";

            int decimals = GetDisplayDecimals(field);
            return decimals <= 0 ? "F0" : $"F{decimals}";
        }

        private static int GetDisplayDecimals(Canboat.Field field)
        {
            double resolution = Math.Abs(field.Resolution);
            if (resolution <= 0)
            {
                return 0;
            }

            int decimals = 0;
            while (resolution < 1 && decimals < 6)
            {
                resolution *= 10;
                decimals++;
            }

            return decimals;
        }

        public static Canboat.Pgn MatchPgnFromRecord(
            List<Canboat.Pgn> pgnList,
            Nmea2000Record record)
        {
            // Filter the list to only include PGNs that match the given PGN number
            var matchingPgns = pgnList.Where(p => p.PGN == Convert.ToUInt32(record.PGN));

            // Convert Data string (hex values separated by spaces) to a byte array
            var dataBytes = record.Data
                .Split(' ')
                .Select(hex => Convert.ToByte(hex, 16))
                .ToArray();

            foreach (var pgnDefinition in matchingPgns)
            {
                bool isMatch = true;

                foreach (var field in pgnDefinition.Fields)
                {
                    if (field.Match.HasValue)
                    {
                        // Extract the field value
                        ulong rawFieldValue = ExtractFieldValue(dataBytes, field);

                        // Decode the field value using DecodeFieldValue
                        var decodedValue = DecodeFieldValue(rawFieldValue, field);

                        // Check if the decoded value matches the expected Match value
                        if (!decodedValue.Equals(field.Match.Value))
                        {
                            isMatch = false;
                            break; // Exit early if a mismatch is found
                        }
                    }
                }

                if (isMatch)
                {
                    return pgnDefinition;
                }
            }

            return null; // No matching PGN found
        }
        private static ulong ExtractFieldValue(byte[] dataBytes, Canboat.Field field)
        {
            // Calculate the starting byte and bit positions
            int byteIndex = field.BitOffset / 8;
            int bitOffsetInByte = field.BitOffset % 8;

            // Calculate the number of bytes the field spans
            int bitLength = field.BitLength;
            int byteSpan = (bitLength + bitOffsetInByte + 7) / 8; // Round up to the next full byte

            // Extract the relevant bytes
            ulong extractedValue = 0;
            for (int i = 0; i < byteSpan; i++)
            {
                if (byteIndex + i < dataBytes.Length)
                {
                    extractedValue |= (ulong)dataBytes[byteIndex + i] << (8 * i); // Combine bytes into a single value
                }
            }

            // Shift to remove extra leading bits and mask the field length
            extractedValue >>= bitOffsetInByte; // Adjust for the bit offset within the starting byte
            extractedValue &= (ulong)((1L << bitLength) - 1); // Mask to keep only the number of bits defined by BitLength

            return extractedValue;
        }

        public static Dictionary<int, int> GetPgnsWithManufacturerCode(List<Canboat.Pgn> pgnList)
        {
            return pgnList
               .GroupBy(pgn => pgn.PGN)
               .ToDictionary(group => group.Key, group => group.Count());
        }
        public static (ulong Mask, ulong MatchValue) GetBitmapMaskAndMatchValue(Canboat.Pgn pgn)
        {
            ulong mask = 0;
            ulong matchValue = 0;

            foreach (var field in pgn.Fields)
            {
                if (field.Match.HasValue) // Check if the field has a Match property
                {
                    // Create the bitmask for the field
                    ulong fieldMask = ((1UL << field.BitLength) - 1) << field.BitOffset;
                    mask |= fieldMask;

                    // Combine the match value into the proper bit offset
                    matchValue |= ((ulong)field.Match.Value << field.BitOffset);
                }
            }

            return (mask, matchValue);
        }

        public static void GenerateDeviceInfo(List<Nmea2000Record> records)
        {
            // PGN 60928: ISO Address Claim. Every NMEA 2000 device should send this,
            // so use it as the baseline device identity when Product Information is absent.
            var filteredRecords = records.Where(record => record.PGN == "60928").ToList();
            foreach (var record in filteredRecords)
            {
                var dataBytes = record.PayloadBytes;
                var pgnDefinition = ((App)Application.Current).CanboatRoot.PGNs
                    .FirstOrDefault(q => q.PGN.ToString() == record.PGN);
                var jsonObject = pgnDefinition == null ? null : DecodePgnData(dataBytes, pgnDefinition);

                if (jsonObject?["Fields"] is not JsonArray fieldsArray)
                {
                    continue;
                }

                var fields = fieldsArray.OfType<JsonObject>().ToList();
                var address = Convert.ToByte(record.Source);
                Globals.Devices[address] = new Device
                {
                    Address = address,
                    MfgCode = GetDecodedFieldString(fields, "Manufacturer Code"),
                    DeviceClass = GetDecodedFieldString(fields, "Device Class"),
                    DeviceFunction = GetDecodedFieldString(fields, "Device Function")
                };
            }

            // PGN 126996: Product Information. This is richer but not always present;
            // when it appears, merge it into the baseline 60928 device entry.
            filteredRecords = records.Where(record => record.PGN == "126996").ToList();
            foreach (var record in filteredRecords)
            {
                var dataBytes = record.PayloadBytes;
                var pgnDefinition = ((App)Application.Current).CanboatRoot.PGNs
                    .FirstOrDefault(q => q.PGN.ToString() == record.PGN);
                var jsonObject = pgnDefinition == null ? null : DecodePgnData(dataBytes, pgnDefinition);

                if (jsonObject?["Fields"] is not JsonArray fieldsArray)
                {
                    continue;
                }

                var fields = fieldsArray.OfType<JsonObject>().ToList();
                var address = Convert.ToByte(record.Source);
                if (!Globals.Devices.TryGetValue(address, out var dev))
                {
                    dev = new Device { Address = address };
                    Globals.Devices[address] = dev;
                }

                dev.ProductCode = GetDecodedFieldDouble(fields, "Product Code") ?? dev.ProductCode;
                dev.ModelID = GetDecodedFieldString(fields, "Model ID") ?? dev.ModelID;
                dev.SoftwareVersionCode = GetDecodedFieldString(fields, "Software Version Code") ?? dev.SoftwareVersionCode;
                dev.ModelVersion = GetDecodedFieldString(fields, "Model Version") ?? dev.ModelVersion;
                dev.ModelSerialCode = GetDecodedFieldString(fields, "Model Serial Code") ?? dev.ModelSerialCode;
                dev.MfgCode = GetDecodedFieldString(fields, "Manufacturer Code") ?? dev.MfgCode;
            }
        }

        private static string? GetDecodedFieldString(IEnumerable<JsonObject> fields, string fieldName)
        {
            var value = fields.FirstOrDefault(obj => obj.ContainsKey(fieldName))?[fieldName];
            if (value == null)
            {
                return null;
            }

            return value.GetValue<object>()?.ToString();
        }

        private static double? GetDecodedFieldDouble(IEnumerable<JsonObject> fields, string fieldName)
        {
            var value = fields.FirstOrDefault(obj => obj.ContainsKey(fieldName))?[fieldName];
            if (value == null)
            {
                return null;
            }

            if (value.GetValue<object>() is double doubleValue)
            {
                return doubleValue;
            }

            return double.TryParse(value.ToString(), CultureInfo.InvariantCulture, out var parsedValue)
                ? parsedValue
                : null;
        }
        public static void ComputeMatchValueAndBitmask(List<Canboat.Pgn> pgnDefinitions)
        {
            var tupleList = new List<(int PGN, ulong MatchValue, ulong Mask, int PGNIndex)>();
            var matchFieldsByIndex = new Dictionary<int, Canboat.Field[]>();

            for (int i = 0; i < pgnDefinitions.Count; i++)
            {
                var pgnDefinition = pgnDefinitions[i];
                ulong matchValue = 0;
                ulong mask = 0;

                if (pgnDefinition.Fields == null || pgnDefinition.Fields.Length == 0)
                    continue;

                var matchFields = pgnDefinition.Fields.Where(field => field.Match.HasValue).ToArray();
                if (matchFields.Length > 0)
                    matchFieldsByIndex[i] = matchFields;

                foreach (var field in matchFields)
                {
                    // The first eight bytes are a quick prefilter. Later match fields
                    // and split fields are verified against their full wire extents.
                    if (field.BitOffset >= 0 && field.BitOffset < 64 && field.BitLength > 0 &&
                        field.BitSegments is not { Length: > 0 })
                    {
                        var prefixBits = Math.Min(field.BitLength, 64 - field.BitOffset);
                        ulong fieldMask = (prefixBits == 64 ? ulong.MaxValue : (1UL << prefixBits) - 1) << field.BitOffset;

                        matchValue |= ((ulong)field.Match!.Value << field.BitOffset) & fieldMask;

                        // Add the field's mask to the overall mask
                        mask |= fieldMask;
                    }
                }

                // Zero-mask definitions are genuine generic fallbacks, indexed with
                // the conditional variants so every consumer resolves the same way.
                tupleList.Add((pgnDefinition.PGN, matchValue, mask, i));
            }
            Globals.PgnMatchFields = matchFieldsByIndex;
            Globals.InitializePGNLookup(tupleList);
        }

        public static int? MatchDataAgainstLookup(byte[] dataBytes, int pgn)
        {
            var originalBytes = dataBytes;
            var availableBits = Math.Min(dataBytes.Length, 8) * 8;
            var availableMask = availableBits == 64 ? ulong.MaxValue : (1UL << availableBits) - 1;
            if (dataBytes.Length < 8)
            {
                var paddedBytes = new byte[8];
                Array.Copy(dataBytes, paddedBytes, dataBytes.Length);
                dataBytes = paddedBytes;
            }

            // Convert the first 8 bytes to ulong
            ulong data = BitConverter.ToUInt64(dataBytes, 0);

            int? matchedIndex = null;
            int? genericIndex = null;

            // Iterate through the dictionary. Prefer the last matching definition so
            // later local.json overrides win over earlier upstream canboat entries.
            foreach (var matcher in Globals.PGNListLookup[pgn])
            {
                ulong matchValue = matcher.Item1;
                ulong mask = matcher.Item2;

                if (!Globals.PgnMatchFields.TryGetValue(matcher.Item3, out var matchFields))
                {
                    genericIndex = matcher.Item3;
                    continue;
                }

                if ((mask & ~availableMask) != 0)
                {
                    continue;
                }

                // Apply the mask and check against the match value
                if ((data & mask) == matchValue && matchFields.All(field => MatchesField(originalBytes, field)))
                {
                    matchedIndex = matcher.Item3;
                }
            }

            return matchedIndex ?? genericIndex;
        }

        private static bool MatchesField(byte[] data, Canboat.Field field)
        {
            if (field.BitLength is <= 0 or > 64)
                return false;
            try
            {
                return ExtractFieldBits(data, field, field.BitOffset) == (ulong)field.Match!.Value;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        internal static Canboat.Pgn? ResolveRecordDefinition(Nmea2000Record record)
        {
            var root = (Application.Current as App)?.CanboatRoot;
            if (root?.PGNs == null || !int.TryParse(record.PGN, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pgn))
                return null;
            // Cached indices may refer to another definition after reload. Re-resolve
            // against the current payload and current definition lookup every time.
            var index = MatchDataAgainstLookup(record.PayloadBytes, pgn);
            return index is int value && value >= 0 && value < root.PGNs.Count && root.PGNs[value].PGN == pgn
                ? root.PGNs[value] : null;
        }

        internal static JsonObject? DecodeRecord(Nmea2000Record record)
        {
            try
            {
                var definition = ResolveRecordDefinition(record);
                if (definition?.PreferOverSeatalk1Decoder == true)
                    return DecodePgnData(record.PayloadBytes, definition);
                if (Seatalk1Parser.TryDecodeEmbeddedSeatalk1(record.PGN, record.PayloadBytes) is { } seatalk)
                    return seatalk;
                if (definition == null)
                    return null;
                var decoded = DecodePgnData(record.PayloadBytes, definition);
                return decoded;
            }
            catch
            {
                return null;
            }
        }
    }
}
