# CaptureViewer

Low-latency capture card monitor for macOS and Windows, built for live monitoring and streaming straight to Discord with audio.

**[Download Latest Release (macOS `.dmg` &amp; Windows `.exe`)](https://github.com/derricktreul/CaptureViewer/releases/latest)** &middot; **[Project Website](https://derricktreul.github.io/CaptureViewer/)**

![CaptureViewer Screenshot](docs/screenshot.png)

## Features

- **Low-latency live video:** Hardware-accelerated capture and GPU rendering for crisp, responsive gameplay with minimal lag.
- **Resolution &amp; FPS selection:** Automatically picks the highest-resolution 60 fps mode in **Auto (Best 60fps)** or lets you select an explicit mode, with a live resolution, FPS, and pixel format readout.
- **Multichannel audio support:** Works with multichannel audio interfaces—choose any adjacent stereo channel pair (`Ch 1–2`, `Ch 3–4`, etc.) and verify signal with live L/R level meters.
- **Discord-ready audio routing:** Built-in **CaptureViewer Silent Output** installer on macOS (or secondary output routing on Windows) lets Discord capture clean app audio without local echo.
- **Audio Delay slider (0–250 ms):** Fine-tune audio/video sync in 5 ms steps.
- **Auto-hiding controls &amp; cursor:** Bottom overlay pill and mouse cursor disappear automatically after 2.5 seconds of inactivity.
- **Saved setup &amp; awake display:** Remembers device, resolution, channel pair, output, volume, delay, and Fit/Fill choices across launches and keeps your display awake while capturing.

## Requirements

- **macOS:** macOS 14.0 (Sonoma) or later (Universal binary: Apple Silicon `arm64` + Intel `x86_64`)
- **Windows:** Windows 10/11 (`x64`)
- A UVC capture card or USB video source (and its audio input, if applicable)

## Usage

1. Launch **CaptureViewer** (on macOS, grant **Camera** and **Microphone** permissions when prompted).
2. Move your mouse to reveal the auto-hiding bottom control bar (fades out with the cursor after 2.5 seconds of inactivity):
   - **Speaker button (`⌘M` / `Ctrl+M`):** Mute or unmute audio output.
   - **Volume slider:** Adjust output playback volume.
   - **Fit / Fill button:** Toggle between Aspect Fit (letterboxed, full frame visible) and Aspect Fill (edge-to-edge, cropped to window aspect ratio).
   - **Fullscreen button (`⌘F` / `F11` / `Ctrl+F` / Double-click):** Toggle fullscreen.
   - **Pin button (`H`):** Keep the control bar visible or let it auto-hide.
   - **Settings button (gear):** Open capture and audio configuration.

### Settings Options

<img src="docs/settings.jpg" alt="Capture Settings" width="350" />

- **Video Source:** Select your capture card or camera.
- **Resolution &amp; FPS:** Choose **Auto (Best 60fps)** to automatically select the highest-resolution 60 fps mode, or pick a specific resolution and frame rate. A live readout below displays active resolution, delivered FPS, and pixel format.
- **Audio Input:** Select your capture card's audio input, or **None (Video Only)** to disable audio capture.
- **Audio Channels:** Pick the stereo input channel pair (`Ch 1–2`, `Ch 3–4`, etc.) on single- or multi-channel audio devices. Live **L / R** meters below confirm incoming audio signal.
- **Audio Output:** Choose where CaptureViewer sends audio—**System Default**, your speakers/headphones, or (on macOS) **CaptureViewer Silent Output**.
- **Install / Uninstall Silent Output (macOS):** Installs or removes the bundled virtual output device directly from Settings.
- **Audio Delay (0–250 ms):** Adjust audio delay in 5 ms steps to align audio and video.
- **Refresh (`⌘R` / `F5` / `Ctrl+R`):** Re-scan connected video and audio devices.

## Streaming to Discord

- **macOS:** In **Settings**, click **Install Silent Output**, select **CaptureViewer Silent Output** as **Audio Output**, keep the in-app volume slider at **100%** and unmuted, then share CaptureViewer in Discord with **Share Audio** enabled. Discord receives full-volume game audio even if your Mac stays quiet.
- **Windows:** Leave CaptureViewer's in-app volume up and unmuted, then share the CaptureViewer application window in Discord. To stream audio to Discord without hearing local playback, select an unused/secondary playback device under **Audio Output** (otherwise choose your headphones or speakers to monitor locally).

## Keyboard Shortcuts

| Action | macOS | Windows |
| --- | --- | --- |
| Toggle Fullscreen | `⌘F` or Double-click | `F11`, `Ctrl+F`, or Double-click |
| Mute / Unmute Audio | `⌘M` | `Ctrl+M` |
| Pin / Unpin Overlay Controls | `H` | `H` |
| Refresh Video &amp; Audio Devices | `⌘R` | `F5` or `Ctrl+R` |

## Technical Architecture

### macOS (`macos/`)

- **Video (`AVFoundation` + `Metal`):** Captures native pixel buffers (`NV12` / `420v`, `YUY2` / `2vuy`, or `BGRA`) via `AVCaptureSession` + `AVCaptureVideoDataOutput` and locks the capture device to the chosen resolution and frame rate. Incoming `CVPixelBuffer` textures are bound with zero CPU copies into `CVMetalTextureCache` and converted/scaled directly on the GPU via custom Metal YCbCr/BGRA fragment shaders onto a `CAMetalLayer`, with a single-frame semaphore drop guard to prevent CoreMedia queue buildup.
- **Audio (`CoreAudio` + HAL Driver):** Reads arbitrary multichannel PCM/Float32 streams from an `AudioUnit` (AUHAL) input callback, extracts the selected stereo channel pair into a lock-guarded `StereoAudioRingBuffer` (`Float32`, 0–250 ms configurable delay with startup priming and drift/underrun protection), and renders cleanly to an output `AudioUnit`. Bundled under `macos/Driver/CaptureViewerSink.c` is a C CoreAudio Audio Server Plug-in (`CaptureViewerSink.driver`) installed on demand into `/Library/Audio/Plug-Ins/HAL/`.

### Windows (`windows/`)

- **Video (`Media Foundation` + `Direct3D 11` + `DXGI`):** Enumerates and opens UVC devices via native `MFEnumDeviceSources`, `MFCreateDeviceSource`, and `IMFSourceReader` configured with `MF_LOW_LATENCY`, hardware transforms, and an `IMFDXGIDeviceManager` on a dedicated `AboveNormal` MTA capture thread. Native `NV12`, `YUY2`, and `BGRA` frames feed directly into an `ID3D11VideoProcessor` (`VideoProcessorBlt`, with opaque alpha and Fit/Fill source/destination rects) targeting a DXGI flip-model swap chain (`IDXGISwapChain1`, `DXGI_SWAP_EFFECT_FLIP_DISCARD`) presented directly with `Present(0, 0)` inside a Win32 `HwndHost` (`D3D11VideoHost`), with WPF `Popup` overlays floating above the swap chain.
- **Audio (`WASAPI` via `NAudio`):** Captures shared-mode multichannel audio with `WasapiCapture` (`16`/`24`/`32`-bit PCM or IEEE Float, `WaveFormatExtensible` aware), extracts the chosen stereo pair into a thread-safe `StereoAudioRingBuffer` (0–250 ms delay + peak metering), converts sample rates via `WdlResamplingSampleProvider` when capture and output rates differ, and wraps output in a custom `MixFormatWaveProvider` matching the render endpoint's exact native `MixFormat` for direct shared-mode `WasapiOut` playback. Endpoint hot-plugging and default-output changes are tracked via `IMMNotificationClient`.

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
