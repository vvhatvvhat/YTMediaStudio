using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Media.Animation;
using Forms = System.Windows.Forms;

namespace YTMediaDownloader;

public partial class MainWindow : Window
{
    private static readonly Regex ProgressRegex = new(@"(?<percent>\d{1,3}(?:\.\d+)?)%", RegexOptions.Compiled);
    private static readonly HttpClient HttpClient = new();
    private const string BestVideoSelector = "bv*[ext=mp4]+ba[ext=m4a]/b[ext=mp4]/best";
    private const double RacingSegmentPixels = 86;
    private const double RacingDurationSeconds = 6.8;
    private static readonly int[] CommonVideoHeights = [2160, 1440, 1080, 720, 480, 360, 240];

    private Process? _activeProcess;
    private CancellationTokenSource? _metadataCts;
    private readonly List<int> _videoHeights = [];
    private bool _isBusy;
    private bool _cancelRequested;
    private bool _updatingFormat;
    private string _selectedFormat = "mp4";

    public MainWindow()
    {
        InitializeComponent();
        OutputFolderBox.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        Loaded += (_, _) =>
        {
            ((Storyboard)FindResource("WindowIntro")).Begin();
            BeginRacingLoop();
        };
        SizeChanged += (_, _) =>
        {
            if (IsLoaded)
            {
                BeginRacingLoop();
            }
        };
        Closed += (_, _) => _metadataCts?.Cancel();
        RefreshQualityOptions();
        UpdateReadyState();
        AppendLog("Готово.");
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        var url = UrlBox.Text.Trim();
        var outputFolder = OutputFolderBox.Text.Trim();
        var format = SelectedFormat();

        if (string.IsNullOrWhiteSpace(url))
        {
            SetStatus("Нужна ссылка", false);
            AppendLog("Укажи ссылку YouTube.");
            UrlBox.Focus();
            return;
        }

        if (format is null)
        {
            SetStatus("Выбери формат", false);
            AppendLog("Выбери MP4 или MP3.");
            return;
        }

        Directory.CreateDirectory(outputFolder);

        var tools = ResolveTools();
        if (!tools.Ok)
        {
            SetStatus("Нет инструментов", false);
            AppendLog(tools.Error ?? "Не найдены yt-dlp.exe или ffmpeg.exe.");
            return;
        }

        SetBusy(true);
        _cancelRequested = false;
        SetProgress(0, "Подготовка");
        AppendLog("");
        AppendLog("Старт загрузки.");

        try
        {
            var exitCode = await RunDownloadAsync(format, url, outputFolder, tools.YtDlpPath!, tools.FfmpegPath!);
            if (_cancelRequested)
            {
                throw new OperationCanceledException();
            }

            if (exitCode != 0)
            {
                AppendLog($"Процесс завершился с кодом {exitCode}.");
                SetStatus("Ошибка", false);
                return;
            }

            SetProgress(100, "Готово");
            SetStatus("Готово", false);
            AppendLog("Загрузка завершена.");
        }
        catch (OperationCanceledException)
        {
            SetStatus("Отменено", false);
            AppendLog("Загрузка отменена.");
        }
        catch (Exception ex)
        {
            SetStatus("Ошибка", false);
            AppendLog($"Ошибка: {ex.Message}");
        }
        finally
        {
            _activeProcess = null;
            SetBusy(false);
        }
    }

    private async Task<int> RunDownloadAsync(string format, string url, string outputFolder, string ytDlpPath, string ffmpegPath)
    {
        var quality = QualityBox.SelectedItem as QualityOption;
        SetProgress(0, format == "mp4" ? "MP4: подготовка" : "MP3: подготовка");
        AppendLog(format == "mp4" ? $"MP4: {quality?.Label ?? "Лучшее доступное"}." : $"MP3: {quality?.Label ?? "Лучший звук"}.");

        var args = BuildArguments(format, url, outputFolder, ffmpegPath);
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = ytDlpPath,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        process.EnableRaisingEvents = true;
        _activeProcess = process;

        process.Start();
        var outputTask = PumpOutputAsync(process.StandardOutput);
        var errorTask = PumpOutputAsync(process.StandardError);
        await Task.WhenAll(outputTask, errorTask, process.WaitForExitAsync());
        _activeProcess = null;

        return process.ExitCode;
    }

    private string BuildArguments(string format, string url, string outputFolder, string ffmpegPath)
    {
        var template = Path.Combine(outputFolder, "%(title).200B.%(ext)s");
        var playlistFlag = PlaylistCheckBox.IsChecked == true ? "--yes-playlist" : "--no-playlist";
        var common = $"--newline --no-warnings {playlistFlag} --ffmpeg-location {Quote(Path.GetDirectoryName(ffmpegPath)!)} -o {Quote(template)}";

        if (format == "mp4")
        {
            var selector = (QualityBox.SelectedItem as QualityOption)?.FormatSelector ?? BestVideoSelector;
            return $"{common} -f {Quote(selector)} --merge-output-format mp4 {Quote(url)}";
        }

        var audioQuality = (QualityBox.SelectedItem as QualityOption)?.AudioQuality ?? "0";
        return $"{common} -f \"ba/best\" -x --audio-format mp3 --audio-quality {audioQuality} {Quote(url)}";
    }

    private async Task PumpOutputAsync(StreamReader reader)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            await Dispatcher.InvokeAsync(() => HandleProcessLine(line));
        }
    }

    private void HandleProcessLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        AppendLog(line);

        var match = ProgressRegex.Match(line);
        if (match.Success && double.TryParse(match.Groups["percent"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent))
        {
            SetProgress(Math.Clamp(percent, 0, 100), ExtractProgressDetails(line));
        }
        else if (line.Contains("Destination:", StringComparison.OrdinalIgnoreCase))
        {
            SetProgress(2, "Создание файла");
        }
        else if (line.Contains("Merging formats", StringComparison.OrdinalIgnoreCase))
        {
            SetProgress(96, "Сборка MP4");
        }
        else if (line.Contains("Deleting original file", StringComparison.OrdinalIgnoreCase))
        {
            SetProgress(99, "Очистка временных файлов");
        }
        else if (line.Contains("ExtractAudio", StringComparison.OrdinalIgnoreCase))
        {
            SetProgress(96, "Конвертация MP3");
        }
    }

    private static string ExtractProgressDetails(string line)
    {
        var cleaned = Regex.Replace(line, @"\s+", " ").Trim();
        return cleaned.Length <= 70 ? cleaned : cleaned[..70] + "...";
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_activeProcess is null || _activeProcess.HasExited)
        {
            return;
        }

        try
        {
            _cancelRequested = true;
            SetStatus("Отмена", true);
            _activeProcess.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            AppendLog($"Не удалось отменить процесс: {ex.Message}");
        }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new Forms.FolderBrowserDialog
        {
            Description = "Выбери папку для сохранения",
            SelectedPath = OutputFolderBox.Text
        };

        if (dialog.ShowDialog() == Forms.DialogResult.OK)
        {
            OutputFolderBox.Text = dialog.SelectedPath;
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = OutputFolderBox.Text.Trim();
        if (!Directory.Exists(folder))
        {
            Directory.CreateDirectory(folder);
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = folder,
            UseShellExecute = true
        });
    }

    private void Input_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        UpdateReadyState();
        ScheduleMetadataLoad();
    }

    private void FormatToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (Mp4Toggle is null || Mp3Toggle is null || QualityBox is null || DownloadButton is null || _updatingFormat)
        {
            return;
        }

        _updatingFormat = true;
        try
        {
            if (ReferenceEquals(sender, Mp4Toggle) && Mp4Toggle.IsChecked == true)
            {
                _selectedFormat = "mp4";
                Mp3Toggle.IsChecked = false;
            }
            else if (ReferenceEquals(sender, Mp3Toggle) && Mp3Toggle.IsChecked == true)
            {
                _selectedFormat = "mp3";
                Mp4Toggle.IsChecked = false;
            }
            else if (Mp4Toggle.IsChecked != true && Mp3Toggle.IsChecked != true)
            {
                if (_selectedFormat == "mp3")
                {
                    Mp3Toggle.IsChecked = true;
                }
                else
                {
                    Mp4Toggle.IsChecked = true;
                }
            }
            else
            {
                _selectedFormat = Mp3Toggle.IsChecked == true ? "mp3" : "mp4";
            }
        }
        finally
        {
            _updatingFormat = false;
        }

        RefreshQualityOptions();
        UpdateReadyState();
    }

    private void QualityBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => UpdateReadyState();

    private string? SelectedFormat()
    {
        if (Mp4Toggle.IsChecked == true)
        {
            return "mp4";
        }

        if (Mp3Toggle.IsChecked == true)
        {
            return "mp3";
        }

        return null;
    }

    private void RefreshQualityOptions()
    {
        if (QualityBox is null || Mp4Toggle is null || Mp3Toggle is null)
        {
            return;
        }

        var previous = (QualityBox.SelectedItem as QualityOption)?.Label;
        List<QualityOption> options;
        if (SelectedFormat() == "mp3")
        {
            options =
            [
                new("Лучшее VBR", null, "0"),
                new("320 kbps", null, "320K"),
                new("256 kbps", null, "256K"),
                new("192 kbps", null, "192K"),
                new("128 kbps", null, "128K")
            ];
            DownloadButton.Content = "Скачать MP3";
        }
        else
        {
            options = [new("Лучшее доступное", BestVideoSelector, null)];
            IEnumerable<int> heights = _videoHeights.Count > 0 ? _videoHeights : CommonVideoHeights;
            foreach (var height in heights.OrderDescending().Take(8))
            {
                var label = height >= 2160 ? $"4K {height}p" : $"{height}p";
                options.Add(new(label, $"bv*[height<={height}][ext=mp4]+ba[ext=m4a]/b[height<={height}][ext=mp4]/best[height<={height}]", null));
            }

            DownloadButton.Content = "Скачать MP4";
        }

        QualityBox.ItemsSource = options;
        var selected = Math.Max(0, options.FindIndex(option => option.Label == previous));
        QualityBox.SelectedIndex = selected;
    }

    private void ScheduleMetadataLoad()
    {
        if (PreviewImage is null || PreviewTitleText is null || PreviewMetaText is null)
        {
            return;
        }

        _metadataCts?.Cancel();
        var url = UrlBox.Text.Trim();
        if (!LooksLikeUrl(url))
        {
            _videoHeights.Clear();
            ResetPreview();
            RefreshQualityOptions();
            return;
        }

        var cts = new CancellationTokenSource();
        _metadataCts = cts;
        _ = LoadMetadataAfterDelayAsync(url, cts.Token);
    }

    private async Task LoadMetadataAfterDelayAsync(string url, CancellationToken token)
    {
        try
        {
            await Task.Delay(650, token);
            await Dispatcher.InvokeAsync(() =>
            {
                PreviewTitleText.Text = "Загрузка превью";
                PreviewMetaText.Text = "Получаю данные";
            }, System.Windows.Threading.DispatcherPriority.Normal, token);

            var metadata = await FetchMetadataAsync(url, token);
            BitmapImage? thumbnail = null;
            try
            {
                thumbnail = await LoadThumbnailAsync(metadata.ThumbnailUrl, token);
            }
            catch
            {
            }

            await Dispatcher.InvokeAsync(() =>
            {
                PreviewImage.Source = thumbnail;
                PreviewTitleText.Text = metadata.Title;
                PreviewMetaText.Text = metadata.Subtitle;
                _videoHeights.Clear();
                _videoHeights.AddRange(metadata.VideoHeights);
                RefreshQualityOptions();
                ProgressDetailsText.Text = "Данные загружены";
            }, System.Windows.Threading.DispatcherPriority.Normal, token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                _videoHeights.Clear();
                RefreshQualityOptions();
                PreviewImage.Source = null;
                PreviewTitleText.Text = "Превью недоступно";
                PreviewMetaText.Text = Shorten(ex.Message, 52);
            });
        }
    }

    private async Task<VideoMetadata> FetchMetadataAsync(string url, CancellationToken token)
    {
        var tools = ResolveTools();
        if (!tools.Ok)
        {
            throw new InvalidOperationException("yt-dlp не найден");
        }

        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = tools.YtDlpPath!,
            Arguments = $"--dump-json --skip-download --no-warnings --no-playlist {Quote(url)}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var output = new StringBuilder();
        var error = new StringBuilder();
        process.Start();
        var outputTask = process.StandardOutput.ReadToEndAsync(token);
        var errorTask = process.StandardError.ReadToEndAsync(token);

        try
        {
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }

        output.Append(await outputTask);
        error.Append(await errorTask);

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(Shorten(error.ToString().Trim(), 80));
        }

        using var document = JsonDocument.Parse(output.ToString());
        var root = document.RootElement;
        var title = GetString(root, "title") ?? "Видео";
        var uploader = GetString(root, "uploader") ?? GetString(root, "channel") ?? "YouTube";
        var duration = GetString(root, "duration_string") ?? FormatDuration(GetDouble(root, "duration"));
        var thumbnail = GetString(root, "thumbnail");
        var heights = ExtractVideoHeights(root);
        var subtitle = string.IsNullOrWhiteSpace(duration) ? uploader : $"{uploader} • {duration}";

        return new VideoMetadata(Shorten(title, 90), subtitle, thumbnail, heights);
    }

    private static async Task<BitmapImage?> LoadThumbnailAsync(string? url, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var bytes = await HttpClient.GetByteArrayAsync(uri, token);
        await using var stream = new MemoryStream(bytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static List<int> ExtractVideoHeights(JsonElement root)
    {
        var heights = new HashSet<int>();
        if (!root.TryGetProperty("formats", out var formats) || formats.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        foreach (var format in formats.EnumerateArray())
        {
            var vcodec = GetString(format, "vcodec");
            if (string.Equals(vcodec, "none", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var height = GetInt(format, "height");
            if (height is >= 144)
            {
                heights.Add(height.Value);
            }
        }

        return heights.OrderDescending().ToList();
    }

    private void ResetPreview()
    {
        PreviewImage.Source = null;
        PreviewTitleText.Text = "Превью видео";
        PreviewMetaText.Text = "Ожидание ссылки";
        ProgressDetailsText.Text = "Ожидание ссылки";
    }

    private void BeginRacingLoop()
    {
        var width = RacingStrip.ActualWidth;
        var height = RacingStrip.ActualHeight;
        var thickness = RacingStrip.StrokeThickness;
        if (width <= 0 || height <= 0 || thickness <= 0)
        {
            return;
        }

        var cornerCorrection = (8 - (2 * Math.PI)) * 28;
        var perimeterPixels = Math.Max(640, (2 * (width + height)) - cornerCorrection);
        var segmentPixels = Math.Min(RacingSegmentPixels, perimeterPixels * 0.08);
        var gapPixels = Math.Max(1, perimeterPixels - segmentPixels);
        var totalUnits = perimeterPixels / thickness;

        RacingStrip.StrokeDashArray = new System.Windows.Media.DoubleCollection
        {
            segmentPixels / thickness,
            gapPixels / thickness
        };

        var animation = new DoubleAnimation
        {
            From = 0,
            To = -totalUnits,
            Duration = TimeSpan.FromSeconds(RacingDurationSeconds),
            RepeatBehavior = RepeatBehavior.Forever
        };

        RacingStrip.BeginAnimation(System.Windows.Shapes.Shape.StrokeDashOffsetProperty, animation);
    }

    private ToolResolution ResolveTools()
    {
        var baseDir = AppContext.BaseDirectory;
        var toolsDir = Path.Combine(baseDir, "tools");
        var ytDlp = Path.Combine(toolsDir, "yt-dlp.exe");
        var ffmpeg = Path.Combine(toolsDir, "ffmpeg.exe");

        if (!File.Exists(ytDlp))
        {
            return ToolResolution.Fail($"Не найден {ytDlp}");
        }

        if (!File.Exists(ffmpeg))
        {
            return ToolResolution.Fail($"Не найден {ffmpeg}");
        }

        return ToolResolution.Success(ytDlp, ffmpeg);
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        DownloadButton.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        UrlBox.IsEnabled = !busy;
        OutputFolderBox.IsEnabled = !busy;
        Mp4Toggle.IsEnabled = !busy;
        Mp3Toggle.IsEnabled = !busy;
        QualityBox.IsEnabled = !busy;
        PlaylistCheckBox.IsEnabled = !busy;

        var pulse = (Storyboard)FindResource("WorkingPulse");
        if (busy)
        {
            SetStatus("В работе", true);
            pulse.Begin();
        }
        else
        {
            pulse.Stop();
            StatusLight.Opacity = 1;
            UpdateReadyState();
        }
    }

    private void UpdateReadyState()
    {
        if (DownloadButton is null || UrlBox is null || Mp4Toggle is null || Mp3Toggle is null || QualityBox is null || StatusText is null || StatusLight is null)
        {
            return;
        }

        if (_isBusy)
        {
            return;
        }

        var hasUrl = !string.IsNullOrWhiteSpace(UrlBox.Text);
        var hasFormat = SelectedFormat() is not null;
        DownloadButton.IsEnabled = hasUrl && hasFormat;
        if (hasUrl && hasFormat)
        {
            SetStatus("Готово", false);
        }
    }

    private void SetStatus(string text, bool active)
    {
        StatusText.Text = text;
        StatusLight.Fill = active ? (System.Windows.Media.Brush)FindResource("AccentBrush") : (System.Windows.Media.Brush)FindResource("TextMutedBrush");
    }

    private void SetProgress(double value, string details)
    {
        var animation = new DoubleAnimation
        {
            To = value,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        DownloadProgress.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty, animation);
        ProgressPercentText.Text = $"{Math.Round(value)}%";
        ProgressDetailsText.Text = details;
    }

    private void AppendLog(string message)
    {
        LogBox.AppendText(message + Environment.NewLine);
        LogBox.ScrollToEnd();
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }

        DragMove();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        _metadataCts?.Cancel();
        if (_activeProcess is not null && !_activeProcess.HasExited)
        {
            _activeProcess.Kill(entireProcessTree: true);
        }

        Close();
    }

    private static bool LooksLikeUrl(string value)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static int? GetInt(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        return value.TryGetInt32(out var number) ? number : null;
    }

    private static double? GetDouble(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        return value.TryGetDouble(out var number) ? number : null;
    }

    private static string FormatDuration(double? seconds)
    {
        if (seconds is null)
        {
            return "";
        }

        var time = TimeSpan.FromSeconds(seconds.Value);
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");
    }

    private static string Shorten(string value, int maxLength)
    {
        var compact = Regex.Replace(value, @"\s+", " ").Trim();
        return compact.Length <= maxLength ? compact : compact[..Math.Max(0, maxLength - 3)] + "...";
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }

    private sealed record VideoMetadata(string Title, string Subtitle, string? ThumbnailUrl, List<int> VideoHeights);

    private sealed record QualityOption(string Label, string? FormatSelector, string? AudioQuality)
    {
        public override string ToString() => Label;
    }

    private sealed record ToolResolution(bool Ok, string? YtDlpPath, string? FfmpegPath, string? Error)
    {
        public static ToolResolution Success(string ytDlpPath, string ffmpegPath) => new(true, ytDlpPath, ffmpegPath, null);
        public static ToolResolution Fail(string error) => new(false, null, null, error);
    }
}
