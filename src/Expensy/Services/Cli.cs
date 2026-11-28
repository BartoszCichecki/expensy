using System.Security.Cryptography;
using Dapper;
using Expensy.Data;
using Microsoft.Data.Sqlite;

namespace Expensy.Services;

/// <summary>
/// Commands run from the server's shell, e.g. when the admin forgot their password:
///
///   docker exec expensy dotnet Expensy.dll list-users
///   docker exec expensy dotnet Expensy.dll reset-password admin
///
/// and to restore a backup, with the app stopped (a one-off container on the same volume):
///
///   docker compose stop expensy
///   docker compose run --rm expensy restore /data/backups/expensy-2026-11-28.zip
///   docker compose start expensy
///
/// They work directly on the data (no login needed — having shell access to the server is the authorization).
/// </summary>
public static class Cli
{
    private static readonly string[] Commands = ["reset-password", "list-users", "restore", "help"];

    public static bool IsCommand(string arg) => Commands.Contains(arg);

    public static int Run(string[] args, AppPaths paths)
    {
        // Before anything opens the current database: restoring replaces it.
        if (args is ["restore", var backupFile]) return RestoreBackup(paths, backupFile);

        var db = new Database(paths);
        db.Migrate();
        switch (args)
        {
            case ["list-users"]:
                return ListUsers(db);
            case ["reset-password", var username]:
                return ResetPassword(db, username);
            default:
                Console.WriteLine(
                    """
                    Expensy commands:
                      list-users                  show all accounts
                      reset-password <username>   set a new random password, re-activate the account
                                                  and log it out everywhere
                      restore <backup.zip>        replace all data (database and photos) with a daily backup;
                                                  stop the app first. The current data is kept in
                                                  before-restore-<date-time> in the data directory.
                    """);
                return args is ["help"] ? 0 : 1;
        }
    }

    private static int RestoreBackup(AppPaths paths, string backupFile)
    {
        if (!File.Exists(backupFile))
        {
            Console.Error.WriteLine($"No such file: {backupFile}");
            return 1;
        }
        try
        {
            var result = Backup.Restore(paths, backupFile);
            SqliteConnection.ClearAllPools(); // nothing may keep pointing at the old database file
            new Database(paths).Migrate(); // a backup from an older version gets upgraded right away
            Console.WriteLine(
                $"""
                Restored {backupFile}: {result.Users} users, {result.Expenses} expenses, {result.Photos} photos.
                The previous data is in {result.PreviousDataDir} — delete it once you've checked everything.
                Start the app again.
                """);
            return 0;
        }
        catch (InvalidDataException ex)
        {
            Console.Error.WriteLine($"Nothing was changed. {ex.Message}");
            return 1;
        }
    }

    private static int ListUsers(Database db)
    {
        using var c = db.Open();
        foreach (var u in c.Query<User>("SELECT * FROM users ORDER BY is_admin DESC, username"))
            Console.WriteLine($"{u.Username,-32} {(u.IsAdmin ? "admin" : "user"),-6} {(u.Active ? "active" : "deactivated")}");
        return 0;
    }

    private static int ResetPassword(Database db, string username)
    {
        // 16 characters from an unambiguous alphabet (no 0/O, 1/l/I).
        const string alphabet = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var password = RandomNumberGenerator.GetString(alphabet, 16);

        using var c = db.Open();
        var id = c.ExecuteScalar<long?>("SELECT id FROM users WHERE username = @username", new { username });
        if (id is null)
        {
            Console.Error.WriteLine($"No user named '{username}'. Run 'list-users' to see accounts.");
            return 1;
        }

        c.Execute("UPDATE users SET password_hash = @hash, active = 1 WHERE id = @id", new { hash = Passwords.Hash(password), id });
        c.Execute("DELETE FROM sessions WHERE user_id = @id", new { id });
        Console.WriteLine($"New password for '{username}': {password}");
        Console.WriteLine("Log in with it and change it in Settings → Account.");
        return 0;
    }
}
