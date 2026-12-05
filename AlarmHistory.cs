using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using Nmea2000Record = NMEA2000Analyzer.MainWindow.Nmea2000Record;

namespace NMEA2000Analyzer
{
    /// <summary>
    /// Builds the alarm history from alarms.json. The code holds no packet-specific
    /// knowledge: records are selected by matched definition Id, and keys, labels,
    /// details and events are composed from decoded field names and lookup values.
    /// </summary>
    internal static class AlarmHistory
    {
        private const string ConfigFileName = "alarms.json";

        public sealed class Config
        {
            public List<TextLink> TextLinks { get; set; } = new();
            public List<Source> Sources { get; set; } = new();
        }

        /// <summary>Text taken from one definition and shown on related records.</summary>
        public sealed class TextLink
        {
            public string Name { get; set; } = string.Empty;
            public string DefinitionId { get; set; } = string.Empty;
            public List<string> KeyFields { get; set; } = new();
            public Part? Text { get; set; }
        }

        public sealed class Source
        {
            public string DefinitionId { get; set; } = string.Empty;
            public string? KeyGroup { get; set; }
            public List<string> KeyFields { get; set; } = new();
            public bool KeyIncludesLabel { get; set; }
            public Part? Label { get; set; }
            public List<Detail> Details { get; set; } = new();
            public List<EventRule> Events { get; set; } = new();
            public string DefaultEvent { get; set; } = "Alarm";
            public bool SelectedRecordSummary { get; set; }
        }

        public sealed class Detail
        {
            public string? Label { get; set; }
            public Part? Value { get; set; }
        }

        public sealed class EventRule
        {
            public string Field { get; set; } = string.Empty;
            public List<string> Values { get; set; } = new();
            public string Event { get; set; } = string.Empty;
        }

        /// <summary>
        /// One value expression. Exactly one of Field, Text, LinkedText, FirstOf or Join is set.
        /// </summary>
        public sealed class Part
        {
            public string? Field { get; set; }
            public string? Text { get; set; }
            public string? LinkedText { get; set; }
            public List<Part>? FirstOf { get; set; }
            public List<Part>? Join { get; set; }
            public string Separator { get; set; } = " - ";
        }

        private sealed class Context
        {
            public required IReadOnlyDictionary<string, string> Fields { get; init; }
            public required IReadOnlyDictionary<string, Dictionary<string, string>> LinkedTexts { get; init; }
            public required IReadOnlyDictionary<string, TextLink> Links { get; init; }
        }

        public static Config LoadConfig()
        {
            var path = Path.Combine(AppContext.BaseDirectory, ConfigFileName);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"{ConfigFileName} was not found next to the application.", path);
            }

            try
            {
                return JsonSerializer.Deserialize<Config>(File.ReadAllText(path), new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                }) ?? new Config();
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"{ConfigFileName} is malformed: {ex.Message}", ex);
            }
        }

        public static List<AlarmHistoryEntry> Build(IEnumerable<Nmea2000Record> records, Config config)
        {
            var sourcesById = config.Sources
                .Where(source => !string.IsNullOrWhiteSpace(source.DefinitionId))
                .GroupBy(source => source.DefinitionId, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            var linksByDefinition = config.TextLinks
                .Where(link => !string.IsNullOrWhiteSpace(link.DefinitionId))
                .ToLookup(link => link.DefinitionId, StringComparer.Ordinal);
            var links = config.TextLinks
                .Where(link => !string.IsNullOrWhiteSpace(link.Name))
                .GroupBy(link => link.Name, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

            var definitionIds = new HashSet<string>(sourcesById.Keys, StringComparer.Ordinal);
            definitionIds.UnionWith(config.TextLinks.Select(link => link.DefinitionId));
            var candidatePgns = GetPgnsForDefinitions(definitionIds);

            var matched = new List<(Nmea2000Record Record, string DefinitionId, IReadOnlyDictionary<string, string> Fields)>();
            foreach (var record in records)
            {
                if (record.PGN == null || !candidatePgns.Contains(record.PGN))
                {
                    continue;
                }

                var definition = PgnDefinitions.ResolveRecordDefinition(record);
                if (definition?.Id == null || !definitionIds.Contains(definition.Id))
                {
                    continue;
                }

                var decoded = PgnDefinitions.DecodeRecord(record);
                if (decoded == null)
                {
                    continue;
                }

                matched.Add((record, definition.Id, MainWindow.ExtractDecodedFields(decoded)));
            }

            matched = matched
                .OrderBy(item => CaptureTimestamp.ForComparison(item.Record.Timestamp ?? string.Empty))
                .ThenBy(item => item.Record.LogSequenceNumber)
                .ToList();

            // First pass: collect linked texts so that text sent after an alarm still labels it.
            var linkedTexts = links.Keys.ToDictionary(
                name => name,
                _ => new Dictionary<string, string>(StringComparer.Ordinal),
                StringComparer.Ordinal);
            foreach (var (_, definitionId, fields) in matched)
            {
                foreach (var link in linksByDefinition[definitionId])
                {
                    var key = BuildKey(fields, link.KeyFields);
                    var text = Evaluate(link.Text, new Context { Fields = fields, LinkedTexts = linkedTexts, Links = links });
                    if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(text) && linkedTexts.TryGetValue(link.Name, out var map))
                    {
                        map[key] = text;
                    }
                }
            }

            var entries = new List<AlarmHistoryEntry>();
            var activeAlarmStates = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (record, definitionId, fields) in matched)
            {
                if (!sourcesById.TryGetValue(definitionId, out var source))
                {
                    continue;
                }

                var context = new Context { Fields = fields, LinkedTexts = linkedTexts, Links = links };
                var label = Evaluate(source.Label, context);
                var alarmEvent = ClassifyEvent(source, fields);
                var keyParts = new List<string>
                {
                    record.Source ?? string.Empty,
                    source.KeyGroup ?? source.DefinitionId,
                    BuildKey(fields, source.KeyFields)
                };
                if (source.KeyIncludesLabel)
                {
                    keyParts.Add(label);
                }

                if (!ShouldInclude(string.Join("|", keyParts), alarmEvent, activeAlarmStates))
                {
                    continue;
                }

                entries.Add(new AlarmHistoryEntry
                {
                    SequenceNumber = record.LogSequenceNumber,
                    Timestamp = record.Timestamp ?? string.Empty,
                    Source = record.Source ?? string.Empty,
                    Device = record.DeviceInfo ?? string.Empty,
                    Pgn = record.PGN ?? string.Empty,
                    Event = alarmEvent,
                    Alarm = label,
                    Details = BuildDetails(source, context)
                });
            }

            return entries
                .OrderBy(entry => CaptureTimestamp.ForComparison(entry.Timestamp))
                .ThenBy(entry => entry.Source, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        /// Label and details for a single record whose source enables SelectedRecordSummary.
        /// Linked texts are not available here; only the record's own fields are used.
        /// </summary>
        public static string BuildSelectedRecordSummary(Nmea2000Record record, JsonObject decoded)
        {
            Config config;
            try
            {
                config = LoadConfig();
            }
            catch (Exception)
            {
                return string.Empty;
            }

            var definitionId = PgnDefinitions.ResolveRecordDefinition(record)?.Id;
            var source = config.Sources.FirstOrDefault(item =>
                item.SelectedRecordSummary && string.Equals(item.DefinitionId, definitionId, StringComparison.Ordinal));
            if (source == null)
            {
                return string.Empty;
            }

            var context = new Context
            {
                Fields = MainWindow.ExtractDecodedFields(decoded),
                LinkedTexts = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal),
                Links = new Dictionary<string, TextLink>(StringComparer.Ordinal)
            };
            return JoinNonEmpty(" | ", Evaluate(source.Label, context), BuildDetails(source, context));
        }

        private static HashSet<string> GetPgnsForDefinitions(ISet<string> definitionIds)
        {
            var root = (Application.Current as App)?.CanboatRoot;
            var pgns = new HashSet<string>(StringComparer.Ordinal);
            if (root?.PGNs == null)
            {
                return pgns;
            }

            foreach (var definition in root.PGNs)
            {
                if (definition.Id != null && definitionIds.Contains(definition.Id))
                {
                    pgns.Add(definition.PGN.ToString(CultureInfo.InvariantCulture));
                }
            }

            return pgns;
        }

        private static string ClassifyEvent(Source source, IReadOnlyDictionary<string, string> fields)
        {
            foreach (var rule in source.Events)
            {
                var value = GetField(fields, rule.Field);
                if (rule.Values.Any(candidate => string.Equals(candidate, value, StringComparison.OrdinalIgnoreCase)))
                {
                    return rule.Event;
                }
            }

            return source.DefaultEvent;
        }

        private static string BuildDetails(Source source, Context context)
        {
            return JoinNonEmpty("; ", source.Details
                .Select(detail =>
                {
                    var value = Evaluate(detail.Value, context);
                    return string.IsNullOrWhiteSpace(detail.Label) || string.IsNullOrWhiteSpace(value)
                        ? value
                        : $"{detail.Label}: {value}";
                })
                .ToArray());
        }

        private static string BuildKey(IReadOnlyDictionary<string, string> fields, IEnumerable<string> keyFields)
        {
            return string.Join("|", keyFields.Select(field => GetField(fields, field)));
        }

        private static string Evaluate(Part? part, Context context)
        {
            if (part == null)
            {
                return string.Empty;
            }

            if (part.Field != null)
            {
                return GetField(context.Fields, part.Field);
            }

            if (part.Text != null)
            {
                return part.Text;
            }

            if (part.LinkedText != null)
            {
                if (!context.Links.TryGetValue(part.LinkedText, out var link) ||
                    !context.LinkedTexts.TryGetValue(part.LinkedText, out var texts))
                {
                    return string.Empty;
                }

                var key = BuildKey(context.Fields, link.KeyFields);
                return !string.IsNullOrWhiteSpace(key) && texts.TryGetValue(key, out var text) ? text : string.Empty;
            }

            if (part.FirstOf != null)
            {
                return part.FirstOf.Select(item => Evaluate(item, context))
                    .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
            }

            if (part.Join != null)
            {
                return JoinNonEmpty(part.Separator, part.Join.Select(item => Evaluate(item, context)).ToArray());
            }

            return string.Empty;
        }

        private static bool ShouldInclude(string alarmKey, string alarmEvent, ISet<string> activeAlarmStates)
        {
            if (string.IsNullOrWhiteSpace(alarmKey))
            {
                return true;
            }

            switch (alarmEvent)
            {
                case "Triggered":
                    activeAlarmStates.Add(alarmKey);
                    return true;
                case "Cleared":
                    if (!activeAlarmStates.Contains(alarmKey))
                    {
                        return false;
                    }

                    activeAlarmStates.Remove(alarmKey);
                    return true;
                case "Suppressed":
                case "Acknowledged":
                case "Silenced":
                    activeAlarmStates.Add(alarmKey);
                    return true;
                default:
                    return true;
            }
        }

        private static string GetField(IReadOnlyDictionary<string, string> fields, string fieldName)
        {
            return fields.TryGetValue(fieldName, out var value) ? value : string.Empty;
        }

        private static string JoinNonEmpty(string separator, params string[] values)
        {
            return string.Join(separator, values.Where(value => !string.IsNullOrWhiteSpace(value)));
        }
    }
}
