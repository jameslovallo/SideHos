using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text;

namespace SideHos.Core.Favorites;

/// <summary>
/// Downloads HLS segments for an online room and remuxes them into an MP4 with
/// ffmpeg. Mirrors ShowMo's RecordingEngine.
/// </summary>
public sealed class RecordingEngine : IDisposable
{
    private sealed class Session
    {
        public required CancellationTokenSource Stop { get; init; }
        public Task Worker { get; set; } = Task.CompletedTask;
        public required object Gate { get; init; }
        public bool Running { get; set; } = true;
    }

    private readonly SiteResolver _resolver;
    private readonly object _gate = new();
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public RecordingEngine(SiteResolver resolver)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
    }

    public static string? FindFfmpeg()
    {
        foreach (var variable in new[] { "SIDEHOS_FFMPEG", "SHOWMO_FFMPEG" })
        {
            var configured = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            {
                try
                {
                    return Path.GetFullPath(configured);
                }
                catch
                {
                    return configured;
                }
            }
        }

        var executable = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = entry.Trim().Trim('"');
            if (directory.Length == 0)
            {
                continue;
            }

            try
            {
                var candidate = Path.Combine(directory, executable);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
            catch
            {
                // Ignore malformed PATH entries.
            }
        }

        return null;
    }

    public static bool FfmpegAvailable => FindFfmpeg() is not null;

    private sealed record RecordingJob(
        string Key,
        string SiteId,
        string SiteName,
        string Name,
        string Referer,
        Func<CancellationToken, Task<IReadOnlyList<HlsVariant>>> GetVariants);

    public bool Start(RoomInfo room, uint targetHeight, string outputPath, Action<string>? status)
    {
        ArgumentNullException.ThrowIfNull(room);
        var job = new RecordingJob(
            room.Key,
            room.SiteId,
            room.SiteName,
            room.Name,
            room.Url,
            ct => _resolver.GetVariantsAsync(room, ct));
        return StartJob(job, targetHeight, outputPath, status);
    }

    /// <summary>
    /// Records a direct HLS URL (a media playlist or a master playlist) with
    /// the same segment download and MP4 combine pipeline used for favorites.
    /// </summary>
    public bool StartStream(
        string key,
        string siteId,
        string siteName,
        string name,
        string refererUrl,
        string streamUrl,
        uint targetHeight,
        string outputPath,
        Action<string>? status)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(streamUrl);
        var safeSiteId = SanitizePathSegment(siteId, "stream");
        var safeName = SanitizePathSegment(name, "recording");
        var safeSiteName = string.IsNullOrWhiteSpace(siteName) ? safeSiteId : siteName.Trim();
        var job = new RecordingJob(
            key,
            safeSiteId,
            safeSiteName,
            safeName,
            refererUrl,
            ct => ResolveStreamVariantsAsync(streamUrl, refererUrl, ct));
        return StartJob(job, targetHeight, outputPath, status);
    }

    private bool StartJob(RecordingJob job, uint targetHeight, string outputPath, Action<string>? status)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_sessions.TryGetValue(job.Key, out var existing))
            {
                lock (existing.Gate)
                {
                    if (existing.Running)
                    {
                        return false;
                    }
                }
            }

            var stop = new CancellationTokenSource();
            var sessionGate = new object();
            var session = new Session { Stop = stop, Gate = sessionGate };
            session.Worker = Task.Run(() => RecordAsync(job, targetHeight, outputPath, stop.Token, session, status));
            _sessions[job.Key] = session;
            return true;
        }
    }

    private async Task<IReadOnlyList<HlsVariant>> ResolveStreamVariantsAsync(
        string streamUrl,
        string refererUrl,
        CancellationToken ct)
    {
        var text = (await GetTextAsync(streamUrl, refererUrl, ct)).TrimStart('\uFEFF');
        if (!text.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal))
        {
            return [];
        }

        var variants = SiteResolver.ParseMasterPlaylist(text, streamUrl);
        if (variants.Count == 0 && text.Contains("#EXTINF", StringComparison.Ordinal))
        {
            variants.Add(new HlsVariant { Url = streamUrl });
        }

        return variants;
    }

    private static string SanitizePathSegment(string? value, string fallback)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return fallback;
        }

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(trimmed.Length);
        foreach (var ch in trimmed)
        {
            builder.Append(invalid.Contains(ch) || ch is ':' or '*' or '?' or '"' or '<' or '>' or '|' ? '_' : ch);
        }

        var cleaned = builder.ToString().Trim().TrimEnd('.');
        if (cleaned.Length > 80)
        {
            cleaned = cleaned[..80].Trim();
        }

        return cleaned.Length == 0 ? fallback : cleaned;
    }

    public bool Stop(string roomKey)
    {
        Session? session;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(roomKey, out session))
            {
                return false;
            }
        }

        lock (session.Gate)
        {
            if (!session.Running)
            {
                return false;
            }
        }

        try
        {
            session.Stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        return true;
    }

    public void StopAll()
    {
        List<Session> sessions;
        lock (_gate)
        {
            sessions = _sessions.Values.ToList();
            _sessions.Clear();
        }

        foreach (var session in sessions)
        {
            try
            {
                session.Stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already finished.
            }
        }

        try
        {
            Task.WaitAll(sessions.Select(session => session.Worker).ToArray(), TimeSpan.FromSeconds(10));
        }
        catch
        {
            // The process is exiting; workers are background tasks.
        }
    }

    private async Task RecordAsync(
        RecordingJob job,
        uint targetHeight,
        string outputPath,
        CancellationToken stopToken,
        Session session,
        Action<string>? status)
    {
        try
        {
            var variants = await job.GetVariants(stopToken);
            var selected = SiteResolver.SelectVariant(variants, targetHeight) ?? variants.FirstOrDefault();
            if (selected is null)
            {
                throw new InvalidOperationException("The stream is offline or did not provide a playable stream.");
            }

            var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var outputRoot = string.IsNullOrWhiteSpace(outputPath)
                ? FavoritesSettings.DefaultOutputPath
                : outputPath;
            var recordingDir = Path.Combine(outputRoot, job.SiteId, job.Name, timestamp);
            Directory.CreateDirectory(recordingDir);
            var manifestPath = Path.Combine(recordingDir, "recording.m3u8");
            var savedSegments = new List<(double Duration, string FileName)>();
            var savedUrls = new HashSet<string>(StringComparer.Ordinal);
            var initializationFile = string.Empty;
            var qualityText = selected.Height > 0 ? $"at {selected.Height}p" : "at source quality";
            Notify(status, $"Recording {job.Name} ({job.SiteName}) {qualityText}.");

            var streamEnded = false;
            var failure = string.Empty;
            try
            {
                while (!stopToken.IsCancellationRequested)
                {
                    var mediaText = await GetTextAsync(selected.Url, job.Referer, stopToken);
                    var media = MediaPlaylistParser.Parse(mediaText, selected.Url);
                    if (media.Encrypted)
                    {
                        throw new InvalidOperationException("Encrypted HLS streams are not supported.");
                    }

                    if (initializationFile.Length == 0 && media.InitializationUrl.Length > 0)
                    {
                        var bytes = await GetBytesAsync(media.InitializationUrl, job.Referer, stopToken);
                        initializationFile = "init" + SegmentExtension(media.InitializationUrl);
                        await WriteBytesAsync(Path.Combine(recordingDir, initializationFile), bytes, stopToken);
                    }

                    foreach (var segment in media.Segments)
                    {
                        if (stopToken.IsCancellationRequested)
                        {
                            break;
                        }

                        if (!savedUrls.Add(segment.Url))
                        {
                            continue;
                        }

                        var bytes = await GetBytesAsync(segment.Url, job.Referer, stopToken);
                        var filename = $"segment_{savedSegments.Count}{SegmentExtension(segment.Url)}";
                        await WriteBytesAsync(Path.Combine(recordingDir, filename), bytes, stopToken);
                        savedSegments.Add((segment.Duration, filename));
                        WriteManifest(manifestPath, media.TargetDuration, initializationFile, savedSegments);
                    }

                    if (media.Ended)
                    {
                        streamEnded = true;
                        break;
                    }

                    var delaySeconds = Math.Max(1, media.TargetDuration / 2);
                    for (var elapsed = 0; elapsed < delaySeconds * 1000 && !stopToken.IsCancellationRequested; elapsed += 250)
                    {
                        try
                        {
                            await Task.Delay(250, stopToken);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
            {
                // Stopping a recording is not a failure.
            }
            catch (Exception ex)
            {
                failure = ex.Message;
            }

            var savedPath = recordingDir;
            var combined = false;
            var combineError = string.Empty;
            if (savedSegments.Count > 0)
            {
                try
                {
                    await File.AppendAllTextAsync(manifestPath, "#EXT-X-ENDLIST\n", CancellationToken.None);
                    Notify(status, $"Combining {savedSegments.Count} stream segments into an MP4...");
                    var destination = Path.Combine(outputRoot, job.SiteId, job.Name, $"{job.Name}-{timestamp}.mp4");
                    var result = CombineSegments(recordingDir, manifestPath, initializationFile, savedSegments, destination);
                    combined = result.Converted;
                    if (combined)
                    {
                        RemoveSourceFiles(recordingDir, manifestPath, initializationFile, savedSegments);
                        savedPath = destination;
                    }
                    else
                    {
                        combineError = result.Error;
                    }
                }
                catch (Exception ex)
                {
                    combineError = ex.Message;
                }
            }

            if (failure.Length > 0)
            {
                var message = "Recording failed: " + failure;
                if (combined)
                {
                    message += $" Partial MP4 saved to {savedPath}.";
                }
                else if (savedSegments.Count > 0)
                {
                    message += $" Partial HLS segments saved to {recordingDir}.";
                }

                Notify(status, message);
            }
            else if (combined)
            {
                Notify(status, (streamEnded ? "Stream ended; " : "Recording stopped. ") + $"MP4 saved to {savedPath}.");
            }
            else if (savedSegments.Count > 0)
            {
                Notify(status, (streamEnded ? "Stream ended; " : "Recording stopped. ") +
                    $"HLS segments saved to {recordingDir} ({combineError}).");
            }
            else
            {
                Notify(status, streamEnded
                    ? "Stream ended before any segments could be saved."
                    : "Recording stopped before any segments were saved.");
            }
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
        {
            Notify(status, "Recording stopped before any segments were saved.");
        }
        catch (Exception ex)
        {
            Notify(status, "Recording failed: " + ex.Message);
        }
        finally
        {
            lock (session.Gate)
            {
                session.Running = false;
            }

            session.Stop.Dispose();
        }
    }

    private async Task<string> GetTextAsync(string url, string referer, CancellationToken ct)
    {
        using var response = await SendAsync(url, referer, ct);
        return await response.Content.ReadAsStringAsync(ct);
    }

    private async Task<byte[]> GetBytesAsync(string url, string referer, CancellationToken ct)
    {
        using var response = await SendAsync(url, referer, ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    private async Task<HttpResponseMessage> SendAsync(string url, string referer, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrEmpty(referer))
        {
            request.Headers.TryAddWithoutValidation("Referer", referer);
        }

        var response = await _resolver.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            var statusCode = (int)response.StatusCode;
            response.Dispose();
            throw new InvalidOperationException($"HTTP {statusCode} while downloading {url}.");
        }

        return response;
    }

    private static async Task WriteBytesAsync(string path, byte[] bytes, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024, useAsync: true);
        await file.WriteAsync(bytes, ct);
    }

    private static string SegmentExtension(string url)
    {
        var end = url.IndexOfAny(['?', '#']);
        var path = end >= 0 ? url[..end] : url;
        var dot = path.LastIndexOf('.');
        var slash = path.LastIndexOf('/');
        if (dot < 0 || (slash >= 0 && dot < slash))
        {
            return ".ts";
        }

        var extension = path[dot..];
        return extension.Length > 8 ? ".ts" : extension;
    }

    private static void WriteManifest(
        string path,
        int targetDuration,
        string initializationFile,
        IReadOnlyList<(double Duration, string FileName)> segments)
    {
        var builder = new StringBuilder();
        builder.Append("#EXTM3U\n");
        builder.Append("#EXT-X-VERSION:").Append(initializationFile.Length == 0 ? 3 : 7).Append('\n');
        builder.Append("#EXT-X-PLAYLIST-TYPE:EVENT\n");
        builder.Append("#EXT-X-TARGETDURATION:").Append(Math.Max(1, targetDuration)).Append('\n');
        if (initializationFile.Length > 0)
        {
            builder.Append("#EXT-X-MAP:URI=\"").Append(initializationFile).Append("\"\n");
        }

        foreach (var segment in segments)
        {
            builder.Append("#EXTINF:").Append(segment.Duration.ToString(CultureInfo.InvariantCulture)).Append(",\n");
            builder.Append(segment.FileName).Append('\n');
        }

        File.WriteAllText(path, builder.ToString(), new UTF8Encoding(false));
    }

    private readonly record struct MuxResult(bool Converted, string Error);

    private static MuxResult CombineSegments(
        string recordingDir,
        string manifestPath,
        string initializationFile,
        IReadOnlyList<(double Duration, string FileName)> segments,
        string destination)
    {
        var ffmpeg = FindFfmpeg();
        if (ffmpeg is null)
        {
            return new MuxResult(false, "ffmpeg.exe was not found");
        }

        var partial = destination + ".partial";
        var logPath = Path.Combine(recordingDir, "ffmpeg.log");
        string input;
        string inputArguments;
        if (initializationFile.Length == 0)
        {
            input = manifestPath;
            inputArguments = $"-f hls -allowed_extensions ALL -i \"{input}\"";
        }
        else
        {
            input = Path.Combine(recordingDir, "joined.mp4");
            inputArguments = $"-i \"{input}\"";
            if (!JoinSegments(recordingDir, initializationFile, segments, input))
            {
                TryDelete(input);
                return new MuxResult(false, "the fragmented-MP4 segments could not be joined");
            }
        }

        var arguments =
            $"-nostdin -hide_banner -loglevel error -y {inputArguments} " +
            $"-map 0:v? -map 0:a? -c copy -movflags +faststart -f mp4 \"{partial}\"";
        var succeeded = RunProcess(ffmpeg, arguments, recordingDir, logPath, out var detail);
        if (initializationFile.Length > 0)
        {
            TryDelete(input);
        }

        if (!succeeded)
        {
            TryDelete(partial);
            return new MuxResult(false, string.IsNullOrWhiteSpace(detail) ? "ffmpeg could not remux the recording" : detail.Trim());
        }

        try
        {
            if (File.Exists(destination))
            {
                File.Delete(destination);
            }

            File.Move(partial, destination);
            return new MuxResult(true, string.Empty);
        }
        catch (Exception ex)
        {
            TryDelete(partial);
            return new MuxResult(false, "the MP4 file could not be finalized (" + ex.Message + ")");
        }
    }

    private static bool JoinSegments(
        string recordingDir,
        string initializationFile,
        IReadOnlyList<(double Duration, string FileName)> segments,
        string destination)
    {
        try
        {
            using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024);
            AppendFile(output, Path.Combine(recordingDir, initializationFile));
            foreach (var segment in segments)
            {
                AppendFile(output, Path.Combine(recordingDir, segment.FileName));
            }

            output.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void AppendFile(FileStream output, string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        input.CopyTo(output);
    }

    private static bool RunProcess(string fileName, string arguments, string workingDirectory, string logPath, out string detail)
    {
        detail = string.Empty;
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    WorkingDirectory = workingDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                },
            };
            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(120_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Best effort.
                }

                detail = "ffmpeg timed out";
                return false;
            }

            var log = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
            try
            {
                File.WriteAllText(logPath, log);
            }
            catch
            {
                // The log is optional.
            }

            if (process.ExitCode != 0)
            {
                detail = string.IsNullOrWhiteSpace(log) ? $"ffmpeg exited with code {process.ExitCode}" : log.Trim();
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
    }

    private static void RemoveSourceFiles(
        string recordingDir,
        string manifestPath,
        string initializationFile,
        IReadOnlyList<(double Duration, string FileName)> segments)
    {
        foreach (var segment in segments)
        {
            TryDelete(Path.Combine(recordingDir, segment.FileName));
        }

        if (initializationFile.Length > 0)
        {
            TryDelete(Path.Combine(recordingDir, initializationFile));
        }

        TryDelete(manifestPath);
        TryDelete(Path.Combine(recordingDir, "joined.mp4"));
        TryDelete(Path.Combine(recordingDir, "ffmpeg.log"));
        try
        {
            if (Directory.Exists(recordingDir) && !Directory.EnumerateFileSystemEntries(recordingDir).Any())
            {
                Directory.Delete(recordingDir);
            }
        }
        catch
        {
            // Keep whatever remains.
        }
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
        catch
        {
            // Best effort.
        }
    }

    private static void Notify(Action<string>? callback, string message)
    {
        try
        {
            callback?.Invoke(message);
        }
        catch
        {
            // Status callbacks must not stop the recorder.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopAll();
    }
}
