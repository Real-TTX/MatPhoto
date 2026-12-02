using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using MatPhoto.Data;
using MatPhoto.Localization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace MatPhoto.Services.Apps;

/// <summary>What a device gets when it starts its sign-in (RFC 8628 in short).</summary>
public sealed record DeviceStart(string DeviceCode, string UserCode, string VerificationUrl, int Interval, int ExpiresIn);

/// <summary>A sign-in of a device as the confirm page shows it.</summary>
public sealed record DeviceRequest(long Id, string UserCode, string Client, string DeviceName, DateTime ExpiresDate);

/// <summary>An app a person connected (the page "Connected apps").</summary>
public sealed record ConnectedApp(long Id, string Client, string DeviceName, DateTime CreateDate, DateTime? LastUsedDate, string? LastIpAddress);

/// <summary>What polling a device code gives: still waiting, the token (once), or no (denied, expired, unknown, fetched already).</summary>
public sealed record DevicePoll(bool Waiting, string? Token, string? AccountName);

/// <summary>
/// The sign-in of apps (ThixPhoto) without a password in the app: the device asks for a code, the person opens MatPhoto in the browser (signed in as always, also
/// through MatIdentity), sees the code and the name of the device and allows it; the device, polling with its secret device code, then gets a token once. Only the
/// hashes of the device code and of the token are kept. A token works only for the API for apps (<c>/api/apps/v1</c>), never for the pages, with the rights of the
/// person; it is disconnected under "Connected apps" (or when the person is switched off).
/// </summary>
public static class AppAccess
{
    public const int Interval = 5;
    public const int ExpiresInSeconds = 600;
    public const string TokenPrefix = "mpa_";

    // no 0/O, 1/I/L: what a person reads off a screen and types
    private const string Letters = "ABCDEFGHJKMNPQRSTUVWXYZ";

    private static int _generation;

    /// <summary>Forget what was cached about tokens (after one was disconnected).</summary>
    public static void Invalidate() => Interlocked.Increment(ref _generation);

    internal static int Generation => _generation;

    public static string Hash(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <summary>A code like <c>WXYZ-1234</c> (the case and the dash do not matter when it is typed).</summary>
    public static string NormalizeUserCode(string? code)
    {
        var clean = new string((code ?? string.Empty).Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        return clean.Length == 8 ? $"{clean[..4]}-{clean[4..]}" : clean;
    }

    /// <summary>Starts the sign-in of a device; <paramref name="baseUrl"/> is the address of MatPhoto the person opens.</summary>
    public static async Task<DeviceStart> StartAsync(AppDbContext db, string? client, string? deviceName, string baseUrl, CancellationToken ct = default)
    {
        var deviceCode = Base64Url(RandomNumberGenerator.GetBytes(32));
        string userCode;
        do
        {
            var letters = new string(Enumerable.Range(0, 4).Select(_ => Letters[RandomNumberGenerator.GetInt32(Letters.Length)]).ToArray());
            userCode = $"{letters}-{RandomNumberGenerator.GetInt32(10000):D4}";
        }
        while (await db.DeviceLinks.AnyAsync(d => d.UserCode == userCode && d.ExpiresDate > DateTime.UtcNow, ct));

        db.DeviceLinks.Add(new DeviceLink
        {
            DeviceCodeHash = Hash(deviceCode),
            UserCode = userCode,
            Client = Cut(client, 40) is { Length: > 0 } c ? c : "app",
            DeviceName = Cut(deviceName, 120) is { Length: > 0 } d ? d : Text.T("Apps.UnknownDevice"),
            ExpiresDate = DateTime.UtcNow.AddSeconds(ExpiresInSeconds),
        });
        await db.SaveChangesAsync(ct);
        var url = $"{baseUrl.TrimEnd('/')}/Account/Apps/Link?code={Uri.EscapeDataString(userCode)}";
        return new DeviceStart(deviceCode, userCode, url, Interval, ExpiresInSeconds);
    }

    /// <summary>The device asks whether the person allowed it. Allowed: a token is made and given this once.</summary>
    public static async Task<DevicePoll> PollAsync(AppDbContext db, string? deviceCode, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(deviceCode) || deviceCode.Length > 200)
        {
            return new DevicePoll(false, null, null);
        }

        var hash = Hash(deviceCode);
        var link = await db.DeviceLinks.FirstOrDefaultAsync(d => d.DeviceCodeHash == hash, ct);
        if (link is null || link.ExpiresDate < DateTime.UtcNow || link.State is DeviceLinkState.Denied or DeviceLinkState.Done)
        {
            return new DevicePoll(false, null, null);
        }

        if (link.State == DeviceLinkState.Pending)
        {
            return new DevicePoll(true, null, null);
        }

        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == link.UserId && u.IsActive, ct);
        if (user is null)
        {
            return new DevicePoll(false, null, null);
        }

        var token = TokenPrefix + Base64Url(RandomNumberGenerator.GetBytes(32));
        var app = db.AppTokens.Add(new AppToken { UserId = user.Id, Client = link.Client, DeviceName = link.DeviceName, TokenHash = Hash(token), CreateUserId = user.Id }).Entity;
        link.State = DeviceLinkState.Done;
        await db.SaveChangesAsync(ct);
        link.AppTokenId = app.Id;
        await db.SaveChangesAsync(ct);
        return new DevicePoll(false, token, user.Email);
    }

    /// <summary>A sign-in that waits for the person (by the code they see); null when there is none or it expired.</summary>
    public static async Task<DeviceRequest?> FindAsync(AppDbContext db, string? userCode, CancellationToken ct = default)
    {
        var code = NormalizeUserCode(userCode);
        if (code.Length != 9)
        {
            return null;
        }

        var now = DateTime.UtcNow;
        return await db.DeviceLinks.AsNoTracking().Where(d => d.UserCode == code && d.State == DeviceLinkState.Pending && d.ExpiresDate > now)
            .Select(d => new DeviceRequest(d.Id, d.UserCode, d.Client, d.DeviceName, d.ExpiresDate)).FirstOrDefaultAsync(ct);
    }

    /// <summary>The person allows (or denies) a device. False when the code waits for nobody any more.</summary>
    public static async Task<bool> ConfirmAsync(AppDbContext db, long userId, string? userCode, bool allow, CancellationToken ct = default)
    {
        var request = await FindAsync(db, userCode, ct);
        if (request is null)
        {
            return false;
        }

        var link = await db.DeviceLinks.FirstAsync(d => d.Id == request.Id, ct);
        link.State = allow ? DeviceLinkState.Approved : DeviceLinkState.Denied;
        link.UserId = userId;
        if (allow)
        {
            Library.ActivityLog.Add(db, userId, "app", link.DeviceName, "connected: " + link.Client);
        }

        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>The apps a person connected (newest first).</summary>
    public static async Task<IReadOnlyList<ConnectedApp>> ListAsync(AppDbContext db, long userId, CancellationToken ct = default)
        => await db.AppTokens.AsNoTracking().Where(t => t.UserId == userId && !t.IsRevoked).OrderByDescending(t => t.CreateDate)
            .Select(t => new ConnectedApp(t.Id, t.Client, t.DeviceName, t.CreateDate, t.LastUsedDate, t.LastIpAddress)).ToListAsync(ct);

    /// <summary>Disconnects an app of the person: its token stops working at once. Answers its name, null when it is not theirs.</summary>
    public static async Task<string?> RevokeAsync(AppDbContext db, long userId, long id, CancellationToken ct = default)
    {
        var token = await db.AppTokens.FirstOrDefaultAsync(t => t.Id == id && t.UserId == userId && !t.IsRevoked, ct);
        if (token is null)
        {
            return null;
        }

        token.IsRevoked = true;
        Library.ActivityLog.Add(db, userId, "app", token.DeviceName, "disconnected");
        await db.SaveChangesAsync(ct);
        Invalidate();
        return token.DeviceName;
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string? Cut(string? text, int max)
    {
        var value = new string((text ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        return value.Length > max ? value[..max] : value;
    }
}

/// <summary>
/// The authentication of the API for apps: <c>Authorization: Bearer mpa_â€¦</c>. The token is looked up by its hash (cached for a few seconds; a disconnect forgets
/// the cache), the person must be active. It sets the person of the request like a session of the browser does, so the business layer sees the same person.
/// A missing or wrong token answers 401 with a message, never the sign-in page.
/// </summary>
public sealed class AppTokenHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, AppDbContext db, IMemoryCache cache)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "MatPhotoApp";

    private static readonly TimeSpan TouchEvery = TimeSpan.FromMinutes(5);

    private sealed record Cached(long TokenId, UserSnapshot User, DateTime? LastUsed);

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        var token = header["Bearer ".Length..].Trim();
        if (!token.StartsWith(AppAccess.TokenPrefix, StringComparison.Ordinal) || token.Length > 200)
        {
            return AuthenticateResult.Fail("Not a token of MatPhoto.");
        }

        var hash = AppAccess.Hash(token);
        var key = $"apptoken:{AppAccess.Generation}:{hash}";
        if (!cache.TryGetValue(key, out Cached? found))
        {
            var row = await db.AppTokens.AsNoTracking().Where(t => t.TokenHash == hash && !t.IsRevoked)
                .Select(t => new { t.Id, t.LastUsedDate, t.User }).FirstOrDefaultAsync(Context.RequestAborted);
            found = row?.User is { IsActive: true } user ? new Cached(row.Id, SessionService.Snapshot(user), row.LastUsedDate) : null;
            cache.Set(key, found, TimeSpan.FromSeconds(20));
        }

        if (found is null)
        {
            return AuthenticateResult.Fail("The token is not valid (any more).");
        }

        var now = DateTime.UtcNow;
        if (found.LastUsed is null || now - found.LastUsed > TouchEvery)
        {
            var ip = Context.Connection.RemoteIpAddress?.ToString();
            await db.AppTokens.Where(t => t.Id == found.TokenId).ExecuteUpdateAsync(s => s.SetProperty(t => t.LastUsedDate, now).SetProperty(t => t.LastIpAddress, ip));
            cache.Set(key, found with { LastUsed = now }, TimeSpan.FromSeconds(20));
        }

        Context.Items[CurrentUser.ItemKey] = found.User;
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, found.User.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new(ClaimTypes.Name, found.User.Email),
            new(ClaimTypes.Role, found.User.Role.ToString()),
            new("app", found.TokenId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        };
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName)), SchemeName));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        await WriteAsync(Text.T("Api.Error.SignIn"));
    }

    protected override async Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        await WriteAsync(Text.T("Api.Error.Forbidden"));
    }

    private Task WriteAsync(string message)
    {
        Response.ContentType = "application/json; charset=utf-8";
        return Response.WriteAsync(JsonSerializer.Serialize(new { message }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }
}
