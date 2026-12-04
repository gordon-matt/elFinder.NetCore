using System.Drawing;
using elFinder.NetCore.Ffmpeg;
using FFMpegCore;

namespace elFinder.NetCore.Drawing;

/// <summary>
/// Grabs one frame with ffmpeg and scales it through <see cref="IPictureEditor"/>.
/// </summary>
public class DefaultVideoEditor : IVideoEditor
{
    private const int MaxConcurrentCaptures = 2;
    private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(15);
    private static readonly SemaphoreSlim Gate = new(MaxConcurrentCaptures, MaxConcurrentCaptures);

    private readonly IPictureEditor pictureEditor;

    public DefaultVideoEditor(IPictureEditor editor)
    {
        ArgumentNullException.ThrowIfNull(editor);
        pictureEditor = editor;
    }

    public bool CanProcessFile(string fileExtension)
    {
        string ext = fileExtension.ToLowerInvariant();
        return ext is ".mp4" or ".mpeg" or ".mpg" or ".mkv" or ".m4v" or ".avi" or ".mov" or ".webm" or ".wmv";
    }

    public async Task<ImageWithMimeType> GenerateThumbnailAsync(
        string videoPath,
        int size,
        bool keepAspectRatio,
        CancellationToken cancellationToken = default)
    {
        if (!FfmpegBootstrap.IsAvailable || string.IsNullOrEmpty(videoPath) || !File.Exists(videoPath))
        {
            return null;
        }

        string tempFile = Path.Combine(Path.GetTempPath(), $"elfinder-{Guid.NewGuid():N}.jpg");
        await Gate.WaitAsync(cancellationToken);
        try
        {
            var at = await GetMidpointAsync(videoPath, cancellationToken);
            bool captured = await TryCaptureAsync(videoPath, tempFile, at, size, keepAspectRatio, cancellationToken)
                || (at > TimeSpan.Zero && await TryCaptureAsync(videoPath, tempFile, TimeSpan.Zero, size, keepAspectRatio, cancellationToken));
            if (!captured)
            {
                return null;
            }

            using var frame = File.OpenRead(tempFile);
            return pictureEditor.GenerateThumbnail(frame, size, keepAspectRatio);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            Gate.Release();
            TryDelete(tempFile);
        }
    }

    private static async Task<TimeSpan> GetMidpointAsync(string videoPath, CancellationToken cancellationToken)
    {
        // Duration is the longest of the container and its streams, so a missing container duration still yields a midpoint.
        var media = await FFProbe.AnalyseAsync(videoPath, cancellationToken: cancellationToken);
        var duration = media.Duration;
        return duration > TimeSpan.Zero
            ? TimeSpan.FromTicks(duration.Ticks / 2)
            : TimeSpan.Zero;
    }

    private static async Task<bool> TryCaptureAsync(
        string videoPath,
        string outputPath,
        TimeSpan at,
        int size,
        bool keepAspectRatio,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CaptureTimeout);
        try
        {
            // Kill ffmpeg as soon as the capture is cancelled. The library otherwise waits five seconds.
            await BuildCapture(videoPath, outputPath, at, size, keepAspectRatio)
                .CancellableThrough(timeout.Token, TimeSpan.Zero)
                .ProcessAsynchronously();

            return File.Exists(outputPath) && new FileInfo(outputPath).Length > 0;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Seeking on the input stops at the nearest keyframe, so ffmpeg does not decode up to the exact time.
    /// The scale filter writes a thumbnail-sized frame, and <c>force_original_aspect_ratio=decrease</c> keeps that frame inside the box.
    /// <c>protocol_whitelist</c> keeps ffmpeg on local files.
    /// </summary>
    internal static FFMpegArgumentProcessor BuildCapture(string videoPath, string outputPath, TimeSpan at, int size, bool keepAspectRatio)
    {
        string scale = keepAspectRatio
            ? $"{size}:{size}:force_original_aspect_ratio=decrease"
            : $"{size}:{size}";

        return FFMpegArguments
            .FromFileInput(videoPath, options => options
                .WithCustomArgument("-nostdin")
                .WithCustomArgument("-protocol_whitelist file")
                .WithStartTime(at))
            .OutputToFile(outputPath, options => options
                .DisableAudio()
                .WithFrameCount(1)
                .WithVideoFilters(filters => filters.WithCustomFilter("scale", scale))
                .WithVideoQualityScale(5));
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }

    public async Task<Size?> GetVideoSize(string videoPath)
    {
        try
        {
            using var stream = File.OpenRead(videoPath);
            if (MetadataReader.TryReadSize(stream, out var headerSize))
            {
                return headerSize;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        try
        {
            var mediaInfo = await FFProbe.AnalyseAsync(videoPath);
            var videoStream = mediaInfo.VideoStreams.FirstOrDefault();
            return videoStream?.Width is not int width || videoStream.Height is not int height || width <= 0 || height <= 0
                ? null
                : new Size(width, height);
        }
        catch
        {
            return null;
        }
    }
}