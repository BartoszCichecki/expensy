using System.IO.Compression;
using Dapper;
using Expensy.Data;
using Microsoft.Data.Sqlite;

namespace Expensy.Services;

/// <summary>
/// A backup of everything as one ZIP (stored, not compressed — photos are compressed already):
///
///   expensy.db      a consistent copy of the database: users, categories, settings, expenses, settlements
///   photos/…        every photo
///
/// Written daily by <see cref="BackupService"/>; put back with the <c>restore</c> command (<see cref="Cli"/>).
/// </summary>
public static class Backup
{
    private const string DatabaseEntry = "expensy.db";
    private const string PhotosFolder = "photos/";

    /// <summary>Writes a backup to <paramref name="zipFile"/>; safe while the app is running.</summary>
    public static void Write(Database db, AppPaths paths, string zipFile)
    {
        var snapshot = zipFile + ".db.tmp";
        var partial = zipFile + ".tmp"; // written fully, then renamed, so a crash never leaves half a backup
        try
        {
            File.Delete(snapshot);
            File.Delete(partial);
            // VACUUM INTO copies the database as it is at this moment, even while others are writing to it.
            using (var c = db.Open()) c.Execute("VACUUM INTO @snapshot", new { snapshot });

            using (var zip = ZipFile.Open(partial, ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(snapshot, DatabaseEntry, CompressionLevel.NoCompression);
                foreach (var photo in Directory.EnumerateFiles(paths.PhotosDir))
                {
                    try { zip.CreateEntryFromFile(photo, PhotosFolder + Path.GetFileName(photo), CompressionLevel.NoCompression); }
                    catch (FileNotFoundException) { } // deleted just now, along with its expense
                }
            }
            File.Move(partial, zipFile, overwrite: true);
        }
        finally
        {
            File.Delete(snapshot);
            File.Delete(partial);
        }
    }

    /// <summary>What a restore did, for the command's output.</summary>
    public sealed record RestoreResult(int Users, int Expenses, int Photos, string PreviousDataDir);

    /// <summary>
    /// Replaces the database and photos with the ones in <paramref name="zipFile"/>. The app must not be running.
    /// The current database and photos aren't deleted: they're moved to data/before-restore-&lt;date-time&gt;.
    /// Throws <see cref="InvalidDataException"/> if the file isn't a usable backup — nothing is changed then.
    /// </summary>
    public static RestoreResult Restore(AppPaths paths, string zipFile)
    {
        using var zip = OpenZip(zipFile);
        var databaseEntry = zip.GetEntry(DatabaseEntry)
            ?? throw new InvalidDataException($"{zipFile} is not an Expensy backup (no {DatabaseEntry} inside).");
        var photoEntries = zip.Entries.Where(IsPhoto).ToList();

        // Check the database before touching anything.
        var restored = paths.DatabaseFile + ".restoring";
        databaseEntry.ExtractToFile(restored, overwrite: true);
        int users, expenses;
        try { (users, expenses) = Check(restored); }
        catch { File.Delete(restored); throw; }

        // Move the current data aside. The -wal / -shm files belong to the old database and must go with it:
        // left next to the restored one, SQLite would try to apply them to it.
        var previous = Path.Combine(paths.DataDir, $"before-restore-{DateTime.Now:yyyy-MM-dd-HHmmss}");
        Directory.CreateDirectory(previous);
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var file = paths.DatabaseFile + suffix;
            if (File.Exists(file)) File.Move(file, Path.Combine(previous, Path.GetFileName(file)));
        }
        Directory.Move(paths.PhotosDir, Path.Combine(previous, "photos"));

        File.Move(restored, paths.DatabaseFile);
        Directory.CreateDirectory(paths.PhotosDir);
        foreach (var entry in photoEntries)
            entry.ExtractToFile(Path.Combine(paths.PhotosDir, entry.Name));

        return new RestoreResult(users, expenses, photoEntries.Count, previous);
    }

    private static ZipArchive OpenZip(string zipFile)
    {
        try { return ZipFile.OpenRead(zipFile); }
        catch (InvalidDataException ex) { throw new InvalidDataException($"{zipFile} is not a ZIP file ({ex.Message})", ex); }
    }

    /// <summary>Only plain files directly in photos/ — never a path that could escape the photos folder.</summary>
    private static bool IsPhoto(ZipArchiveEntry entry) =>
        entry.FullName.StartsWith(PhotosFolder, StringComparison.Ordinal)
        && entry.FullName == PhotosFolder + entry.Name
        && entry.Name is not ("" or "." or "..")
        && entry.Name == Path.GetFileName(entry.Name);

    /// <summary>Opens the database from a backup and checks it's intact and really Expensy's.</summary>
    private static (int Users, int Expenses) Check(string databaseFile)
    {
        // No pooling, so the file is closed (and can be moved) as soon as this connection is.
        var connectionString = new SqliteConnectionStringBuilder
            { DataSource = databaseFile, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        try
        {
            using var c = new SqliteConnection(connectionString);
            c.Open();
            var integrity = c.ExecuteScalar<string>("PRAGMA integrity_check");
            if (integrity != "ok") throw new InvalidDataException($"The database in the backup is damaged: {integrity}");
            return (c.ExecuteScalar<int>("SELECT COUNT(*) FROM users"), c.ExecuteScalar<int>("SELECT COUNT(*) FROM expenses"));
        }
        catch (SqliteException ex)
        {
            throw new InvalidDataException($"The database in the backup can't be read: {ex.Message}", ex);
        }
    }
}
