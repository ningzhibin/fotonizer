using System.IO;
using Fotonizer.Core.Import;
using Fotonizer.Core.Logging;
using Fotonizer.Core.Models;
using Fotonizer.Core.Settings;

namespace Fotonizer.Core.Backup;

/// <summary>
/// Copies locally staged imports to the final library (usually a NAS/network share).
/// Runs at the lowest priority: it only starts once the Google Photos upload queue is empty,
/// retries indefinitely with resume support, and can remove the local staging copy after
/// both upload and backup have completed.
/// </summary>
public sealed class BackupService : IDisposable
{
    private readonly SettingsStore _settings;
    private readonly ImportDatabase _database;
    private readonly AppLog _log = AppLog.Shared;
    private readonly SemaphoreSlim _signal = new(0, 1);
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public BackupService(SettingsStore settings, ImportDatabase database)
    {
        _settings = settings;
        _database = database;
    }

    public void Start()
    {
        if (_loop != null) return;
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public void Kick()
    {
        if (_loop == null) return;
        if (_signal.CurrentCount == 0)
        {
            try
            {
                _signal.Release();
            }
            catch (SemaphoreFullException)
            {
            }
        }
    }

    public async Task StopAsync()
    {
        if (_loop == null) return;
        _cts?.Cancel();
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        _loop = null;
        _cts?.Dispose();
        _cts = null;
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (await ProcessOnceAsync(cancellationToken).ConfigureAwait(false))
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
                    continue;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Warn($"后台备份循环异常，将继续运行：{ex.Message}");
            }

            try
            {
                await _signal.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task<bool> ProcessOnceAsync(CancellationToken cancellationToken)
    {
        var settings = _settings.Current;
        if (!settings.LocalStagingEnabled || string.IsNullOrWhiteSpace(settings.DestinationRoot))
            return false;

        var stagingRoot = Path.GetFullPath(settings.ImportRoot);
        var destinationRoot = Path.GetFullPath(settings.DestinationRoot);
        if (string.Equals(stagingRoot, destinationRoot, StringComparison.OrdinalIgnoreCase))
            return false;

        CleanupStagingCopies(settings, stagingRoot, destinationRoot);

        // Lowest priority: do not compete with Google Photos uploads.
        if (settings.UploadEnabled && _database.GetStats().PendingUpload > 0)
            return false;

        var candidates = _database.GetPendingBackups(1, stagingRoot);
        if (candidates.Count == 0) return false;

        var candidate = candidates[0];
        if (!AppPaths.IsUnder(candidate.DestPath, stagingRoot))
        {
            // Already lives in the final library (e.g. imported before staging was enabled).
            _database.MarkBackupDone(candidate.Sha256, candidate.DestPath, updateDestPath: false);
            return true;
        }

        if (!File.Exists(candidate.DestPath))
        {
            _database.MarkBackupAttemptFailed(candidate.Sha256, "本地暂存文件已不存在");
            return true;
        }

        var relative = Path.GetRelativePath(stagingRoot, candidate.DestPath);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            _database.MarkBackupAttemptFailed(candidate.Sha256, "无法计算暂存文件的相对路径");
            return true;
        }

        var target = Path.Combine(destinationRoot, relative);
        var targetDirectory = Path.GetDirectoryName(target);
        if (!string.IsNullOrWhiteSpace(targetDirectory))
            Directory.CreateDirectory(targetDirectory);

        try
        {
            var targetSize = File.Exists(target) ? new FileInfo(target).Length : -1;
            if (targetSize == candidate.Size)
            {
                CompleteBackup(settings, candidate.Sha256, candidate.DestPath, target, candidate.UploadState);
                return true;
            }

            if (targetSize > candidate.Size)
            {
                // A stale/partial file from an earlier attempt cannot be resumed safely.
                File.Delete(target);
            }

            await CopyResumableAsync(candidate.DestPath, target, cancellationToken).ConfigureAwait(false);
            CompleteBackup(settings, candidate.Sha256, candidate.DestPath, target, candidate.UploadState);
            _log.Info($"已备份到照片库：{candidate.FileName} -> {target}");
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _database.MarkBackupAttemptFailed(candidate.Sha256, ex.Message);
            _log.Warn($"备份失败（将稍后重试）{candidate.FileName}：{ex.Message}");
            return true;
        }
    }

    private void CompleteBackup(AppSettings settings, string sha, string stagedPath, string backupPath,
        int uploadState)
    {
        var canDelete = settings.DeleteStagedAfterBackup &&
                        (uploadState is 1 or 3 || !settings.UploadEnabled);
        if (!canDelete)
        {
            _database.MarkBackupDone(sha, backupPath, updateDestPath: false);
            return;
        }

        try
        {
            if (File.Exists(stagedPath)) File.Delete(stagedPath);
            _database.MarkBackupDone(sha, backupPath, updateDestPath: true);
        }
        catch (Exception ex)
        {
            _database.MarkBackupDone(sha, backupPath, updateDestPath: false);
            _log.Warn($"备份成功但删除本地暂存失败：{Path.GetFileName(stagedPath)}：{ex.Message}");
        }
    }

    private void CleanupStagingCopies(AppSettings settings, string stagingRoot, string destinationRoot)
    {
        if (!settings.DeleteStagedAfterBackup) return;

        foreach (var (sha, stagedPath, backupPath) in _database.GetCleanupCandidates(stagingRoot))
        {
            try
            {
                if (!File.Exists(stagedPath))
                {
                    _database.UpdateDestPath(sha, backupPath);
                    continue;
                }

                if (!File.Exists(backupPath)) continue;
                File.Delete(stagedPath);
                _database.UpdateDestPath(sha, backupPath);
                _log.Info($"已删除本地暂存副本：{Path.GetFileName(stagedPath)}");
            }
            catch (Exception ex)
            {
                _log.Debug($"删除本地暂存副本失败：{Path.GetFileName(stagedPath)}：{ex.Message}");
            }
        }
    }

    private async Task CopyResumableAsync(string source, string destination,
        CancellationToken cancellationToken)
    {
        const int bufferSize = 1024 * 1024;
        var length = new FileInfo(source).Length;
        var offset = File.Exists(destination)
            ? Math.Min(new FileInfo(destination).Length, length)
            : 0;

        var lastError = "";
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var input = new FileStream(source, FileMode.Open, FileAccess.Read,
                    FileShare.Read, bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var output = new FileStream(destination, FileMode.OpenOrCreate, FileAccess.Write,
                    FileShare.None, bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

                input.Seek(offset, SeekOrigin.Begin);
                output.Seek(offset, SeekOrigin.Begin);
                var buffer = new byte[bufferSize];
                while (offset < length)
                {
                    var read = await input.ReadAsync(buffer.AsMemory(0, bufferSize), cancellationToken)
                        .ConfigureAwait(false);
                    if (read == 0) throw new EndOfStreamException("源文件提前结束。");
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                        .ConfigureAwait(false);
                    offset += read;
                }

                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (IOException ex) when (attempt < 5)
            {
                lastError = ex.Message;
                offset = File.Exists(destination)
                    ? Math.Min(new FileInfo(destination).Length, length)
                    : 0;
                _log.Warn($"备份网络中断，第 {attempt}/5 次，从 {offset / 1024 / 1024} MB 继续：" +
                          $"{Path.GetFileName(source)}：{ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(attempt * 3, 15)), cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        throw new IOException(lastError);
    }

    public void Dispose()
    {
        try
        {
            StopAsync().GetAwaiter().GetResult();
        }
        catch
        {
        }
        _signal.Dispose();
    }
}
