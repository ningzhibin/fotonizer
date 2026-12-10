using Fotonizer.Core.Backup;
using Fotonizer.Core.Import;
using Fotonizer.Core.Models;
using Fotonizer.Core.Settings;

namespace Fotonizer.Tests;

public class BackupServiceTests
{
    [Fact]
    public async Task BacksUpStagedFileAndRemovesLocalCopy()
    {
        var root = TestImages.CreateTempDirectory();
        try
        {
            var staging = Path.Combine(root, "staging");
            var library = Path.Combine(root, "library");
            var data = Path.Combine(root, "data");
            Directory.CreateDirectory(staging);
            Directory.CreateDirectory(library);

            var source = Path.Combine(staging, "photo.jpg");
            await File.WriteAllBytesAsync(source, new byte[4096]);

            var settings = new SettingsStore(Path.Combine(data, "settings.json"));
            settings.Current.DestinationRoot = library;
            settings.Current.LocalStagingEnabled = true;
            settings.Current.StagingRoot = staging;
            settings.Current.DeleteStagedAfterBackup = true;
            settings.Current.UploadEnabled = false;
            settings.Save();

            using var database = new ImportDatabase(Path.Combine(data, "library.db"));
            database.AddFile(new ImportedFileRecord
            {
                Sha256 = "backup-sha",
                QuickHash = "backup-quick",
                DestPath = source,
                FileName = "photo.jpg",
                Size = 4096,
                CapturedAt = DateTime.Now,
                ImportedAt = DateTime.Now,
                UploadState = UploadState.Uploaded,
                GoogleMediaItemId = "media-id",
                UploadedAt = DateTime.Now
            });

            using var service = new BackupService(settings, database);
            service.Start();

            var target = Path.Combine(library, "photo.jpg");
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline && !File.Exists(target))
                await Task.Delay(200);

            await service.StopAsync();

            Assert.True(File.Exists(target));
            Assert.False(File.Exists(source));
            Assert.Equal(4096, new FileInfo(target).Length);
            Assert.Empty(database.GetPendingBackups(10));
        }
        finally
        {
            TestImages.DeleteDirectory(root);
        }
    }
}
