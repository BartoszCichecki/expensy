using System.Data;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Expensy.Data;

namespace Expensy.Services;

/// <summary>
/// User sessions. Logging in creates a long-lived cookie (one year) so the home-screen app stays signed in.
/// Only a SHA-256 hash of the session token is stored in the database.
/// The middleware in Program.cs resolves the user once per request; endpoints read it with ctx.CurrentUser().
///
/// "View as": the admin can switch their own session to show another user's data. Every endpoint then simply
/// gets that user from ctx.CurrentUser(), while the API guard (Web/Security.cs) lets no change through.
/// </summary>
public sealed class Auth(Database db, ILogger<Auth> logger)
{
    public const string CookieName = "expensy_session";
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(365);
    private const string UserItemKey = "expensy.user";
    private const string RealUserItemKey = "expensy.realUser";

    /// <summary>True until the first (admin) account has been created on the setup screen.</summary>
    public bool SetupRequired()
    {
        using var c = db.Open();
        return c.ExecuteScalar<long>("SELECT COUNT(*) FROM users") == 0;
    }

    /// <summary>Returns the user if the username/password match an active account.</summary>
    public User? CheckCredentials(string username, string password)
    {
        using var c = db.Open();
        var user = c.QuerySingleOrDefault<User>("SELECT * FROM users WHERE username = @username AND active = 1", new { username });
        // Always run the (slow) hash check so response time doesn't reveal whether the username exists.
        var ok = Passwords.Verify(password, user?.PasswordHash ?? Passwords.Dummy);
        return ok ? user : null;
    }

    /// <summary>
    /// Looks up the user for the request's session cookie (null if not logged in) and caches it on the context.
    /// While viewing someone's list, that's the viewed user; the viewer is then <see cref="RealUser"/>.
    /// </summary>
    public User? Resolve(HttpContext ctx)
    {
        if (ctx.Request.Cookies[CookieName] is not { Length: > 0 } token) return null;

        using var c = db.Open();
        var session = c.QuerySingleOrDefault<(long UserId, long? ViewingUserId)>(
            """
            SELECT s.user_id, s.viewing_user_id FROM sessions s JOIN users u ON u.id = s.user_id
            WHERE s.token = @hash AND s.expires_at > @now AND u.active = 1
            """, new { hash = Hash(token), now = Time.Now() });
        if (session.UserId == 0) return null;
        var user = GetUser(c, session.UserId)!;

        // Checked on every request, so taking a share back ends the viewing right away.
        if (session.ViewingUserId is { } viewedId && GetUser(c, viewedId) is { } viewed && CanView(c, user, viewed))
        {
            ctx.Items[RealUserItemKey] = user;
            user = viewed;
        }
        ctx.Items[UserItemKey] = user;
        return user;
    }

    public static User? Current(HttpContext ctx) => ctx.Items[UserItemKey] as User;

    /// <summary>The viewer behind a "view as" session; null when the session is just the logged-in user's own.</summary>
    public static User? RealUser(HttpContext ctx) => ctx.Items[RealUserItemKey] as User;

    public static bool CanView(IDbConnection c, User viewer, User owner) =>
        viewer.Id != owner.Id && owner.Active &&
        ((viewer.IsAdmin && !owner.IsAdmin) || c.ExecuteScalar<bool>(
            "SELECT EXISTS (SELECT 1 FROM list_shares WHERE owner_id = @ownerId AND viewer_id = @viewerId)",
            new { ownerId = owner.Id, viewerId = viewer.Id }));

    /// <summary>Switches the viewer's current session to show <paramref name="user"/>'s data (read-only).</summary>
    public void StartViewing(HttpContext ctx, User viewer, User user)
    {
        SetViewing(ctx, user.Id);
        logger.LogInformation("{Viewer} is viewing the app as {User}", viewer.Username, user.Username);
    }

    public void StopViewing(HttpContext ctx, User viewer)
    {
        SetViewing(ctx, null);
        logger.LogInformation("{Viewer} stopped viewing as another user", viewer.Username);
    }

    private void SetViewing(HttpContext ctx, long? userId)
    {
        if (ctx.Request.Cookies[CookieName] is not { Length: > 0 } token) return;
        using var c = db.Open();
        c.Execute("UPDATE sessions SET viewing_user_id = @userId WHERE token = @hash", new { userId, hash = Hash(token) });
    }

    private static User? GetUser(IDbConnection c, long id) =>
        c.QuerySingleOrDefault<User>("SELECT * FROM users WHERE id = @id", new { id });

    public void SignIn(HttpContext ctx, User user)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using (var c = db.Open())
        {
            c.Execute("DELETE FROM sessions WHERE expires_at < @now", new { now = Time.Now() });
            c.Execute("INSERT INTO sessions (token, user_id, expires_at) VALUES (@hash, @userId, @expires)",
                new { hash = Hash(token), userId = user.Id, expires = Time.Format(DateTime.UtcNow + SessionLifetime) });
        }

        ctx.Response.Cookies.Append(CookieName, token, new CookieOptions
        {
            HttpOnly = true,
            Secure = ctx.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            MaxAge = SessionLifetime,
        });
    }

    public void SignOut(HttpContext ctx)
    {
        if (ctx.Request.Cookies[CookieName] is { Length: > 0 } token)
        {
            using var c = db.Open();
            c.Execute("DELETE FROM sessions WHERE token = @hash", new { hash = Hash(token) });
        }
        ctx.Response.Cookies.Delete(CookieName);
    }

    /// <summary>Logs a user out everywhere (after deactivation or a password reset).</summary>
    public void EndAllSessions(long userId, HttpContext? keepCurrent = null)
    {
        using var c = db.Open();
        var keep = keepCurrent?.Request.Cookies[CookieName] is { Length: > 0 } token ? Hash(token) : "";
        c.Execute("DELETE FROM sessions WHERE user_id = @userId AND token <> @keep", new { userId, keep });
    }

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}

public static class HttpContextUserExtensions
{
    /// <summary>The logged-in user. Only call from endpoints behind the auth middleware (all of /api except session/login/setup).</summary>
    public static User CurrentUser(this HttpContext ctx) =>
        Auth.Current(ctx) ?? throw new InvalidOperationException("No user on this request.");
}
