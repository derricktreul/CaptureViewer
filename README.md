# CaptureViewer

Low-latency capture card monitor for streaming to Discord with audio (macOS available now; Windows planned).

**[Download Latest Release (.dmg)](https://github.com/derricktreul/CaptureViewer/releases/latest)**

![CaptureViewer Screenshot](docs/screenshot.png)

## Features

- **Low-latency live video:** Renders incoming capture card frames directly with hardware acceleration for smooth, responsive playback.
- **Resolution & FPS selection:** Automatically chooses the best 60 fps mode in **Auto (Best 60fps)** or lets you pick a specific resolution and frame rate, with a live FPS readout in Settings.
- **Multichannel audio device support:** Supports multichannel audio devices, letting you select any stereo channel pair and check active signal with live L/R level bars.
- **Built-in silent audio output (one-click install):** Installs **CaptureViewer Silent Output** directly from Settings so Discord captures full-volume audio from CaptureViewer without playing it through your speakers or headphones.
- **Audio Delay slider (0–250 ms):** Fine-tune audio/video sync in 5 ms steps.
- **Auto-hiding controls & cursor:** Overlay bar and mouse cursor fade out automatically after 2.5 seconds of inactivity so friends only see your stream.
- **Remembered preferences & awake display:** Saves your device, format, channel, output, and delay settings across launches and keeps your display awake while capturing.

## Requirements

- **macOS 14.0 (Sonoma)** or later (Universal binary: Apple Silicon `arm64` + Intel `x86_64`)
- A UVC capture card or USB video source (and its audio input, if applicable)

## Usage

1. Launch **CaptureViewer.app** and grant **Camera** and **Microphone** permissions when prompted (macOS classifies all audio inputs, including capture card audio, under Microphone).
2. Move your mouse to reveal the auto-hiding bottom control bar (it fades out along with the cursor after 2.5 seconds of inactivity):
   - **Speaker button (`⌘M`):** Mute or unmute audio output.
   - **Volume slider:** Adjust output playback volume.
   - **Fit / Fill button:** Toggle between Aspect Fit (letterboxed, full frame visible) and Aspect Fill (edge-to-edge, cropped to window aspect ratio).
   - **Fullscreen button (`⌘F` or double-click):** Enter or exit macOS fullscreen.
   - **Pin button (`H`):** Keep the control bar visible or let it auto-hide.
   - **Settings button (gear):** Open capture and audio configuration.

### Settings Options

<img src="docs/settings.jpg" alt="Capture Settings" width="350" />

- **Video Source:** Select your capture card or camera.
- **Resolution & FPS:** Choose **Auto (Best 60fps)** to automatically select the highest-resolution 60 fps mode, or pick an explicit resolution and frame rate. A live readout below shows the active resolution and delivered FPS.
- **Audio Input:** Select your capture card's audio input, or **None (Video Only)** to disable audio capture.
- **Audio Channels:** Pick the stereo input channel pair (`Ch 1–2`, `Ch 3–4`, etc.) on single- or multi-channel audio devices. The live **L / R** level bars directly below confirm incoming audio signal.
- **Audio Output:** Choose where CaptureViewer plays audio—**System Default**, your speakers/headphones, or **CaptureViewer Silent Output**.
- **Install / Uninstall Silent Output:** Installs (or removes) the built-in **CaptureViewer Silent Output** device, making it selectable in the **Audio Output** picker.
- **Audio Delay (0–250 ms):** Adjust audio delay in 5 ms steps if you need to fine-tune audio/video sync.
- **Refresh (`⌘R`):** Re-scan connected video and audio devices.

## Streaming to Discord

In CaptureViewer **Settings**, set **Audio Output** to **CaptureViewer Silent Output** (click **Install Silent Output** first if you haven't yet), leave the volume slider at **100%**, and make sure it is unmuted.

This lets Discord capture CaptureViewer's full-volume audio even if you already monitor audio directly on your capture hardware or prefer not to hear duplicate playback locally. If you want to hear audio through CaptureViewer too, simply select your headphones or speakers as **Audio Output** instead.

### About Silent Output

Installing **CaptureViewer Silent Output** asks for your macOS administrator password once so macOS can register the virtual audio output device. It is output-only (no extra microphone is added), macOS won't automatically switch your system sound to it, and you can remove it anytime via **Uninstall** in Settings.

## Keyboard Shortcuts

| Shortcut | Action |
| --- | --- |
| `⌘F` or Double-click | Toggle Fullscreen |
| `⌘M` | Mute / Unmute Audio |
| `H` | Pin / Unpin Overlay Controls |
| `⌘R` | Refresh Video & Audio Devices |

## Building from Source

### macOS

```bash
cd macos
./build-app.sh
open build/CaptureViewer.app
```

### Windows

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) on Windows 10/11:

```powershell
cd windows
.\build-windows.ps1
.\dist\CaptureViewer.exe
```

## License

[MIT](LICENSE)
