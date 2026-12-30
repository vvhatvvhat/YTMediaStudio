# YTMediaStudio

YTMediaStudio is a Windows desktop interface for yt-dlp. Paste a media URL to read its metadata, choose an available audio or video format, and follow the download in the app.

![YTMediaStudio showing a media preview and an active download](docs/download.png)

## Features

- Metadata preview and available quality options.
- Output folder selection and visible download progress.
- Audio extraction and merging of separate audio and video streams through FFmpeg.
- Cancellation for metadata requests and downloads.

## Architecture

The C# and WPF interface debounces URL edits before spawning a metadata request. It reads yt-dlp JSON to populate the format selector. A download starts a separate yt-dlp process with the selected format, output path, and FFmpeg location. The application reads output and errors asynchronously and dispatches progress updates to the UI thread. Cancelling a download stops the process tree, including child media processes.

## Screenshot

![YTMediaStudio download window](docs/application.png)

## Download

Download the Windows x64 ZIP from [Releases](../../releases/latest) and extract it. Add the tools described below, then run `YTMediaDownloader.exe`. The app bundle includes the .NET runtime.

## Requirements

Windows x64. Install the .NET 10 SDK for source builds. The application expects `yt-dlp.exe` and `ffmpeg.exe` in a `tools` folder next to its executable. Obtain those tools from their respective projects.

## Use

1. Place the tools in the `tools` folder and open the application.
2. Paste a media URL and wait for the format list.
3. Choose a format and output folder, then start the download.

Use the app with media you have permission to download.

## Build from source

```powershell
dotnet build -c Release
```

The executable is built in `bin/Release/net10.0-windows/`.
