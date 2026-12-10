using System.IO;
using Fotonizer.Core.Import;
using Fotonizer.Core.Logging;
using Fotonizer.Core.Media;
using Fotonizer.Core.Models;
using Fotonizer.Core.Settings;

namespace Fotonizer.Core.Upload;

public sealed record UploadStatus(int Uploaded, int Failed, int Remaining, string Message);

/// <summary>Background uploader: drains the pending queue in the library database.</summary>
public sealed class UploadService : IDisposable
{
    private readonly SettingsStore _settings;
    private readonly ImportDatabase _database;
    private readonly GooglePhotosClient _client;
    private readonly AppLog _log = AppLog.Shared;
    private readonly SemaphoreSlim _signal = new(0, 1);
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private DateTime _lastConfigurationWarning = DateTime.MinValue;
    private DateTime _lastReauthorizationWarning = DateTime.MinValue;

    public event EventHandler<UploadStatus>? StatusChanged;

    public UploadService(SettingsStore settings, ImportDatabase database, GooglePhotosClient client)
    {
        _settings = settings;
        _database = database;
        _client = client;
    }

    public void Start()
    {
        if (_loop != null) return;
        SkipUnsupportedRawUploads();
        CleanupSpoolCache();
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    /// <summary>
    /// Marks RAW files that were queued or failed before the skip rule existed. Google
    /// Photos' API rejects CR3/NEF/ARW etc., so retrying them can never succeed.
    /// </summary>
    private void SkipUnsupportedRawUploads()
    {
        try
        {
            var count = 0;
            foreach (var (sha, path) in _database.GetPendingOrFailedUploads())
            {
                if (!MediaTypes.IsRaw(path)) continue;
                _database.MarkUploadSkipped(sha, "Google 照片不支持 RAW 格式");
                count++;
            }

            if (count > 0)
                _log.Info($"已将 {count} 个 RAW 文件标记为跳过上传。");
        }
        catch (Exception ex)
        {
            _log.Warn($"清理待上传 RAW 文件失败：{ex.Message}");
        }
    }

    public void Kick()
    {
        try
        {
            if (_signal.CurrentCount == 0) _signal.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    public async Task StopAsync()
    {
        if (_cts == null) return;
        _cts.Cancel();
        if (_loop != null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _loop = null;
        _cts.Dispose();
        _cts = null;
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var didWork = false;
            try
            {
                didWork = await ProcessAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException ex)
            {
                _log.Warn($"上传循环被意外取消，将继续运行：{ex.Message}");
            }
            catch (Exception ex)
            {
                _log.Warn($"上传循环异常：{ex.Message}");
            }

            var delay = didWork ? TimeSpan.FromSeconds(3) : TimeSpan.FromSeconds(30);
            try
            {
                await _signal.WaitAsync(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<bool> ProcessAsync(CancellationToken cancellationToken)
    {
        var settings = _settings.Current;
        if (!settings.UploadEnabled) return false;

        if (!_client.IsConfigured)
        {
            if (DateTime.Now - _lastConfigurationWarning > TimeSpan.FromMinutes(10))
            {
                _lastConfigurationWarning = DateTime.Now;
                _log.Warn("已开启 Google 照片上传，但还没有完成授权，暂不上传。");
            }

            return false;
        }

        if (_client.NeedsReauthorization)
        {
            if (DateTime.Now - _lastReauthorizationWarning > TimeSpan.FromMinutes(10))
            {
                _lastReauthorizationWarning = DateTime.Now;
                _log.Warn("Google 照片授权已失效，请打开设置重新连接。");
            }

            return false;
        }

        var pending = _database.GetPendingUploads(25, settings.UploadRetryLimit);
        if (pending.Count == 0) return false;

        var uploaded = 0;
        var failed = 0;
        var remaining = pending.Count;

        foreach (var record in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            remaining--;

            if (!settings.UploadVideos && MediaTypes.IsVideo(record.DestPath))
            {
                _database.MarkUploadSkipped(record.Sha256, "设置中已关闭视频上传");
                continue;
            }

            if (!File.Exists(record.DestPath))
            {
                _database.MarkUploadAttemptFailed(record.Sha256, "本地文件已不存在", settings.UploadRetryLimit);
                failed++;
                Report(uploaded, failed, remaining, $"文件缺失：{record.FileName}");
                continue;
            }

            if (MediaTypes.IsRaw(record.DestPath))
            {
                _database.MarkUploadSkipped(record.Sha256, "Google 照片不支持 RAW 格式");
                _log.Info($"跳过 Google 照片不支持的 RAW 文件：{record.FileName}");
                continue;
            }

            var albumTitle = RenderAlbumTitle(record, settings);
            string? albumId = null;
            if (!string.IsNullOrWhiteSpace(albumTitle))
            {
                try
                {
                    albumId = await GetOrCreateAlbumAsync(albumTitle, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.Warn($"创建/使用 Google 相册“{albumTitle}”失败，将上传到时间线：{ex.Message}");
                }
            }

            string? spoolPath = null;
            try
            {
                var uploadPath = record.DestPath;
                if (settings.SpoolNetworkUploads && IsNetworkPath(record.DestPath))
                {
                    Report(uploaded, failed, remaining,
                        $"正在缓存 {record.FileName}（{FormatSize(record.Size)}）…");
                    _log.Info($"照片库在网络盘上，先缓存到本地再上传：{record.FileName}");
                    spoolPath = await SpoolNetworkFileAsync(record, cancellationToken).ConfigureAwait(false);
                    uploadPath = spoolPath;
                }

                Report(uploaded, failed, remaining,
                    $"正在上传 {record.FileName}（{FormatSize(record.Size)}）…");
                _log.Info($"开始上传 {record.FileName}（{FormatSize(record.Size)}）…");
                var mediaItemId = await _client
                    .UploadAsync(uploadPath, record.FileName, albumId, cancellationToken)
                    .ConfigureAwait(false);

                _database.MarkUploaded(record.Sha256, mediaItemId);
                uploaded++;
                _log.Info($"已上传到 Google 照片：{record.FileName}");
                Report(uploaded, failed, remaining, $"已上传 {record.FileName}");
            }
            catch (GoogleAuthException ex)
            {
                _log.Warn($"Google 授权失效，暂停上传：{ex.Message}");
                Report(uploaded, failed, remaining, "Google 授权失效，请重新连接");
                return uploaded > 0;
            }
            catch (GooglePhotosException ex) when (ex.StatusCode is System.Net.HttpStatusCode.TooManyRequests
                                                       or System.Net.HttpStatusCode.ServiceUnavailable)
            {
                _log.Warn($"Google 暂时限流/不可用：{ex.Message}");
                Report(uploaded, failed, remaining, "Google 限流，稍后自动重试");
                return uploaded > 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                // A per-request timeout (not the app shutting down) must never kill the
                // upload worker. Record the failure and let the next loop retry.
                failed++;
                _database.MarkUploadAttemptFailed(record.Sha256, "上传超时", settings.UploadRetryLimit);
                _log.Warn($"上传超时 {record.FileName}：{ex.Message}");
                Report(uploaded, failed, remaining, $"上传超时：{record.FileName}");
            }
            catch (Exception ex)
            {
                failed++;
                _database.MarkUploadAttemptFailed(record.Sha256, ex.Message, settings.UploadRetryLimit);
                _log.Warn($"上传失败 {record.FileName}：{DescribeException(ex)}");
                _log.Debug($"上传异常详情（{record.FileName}，{record.DestPath}）：{ex}");
                Report(uploaded, failed, remaining, $"上传失败：{record.FileName}");
            }
            finally
            {
                if (spoolPath != null)
                    TryDelete(spoolPath);
            }
        }

        return uploaded > 0 || failed > 0;
    }

    private async Task<string?> GetOrCreateAlbumAsync(string title, CancellationToken cancellationToken)
    {
        var key = "album:" + title;
        var existing = _database.GetMeta(key);
        if (!string.IsNullOrWhiteSpace(existing)) return existing;

        var id = await _client.CreateAlbumAsync(title, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(id)) return null;

        _database.SetMeta(key, id);
        _log.Info($"已创建 Google 相册：{title}");
        return id;
    }

    private static string RenderAlbumTitle(ImportedFileRecord record, AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.AlbumTemplate)) return "";
        var meta = new PhotoMetadata
        {
            SourcePath = record.FileName,
            CapturedAt = record.CapturedAt
        };
        return NamingTemplate.Render(settings.AlbumTemplate, meta).Trim();
    }

    private static string DescribeException(Exception ex)
    {
        var parts = new List<string>();
        for (Exception? current = ex; current != null; current = current.InnerException)
            parts.Add($"{current.GetType().Name}: {current.Message}");
        return string.Join(" -> ", parts);
    }

    private string SpoolCacheDirectory
    {
        get
        {
            var configured = _settings.Current.UploadCacheDirectory;
            if (!string.IsNullOrWhiteSpace(configured))
            {
                try
                {
                    var expanded = Environment.ExpandEnvironmentVariables(configured.Trim());
                    var root = Path.GetPathRoot(expanded);
                    if (!string.IsNullOrWhiteSpace(root) &&
                        new DriveInfo(root).DriveType != DriveType.Network)
                        return expanded;

                    _log.Warn($"上传缓存目录不在本地磁盘，改用默认缓存目录：{configured}");
                }
                catch (Exception ex)
                {
                    _log.Warn($"上传缓存目录无效，改用默认缓存目录：{configured}（{ex.Message}）");
                }
            }

            return Path.Combine(AppPaths.LocalDirectory, "upload-cache");
        }
    }

    private static bool IsNetworkPath(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            return true;

        try
        {
            var root = Path.GetPathRoot(path);
            return !string.IsNullOrWhiteSpace(root) &&
                   new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch
        {
            return false;
        }
    }

    private void CleanupSpoolCache()
    {
        try
        {
            if (!Directory.Exists(SpoolCacheDirectory)) return;
            var cutoff = DateTime.UtcNow.AddHours(-12);
            foreach (var path in Directory.EnumerateFiles(SpoolCacheDirectory))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(path) < cutoff)
                        TryDelete(path);
                }
                catch
                {
                }
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"清理上传缓存失败：{ex.Message}");
        }
    }

    /// <summary>
    /// Copies a file from a network share to a local cache. SMB sessions can be reset
    /// while a large file is being read (the upload keeps the source open for minutes),
    /// so the copy resumes from the last written offset after a reconnect.
    /// </summary>
    private async Task<string> SpoolNetworkFileAsync(ImportedFileRecord record,
        CancellationToken cancellationToken)
    {
        const int bufferSize = 1024 * 1024;
        const long reserveBytes = 512L * 1024 * 1024;

        var source = record.DestPath;
        var length = new FileInfo(source).Length;
        Directory.CreateDirectory(SpoolCacheDirectory);

        var root = Path.GetPathRoot(SpoolCacheDirectory);
        if (string.IsNullOrWhiteSpace(root))
            throw new IOException("无法确定本地缓存目录所在磁盘。");
        var free = new DriveInfo(root).AvailableFreeSpace;
        if (free < length + reserveBytes)
            throw new IOException(
                $"本地缓存空间不足：需要 {FormatSize(length + reserveBytes)}，剩余 {FormatSize(free)}。");

        var destination = Path.Combine(SpoolCacheDirectory,
            $"upload-{Guid.NewGuid():N}{Path.GetExtension(source)}");
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        long offset = 0;

        try
        {
            for (var attempt = 1; attempt <= 5; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var input = new FileStream(source, FileMode.Open, FileAccess.Read,
                        FileShare.Read, bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    using var output = new FileStream(destination,
                        offset == 0 ? FileMode.Create : FileMode.OpenOrCreate,
                        FileAccess.Write, FileShare.None, bufferSize,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);

                    input.Seek(offset, SeekOrigin.Begin);
                    output.Seek(offset, SeekOrigin.Begin);

                    var buffer = new byte[bufferSize];
                    while (offset < length)
                    {
                        var read = await input.ReadAsync(buffer.AsMemory(0, bufferSize), cancellationToken)
                            .ConfigureAwait(false);
                        if (read == 0)
                            throw new EndOfStreamException($"源文件在 {offset} 字节处提前结束。");
                        await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                            .ConfigureAwait(false);
                        offset += read;
                    }

                    await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                    if (offset != length)
                        throw new IOException($"源文件大小在缓存过程中发生变化（{offset}/{length}）。");

                    _log.Info($"网络文件已缓存到本地：{record.FileName}（{FormatSize(length)}，" +
                              $"{stopwatch.Elapsed.TotalSeconds:F0}s）");
                    return destination;
                }
                catch (IOException ex) when (attempt < 5)
                {
                    _log.Warn($"缓存网络文件中断，第 {attempt}/5 次，从 {FormatSize(offset)} 继续：" +
                              $"{record.FileName}：{ex.Message}");
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(attempt * 2, 8)),
                        cancellationToken).ConfigureAwait(false);
                }
            }

            throw new IOException($"网络文件缓存失败：{record.FileName}");
        }
        catch
        {
            TryDelete(destination);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }
    }

    private void Report(int uploaded, int failed, int remaining, string message)
    {
        try
        {
            StatusChanged?.Invoke(this, new UploadStatus(uploaded, failed, remaining, message));
        }
        catch
        {
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "0 MB";
        var mb = bytes / 1024.0 / 1024.0;
        return mb >= 1024 ? $"{mb / 1024:F2} GB" : $"{mb:F1} MB";
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _signal.Dispose();
    }
}
