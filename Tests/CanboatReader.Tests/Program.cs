using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using Newtonsoft.Json.Linq;
using NMEA2000Analyzer;

internal static class Program
{
    private static int checks;
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };
    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
        checks++;
    }

    [STAThread]
    private static void Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Options.Converters.Add(new JsonStringCoercionConverter());
        var repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        var catalog = args.Length > 1 ? args[1] : Path.Combine(repo, "bin/Debug/net8.0-windows/canboat.json");
        var localPath = args.Length > 2 ? args[2] : Path.Combine(repo, "local.json");
        var merged = JObject.Parse(File.ReadAllText(catalog));
        var local = JObject.Parse(File.ReadAllText(localPath));
        merged.Merge(local, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Concat });
        foreach (var method in new[] { "ApplyLocalPgnOverrides", "ApplyLocalEnumerationOverrides" })
            typeof(PgnDefinitions).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)?.Invoke(null, new object[] { merged, local });
        var root = JsonSerializer.Deserialize<Canboat.Rootobject>(merged.ToString(), Options)!;
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown, CanboatRoot = root };
        PgnDefinitions.ComputeMatchValueAndBitmask(root.PGNs);
        if (args.Length > 0 && args[0] == "replay")
        {
            using var output = File.CreateText(args[4]);
            int records = 0;
            foreach (var line in File.ReadLines(args[3]))
            {
                var sample = JsonNode.Parse(line)!;
                int pgn = sample["pgn"]!.GetValue<int>();
                var bytes = sample["raw"]!.GetValue<string>().Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => Convert.ToByte(s.Replace("0x", ""), 16)).ToArray();
                var result = new JsonObject { ["index"] = records++, ["pgn"] = pgn };
                try
                {
                    var index = PgnDefinitions.MatchDataAgainstLookup(bytes, pgn);
                    result["id"] = index.HasValue ? root.PGNs[index.Value].Id : null;
                    result["decoded"] = index.HasValue ? PgnDefinitions.DecodePgnData(bytes, root.PGNs[index.Value]) : null;
                }
                catch (Exception ex) { result["error"] = ex.GetType().Name + ": " + ex.Message; }
                output.WriteLine(result.ToJsonString());
            }
            Console.WriteLine($"Replayed {records} recorded payload variants.");
        }
        else
        {
            ReaderChecks(root, catalog);
            Console.WriteLine($"PASS: {checks} standard canboat reader checks");
        }
        app.Shutdown();
    }

    private static Canboat.Pgn Definition(string json) => JsonSerializer.Deserialize<Canboat.Pgn>(json, Options)!;
    private static JsonObject Decode(string hex, Canboat.Pgn definition) => PgnDefinitions.DecodePgnData(Convert.FromHexString(hex), definition)!;
    private static JsonObject Fields(JsonObject decoded)
    {
        var fields = new JsonObject();
        foreach (var item in decoded["Fields"]!.AsArray())
            foreach (var pair in item!.AsObject()) fields[pair.Key] = pair.Value?.DeepClone();
        return fields;
    }

    private static void ReaderChecks(Canboat.Rootobject root, string catalog)
    {
        var shortFixed = Definition("""
        {"PGN":1,"Length":4,"Fields":[
          {"Order":1,"Name":"First","FieldType":"NUMBER","BitOffset":0,"BitLength":8,"Resolution":1},
          {"Order":2,"Name":"Second","FieldType":"NUMBER","BitOffset":8,"BitLength":24,"Resolution":1}]}
        """);
        var shortDecoded = Decode("07", shortFixed);
        Check(shortDecoded["Warnings"] is JsonArray && Fields(shortDecoded)["First"]!.GetValue<double>() == 7,
            "Length is a byte count; a truncated payload retains its available header");
        var fallback = root.PGNs.Single(p => p.Id == "0x1ef00ManufacturerProprietaryFastPacketAddressed");
        shortDecoded = Decode("3B9F00FF12", fallback);
        Check(shortDecoded["Warnings"] == null && Fields(shortDecoded)["Data"]!.GetValue<string>() == "0x00 0xFF 0x12",
            "Standard fallback length is an opaque maximum and preserves the available bytes");
        var bounded = Definition("""
        {"PGN":1,"Description":"Referenced bits","Fields":[
          {"Order":1,"Name":"Bits","FieldType":"NUMBER","BitLength":8,"Resolution":1},
          {"Order":2,"Name":"Payload","FieldType":"BINARY","BitLengthVariable":true,"BitLengthField":1},
          {"Order":3,"Name":"After","FieldType":"NUMBER","BitLength":4,"Resolution":1}]}
        """);
        var d = Decode("0CABC5", bounded);
        Check(d["Warnings"] == null && Fields(d)["After"]!.GetValue<double>() == 12, "BitLengthField counts bits and advances to an unaligned following scalar");
        Check(Fields(d)["Payload"]!.GetValue<string>() == "0xAB 0x05", "Referenced binary preserves the exact low twelve bits");
        foreach (var hex in new[] { "18ABC5", "FF", "0C" })
        {
            d = Decode(hex, bounded);
            Check(d["Warnings"] is JsonArray && !Fields(d).ContainsKey("After"), "Truncated extent cannot shift or fabricate a following value");
        }
        var unknownReference = Definition("""
        {"PGN":1,"Fields":[{"Order":1,"Name":"Data","FieldType":"BINARY","BitLengthVariable":true,"BitLengthField":5}]}
        """);
        Check(Decode("AA", unknownReference)["Warnings"] is JsonArray, "Missing length reference is explicit");

        // Exercise the real bundled AIS definition and an unrelated synthetic packet.
        var ais = root.PGNs.Single(p => p.Id == "aisBinaryBroadcastMessage");
        var wire = new byte[14];
        var lengthField = ais.Fields.Single(f => f.Order == ais.Fields.Last().BitLengthField);
        void Put(int offset, int bits, ulong value)
        {
            for (var bit = 0; bit < bits; bit++)
                if ((value & (1UL << bit)) != 0) wire[(offset + bit) / 8] |= (byte)(1 << ((offset + bit) % 8));
        }
        Put(lengthField.BitOffset, lengthField.BitLength, 8);
        Put(ais.Fields.Last().BitOffset, 8, 0xA5);
        d = PgnDefinitions.DecodePgnData(wire, ais)!;
        Check(d["Warnings"] == null && Fields(d)[ais.Fields.Last().Name]!.GetValue<string>() == "0xA5", "Bundled AIS payload uses its declared bit count rather than the packet tail");

        var sets = Definition("""
        {"PGN":1,"RepeatingFieldSet1StartField":3,"RepeatingFieldSet1Size":2,"RepeatingFieldSet1CountField":1,
         "RepeatingFieldSet2StartField":5,"RepeatingFieldSet2Size":1,"RepeatingFieldSet2CountField":2,"Fields":[
          {"Order":1,"Name":"A count","FieldType":"NUMBER","BitLength":8,"Resolution":1},
          {"Order":2,"Name":"B count","FieldType":"NUMBER","BitLength":8,"Resolution":1},
          {"Order":3,"Name":"Text","FieldType":"STRING_LAU","BitLengthVariable":true},
          {"Order":4,"Name":"Code","FieldType":"NUMBER","BitLength":8,"Resolution":1},
          {"Order":5,"Name":"Other","FieldType":"NUMBER","BitLength":8,"Resolution":1},
          {"Order":6,"Name":"Trailer","FieldType":"NUMBER","BitLength":8,"Resolution":1}]}
        """);
        d = Decode("02020301410003014209787955", sets);
        Check(d["Warnings"] == null && d["RepeatedFields"]!.AsArray().Count == 2 && d["RepeatedFields2"]!.AsArray().Count == 2, "Both repeated sets consume their own count");
        Check(d["RepeatedFields"]![0]!["Code"]!.GetValue<double>() == 0 && d["RepeatedFields"]![1]!["Text"]!.GetValue<string>() == "B", "Counted strings preserve a zero following value and use declared extents");
        Check(d["RepeatedFields2"]![0]!["Other"]!.GetValue<double>() == 120 && Fields(d)["Trailer"]!.GetValue<double>() == 85, "Second set and trailer begin after the variable first set");
        d = Decode("000055", sets);
        Check(d["Warnings"] == null && d["RepeatedFields"]!.AsArray().Count == 0 && Fields(d)["Trailer"]!.GetValue<double>() == 85, "Zero counts consume no template bytes");
        d = Decode("FF020301410004014209787955", sets);
        Check(d["Warnings"] is JsonArray, "Oversized repetition count terminates at the payload boundary");

        // Real canboat group-function definitions contain conditional manufacturer fields and both sets.
        var gf = root.PGNs.Single(p => p.Id == "nmeaReadFieldsReplyGroupFunction");
        // Construct against unambiguous standard target fields instead of relying on proprietary layouts.
        var target = Definition("""
        {"PGN":65000,"Id":"testTarget","Fields":[
          {"Order":1,"Name":"First","FieldType":"NUMBER","BitLength":8,"Resolution":1},
          {"Order":2,"Name":"Second","FieldType":"NUMBER","BitLength":16,"Resolution":1}]}
        """);
        root.PGNs.Add(target);
        d = Decode("04E8FD00070101017B02C801", gf);
        Check(d["Warnings"] == null && Fields(d)["Unique ID"]!.GetValue<double>() == 7, "Nonproprietary PGN omits the conditional header");
        Check(d["RepeatedFields"]![0]!["First"]!.GetValue<double>() == 123 && d["RepeatedFields2"]![0]!["Second"]!.GetValue<double>() == 456, "Bundled group function resolves both FIELD_INDEX/VARIABLE sets in sequence");
        var proprietary = JsonSerializer.Deserialize<Canboat.Pgn>(JsonSerializer.Serialize(target), Options)!;
        proprietary.PGN = 196352; proprietary.Id = "testProprietaryTarget"; root.PGNs.Add(proprietary);
        d = Decode("0400FF022A98070101017B02C801", gf);
        Check(d["Warnings"] == null && Fields(d)["Unique ID"]!.GetValue<double>() == 7 && Fields(d).ContainsKey("Manufacturer Code"), "Proprietary PGN includes the conditional manufacturer header");
        root.PGNs.Remove(target); root.PGNs.Remove(proprietary);

        var bits = root.LookupBitEnumerations.First(e => e.EnumBitValues.Length > 0 && e.EnumBitValues[0].Bit < 8);
        var bitField = new Canboat.Field { Name = "Flags", FieldType = "BITLOOKUP", BitOffset = 0, BitLength = 8, LookupBitEnumeration = bits.Name };
        d = PgnDefinitions.DecodePgnData(new[] { (byte)(1 << bits.EnumBitValues[0].Bit) }, new Canboat.Pgn { PGN = 1, Fields = new[] { bitField } })!;
        Check(Fields(d)["Flags"]!.AsArray().Any(v => v!.GetValue<string>() == bits.EnumBitValues[0].Name), "Bit meanings come from the JSON lookup");
        d = PgnDefinitions.DecodePgnData(new byte[] { 0 }, new Canboat.Pgn { PGN = 1, Fields = new[] { bitField } })!;
        Check(Fields(d)["Flags"]!.AsArray().Count == 0, "A zero bit mask has no active flags");
    }
}
