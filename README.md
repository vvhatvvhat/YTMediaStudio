# YTMediaStudio

A Windows desktop interface for yt-dlp. Preview available formats, choose an output folder, and track or cancel video and audio downloads.

## Build

On Windows with the .NET 10 SDK:

```powershell
dotnet build -c Release
```

Place `yt-dlp.exe` and `ffmpeg.exe` in a `tools` folder next to the built application. Use the app with media you have permission to download.
