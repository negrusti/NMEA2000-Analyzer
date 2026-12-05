using System.Text.RegularExpressions;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NMEA2000Analyzer;

internal sealed record SshCaptureOptions(string Host, int Port, string Username, string Interface, int FrameLimit)
{
    [JsonIgnore]
    public string Label => $"{Username}@{Host}:{Port} / {Interface}";
    internal static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NMEA2000Analyzer", "ssh-capture.json");

    public static SshCaptureOptions? Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return null;
            var options = JsonSerializer.Deserialize<SshCaptureOptions>(File.ReadAllText(SettingsPath));
            options?.Validate();
            return options;
        }
        catch (Exception) { return null; }
    }

    public void Save()
    {
        Validate();
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Host) || Host.Any(char.IsControl))
            throw new ArgumentException("Enter an SSH host name or IP address.");
        if (Port is < 1 or > 65535)
            throw new ArgumentException("SSH port must be between 1 and 65535.");
        if (string.IsNullOrWhiteSpace(Username) || Username.Any(char.IsControl))
            throw new ArgumentException("Enter an SSH username.");
        if (!Regex.IsMatch(Interface, @"\A[a-zA-Z0-9_][a-zA-Z0-9_.-]{0,14}\z") || Interface == "any")
            throw new ArgumentException("Enter one CAN interface, such as can0 or vecan1 (up to 15 characters).");
        if (FrameLimit is < 1000 or > 2000000)
            throw new ArgumentException("Frame limit must be between 1,000 and 2,000,000.");
    }
}
