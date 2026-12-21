# Silicon

A lightweight Windows screen recorder and multi-track video editor built with C# WPF, NAudio, and FFmpeg.

## Features
- Record desktop screen (with hardware encoder auto-detection: NVENC / Quick Sync / AMF / x264)
- Separate microphone and system loopback audio tracks (WASAPI)
- Global hotkeys: `Ctrl+Shift+R` (start/stop), `Ctrl+Shift+P` (pause/resume)
- Multi-track timeline editor with split, delete, ripple cut, undo, zoom, and clip overlays
- Export to MP4 via FFmpeg

## Requirements
- Windows 10/11
- .NET 8 SDK
- `ffmpeg.exe` and `ffprobe.exe` next to `Silicon.exe` or in `PATH`
