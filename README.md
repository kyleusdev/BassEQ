# SubGain

Minimalist bass boost and master volume controller for Windows (`.NET 10 WPF + Edge WebView2 + NAudio`).

## Features

- **Bass Boost (`0` to `+24 dB`, `0.5 dB` steps)** with instant bypass (`B`), adjustable cutoff frequency (`40–180 Hz`), and soft-clipping limiter headroom protection.
- **Bidirectional Windows Master Volume (`0–100%`) & Mute (`M`)** via Windows Core Audio (`IAudioEndpointVolume`), staying in sync with hardware headset wheels and the Windows mixer.
- **Live EQ Curve & Sub-Bass Spectrum (`20–400 Hz`)** plotted from the exact biquad filter transfer function with real-time WASAPI loopback FFT metering.
- **4 Acoustic Presets**: Flat (`0 dB`), Warm (`+5 dB / 95 Hz`), Club (`+10 dB / 80 Hz`), Sub (`+16 dB / 65 Hz`).
- **System-Wide & Local DSP Modes**:
  - **Equalizer APO integration** — automatically syncs `subgain_bass.txt` (included from `config.txt` without overwriting existing rules) for zero-latency system-wide bass boost across all Windows apps.
  - **Built-in 32-bit float Biquad DSP** — live WASAPI routing (virtual device to output), built-in sub-bass acoustic test groove, and local `.mp3`/`.wav`/`.flac`/`.m4a` auditioning.
- **Dark & Light Themes** plus System Tray support.

## Requirements

- Windows 10 / 11 with Microsoft Edge WebView2 Runtime (preinstalled on Windows 11)
- [.NET 10 SDK](https://dotnet.microsoft.com/) to build from source
- Optional: [Equalizer APO](https://sourceforge.net/projects/equalizerapo/) for system-wide processing on all apps without a virtual audio cable

## Build & Run

```powershell
dotnet build -c Release
.\bin\Release\net10.0-windows\SubGain.exe
```

Or publish a portable folder into `dist/`:

```powershell
dotnet publish -c Release -o dist
```
