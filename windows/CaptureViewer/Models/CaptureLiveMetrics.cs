namespace CaptureViewer.Models;

/// <summary>
/// Live telemetry for the active video stream (resolution, frame rate, pixel format).
/// </summary>
public sealed class CaptureLiveMetrics : ObservableObject
{
    private uint _width;
    private uint _height;
    private double _fps;
    private string _format = string.Empty;

    public uint Width
    {
        get => _width;
        set
        {
            if (SetProperty(ref _width, value))
            {
                OnPropertyChanged(nameof(Summary));
                OnPropertyChanged(nameof(HasMetrics));
            }
        }
    }

    public uint Height
    {
        get => _height;
        set
        {
            if (SetProperty(ref _height, value))
            {
                OnPropertyChanged(nameof(Summary));
                OnPropertyChanged(nameof(HasMetrics));
            }
        }
    }

    public double Fps
    {
        get => _fps;
        set
        {
            if (SetProperty(ref _fps, value))
            {
                OnPropertyChanged(nameof(Summary));
            }
        }
    }

    public string Format
    {
        get => _format;
        set
        {
            if (SetProperty(ref _format, value))
            {
                OnPropertyChanged(nameof(Summary));
            }
        }
    }

    public bool HasMetrics => Width > 0 && Height > 0;

    public string Summary =>
        HasMetrics
            ? $"{Width}×{Height}  •  {Fps:F1} fps  •  {Format}"
            : string.Empty;

    public void Reset()
    {
        Width = 0;
        Height = 0;
        Fps = 0;
        Format = string.Empty;
    }
}
