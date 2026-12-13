using System.IO;
using System.Text.Json;

namespace CaptureViewer.Services;

/// <summary>
/// Persists user preferences in %LOCALAPPDATA%\CaptureViewer\settings.json.
/// </summary>
public sealed class CaptureSettingsData
{
    public string? SelectedVideoDeviceId { get; set; }
    public string? SelectedVideoFormatId { get; set; }
    public string? SelectedAudioInputId { get; set; }
    public string? SelectedAudioOutputId { get; set; }
    public float Volume { get; set; } = 1.0f;
    public bool IsMuted { get; set; }
    public int AudioDelayMs { get; set; }
    public bool FillScreen { get; set; }
    public Dictionary<string, string> ChannelPairByDevice { get; set; } = new();
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _settingsPath;

    public SettingsStore()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string dir = Path.Combine(appData, "CaptureViewer");
        _settingsPath = Path.Combine(dir, "settings.json");
    }

    public CaptureSettingsData Load()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                return new CaptureSettingsData();
            }

            string json = File.ReadAllText(_settingsPath);
            CaptureSettingsData? data = JsonSerializer.Deserialize<CaptureSettingsData>(json, JsonOptions);
            if (data is null)
            {
                return new CaptureSettingsData();
            }

            data.Volume = Math.Clamp(data.Volume, 0f, 1f);
            data.AudioDelayMs = Math.Clamp(data.AudioDelayMs, 0, 250);
            data.ChannelPairByDevice ??= new Dictionary<string, string>();
            return data;
        }
        catch
        {
            return new CaptureSettingsData();
        }
    }

    public void Save(CaptureSettingsData data)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(data, JsonOptions);
            File.WriteAllText(_settingsPath, json);
        }
        catch
        {
            // Ignore transient settings write failures so capture never interrupts.
        }
    }
}
