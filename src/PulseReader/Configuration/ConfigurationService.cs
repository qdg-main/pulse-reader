using System.Text.Json;
using System.Text.Json.Serialization;
using PulseReader.Hotkeys;
using PulseReader.Playback;
using PulseReader.Speech;

namespace PulseReader.Configuration;

internal sealed class ConfigurationService
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, false) }
    };

    public ConfigurationService(string? localApplicationDataPath = null)
    {
        var localAppData = localApplicationDataPath
            ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        ConfigPath = Path.Combine(localAppData, "PulseReader", "config.json");
    }

    public string ConfigPath { get; }

    private bool _preserveOriginal;

    public ConfigurationLoadResult LoadOrCreate()
    {
        try
        {
            // Read directly so an access failure is never mistaken for a new profile.
            using var json = JsonDocument.Parse(File.ReadAllText(ConfigPath));
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            try
            {
                var loaded = json.RootElement.Deserialize<AppConfiguration>(SerializerOptions);
                if (loaded is not null && Valid(loaded))
                {
                    HotkeyDefinition.TryCreate(loaded.Hotkey, out var configured);
                    _preserveOriginal = false;
                    return new(loaded, configured, false, null);
                }
            }
            catch (JsonException) { /* Recover the individually valid fields below. */ }

            var validFields = new Dictionary<string, JsonElement>();
            var recovered = false;
            foreach (var property in json.RootElement.EnumerateObject())
            {
                // Validate properties independently. A broken nested hotkey or enum
                // must not reset unrelated voice, update and playback preferences.
                try
                {
                    var value = JsonSerializer.Deserialize<AppConfiguration>(
                        "{" + JsonSerializer.Serialize(property.Name) + ":" + property.Value.GetRawText() + "}", SerializerOptions);
                    if (value is null || !Valid(value)) { recovered = true; continue; }
                    // Retain only valid input fields. Missing properties inherit their normal defaults.
                    validFields[property.Name] = property.Value;
                }
                catch (JsonException) { recovered = true; }
            }
            var settings = JsonSerializer.Deserialize<AppConfiguration>(
                JsonSerializer.Serialize(validFields), SerializerOptions)!;
            HotkeyDefinition.TryCreate(settings.Hotkey, out var hotkey);
            _preserveOriginal = recovered;
            return new(settings, hotkey, recovered, recovered
                ? "Pulse Reader kept your valid settings and used defaults for invalid values. The original will be backed up on save."
                : null);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            TrySave(AppConfiguration.Default, out var warning);
            return new(AppConfiguration.Default, HotkeyDefinition.Default, true, warning);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _preserveOriginal = true;
            return new(AppConfiguration.Default, HotkeyDefinition.Default, true,
                "Pulse Reader could not read its configuration. Using defaults without replacing the original file.");
        }
    }

    private static bool Valid(AppConfiguration value) =>
        Enum.IsDefined(value.SpeechBackend)
        && HotkeyDefinition.TryCreate(value.Hotkey, out _)
        && KokoroSpeechSettings.IsValid(value.KokoroVoice, value.SpeechSpeed, value.SpeechVolume,
            value.KokoroSecondaryVoice, value.KokoroPrimaryVoiceWeight)
        && WindowsSpeechSettings.IsValid(value.WindowsVoice, value.WindowsSpeechRate, value.WindowsSpeechVolume)
        && new PlaybackIslandPinState(value.PlaybackControlsPinned, value.PlaybackControlsPinnedX,
            value.PlaybackControlsPinnedY, value.PlaybackControlsPinAnchor, value.PlaybackControlsWindowPinnedX,
            value.PlaybackControlsWindowPinnedY).IsValid();

    public bool TrySave(AppConfiguration configuration, out string? error)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var temporaryPath = ConfigPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            var directory = Path.GetDirectoryName(ConfigPath)!;
            Directory.CreateDirectory(directory);
            File.WriteAllText(
                temporaryPath,
                JsonSerializer.Serialize(configuration, SerializerOptions) + Environment.NewLine);
            if (_preserveOriginal)
            {
                File.Replace(temporaryPath, ConfigPath, ConfigPath + "." + Guid.NewGuid().ToString("N") + ".bak");
                _preserveOriginal = false;
            }
            else File.Move(temporaryPath, ConfigPath, true);
            error = null;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception cleanupException) when (cleanupException is IOException or UnauthorizedAccessException)
            {
                // The next successful save overwrites the temporary file.
            }

            error = "Pulse Reader could not save its settings.";
            return false;
        }
    }

}

internal sealed record ConfigurationLoadResult(
    AppConfiguration Configuration,
    HotkeyDefinition Hotkey,
    bool UsedDefaults,
    string? Warning)
{
    public SpeechBackend SpeechBackend => Configuration.SpeechBackend;
}
