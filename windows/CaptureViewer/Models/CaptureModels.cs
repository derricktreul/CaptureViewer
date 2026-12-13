using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace CaptureViewer.Models;

/// <summary>
/// Lightweight base class implementing <see cref="INotifyPropertyChanged"/> for view models and state objects.
/// </summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

/// <summary>
/// Represents an available video capture device.
/// </summary>
public sealed record VideoDeviceOption(string Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>
/// Represents a video resolution, frame rate, and pixel format option (or Auto mode).
/// </summary>
public sealed record VideoFormatOption(
    string Id,
    uint Width,
    uint Height,
    double FrameRate,
    string Subtype,
    string FriendlyFormat,
    bool IsAuto = false)
{
    public const string AutoId = "auto";

    public static VideoFormatOption Auto { get; } = new(
        AutoId,
        0,
        0,
        0,
        string.Empty,
        string.Empty,
        IsAuto: true);

    public string DisplayName
    {
        get
        {
            if (IsAuto)
            {
                return "Auto (Best 60fps)";
            }

            string fpsText = Math.Abs(FrameRate - Math.Round(FrameRate)) < 0.05
                ? $"{Math.Round(FrameRate):F0}"
                : $"{FrameRate:F2}";
            return $"{Width}×{Height} · {fpsText} fps · {FriendlyFormat}";
        }
    }

    public override string ToString() => DisplayName;
}

/// <summary>
/// Represents a WASAPI audio capture or render endpoint.
/// </summary>
public sealed record AudioDeviceOption(
    string Id,
    string Name,
    bool IsNone = false,
    bool IsSystemDefault = false,
    int ChannelCount = 2)
{
    public const string NoneId = "__none__";
    public const string SystemDefaultId = "__system_default__";

    public static AudioDeviceOption None { get; } = new(
        NoneId,
        "None (Video Only)",
        IsNone: true,
        ChannelCount: 0);

    public static AudioDeviceOption SystemDefault { get; } = new(
        SystemDefaultId,
        "System Default",
        IsSystemDefault: true,
        ChannelCount: 2);

    public override string ToString() => Name;
}

/// <summary>
/// Represents a selectable adjacent stereo channel pair on a multichannel audio capture device.
/// </summary>
public sealed record ChannelPairOption(int LeftChannel, int RightChannel, string Label)
{
    public string Key => $"{LeftChannel}:{RightChannel}";

    public override string ToString() => Label;
}
