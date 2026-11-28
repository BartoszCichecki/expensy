using Expensy.Data;

namespace Expensy.Services;

/// <summary>
/// Daily backup of everything — database and photos — to &lt;data dir&gt;/backups/expensy-yyyy-MM-dd.zip
/// (EXPENSY_BACKUP = how many days to keep; 0 = off). See <see cref="Backup"/> for what's inside and how to restore.
///
/// Runs at midnight (server time zone, TZ). If the server was off at midnight, the day's backup is made at startup.
/// Older backups beyond the limit are deleted.
/// </summary>
public sealed class BackupService(Database db, AppPaths paths, IConfiguration config, ILogger<BackupService> logger)
    : BackgroundService
{
    private const string Prefix = "expensy-";
    private const string Extension = ".zip";

    private int Keep => Math.Max(0, config.GetNumber("BACKUP", logger));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Keep == 0) return;
        logger.LogInformation("Daily backups to {Dir}, keeping the last {Keep}", paths.BackupsDir, Keep);

        while (!stoppingToken.IsCancellationRequested)
        {
            try { BackUpIfMissing(DateTime.Now); }
            catch (Exception ex) { logger.LogError(ex, "Backup failed"); } // try again tomorrow

            var untilMidnight = DateTime.Today.AddDays(1) - DateTime.Now;
            try { await Task.Delay(untilMidnight + TimeSpan.FromSeconds(5), stoppingToken); }
            catch (TaskCanceledException) { return; }
        }
    }

    /// <summary>Writes today's backup unless it already exists, then removes the oldest ones.</summary>
    public void BackUpIfMissing(DateTime now)
    {
        var file = Path.Combine(paths.BackupsDir, $"{Prefix}{now:yyyy-MM-dd}{Extension}");
        if (!File.Exists(file))
        {
            Backup.Write(db, paths, file);
            logger.LogInformation("Backup written: {File} ({Size:N0} bytes)", file, new FileInfo(file).Length);
        }

        var old = Directory.GetFiles(paths.BackupsDir, $"{Prefix}*{Extension}")
            .OrderDescending() // names sort by date
            .Skip(Keep);
        foreach (var path in old) File.Delete(path);
    }
}
