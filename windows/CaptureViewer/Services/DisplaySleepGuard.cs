using System.Runtime.InteropServices;

namespace CaptureViewer.Services;

/// <summary>
/// Prevents Windows from turning off the display or sleeping while live video capture is active.
/// </summary>
public sealed class DisplaySleepGuard : IDisposable
{
    [Flags]
    private enum ExecutionState : uint
    {
        Continuous = 0x80000000,
        SystemRequired = 0x00000001,
        DisplayRequired = 0x00000002
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern ExecutionState SetThreadExecutionState(ExecutionState esFlags);

    private bool _active;

    public void SetActive(bool active)
    {
        if (_active == active)
        {
            return;
        }

        _active = active;
        if (active)
        {
            SetThreadExecutionState(
                ExecutionState.Continuous |
                ExecutionState.DisplayRequired |
                ExecutionState.SystemRequired);
        }
        else
        {
            SetThreadExecutionState(ExecutionState.Continuous);
        }
    }

    public void Dispose()
    {
        SetActive(false);
    }
}
