using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ImageMagick;
using MatPhoto.Data;
using MatPhoto.Services.Apps;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MatPhoto.Tests;

/// <summary>
/// The API for apps against its contract (ThixPhoto's docs/MATPHOTO-API.md): MatPhoto in memory with a real PostgreSQL and a folder of photos; every answer is read
/// with the shapes and the JSON options of ThixPhoto's client (<c>MatPhotoClient.cs</c>, copied below), so a change that would break ThixPhoto breaks a test.
/// </summary>
public sealed partial class AppApiTests : IAsyncLifetime
{
    // ---- the client's side of the contract (ThixPhoto.Core/Sources/MatPhotoClient.cs, Models/Develop.cs, Models/Query.cs) ------------------------------------

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    private sealed record DeviceStart(string DeviceCode, string UserCode, string VerificationUrl, int Interval, int ExpiresIn);

    private sealed record DeviceToken(string Token, string AccountName);

    private sealed record LibraryDto(string Id, string Name, int PhotoCount, bool CanWrite, string AlbumDateFormat, int RejectedTrashDays = 0, bool CanDevelop = false);

    private sealed record MarksDto(int Rating, string Flag, string Label, IReadOnlyList<string> Keywords, string Title, string Caption, string Creator, string Copyright,
        IReadOnlyList<FaceDto>? Faces = null, string? RejectedAt = null);

    private sealed record FaceDto(double X, double Y, double Width, double Height, string Name, IReadOnlyList<string> NotNames);

    private sealed record Develop
    {
        public double Exposure { get; init; }

        public double Contrast { get; init; }

        public double Vibrance { get; init; }

        public double Clarity { get; init; }

        public bool Grayscale { get; init; }

        public double Enhance { get; init; }

        public double Texture { get; init; }

        public double Sky { get; init; }

        public double GoldenHour { get; init; }

        public double Foliage { get; init; }

        public double Glow { get; init; }

        public double ShadowHue { get; init; }

        public double ShadowSaturation { get; init; }

        public double HighlightHue { get; init; }

        public double HighlightSaturation { get; init; }

        public double ToningBalance { get; init; }

        public double Grain { get; init; }

        public double NoiseReduction { get; init; }

        public double ColorNoiseReduction { get; init; }

        public int Rotation { get; init; }

        public bool FlipHorizontal { get; init; }

        public double Angle { get; init; }

        public double CropLeft { get; init; }

        public double CropTop { get; init; }

        public double CropRight { get; init; } = 1;

        public double CropBottom { get; init; } = 1;
    }

    private sealed record MediaDto
    {
        public string Id { get; init; } = "";

        public string AlbumPath { get; init; } = "";

        public string FileName { get; init; } = "";

        public string Kind { get; init; } = "photo";

        public bool IsRaw { get; init; }

        public long Size { get; init; }

        public DateTimeOffset Modified { get; init; }

        public DateTime TakenDate { get; init; }

        public int Width { get; init; }

        public int Height { get; init; }

        public string? CameraMake { get; init; }

        public string? CameraModel { get; init; }

        public MarksDto? Marks { get; init; }

        public Develop? Develop { get; init; }

        public string Version { get; init; } = "";

        public string PictureVersion { get; init; } = "";

        /// <summary>False: MatPhoto could not read the development as its sidecar has it (an older MatPhoto sends none: read).</summary>
        public bool DevelopRead { get; init; } = true;

        /// <summary>SHA-256 of the file as MatPhoto's indexer makes it (64 lowercase hex; empty when unknown, an older MatPhoto sends none).</summary>
        public string ContentHash { get; init; } = "";

        /// <summary>The heart of the account (MatPhotoMobile's ios/Shared/PhotoAPI.swift: <c>favorite: Bool?</c>; ThixPhoto reads none, an older MatPhoto sends none).</summary>
        public bool? Favorite { get; init; }
    }

    // ---- the shapes of MatPhoto for iOS (MatPhotoMobile ios/Shared/PhotoAPI.swift): people, the import, Explore ---------------------------------------------

    private sealed record PersonDto(string Id, string? Name, int PhotoCount, string? CoverFaceId, bool Hidden);

    private sealed record MediaRefDto(string Library, string Id);

    private sealed record PhotoFaceDto(string FaceId, string? PersonId, string? Name, double X, double Y, double Width, double Height);

    private sealed record ImportSourceDto(string Id, string Name, bool CanMove);

    private sealed record ImportTargetDto(string Id, string Name);

    private sealed record ImportSourcesDto(IReadOnlyList<ImportSourceDto> Sources, IReadOnlyList<ImportTargetDto> Targets);

    private sealed record FolderDto(string Name, string Path);

    private sealed record ImportTokenDto(string Token, bool Reopened = false);

    private sealed record ImportFromDto(string? Storage, string? Name, string? Path, bool Move);

    private sealed record ImportIntoDto(string? Library, string Folder);

    private sealed record AlbumRefDto(string Id, string Library, string Path);

    private sealed record ImportItemDto(string Id, string FileName, string Kind, DateTime? TakenDate, string? City, bool Duplicate, string State, string? Error, string? Fate = null,
        ImportRuleDto? Rule = null, bool HasThumb = false);

    private sealed record ImportRuleDto(string Reason, string Then, bool Dismissed);

    private sealed record InboxRulesDto(int Version, IReadOnlyList<InboxRuleDto> Rules, bool Custom, bool CanChange, ImageModelDto? ImageModel = null);

    private sealed record ImageModelDto(bool Enabled, bool Available, int Done, int Total);

    private sealed record InboxRuleDto(string Name, bool Enabled, InboxWhenDto When, string Then);

    private sealed record InboxWhenDto(IReadOnlyList<string> Kinds, IReadOnlyList<string> Sources, IReadOnlyList<string> Cameras, IReadOnlyList<string> Aspects, string? From, string? To,
        IReadOnlyList<string>? Contents = null, string? Similar = null);

    private sealed record ImportGroupDto(string Id, int Position, string Name, DateTime? StartDate, DateTime? EndDate, string? Place, string Reason, string ReasonText, bool Include,
        AlbumRefDto? ExistingAlbum, int ItemCount, IReadOnlyList<ImportItemDto> Items, string Fate = "import");

    private sealed record AlbumChoiceDto(string Id, string Library, string Path, string Name, DateTime? StartDate);

    private sealed record ImportDto(string Token, string State, ImportFromDto Source, int Total, int Done, int Imported, int Skipped, int Failed, string? Message, ImportIntoDto Target,
        IReadOnlyList<ImportGroupDto> Groups, IReadOnlyList<AlbumChoiceDto> AlbumChoices, IReadOnlyList<ImportItemDto>? Duplicates = null, IReadOnlyList<string>? Cleanup = null,
        int Rejected = 0, int Discarded = 0, bool Inbox = false, bool CanSkip = true, int Waiting = 0, IReadOnlyList<ImportItemDto>? Unreadable = null);

    private sealed record ImportRowDto(string Token, string Source, string State, int Total, int Imported, int Skipped, int Failed, DateTimeOffset CreateDate, DateTimeOffset? FinishedDate,
        bool Automatic = false, string? Path = null, string? Library = null);

    // ---- the shapes of the backup of MatPhoto for iOS (docs/DEVICE-BACKUP.md) ----------------------------------------------------------------------------

    private sealed record BackupCountsDto(int BackedUp, int Waiting, int Imported);

    private sealed record DeviceDto(string Id, string Name, string App, string? Library, string? Folder, BackupCountsDto Counts, DateTimeOffset? LastBackup, bool AutoSort,
        JsonElement? Selection, bool Current);

    private sealed record KnownDto(string Asset, string Resource, string State, string? MediaId, string? Library);

    private sealed record BackupItemDto(string Id, string Asset, string Resource, string FileName, string State, string? Path, string? Library, string? MediaId, long Size,
        string Hash, DateTimeOffset? TakenDate);

    private sealed record BackupPageDto(IReadOnlyList<BackupItemDto> Items, string? Next, int Total);

    private sealed record WaitingFolderDto(string Library, string LibraryName, string Path, string Name, string Kind, string? Device, string? DeviceName, int Count, long Bytes,
        bool Owned, string? Review = null, int Held = 0);

    private sealed record ExploreCardDto(string Scope, string Title, string? Subtitle, int Count, string Icon, MediaRefDto? Cover);

    private sealed record ExploreDto(IReadOnlyList<ExploreCardDto> Places, IReadOnlyList<ExploreCardDto> Countries, IReadOnlyList<ExploreCardDto> Types,
        IReadOnlyList<ExploreCardDto> Cameras, IReadOnlyList<ExploreCardDto> Years, IReadOnlyList<PersonDto> People);

    private sealed record MediaPage(IReadOnlyList<MediaDto> Items, string? Next, long Revision);

    private sealed record Changes(IReadOnlyList<MediaDto> Items, IReadOnlyList<string> Deleted, IReadOnlyList<string> Albums, long Revision, bool CollectionsChanged,
        bool AlbumsChanged);

    private sealed record AlbumDto(string Path, int PhotoCount);

    private sealed record TrashDto(string Id, string OriginalPath, string FileName, long Size, DateTimeOffset DeletedDate, string Kind);

    private enum Flag
    {
        None = 0,
        Pick = 1,
        Reject = 2,
    }

    private enum Label
    {
        None = 0,
        Red = 1,
        Yellow = 2,
        Green = 3,
        Blue = 4,
        Purple = 5,
    }

    private sealed record Filter
    {
        public string Search { get; init; } = "";

        public int MinRating { get; init; }

        public Flag? Flag { get; init; }

        public Label? Label { get; init; }

        public string Keyword { get; init; } = "";

        public string Camera { get; init; } = "";

        public DateOnly? TakenFrom { get; init; }

        public DateOnly? TakenTo { get; init; }
    }

    private sealed record CollectionDto(string Id, string Name, string Description, IReadOnlyList<string> MediaIds, Filter? SmartFilter, DateTimeOffset UpdateDate);

    private sealed record Error(string Message, string? Field);

    // ---- the server ------------------------------------------------------------------------------------------------------------------------

    private const string Summer = "2024/2024.07.14 Sommer am See";
    private const string Harz = "2025/2025.05.03 Wanderung im Harz";

    private TestDatabase? _database;
    private WebApplicationFactory<Program>? _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "matphoto-tests", "api-" + Guid.NewGuid().ToString("N")[..12]);
    private Storage _storage = null!;
    private User _anna = null!;
    private User _ben = null!;
    private User _carl = null!;

    private string Photos => Path.Combine(_root, "photos");

    private string Library => _storage.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public async Task InitializeAsync()
    {
        if (TestDatabase.Admin is null)
        {
            return;
        }

        _database = await TestDatabase.CreateAsync();
        Picture(Path.Combine(Photos, Summer, "IMG_2041.JPG"), "#ff8040-#2040a0", new DateTime(2024, 7, 14, 10, 12, 5));
        Picture(Path.Combine(Photos, Summer, "IMG_2047.JPG"), "#20a040-#a02080", new DateTime(2024, 7, 14, 12, 40, 31));
        Picture(Path.Combine(Photos, Harz, "P1050101.JPG"), "#4060ff-#ffe020", new DateTime(2025, 5, 3, 9, 1, 0));

        var db = _database.Db;
        _anna = await _database.AddUserAsync("Anna");
        _ben = await _database.AddUserAsync("Ben");
        _carl = await _database.AddUserAsync("Carl");
        _storage = new Storage { Name = "Familie", Kind = StorageKind.Local, RootPath = Photos, ForEveryone = false, IsLibrary = true };
        db.Storages.Add(_storage);
        await db.SaveChangesAsync();
        db.StorageAccess.Add(new StorageAccessEntry { StorageId = _storage.Id, UserId = _anna.Id, Role = AccessRole.Editor });
        db.StorageAccess.Add(new StorageAccessEntry { StorageId = _storage.Id, UserId = _ben.Id, Role = AccessRole.Viewer });
        await db.SaveChangesAsync();

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            web.UseEnvironment("Development");
            web.UseSetting("ConnectionStrings:Default", db.Database.GetConnectionString());
            web.UseSetting("DataDirectory", Path.Combine(_root, "data"));
            web.UseSetting("Logging:LogLevel:Default", "Warning");
            web.UseSetting("MAT_PUBLIC_URL", "https://photos.example.com/");

            // nothing runs on its own (the scanner after 15 s, the check of the storages after 5 s): the tests scan and report reachability when they mean to
            web.ConfigureTestServices(services =>
            {
                services.RemoveAll<Microsoft.Extensions.Hosting.IHostedService>();
                services.AddHttpClient(ImageEditService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _pixel);
            });
        });
        await ScanAsync();
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        if (_database is not null)
        {
            await _database.DisposeAsync();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static void Picture(string file, string colours, DateTime taken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var image = new MagickImage($"plasma:{colours}", 640, 480);
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.DateTimeOriginal, taken.ToString("yyyy:MM:dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
        exif.SetValue(ExifTag.Make, "Canon");
        exif.SetValue(ExifTag.Model, "Canon EOS R6");
        image.SetProfile(exif);
        // (under a plain path first: ImageMagick takes a colon in a path for the end of the name of a format)
        var plain = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("n") + Path.GetExtension(file));
        image.Write(plain);
        File.Move(plain, file, overwrite: true);
    }

    private async Task ScanAsync()
    {
        var progress = await _factory!.Services.GetRequiredService<LibraryScanner>().ScanAsync(_storage.Id, CancellationToken.None);
        Assert.Equal("done", progress.Phase);
    }

    private async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> work)
    {
        using var scope = _factory!.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private HttpClient Client(string? token = null)
    {
        var client = _factory!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("http://localhost/api/apps/v1/") });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    /// <summary>The sign-in of ThixPhoto: start, the person allows the code in the browser, poll.</summary>
    private async Task<string> SignInAsync(User user)
    {
        using var api = Client();
        var start = await ReadAsync<DeviceStart>(await api.PostAsJsonAsync("device/start", new { client = "thixphoto", deviceName = "ThixPhoto auf ANNA-PC" }, Json));
        Assert.True(await WithDbAsync(db => AppAccess.ConfirmAsync(db, user.Id, start.UserCode, true)));
        var token = await ReadAsync<DeviceToken>(await api.PostAsJsonAsync("device/poll", new { deviceCode = start.DeviceCode }, Json));
        return token.Token;
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<T>(body, Json)!;
    }

    private static async Task<Error> ErrorAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"{(int)response.StatusCode} instead of {(int)expected}: {body}");
        var error = JsonSerializer.Deserialize<Error>(body, Json)!;
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
        return error;
    }

    private async Task<List<MediaDto>> AllMediaAsync(HttpClient api)
    {
        var page = await ReadAsync<MediaPage>(await api.GetAsync($"libraries/{Library}/media?limit=500"));
        return [.. page.Items];
    }

    private async Task<MediaDto> MediaAsync(HttpClient api, string fileName) => (await AllMediaAsync(api)).Single(m => m.FileName == fileName);

    private static string Marks(int rating, string flag = "none", string label = "none", string[]? keywords = null, string title = "") =>
        JsonSerializer.Serialize(new MarksDto(rating, flag, label, keywords ?? [], title, "", "", ""), Json);

    private static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    /// <summary>A storage whose sidecars MatPhoto may not read (another user's files, mode 600): everything else as the storage does it.</summary>
    private sealed class UnreadableSidecars(IStorageProvider inner) : IStorageProvider
    {
        public StorageKind Kind => inner.Kind;

        public bool HasPermissions => inner.HasPermissions;

        public Task CheckAsync(CancellationToken ct) => inner.CheckAsync(ct);

        public Task<IReadOnlyList<StorageEntry>> ListAsync(string path, CancellationToken ct) => inner.ListAsync(path, ct);

        public Task<StorageEntry?> GetAsync(string path, CancellationToken ct) => inner.GetAsync(path, ct);

        public Task<Stream> OpenReadAsync(string path, long offset, CancellationToken ct) =>
            XmpSidecar.IsSidecar(Path.GetFileName(path)) ? throw new StorageException(StorageError.AccessDenied) : inner.OpenReadAsync(path, offset, ct);

        public Task WriteAsync(string path, Stream content, long? length, bool overwrite, CancellationToken ct) => inner.WriteAsync(path, content, length, overwrite, ct);

        public Task CreateFolderAsync(string path, CancellationToken ct) => inner.CreateFolderAsync(path, ct);

        public Task MoveAsync(string from, string to, bool overwrite, CancellationToken ct) => inner.MoveAsync(from, to, overwrite, ct);

        public Task DeleteAsync(string path, CancellationToken ct) => inner.DeleteAsync(path, ct);

        public Task<StorageSpace?> SpaceAsync(CancellationToken ct) => inner.SpaceAsync(ct);
    }

    /// <summary>
    /// A storage whose sidecars are read through <paramref name="read"/>: it gets the path and the bytes of the file and answers the bytes – or throws (a lock, an
    /// error of the disk, the NAS gone), or does something meanwhile. Everything else as the storage does it.
    /// </summary>
    private sealed class SidecarReads(IStorageProvider inner, Func<string, byte[], Task<byte[]>> read) : IStorageProvider
    {
        public StorageKind Kind => inner.Kind;

        public bool HasPermissions => inner.HasPermissions;

        public Task CheckAsync(CancellationToken ct) => inner.CheckAsync(ct);

        public Task<IReadOnlyList<StorageEntry>> ListAsync(string path, CancellationToken ct) => inner.ListAsync(path, ct);

        public Task<StorageEntry?> GetAsync(string path, CancellationToken ct) => inner.GetAsync(path, ct);

        public async Task<Stream> OpenReadAsync(string path, long offset, CancellationToken ct)
        {
            if (!XmpSidecar.IsSidecar(Path.GetFileName(path)))
            {
                return await inner.OpenReadAsync(path, offset, ct);
            }

            using var bytes = new MemoryStream();
            await using (var stream = await inner.OpenReadAsync(path, offset, ct))
            {
                await stream.CopyToAsync(bytes, ct);
            }

            return new MemoryStream(await read(path, bytes.ToArray()));
        }

        public Task WriteAsync(string path, Stream content, long? length, bool overwrite, CancellationToken ct) => inner.WriteAsync(path, content, length, overwrite, ct);

        public Task CreateFolderAsync(string path, CancellationToken ct) => inner.CreateFolderAsync(path, ct);

        public Task MoveAsync(string from, string to, bool overwrite, CancellationToken ct) => inner.MoveAsync(from, to, overwrite, ct);

        public Task DeleteAsync(string path, CancellationToken ct) => inner.DeleteAsync(path, ct);

        public Task<StorageSpace?> SpaceAsync(CancellationToken ct) => inner.SpaceAsync(ct);
    }

    /// <summary>
    /// A storage where listing a folder or opening a file fails as <paramref name="fault"/> says (it gets the path and answers the error, or null: as the storage
    /// does it), and moving a file as <paramref name="move"/> says (it gets the path moved). Everything else as the storage does it.
    /// </summary>
    private sealed class Faulty(IStorageProvider inner, Func<string, Exception?> fault, Func<string, Exception?>? move = null, Action<string>? deleting = null) : IStorageProvider
    {
        public StorageKind Kind => inner.Kind;

        public bool HasPermissions => inner.HasPermissions;

        public Task CheckAsync(CancellationToken ct) => inner.CheckAsync(ct);

        public Task<IReadOnlyList<StorageEntry>> ListAsync(string path, CancellationToken ct) => fault(path) is { } error ? throw error : inner.ListAsync(path, ct);

        public Task<StorageEntry?> GetAsync(string path, CancellationToken ct) => inner.GetAsync(path, ct);

        public Task<Stream> OpenReadAsync(string path, long offset, CancellationToken ct) => fault(path) is { } error ? throw error : inner.OpenReadAsync(path, offset, ct);

        public Task WriteAsync(string path, Stream content, long? length, bool overwrite, CancellationToken ct) => inner.WriteAsync(path, content, length, overwrite, ct);

        public Task CreateFolderAsync(string path, CancellationToken ct) => inner.CreateFolderAsync(path, ct);

        public Task MoveAsync(string from, string to, bool overwrite, CancellationToken ct) => move?.Invoke(from) is { } error ? throw error : inner.MoveAsync(from, to, overwrite, ct);

        public Task DeleteAsync(string path, CancellationToken ct)
        {
            deleting?.Invoke(path);
            return inner.DeleteAsync(path, ct);
        }

        public Task<StorageSpace?> SpaceAsync(CancellationToken ct) => inner.SpaceAsync(ct);
    }

    /// <summary>Every provider of the app moves no file of these names until the result is disposed (a lock of the share: the trash or a move refused).</summary>
    private IDisposable Unmovable(params string[] names) => Wrap(inner => new Faulty(inner, _ => null,
        path => names.Any(n => path.EndsWith("/" + n, StringComparison.Ordinal)) ? new StorageException(StorageError.Locked) : null));

    /// <summary>Every provider of the app (scan, API) reads the sidecars through <paramref name="read"/> until the result is disposed.</summary>
    private IDisposable SidecarsRead(Func<string, byte[], Task<byte[]>> read) => Wrap(inner => new SidecarReads(inner, read));

    /// <summary>Every provider of the app (scan, API, the developed pictures) fails as <paramref name="fault"/> says until the result is disposed.</summary>
    private IDisposable Faults(Func<string, Exception?> fault) => Wrap(inner => new Faulty(inner, fault));

    private IDisposable Wrap(Func<IStorageProvider, IStorageProvider> wrap)
    {
        var connections = _factory!.Services.GetRequiredService<StorageConnections>();
        connections.WrapForTests = wrap;
        return new Unwrap(connections);
    }

    private sealed class Unwrap(StorageConnections connections) : IDisposable
    {
        public void Dispose() => connections.WrapForTests = null;
    }

    // ---- sign-in ---------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_device_gets_its_token_once_after_the_person_allows_its_code()
    {
        using var api = Client();
        var start = await ReadAsync<DeviceStart>(await api.PostAsJsonAsync("device/start", new { client = "thixphoto", deviceName = "ThixPhoto auf ANNA-PC" }, Json));
        Assert.Matches("^[A-Z]{4}-[0-9]{4}$", start.UserCode);
        Assert.Equal($"https://photos.example.com/Account/Apps/Link?code={start.UserCode}", start.VerificationUrl);
        Assert.Equal((5, 600), (start.Interval, start.ExpiresIn));

        // waiting: 428 (the client polls on)
        var waiting = await api.PostAsJsonAsync("device/poll", new { deviceCode = start.DeviceCode }, Json);
        Assert.Equal(HttpStatusCode.PreconditionRequired, waiting.StatusCode);

        // the confirm page knows the code, typed in any case
        var request = await WithDbAsync(db => AppAccess.FindAsync(db, start.UserCode.ToLowerInvariant().Replace("-", string.Empty, StringComparison.Ordinal)));
        Assert.Equal("ThixPhoto auf ANNA-PC", request!.DeviceName);
        Assert.True(await WithDbAsync(db => AppAccess.ConfirmAsync(db, _anna.Id, start.UserCode, true)));
        var token = await ReadAsync<DeviceToken>(await api.PostAsJsonAsync("device/poll", new { deviceCode = start.DeviceCode }, Json));
        Assert.StartsWith("mpa_", token.Token, StringComparison.Ordinal);
        Assert.Equal("anna@example.com", token.AccountName);

        // once: the device code is used up, an unknown one is no
        await ErrorAsync(await api.PostAsJsonAsync("device/poll", new { deviceCode = start.DeviceCode }, Json), HttpStatusCode.BadRequest);
        await ErrorAsync(await api.PostAsJsonAsync("device/poll", new { deviceCode = "nonsense" }, Json), HttpStatusCode.BadRequest);

        // a denied code gives no token
        var other = await ReadAsync<DeviceStart>(await api.PostAsJsonAsync("device/start", new { client = "thixphoto", deviceName = "Laptop" }, Json));
        Assert.True(await WithDbAsync(db => AppAccess.ConfirmAsync(db, _anna.Id, other.UserCode, false)));
        await ErrorAsync(await api.PostAsJsonAsync("device/poll", new { deviceCode = other.DeviceCode }, Json), HttpStatusCode.BadRequest);
        Assert.False(await WithDbAsync(db => AppAccess.ConfirmAsync(db, _anna.Id, other.UserCode, true)));

        // the person sees the app under "Connected apps"
        var apps = await WithDbAsync(db => AppAccess.ListAsync(db, _anna.Id));
        Assert.Equal("ThixPhoto auf ANNA-PC", Assert.Single(apps).DeviceName);
    }

    [DbFact]
    public async Task Without_a_valid_token_the_api_answers_401_and_the_token_opens_no_page()
    {
        using var anonymous = Client();
        var error = await ErrorAsync(await anonymous.GetAsync("libraries"), HttpStatusCode.Unauthorized);
        Assert.Contains("anmelden", error.Message, StringComparison.OrdinalIgnoreCase); // German for people
        using var wrong = Client("mpa_wrong");
        await ErrorAsync(await wrong.GetAsync("libraries"), HttpStatusCode.Unauthorized);

        var token = await SignInAsync(_anna);
        using var web = _factory!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        web.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        web.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        Assert.Equal(HttpStatusCode.Unauthorized, (await web.GetAsync("/live/timeline")).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await web.GetAsync("/Photos")).StatusCode);

        // disconnected under "Connected apps": the token stops at once
        using var api = Client(token);
        Assert.Equal(HttpStatusCode.OK, (await api.GetAsync("libraries")).StatusCode);
        var app = Assert.Single(await WithDbAsync(db => AppAccess.ListAsync(db, _anna.Id)));
        Assert.Equal("ThixPhoto auf ANNA-PC", await WithDbAsync(db => AppAccess.RevokeAsync(db, _anna.Id, app.Id)));
        await ErrorAsync(await api.GetAsync("libraries"), HttpStatusCode.Unauthorized);
    }

    // ---- reading -------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Libraries_photos_and_albums_have_the_shape_of_the_contract()
    {
        using var api = Client(await SignInAsync(_anna));
        var library = Assert.Single(await ReadAsync<List<LibraryDto>>(await api.GetAsync("libraries")));
        Assert.Equal((Library, "Familie", 3, true, "yyyy.MM.dd"), (library.Id, library.Name, library.PhotoCount, library.CanWrite, library.AlbumDateFormat));

        // pages in a stable order with a cursor
        var first = await ReadAsync<MediaPage>(await api.GetAsync($"libraries/{Library}/media?limit=2"));
        Assert.Equal(2, first.Items.Count);
        Assert.NotNull(first.Next);
        Assert.True(first.Revision > 0);
        var second = await ReadAsync<MediaPage>(await api.GetAsync($"libraries/{Library}/media?limit=2&cursor={Uri.EscapeDataString(first.Next!)}"));
        Assert.Null(second.Next);
        var all = first.Items.Concat(second.Items).ToList();
        Assert.Equal(3, all.Select(m => m.Id).Distinct().Count());
        Assert.Equal(all.OrderBy(m => long.Parse(m.Id, System.Globalization.CultureInfo.InvariantCulture)).Select(m => m.Id), all.Select(m => m.Id));

        var photo = all.Single(m => m.FileName == "IMG_2041.JPG");
        Assert.Equal(Summer, photo.AlbumPath);
        Assert.Equal(("photo", false), (photo.Kind, photo.IsRaw));
        Assert.Equal(new DateTime(2024, 7, 14, 10, 12, 5), photo.TakenDate);
        Assert.Equal((640, 480), (photo.Width, photo.Height));
        Assert.Equal(("Canon", "Canon EOS R6"), (photo.CameraMake, photo.CameraModel));
        Assert.Equal(new FileInfo(Path.Combine(Photos, Summer, "IMG_2041.JPG")).Length, photo.Size);
        Assert.Equal((0, "none", "none", 0, ""), (photo.Marks!.Rating, photo.Marks.Flag, photo.Marks.Label, photo.Marks.Keywords.Count, photo.Marks.Title));
        Assert.Null(photo.Develop);
        Assert.False(string.IsNullOrEmpty(photo.Version));

        // the JSON itself: camelCase, takenDate without an offset
        var raw = await api.GetStringAsync($"libraries/{Library}/media?limit=1");
        Assert.Contains("\"albumPath\":", raw, StringComparison.Ordinal);
        Assert.Matches("\"takenDate\":\"\\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}:\\d{2}\"", raw);

        var albums = await ReadAsync<List<AlbumDto>>(await api.GetAsync($"libraries/{Library}/albums"));
        Assert.Equal([new AlbumDto(Summer, 2), new AlbumDto(Harz, 1)], albums);

        // nothing changed since the revision of the page
        var changes = await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={first.Revision}"));
        Assert.Equal((0, 0, first.Revision, false), (changes.Items.Count, changes.Deleted.Count, changes.Revision, changes.CollectionsChanged));
    }

    [DbFact]
    public async Task Pictures_and_the_original_are_served()
    {
        using var api = Client(await SignInAsync(_anna));
        var photo = await MediaAsync(api, "IMG_2047.JPG");
        foreach (var kind in new[] { "thumb", "preview" })
        {
            var response = await api.GetAsync($"libraries/{Library}/media/{photo.Id}/{kind}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            Assert.Equal([0xFF, 0xD8], bytes[..2]);
        }

        var original = await api.GetByteArrayAsync($"libraries/{Library}/media/{photo.Id}/original");
        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(Photos, Summer, "IMG_2047.JPG")), original);
        using var range = new HttpRequestMessage(HttpMethod.Get, $"libraries/{Library}/media/{photo.Id}/original");
        range.Headers.Range = new RangeHeaderValue(0, 9);
        var partial = await api.SendAsync(range);
        Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
        Assert.Equal(10, (await partial.Content.ReadAsByteArrayAsync()).Length);

        await ErrorAsync(await api.GetAsync($"libraries/{Library}/media/999999/thumb"), HttpStatusCode.NotFound);
        await ErrorAsync(await api.GetAsync("libraries/999999/media"), HttpStatusCode.NotFound);
    }

    // ---- marks and development -----------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Marks_go_into_the_sidecar_keep_foreign_properties_and_raise_the_revision()
    {
        using var api = Client(await SignInAsync(_anna));
        var photo = await MediaAsync(api, "IMG_2041.JPG");
        var revision = (await ReadAsync<MediaPage>(await api.GetAsync($"libraries/{Library}/media"))).Revision;

        // Lightroom wrote a sidecar before: its own properties stay
        var file = Path.Combine(Photos, Summer, "IMG_2041.JPG");
        await File.WriteAllTextAsync(Path.Combine(Photos, Summer, "IMG_2041.xmp"), """
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
            <rdf:Description rdf:about="" xmlns:crs="http://ns.adobe.com/camera-raw-settings/1.0/" crs:ToneCurveName2012="Linear"/></rdf:RDF></x:xmpmeta>
            """);

        var changed = await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/marks",
            JsonBody(Marks(4, "pick", "green", ["Familie|Julius", "Sommer"], "Am See"))));
        Assert.Equal((4, "pick", "green", "Am See"), (changed.Marks!.Rating, changed.Marks.Flag, changed.Marks.Label, changed.Marks.Title));
        Assert.Equal(["Familie|Julius", "Sommer"], changed.Marks!.Keywords);
        Assert.NotEqual(photo.Version, changed.Version);

        var sidecar = await File.ReadAllTextAsync(file + ".xmp");
        Assert.Contains("xmp:Rating=\"4\"", sidecar, StringComparison.Ordinal);
        Assert.Contains("xmp:Label=\"Green\"", sidecar, StringComparison.Ordinal);
        Assert.Contains("thixphoto:Flag=\"pick\"", sidecar, StringComparison.Ordinal);
        Assert.Contains("Familie|Julius", sidecar, StringComparison.Ordinal);
        Assert.Contains("crs:ToneCurveName2012=\"Linear\"", sidecar, StringComparison.Ordinal);
        Assert.DoesNotContain(Directory.GetFiles(Path.Combine(Photos, Summer)), f => Path.GetFileName(f).StartsWith('.')); // no temporary file is left

        // the change feed has it, with the next revision
        var changes = await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={revision}"));
        Assert.Equal(photo.Id, Assert.Single(changes.Items).Id);
        Assert.True(changes.Revision > revision);
        Assert.Empty((await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={changes.Revision}"))).Items);

        // −1 = rejected (as Lightroom writes it); wrong values are refused with the field
        var rejected = await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/marks", JsonBody(Marks(-1))));
        Assert.Equal((0, "reject"), (rejected.Marks!.Rating, rejected.Marks.Flag));
        Assert.Contains("xmp:Rating=\"-1\"", await File.ReadAllTextAsync(file + ".xmp"), StringComparison.Ordinal);
        Assert.Equal("rating", (await ErrorAsync(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/marks", JsonBody(Marks(7))), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("label", (await ErrorAsync(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/marks", JsonBody(Marks(1, label: "orange"))), HttpStatusCode.BadRequest)).Field);
        await ErrorAsync(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/marks", JsonBody("{")), HttpStatusCode.BadRequest);
    }

    [DbFact]
    public async Task The_development_is_stored_and_the_server_renders_it()
    {
        using var api = Client(await SignInAsync(_anna));
        var photo = await MediaAsync(api, "IMG_2041.JPG");
        await api.PutAsync($"libraries/{Library}/media/{photo.Id}/marks", JsonBody(Marks(3)));

        var develop = new Develop { Exposure = 0.3, Contrast = 15, Vibrance = 25, Rotation = 1, CropRight = 0.5 };
        var developed = await ReadAsync<MediaDto>(await api.PutAsJsonAsync($"libraries/{Library}/media/{photo.Id}/develop", develop, Json));
        Assert.Equal(develop, developed.Develop);
        Assert.Equal(3, developed.Marks!.Rating); // the marks stay

        var sidecar = await File.ReadAllTextAsync(Path.Combine(Photos, Summer, "IMG_2041.JPG.xmp"));
        Assert.Contains("crs:Exposure2012=\"+0.30\"", sidecar, StringComparison.Ordinal);
        Assert.Contains("thixphoto:Rotation=\"1\"", sidecar, StringComparison.Ordinal);
        Assert.Contains("thixphoto:CropRight=\"0.5\"", sidecar, StringComparison.Ordinal);
        Assert.Contains("xmp:Rating=\"3\"", sidecar, StringComparison.Ordinal);

        // turned a quarter and cropped to the left half: 480 × 640 → 240 wide, 640 high (the preview keeps that shape)
        using (var preview = new MagickImage(await api.GetByteArrayAsync($"libraries/{Library}/media/{photo.Id}/preview")))
        {
            Assert.Equal((240u, 640u), (preview.Width, preview.Height));
        }

        using (var thumb = new MagickImage(await api.GetByteArrayAsync($"libraries/{Library}/media/{photo.Id}/thumb")))
        {
            Assert.True(thumb.Height > thumb.Width);
        }

        // the original is never touched
        Assert.Equal(photo.Size, new FileInfo(Path.Combine(Photos, Summer, "IMG_2041.JPG")).Length);

        // back to nothing: no development, the picture as it is
        var reset = await ReadAsync<MediaDto>(await api.PutAsJsonAsync($"libraries/{Library}/media/{photo.Id}/develop", new Develop(), Json));
        Assert.Null(reset.Develop);
        using var plain = new MagickImage(await api.GetByteArrayAsync($"libraries/{Library}/media/{photo.Id}/preview"));
        Assert.Equal((640u, 480u), (plain.Width, plain.Height));
    }

    [DbFact]
    public async Task The_new_tools_are_stored_and_an_older_client_keeps_working()
    {
        using var api = Client(await SignInAsync(_anna));
        var photo = await MediaAsync(api, "IMG_2047.JPG");
        var id = long.Parse(photo.Id, System.Globalization.CultureInfo.InvariantCulture);
        var file = Path.Combine(Photos, Summer, "IMG_2047.JPG.xmp");
        async Task<(string ContentHash, string? DevelopHash)> KeysAsync()
        {
            var row = await WithDbAsync(db => db.Media.Where(m => m.Id == id).Select(m => new { m.ContentHash, m.DevelopHash }).FirstAsync());
            return (row.ContentHash, row.DevelopHash);
        }

        // an older client knows no new tools: they are 0, the key of the developed pictures is the one of before
        var older = await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/develop", JsonBody("""{"exposure":0.3,"contrast":15}""")));
        Assert.Equal(new Develop { Exposure = 0.3, Contrast = 15 }, older.Develop);
        var (content, olderKey) = await KeysAsync();
        Assert.Equal(MarksTests.KeyBefore(content, new DevelopSettings { Exposure = 0.3, Contrast = 15 }), olderKey);
        Assert.DoesNotContain("GrainAmount", await File.ReadAllTextAsync(file), StringComparison.Ordinal);

        // the new tools: in the sidecar with the names of Adobe and of ThixPhoto, back in the answer, another key
        var develop = new Develop
        {
            Exposure = 0.3, Contrast = 15, Enhance = 50, Texture = -20, Sky = 60, GoldenHour = 40, Foliage = 30, Glow = 25, ShadowHue = 220, ShadowSaturation = 30,
            HighlightHue = 45, HighlightSaturation = 20, ToningBalance = -10, Grain = 35, NoiseReduction = 40, ColorNoiseReduction = 25,
        };
        var developed = await ReadAsync<MediaDto>(await api.PutAsJsonAsync($"libraries/{Library}/media/{photo.Id}/develop", develop, Json));
        Assert.Equal(develop, developed.Develop);
        Assert.NotEqual(older.Version, developed.Version);
        var sidecar = await File.ReadAllTextAsync(file);
        foreach (var property in new[] { "crs:Texture=\"-20\"", "crs:GrainAmount=\"35\"", "crs:LuminanceSmoothing=\"40\"", "crs:ColorNoiseReduction=\"25\"",
            "crs:SplitToningShadowHue=\"220\"", "crs:SplitToningShadowSaturation=\"30\"", "crs:SplitToningHighlightHue=\"45\"", "crs:SplitToningHighlightSaturation=\"20\"",
            "crs:SplitToningBalance=\"-10\"", "thixphoto:Enhance=\"50\"", "thixphoto:Sky=\"60\"", "thixphoto:GoldenHour=\"40\"", "thixphoto:Foliage=\"30\"",
            "thixphoto:Glow=\"25\"" })
        {
            Assert.Contains(property, sidecar, StringComparison.Ordinal);
        }

        var (_, newKey) = await KeysAsync();
        Assert.NotNull(newKey);
        Assert.NotEqual(olderKey, newKey);

        // the server renders it with every tool (the shape stays) and the scan reads the same from the file
        using (var preview = new MagickImage(await api.GetByteArrayAsync($"libraries/{Library}/media/{photo.Id}/preview")))
        {
            Assert.Equal((640u, 480u), (preview.Width, preview.Height));
        }

        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(1));
        await ScanAsync();
        Assert.Equal(develop, (await MediaAsync(api, "IMG_2047.JPG")).Develop);
        Assert.Equal(newKey, (await KeysAsync()).DevelopHash);
    }

    /// <summary>The body of <c>PUT …/develop</c> of ThixPhoto before the new tools (v0.1.15): every field it knows, none of the new ones.</summary>
    private static string OlderDevelop(double exposure) =>
        $$"""{"exposure":{{exposure.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"contrast":15,"highlights":0,"shadows":0,"whites":0,"blacks":0,"temperature":0,"tint":0,"vibrance":0,"saturation":0,"clarity":0,"dehaze":0,"sharpness":0,"vignette":0,"grayscale":false,"rotation":0,"flipHorizontal":false,"angle":0,"cropLeft":0,"cropTop":0,"cropRight":1,"cropBottom":1}""";

    private async Task<(string ContentHash, string? DevelopHash, int SidecarReader)> RecordAsync(long id)
    {
        var row = await WithDbAsync(db => db.Media.Where(m => m.Id == id).Select(m => new { m.ContentHash, m.DevelopHash, m.SidecarReader }).FirstAsync());
        return (row.ContentHash, row.DevelopHash, row.SidecarReader);
    }

    [DbFact]
    public async Task An_older_client_erases_none_of_the_new_tools_and_a_star_keeps_the_development()
    {
        using var api = Client(await SignInAsync(_anna));
        var photo = await MediaAsync(api, "IMG_2041.JPG");
        var id = long.Parse(photo.Id, System.Globalization.CultureInfo.InvariantCulture);
        var file = Path.Combine(Photos, Summer, "IMG_2041.JPG.xmp");
        string[] newTools = ["thixphoto:Sky=\"60\"", "thixphoto:Glow=\"25\"", "crs:Texture=\"-20\"", "crs:GrainAmount=\"35\"", "crs:SplitToningShadowHue=\"220\""];

        // a newer ThixPhoto developed it with the new tools
        var develop = new Develop { Exposure = 0.3, Contrast = 15, Texture = -20, Sky = 60, Glow = 25, Grain = 35, ShadowHue = 220, ShadowSaturation = 30 };
        Assert.Equal(develop, (await ReadAsync<MediaDto>(await api.PutAsJsonAsync($"libraries/{Library}/media/{photo.Id}/develop", develop, Json))).Develop);
        var key = (await RecordAsync(id)).DevelopHash;
        Assert.NotNull(key);

        // a star (ThixPhoto sends the marks only): the development stays as the sidecar has it, and the answer shows it
        var starred = await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/marks", JsonBody(Marks(3))));
        Assert.Equal(develop, starred.Develop);
        Assert.Equal(key, (await RecordAsync(id)).DevelopHash);

        // an older ThixPhoto sends its development after a star: what it leaves out keeps its value – nothing changes, the sidecar is not written
        var written = File.GetLastWriteTimeUtc(file);
        var same = await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/develop", JsonBody(OlderDevelop(0.3))));
        Assert.Equal(develop, same.Develop);
        Assert.Equal(starred.Version, same.Version);
        Assert.Equal(key, (await RecordAsync(id)).DevelopHash);
        Assert.Equal(written, File.GetLastWriteTimeUtc(file));
        var sidecar = await File.ReadAllTextAsync(file);
        Assert.All(newTools, property => Assert.Contains(property, sidecar, StringComparison.Ordinal));

        // it changes the exposure: only the exposure changes
        var brighter = await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/develop", JsonBody(OlderDevelop(0.6))));
        Assert.Equal(develop with { Exposure = 0.6 }, brighter.Develop);
        sidecar = await File.ReadAllTextAsync(file);
        Assert.All(newTools, property => Assert.Contains(property, sidecar, StringComparison.Ordinal));
        Assert.Contains("crs:Exposure2012=\"+0.60\"", sidecar, StringComparison.Ordinal);
        Assert.Equal(3, brighter.Marks!.Rating);

        // a null keeps its value, a 0 is a 0; a value of the wrong kind (with its field), a list or nothing is refused
        var noGlow = await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/develop", JsonBody("""{"sky":null,"glow":0}""")));
        Assert.Equal(develop with { Exposure = 0.6, Glow = 0 }, noGlow.Develop);
        Assert.Equal("sky", (await ErrorAsync(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/develop", JsonBody("""{"sky":"viel"}""")), HttpStatusCode.BadRequest)).Field);
        await ErrorAsync(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/develop", JsonBody("[1,2]")), HttpStatusCode.BadRequest);
        await ErrorAsync(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/develop", JsonBody("null")), HttpStatusCode.BadRequest);

        // a field named twice (in any case) is a 400 with its name, never a 500; a body of very many names is refused at once
        Assert.Equal("exposure", (await ErrorAsync(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/develop",
            JsonBody("""{"exposure":0.5,"Exposure":0.7}""")), HttpStatusCode.BadRequest)).Field);
        await ErrorAsync(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/develop", JsonBody("""{"glow":1,"glow":2}""")), HttpStatusCode.BadRequest);
        var many = "{" + string.Join(',', Enumerable.Range(0, 50_000).Select(i => $"\"k{i}\":0")) + "}";
        await ErrorAsync(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/develop", JsonBody(many)), HttpStatusCode.BadRequest);

        // JSON the parser takes but that is no text – an escaped lone surrogate in a name or in a number written as text – is a 400 too, never a 500
        await ErrorAsync(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/develop", JsonBody("""{"\uDC00":0}""")), HttpStatusCode.BadRequest);
        Assert.Equal("exposure", (await ErrorAsync(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/develop",
            JsonBody("""{"exposure":"\uDC00"}""")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal(develop with { Exposure = 0.6, Glow = 0 }, (await MediaAsync(api, "IMG_2041.JPG")).Develop);
    }

    [DbFact]
    public async Task The_faces_a_sidecar_names_come_with_the_marks_and_a_change_of_marks_keeps_them()
    {
        using var api = Client(await SignInAsync(_anna));
        var photo = await MediaAsync(api, "IMG_2041.JPG");
        Assert.Empty(photo.Marks!.Faces ?? []);
        var revision = (await ReadAsync<MediaPage>(await api.GetAsync($"libraries/{Library}/media"))).Revision;

        // ThixPhoto named a face on the NAS (MWG: the centre of the region)
        var file = Path.Combine(Photos, Summer, "IMG_2041.JPG");
        await File.WriteAllTextAsync(file + ".xmp", """
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
             <rdf:Description rdf:about="" xmlns:mwg-rs="http://www.metadataworkinggroup.com/schemas/regions/" xmlns:stArea="http://ns.adobe.com/xmp/sType/Area#"
               xmlns:thixphoto="https://thixphoto.de/ns/1.0/">
              <mwg-rs:Regions rdf:parseType="Resource"><mwg-rs:RegionList><rdf:Bag>
               <rdf:li><rdf:Description mwg-rs:Name="Lena" mwg-rs:Type="Face"><mwg-rs:Area stArea:x="0.25" stArea:y="0.36" stArea:w="0.1" stArea:h="0.12" stArea:unit="normalized"/></rdf:Description></rdf:li>
               <rdf:li><rdf:Description mwg-rs:Type="Face"><mwg-rs:Area stArea:x="0.65" stArea:y="0.36" stArea:w="0.1" stArea:h="0.12" stArea:unit="normalized"/>
                <thixphoto:NotNames><rdf:Bag><rdf:li>Lena</rdf:li></rdf:Bag></thixphoto:NotNames></rdf:Description></rdf:li>
              </rdf:Bag></mwg-rs:RegionList></mwg-rs:Regions>
             </rdf:Description></rdf:RDF></x:xmpmeta>
            """);
        await ScanAsync();
        var named = await MediaAsync(api, "IMG_2041.JPG");
        Assert.Equal(2, named.Marks!.Faces!.Count);
        Assert.Equal(("Lena", 0.2, 0.3, 0.1, 0.12), (named.Marks.Faces[0].Name, named.Marks.Faces[0].X, named.Marks.Faces[0].Y, named.Marks.Faces[0].Width, named.Marks.Faces[0].Height));
        Assert.Equal(["Lena"], named.Marks.Faces[1].NotNames);
        Assert.NotEqual(photo.Version, named.Version);
        Assert.Contains((await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={revision}"))).Items, item => item.Id == photo.Id);

        // a star of an app (which sends no faces) keeps them in the sidecar
        var starred = await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/marks", JsonBody(Marks(5))));
        Assert.Equal(2, starred.Marks!.Faces!.Count);
        Assert.Contains("mwg-rs:Name=\"Lena\"", await File.ReadAllTextAsync(file + ".xmp"), StringComparison.Ordinal);
    }

    [DbFact]
    public async Task Every_sidecar_is_read_again_once_after_the_reader_learnt_more()
    {
        using var api = Client(await SignInAsync(_anna));
        var photo = await MediaAsync(api, "P1050101.JPG");
        var id = long.Parse(photo.Id, System.Globalization.CultureInfo.InvariantCulture);

        // Lightroom's sidecar with texture, grain and the colour noise reduction it writes for a RAW
        await File.WriteAllTextAsync(Path.Combine(Photos, Harz, "P1050101.xmp"), """
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
            <rdf:Description rdf:about="" xmlns:crs="http://ns.adobe.com/camera-raw-settings/1.0/" crs:Exposure2012="+0.35" crs:Texture="+30" crs:GrainAmount="20"
              crs:ColorNoiseReduction="25" crs:ToneCurveName2012="Linear"/></rdf:RDF></x:xmpmeta>
            """);
        await ScanAsync();
        var lightroom = new Develop { Exposure = 0.35, Texture = 30, Grain = 20, ColorNoiseReduction = 25 };
        Assert.Equal(lightroom, (await MediaAsync(api, "P1050101.JPG")).Develop);
        var (content, key, reader) = await RecordAsync(id);
        Assert.Equal(XmpSidecar.ReaderVersion, reader);

        // the record as a MatPhoto before the new tools left it (the migration SidecarReader leaves every record at 0): the development without them
        var before = new DevelopSettings { Exposure = 0.35 };
        var beforeJson = before.ToJson();
        var beforeKey = before.CacheKey(content);
        Assert.NotEqual(key, beforeKey);
        await WithDbAsync(db => db.Media.Where(m => m.Id == id).ExecuteUpdateAsync(u => u
            .SetProperty(m => m.Develop, beforeJson).SetProperty(m => m.DevelopHash, beforeKey).SetProperty(m => m.SidecarReader, 0)));
        var revision = await WithDbAsync(db => AppLibrary.RevisionAsync(db, _storage.Id));

        // the next scan reads the unchanged sidecar again: Lightroom's tools, their key, and the change feed tells the apps
        await ScanAsync();
        var changes = await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={revision}"));
        Assert.Equal(lightroom, Assert.Single(changes.Items).Develop);
        Assert.Equal((key, XmpSidecar.ReaderVersion), ((await RecordAsync(id)).DevelopHash, (await RecordAsync(id)).SidecarReader));

        // once: a sidecar the reader of now read is not read again until it changes
        await WithDbAsync(db => db.Media.Where(m => m.Id == id).ExecuteUpdateAsync(u => u.SetProperty(m => m.Develop, beforeJson)));
        await ScanAsync();
        Assert.Equal(new Develop { Exposure = 0.35 }, (await MediaAsync(api, "P1050101.JPG")).Develop);
        await WithDbAsync(db => db.Media.Where(m => m.Id == id).ExecuteUpdateAsync(u => u.SetProperty(m => m.SidecarReader, XmpSidecar.ReaderVersion - 1)));
        await ScanAsync();
        Assert.Equal(lightroom, (await MediaAsync(api, "P1050101.JPG")).Develop);

        // a star of ThixPhoto then keeps Lightroom's tools in the own sidecar MatPhoto writes beside the photo
        Assert.Equal(lightroom, (await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/marks", JsonBody(Marks(4))))).Develop);
        var own = await File.ReadAllTextAsync(Path.Combine(Photos, Harz, "P1050101.JPG.xmp"));
        foreach (var property in new[] { "crs:Texture=\"+30\"", "crs:GrainAmount=\"20\"", "crs:ColorNoiseReduction=\"25\"", "crs:ToneCurveName2012=\"Linear\"", "xmp:Rating=\"4\"" })
        {
            Assert.Contains(property, own, StringComparison.Ordinal);
        }
    }

    [DbFact]
    public async Task At_the_start_a_library_with_a_sidecar_an_older_reader_read_is_scanned_whatever_its_interval()
    {
        // scanned just now and only by hand (interval 0): not due, also at the start while no sidecar waits for the reader of now
        var scanner = _factory!.Services.GetRequiredService<LibraryScanner>();
        await WithDbAsync(db => db.Storages.Where(s => s.Id == _storage.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.ScanIntervalMinutes, 0)));
        Assert.DoesNotContain(_storage.Id, await scanner.DueAsync(atStart: true, CancellationToken.None));
        await File.WriteAllTextAsync(Path.Combine(Photos, Harz, "P1050101.JPG.xmp"), XmpSidecar.Write(null, new PhotoMarks { Rating = 2 }, new DevelopSettings { Texture = 30 }));
        await ScanAsync();
        Assert.DoesNotContain(_storage.Id, await scanner.DueAsync(atStart: true, CancellationToken.None));

        // after the update its record was read by an older reader (the migration SidecarReader leaves every record at 0): the first look scans it at once
        await WithDbAsync(db => db.Media.Where(m => m.FileName == "P1050101.JPG").ExecuteUpdateAsync(u => u.SetProperty(m => m.SidecarReader, 0)));
        Assert.Equal([_storage.Id], await WithDbAsync(db => MarkService.OutdatedAsync(db, CancellationToken.None)));
        Assert.Contains(_storage.Id, await scanner.DueAsync(atStart: true, CancellationToken.None));
        Assert.Contains(_storage.Id, await scanner.DueAsync(atStart: false, CancellationToken.None)); // until a scan of it has run

        // that scan reads it again: nothing waits, also not at the next start
        await ScanAsync();
        Assert.Empty(await WithDbAsync(db => MarkService.OutdatedAsync(db, CancellationToken.None)));
        Assert.DoesNotContain(_storage.Id, await scanner.DueAsync(atStart: false, CancellationToken.None));
        Assert.DoesNotContain(_storage.Id, await scanner.DueAsync(atStart: true, CancellationToken.None));
    }

    private Task<int> ScannedMinutesAgoAsync(int minutes) =>
        WithDbAsync(db => db.Storages.Where(s => s.Id == _storage.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.LastScanDate, DateTime.UtcNow.AddMinutes(-minutes))));

    [DbFact]
    public async Task The_reread_of_a_library_waits_until_a_scan_of_it_has_succeeded()
    {
        var scanner = _factory!.Services.GetRequiredService<LibraryScanner>();
        var connections = _factory.Services.GetRequiredService<StorageConnections>();

        // a library scanned only by hand with a sidecar an older reader read (the update); the storage was reachable at the last check
        await WithDbAsync(db => db.Storages.Where(s => s.Id == _storage.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.ScanIntervalMinutes, 0)));
        await File.WriteAllTextAsync(Path.Combine(Photos, Harz, "P1050101.JPG.xmp"), XmpSidecar.Write(null, new PhotoMarks { Rating = 2 }, new DevelopSettings { Texture = 30 }));
        await ScanAsync();
        await WithDbAsync(db => db.Media.Where(m => m.FileName == "P1050101.JPG").ExecuteUpdateAsync(u => u.SetProperty(m => m.SidecarReader, 0)));
        connections.Report(_storage.Id, new StorageStatus(true, DateTime.UtcNow));
        Assert.Contains(_storage.Id, await scanner.DueAsync(atStart: true, CancellationToken.None));

        // the NAS is not mounted yet when the start-up scan runs: it fails
        var away = Photos + "-away";
        Directory.Move(Photos, away);
        try
        {
            Assert.Equal("failed", (await scanner.ScanAsync(_storage.Id, CancellationToken.None)).Phase);
        }
        finally
        {
            Directory.Move(away, Photos);
        }

        // the library stays due: not at once again, not while the storage is known to be unreachable, then once more
        Assert.DoesNotContain(_storage.Id, await scanner.DueAsync(atStart: false, CancellationToken.None));
        await ScannedMinutesAgoAsync(10);
        connections.Report(_storage.Id, new StorageStatus(false, DateTime.UtcNow, StorageError.Unreachable));
        Assert.DoesNotContain(_storage.Id, await scanner.DueAsync(atStart: false, CancellationToken.None));
        connections.Report(_storage.Id, new StorageStatus(true, DateTime.UtcNow));
        Assert.Contains(_storage.Id, await scanner.DueAsync(atStart: false, CancellationToken.None));

        // a scan that succeeds – also one somebody asked for – reads the sidecar again: nothing waits any more
        await ScanAsync();
        Assert.Equal(XmpSidecar.ReaderVersion, (await WithDbAsync(db => db.Media.Where(m => m.FileName == "P1050101.JPG").Select(m => m.SidecarReader).FirstAsync())));
        await ScannedMinutesAgoAsync(10);
        Assert.DoesNotContain(_storage.Id, await scanner.DueAsync(atStart: false, CancellationToken.None));
    }

    [DbFact]
    public async Task A_sidecar_that_cannot_be_read_counts_as_read_after_three_scans_and_stays_unconfirmed_until_it_is_read()
    {
        using var api = Client(await SignInAsync(_anna));
        var scanner = _factory!.Services.GetRequiredService<LibraryScanner>();
        var connections = _factory.Services.GetRequiredService<StorageConnections>();
        await WithDbAsync(db => db.Storages.Where(s => s.Id == _storage.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.ScanIntervalMinutes, 0)));
        await File.WriteAllTextAsync(Path.Combine(Photos, Harz, "P1050101.JPG.xmp"), XmpSidecar.Write(null, PhotoMarks.Empty, new DevelopSettings { Exposure = 0.2, Texture = 30 }));
        await ScanAsync();
        var photo = await MediaAsync(api, "P1050101.JPG");
        Assert.True(photo.DevelopRead);
        var file = new Develop { Exposure = 0.2, Texture = 30 };
        var old = new Develop { Exposure = 0.2 };
        async Task<(int Failures, int Reader, DateTime? Modified)> StateAsync()
        {
            var m = await WithDbAsync(db => db.Media.AsNoTracking().FirstAsync(x => x.FileName == "P1050101.JPG"));
            return (m.SidecarFailures, m.SidecarReader, m.SidecarModified);
        }

        // after the update its record is one of an older reader: unconfirmed in a page, and the start scans the library for it
        var oldJson = new DevelopSettings { Exposure = 0.2 }.ToJson();
        await WithDbAsync(db => db.Media.Where(m => m.FileName == "P1050101.JPG").ExecuteUpdateAsync(u => u.SetProperty(m => m.Develop, oldJson).SetProperty(m => m.SidecarReader, 0)));
        Assert.False((await MediaAsync(api, "P1050101.JPG")).DevelopRead);
        connections.Report(_storage.Id, new StorageStatus(true, DateTime.UtcNow));
        Assert.Contains(_storage.Id, await scanner.DueAsync(atStart: true, CancellationToken.None));

        // the sidecar belongs to another user now (mode 600): no scan may read it. Each scan counts it, the library stays due – until the third
        using (Wrap(inner => new UnreadableSidecars(inner)))
        {
            for (var scan = 1; scan <= MarkService.MaxSidecarFailures; scan++)
            {
                await ScanAsync();
                var state = await StateAsync();
                Assert.Equal(scan, state.Failures);
                if (scan < MarkService.MaxSidecarFailures)
                {
                    Assert.Equal(0, state.Reader);
                    Assert.Equal(scan, scanner.RereadTries(_storage.Id));
                    await ScannedMinutesAgoAsync((int)LibraryScanner.RereadWait(scan).TotalMinutes + 1);
                    Assert.Contains(_storage.Id, await scanner.DueAsync(atStart: false, CancellationToken.None));
                }
            }

            // then it counts as read: nothing waits for it, not even the next start (the defect of every start scanning the library), and the record keeps
            // what it has – unconfirmed, in a page and in the one photo, which tries the file again and still may not read it
            Assert.Equal((XmpSidecar.ReaderVersion, (DateTime?)null), ((await StateAsync()).Reader, (await StateAsync()).Modified));
            Assert.Null(scanner.RereadTries(_storage.Id));
            Assert.Empty(await WithDbAsync(db => MarkService.OutdatedAsync(db, CancellationToken.None)));
            await ScannedMinutesAgoAsync(120);
            Assert.DoesNotContain(_storage.Id, await scanner.DueAsync(atStart: false, CancellationToken.None));
            Assert.DoesNotContain(_storage.Id, await scanner.DueAsync(atStart: true, CancellationToken.None));
            var page = await MediaAsync(api, "P1050101.JPG");
            Assert.Equal((old, false), (page.Develop, page.DevelopRead));
            var one = await ReadAsync<MediaDto>(await api.GetAsync($"libraries/{Library}/media/{photo.Id}"));
            Assert.Equal((old, false), (one.Develop, one.DevelopRead));
            Assert.Equal(MarkService.MaxSidecarFailures, (await StateAsync()).Failures);
        }

        // it may be read again: every scan that runs anyway tries it – the record has what the file says, confirmed
        await ScanAsync();
        var read = await MediaAsync(api, "P1050101.JPG");
        Assert.Equal((file, true), (read.Develop, read.DevelopRead));
        Assert.Equal(0, (await StateAsync()).Failures);

        // and so does the one photo an app asks for
        await WithDbAsync(db => db.Media.Where(m => m.FileName == "P1050101.JPG").ExecuteUpdateAsync(u => u
            .SetProperty(m => m.Develop, oldJson).SetProperty(m => m.SidecarFailures, MarkService.MaxSidecarFailures).SetProperty(m => m.SidecarModified, (DateTime?)null)));
        Assert.False((await MediaAsync(api, "P1050101.JPG")).DevelopRead);
        var asked = await ReadAsync<MediaDto>(await api.GetAsync($"libraries/{Library}/media/{photo.Id}"));
        Assert.Equal((file, true), (asked.Develop, asked.DevelopRead));
        Assert.Equal(0, (await StateAsync()).Failures);
    }

    /// <summary>Lightroom's sidecars of the two photos of the summer with texture and split toning, read by the scan; answers the development they have.</summary>
    private async Task<Develop> LightroomSummerAsync()
    {
        foreach (var name in new[] { "IMG_2041", "IMG_2047" })
        {
            await File.WriteAllTextAsync(Path.Combine(Photos, Summer, name + ".xmp"), """
                <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                <rdf:Description rdf:about="" xmlns:crs="http://ns.adobe.com/camera-raw-settings/1.0/" crs:Exposure2012="+0.20" crs:Texture="+30"
                  crs:SplitToningShadowHue="210" crs:SplitToningShadowSaturation="20"/></rdf:RDF></x:xmpmeta>
                """);
        }

        await ScanAsync();
        return new Develop { Exposure = 0.2, Texture = 30, ShadowHue = 210, ShadowSaturation = 20 };
    }

    /// <summary>A record as a MatPhoto before the new tools left it (the scan after the update has not read it yet): the development without them, its key, reader 0.</summary>
    private async Task OldReadingAsync(string fileName)
    {
        var content = await WithDbAsync(db => db.Media.Where(m => m.FileName == fileName).Select(m => m.ContentHash).FirstAsync());
        var old = new DevelopSettings { Exposure = 0.2 };
        var json = old.ToJson();
        var key = old.CacheKey(content);
        await WithDbAsync(db => db.Media.Where(m => m.FileName == fileName).ExecuteUpdateAsync(u => u
            .SetProperty(m => m.Develop, json).SetProperty(m => m.DevelopHash, key).SetProperty(m => m.SidecarReader, 0)));
    }

    private Task<int> ReaderOfAsync(string fileName) => WithDbAsync(db => db.Media.Where(m => m.FileName == fileName).Select(m => m.SidecarReader).FirstAsync());

    [DbFact]
    public async Task One_photo_is_read_from_its_sidecar_when_an_older_reader_read_it_and_pages_and_the_change_feed_read_no_file()
    {
        using var api = Client(await SignInAsync(_anna));
        var lightroom = await LightroomSummerAsync();
        var source = await MediaAsync(api, "IMG_2041.JPG");
        var target = await MediaAsync(api, "IMG_2047.JPG");
        var sourceId = long.Parse(source.Id, System.Globalization.CultureInfo.InvariantCulture);
        var (_, key, _) = await RecordAsync(sourceId);
        Assert.Equal(lightroom, source.Develop);

        // after the update: the records of an older reader. A page of photos and the change feed answer them as they are – no file is read, nothing written
        var revision = (await ReadAsync<MediaPage>(await api.GetAsync($"libraries/{Library}/media"))).Revision;
        await OldReadingAsync("IMG_2041.JPG");
        await OldReadingAsync("IMG_2047.JPG");
        var old = new Develop { Exposure = 0.2 };
        Assert.All((await AllMediaAsync(api)).Where(m => m.AlbumPath == Summer), m => Assert.Equal((old, false), (m.Develop, m.DevelopRead)));
        var changes = await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={revision}"));
        Assert.Equal(new[] { source.Id, target.Id }.Order(), changes.Items.Select(m => m.Id).Order());
        Assert.All(changes.Items, m => Assert.Equal(old, m.Develop));
        Assert.Equal((0, 0), (await ReaderOfAsync("IMG_2041.JPG"), await ReaderOfAsync("IMG_2047.JPG")));

        // the one photo an app asks for is read first and saved at once, with the key of what the file says: the change feed carries it too
        var fresh = await ReadAsync<MediaDto>(await api.GetAsync($"libraries/{Library}/media/{source.Id}"));
        Assert.True(source.DevelopRead);
        Assert.Equal((lightroom, true), (fresh.Develop, fresh.DevelopRead));
        Assert.Equal((source.Id, source.FileName, source.AlbumPath, source.Version, source.PictureVersion), (fresh.Id, fresh.FileName, fresh.AlbumPath, fresh.Version, fresh.PictureVersion));
        Assert.Equal((key, XmpSidecar.ReaderVersion), ((await RecordAsync(sourceId)).DevelopHash, (await RecordAsync(sourceId)).SidecarReader));
        var read = await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={changes.Revision}"));
        Assert.Equal(lightroom, Assert.Single(read.Items).Develop);
        Assert.Equal(0, await ReaderOfAsync("IMG_2047.JPG"));

        // asked again, it is not read again (nothing changes)
        Assert.Equal(lightroom, (await ReadAsync<MediaDto>(await api.GetAsync($"libraries/{Library}/media/{source.Id}"))).Develop);
        Assert.Empty((await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={read.Revision}"))).Items);

        // ThixPhoto copies the development of a photo whose record is old (it asks for that photo first) and pastes it onto one the server has read again (a
        // star): nothing of Lightroom's is erased
        await OldReadingAsync("IMG_2041.JPG");
        Assert.Equal(lightroom, (await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{target.Id}/marks", JsonBody(Marks(3))))).Develop);
        var copied = (await ReadAsync<MediaDto>(await api.GetAsync($"libraries/{Library}/media/{source.Id}"))).Develop;
        Assert.Equal(lightroom, copied);
        Assert.Equal(lightroom, (await ReadAsync<MediaDto>(await api.PutAsJsonAsync($"libraries/{Library}/media/{target.Id}/develop", copied, Json))).Develop);
        var sidecar = await File.ReadAllTextAsync(Path.Combine(Photos, Summer, "IMG_2047.JPG.xmp"));
        Assert.Contains("crs:Texture=\"+30\"", sidecar, StringComparison.Ordinal);
        Assert.Contains("crs:SplitToningShadowHue=\"210\"", sidecar, StringComparison.Ordinal);

        // a photo that is not there, not one of this library or no id: 404; a Viewer may ask too
        await ErrorAsync(await api.GetAsync($"libraries/{Library}/media/999999"), HttpStatusCode.NotFound);
        await ErrorAsync(await api.GetAsync($"libraries/{Library}/media/abc"), HttpStatusCode.NotFound);
        await ErrorAsync(await api.GetAsync($"libraries/999999/media/{source.Id}"), HttpStatusCode.NotFound);
        using var viewer = Client(await SignInAsync(_ben));
        Assert.Equal(source.Id, (await ReadAsync<MediaDto>(await viewer.GetAsync($"libraries/{Library}/media/{source.Id}"))).Id);
        using var stranger = Client(await SignInAsync(_carl));
        await ErrorAsync(await stranger.GetAsync($"libraries/{Library}/media/{source.Id}"), HttpStatusCode.NotFound);
    }

    [DbFact]
    public async Task One_photo_whose_sidecar_cannot_be_read_now_is_answered_as_its_record_has_it()
    {
        using var api = Client(await SignInAsync(_anna));
        var lightroom = await LightroomSummerAsync();
        var photo = await MediaAsync(api, "IMG_2041.JPG");
        await OldReadingAsync("IMG_2041.JPG");
        var old = new Develop { Exposure = 0.2 };

        // whatever the read of the sidecar throws – an error of the disk, a lock, the NAS gone, something nobody expected – the answer is the record, nothing is
        // written, and it says that its development is not confirmed (an app copies nothing from it)
        foreach (var error in new Exception[] { new IOException("Input/output error"), new StorageException(StorageError.Locked), new StorageException(StorageError.Unreachable),
            new StorageException(StorageError.Timeout), new InvalidOperationException("unexpected"), new TimeoutException() })
        {
            using (SidecarsRead((_, _) => throw error))
            {
                var answer = await ReadAsync<MediaDto>(await api.GetAsync($"libraries/{Library}/media/{photo.Id}"));
                Assert.Equal((old, false), (answer.Develop, answer.DevelopRead));
            }

            Assert.Equal(0, await ReaderOfAsync("IMG_2041.JPG"));
        }

        // a storage known to be unreachable is not asked at all
        var connections = _factory!.Services.GetRequiredService<StorageConnections>();
        var reads = 0;
        connections.Report(_storage.Id, new StorageStatus(false, DateTime.UtcNow, StorageError.Unreachable));
        using (SidecarsRead((_, bytes) =>
        {
            reads++;
            return Task.FromResult(bytes);
        }))
        {
            var away = await ReadAsync<MediaDto>(await api.GetAsync($"libraries/{Library}/media/{photo.Id}"));
            Assert.Equal((old, false), (away.Develop, away.DevelopRead));
            Assert.Equal(0, reads);

            // reachable again: read, confirmed
            connections.Report(_storage.Id, new StorageStatus(true, DateTime.UtcNow));
            var read = await ReadAsync<MediaDto>(await api.GetAsync($"libraries/{Library}/media/{photo.Id}"));
            Assert.Equal((lightroom, true), (read.Develop, read.DevelopRead));
            Assert.Equal(1, reads);
        }

        Assert.Equal(XmpSidecar.ReaderVersion, await ReaderOfAsync("IMG_2041.JPG"));
    }

    [DbFact]
    public async Task A_change_made_while_one_photo_is_read_wins()
    {
        using var api = Client(await SignInAsync(_anna));
        using var other = Client(await SignInAsync(_anna));
        var lightroom = await LightroomSummerAsync();
        var photo = await MediaAsync(api, "IMG_2041.JPG");
        await OldReadingAsync("IMG_2041.JPG");

        // while the photo is read for one app (the file as it was), another one sets the exposure – into the file and the record
        var first = true;
        using (SidecarsRead(async (_, bytes) =>
        {
            if (first)
            {
                first = false;
                await ReadAsync<MediaDto>(await other.PutAsync($"libraries/{Library}/media/{photo.Id}/develop", JsonBody("""{"exposure":1}""")));
            }

            return bytes;
        }))
        {
            // the read made before that change does not overwrite it: the answer is the record with the change
            var answer = await ReadAsync<MediaDto>(await api.GetAsync($"libraries/{Library}/media/{photo.Id}"));
            Assert.Equal(lightroom with { Exposure = 1 }, answer.Develop);
        }

        Assert.Equal(lightroom with { Exposure = 1 }, (await MediaAsync(api, "IMG_2041.JPG")).Develop);
        Assert.Contains("crs:Exposure2012=\"+1.00\"", await File.ReadAllTextAsync(Path.Combine(Photos, Summer, "IMG_2041.JPG.xmp")), StringComparison.Ordinal);
        Assert.Equal(XmpSidecar.ReaderVersion, await ReaderOfAsync("IMG_2041.JPG"));
    }

    [DbFact]
    public async Task The_reread_after_an_update_stays_due_until_every_sidecar_is_read_and_waits_longer_each_time()
    {
        var scanner = _factory!.Services.GetRequiredService<LibraryScanner>();
        var connections = _factory.Services.GetRequiredService<StorageConnections>();
        Assert.Equal([0, 5, 15, 60, 60, 60], Enumerable.Range(0, 6).Select(i => (int)LibraryScanner.RereadWait(i).TotalMinutes));

        // a library scanned only by hand, with a sidecar an older reader read (the update); the storage was reachable at the last check
        await WithDbAsync(db => db.Storages.Where(s => s.Id == _storage.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.ScanIntervalMinutes, 0)));
        await LightroomSummerAsync();
        await OldReadingAsync("IMG_2041.JPG");
        connections.Report(_storage.Id, new StorageStatus(true, DateTime.UtcNow));
        Assert.Contains(_storage.Id, await scanner.DueAsync(atStart: true, CancellationToken.None));

        // Lightroom holds the sidecar open (a lock passes): the scan succeeds, but the record keeps the old reading and the library stays due – 5 minutes later
        using (SidecarsRead((path, bytes) => path.EndsWith("IMG_2041.xmp", StringComparison.Ordinal) ? throw new StorageException(StorageError.Locked, "STATUS_SHARING_VIOLATION") : Task.FromResult(bytes)))
        {
            await ScanAsync();
            Assert.Equal(0, await ReaderOfAsync("IMG_2041.JPG"));
            Assert.Equal(1, scanner.RereadTries(_storage.Id));
            Assert.DoesNotContain(_storage.Id, await scanner.DueAsync(atStart: false, CancellationToken.None));
            await ScannedMinutesAgoAsync(6);
            Assert.Contains(_storage.Id, await scanner.DueAsync(atStart: false, CancellationToken.None));

            // still locked: then 15 minutes
            await ScanAsync();
            Assert.Equal(2, scanner.RereadTries(_storage.Id));
            await ScannedMinutesAgoAsync(10);
            Assert.DoesNotContain(_storage.Id, await scanner.DueAsync(atStart: false, CancellationToken.None));
            await ScannedMinutesAgoAsync(16);
            Assert.Contains(_storage.Id, await scanner.DueAsync(atStart: false, CancellationToken.None));
        }

        // the lock is gone: the scan reads it, nothing waits any more
        await ScanAsync();
        Assert.Equal(XmpSidecar.ReaderVersion, await ReaderOfAsync("IMG_2041.JPG"));
        Assert.Equal(new DevelopSettings { Exposure = 0.2, Texture = 30, ShadowHue = 210, ShadowSaturation = 20 },
            DevelopSettings.FromJson(await WithDbAsync(db => db.Media.Where(m => m.FileName == "IMG_2041.JPG").Select(m => m.Develop).FirstAsync())));
        Assert.Null(scanner.RereadTries(_storage.Id));
        await ScannedMinutesAgoAsync(120);
        Assert.DoesNotContain(_storage.Id, await scanner.DueAsync(atStart: false, CancellationToken.None));
    }

    [DbFact]
    public async Task A_scan_whose_storage_goes_away_while_it_reads_the_sidecars_fails_and_the_reread_waits()
    {
        var scanner = _factory!.Services.GetRequiredService<LibraryScanner>();
        var connections = _factory.Services.GetRequiredService<StorageConnections>();
        await WithDbAsync(db => db.Storages.Where(s => s.Id == _storage.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.ScanIntervalMinutes, 0)));
        await LightroomSummerAsync();
        await OldReadingAsync("IMG_2041.JPG");
        await OldReadingAsync("IMG_2047.JPG");
        connections.Report(_storage.Id, new StorageStatus(true, DateTime.UtcNow));
        Assert.Contains(_storage.Id, await scanner.DueAsync(atStart: true, CancellationToken.None));

        // the NAS drops out after the first sidecar: the scan fails (it does not end "done"), the one read keeps its reading, the other waits
        var reads = 0;
        using (SidecarsRead((_, bytes) => ++reads > 1 ? throw new StorageException(StorageError.Unreachable, "Connection reset") : Task.FromResult(bytes)))
        {
            Assert.Equal("failed", (await scanner.ScanAsync(_storage.Id, CancellationToken.None)).Phase);
        }

        Assert.Equal(2, reads);
        Assert.Equal([0, XmpSidecar.ReaderVersion], new[] { await ReaderOfAsync("IMG_2041.JPG"), await ReaderOfAsync("IMG_2047.JPG") }.Order());
        Assert.Equal(1, scanner.RereadTries(_storage.Id));
        await ScannedMinutesAgoAsync(6);
        Assert.Contains(_storage.Id, await scanner.DueAsync(atStart: false, CancellationToken.None));

        // the next scan reads the rest
        await ScanAsync();
        Assert.Equal((XmpSidecar.ReaderVersion, XmpSidecar.ReaderVersion), (await ReaderOfAsync("IMG_2041.JPG"), await ReaderOfAsync("IMG_2047.JPG")));
        Assert.Null(scanner.RereadTries(_storage.Id));
    }

    [DbFact]
    public async Task Every_failed_read_of_an_outdated_sidecar_counts_and_three_in_a_row_make_it_read_unconfirmed()
    {
        using var api = Client(await SignInAsync(_anna));
        var connections = _factory!.Services.GetRequiredService<StorageConnections>();
        var photo = await MediaAsync(api, "IMG_2047.JPG");
        var id = long.Parse(photo.Id, System.Globalization.CultureInfo.InvariantCulture);
        var develop = new Develop { Exposure = 0.3, Grain = 35 };
        await ReadAsync<MediaDto>(await api.PutAsJsonAsync($"libraries/{Library}/media/{photo.Id}/develop", develop, Json));
        var (_, key, _) = await RecordAsync(id);
        Task<int> AsAfterTheUpdateAsync() =>
            WithDbAsync(db => db.Media.Where(m => m.Id == id).ExecuteUpdateAsync(u => u.SetProperty(m => m.SidecarReader, 0).SetProperty(m => m.SidecarFailures, 0)));
        Task<int> FailuresAsync() => WithDbAsync(db => db.Media.Where(m => m.Id == id).Select(m => m.SidecarFailures).FirstAsync());
        var file = $"{Summer}/IMG_2047.JPG.xmp";
        var entry = (await connections.Create(_storage).GetAsync(file, CancellationToken.None))!;
        Task SyncAsync(IStorageProvider provider) =>
            WithDbAsync(db => MarkService.SyncAsync(db, provider, _storage.Id, new Dictionary<string, StorageEntry> { [entry.Path] = entry }, CancellationToken.None));
        IStorageProvider Failing(Exception error) => new SidecarReads(connections.Create(_storage), (_, _) => throw error);

        // a lock of another program, an error of the disk or of the server, no permission (counted like any other): the record keeps its reading and its key, the
        // failure is counted, and it stays to be read
        foreach (var error in new Exception[] { new StorageException(StorageError.Locked, "423 Locked"), new IOException("Input/output error"),
            new StorageException(StorageError.Remote, "500"), new StorageException(StorageError.AccessDenied, "550 Permission denied") })
        {
            await AsAfterTheUpdateAsync();
            await SyncAsync(Failing(error));
            Assert.Equal((key, 0), ((await RecordAsync(id)).DevelopHash, (await RecordAsync(id)).SidecarReader));
            Assert.Equal(1, await FailuresAsync());
            Assert.Equal([_storage.Id], await WithDbAsync(db => MarkService.OutdatedAsync(db, CancellationToken.None)));
        }

        // in a row: a read that succeeds in between starts again from 0
        await AsAfterTheUpdateAsync();
        await SyncAsync(Failing(new IOException("Input/output error")));
        await SyncAsync(Failing(new IOException("Input/output error")));
        Assert.Equal(2, await FailuresAsync());
        await SyncAsync(connections.Create(_storage));
        Assert.Equal((0, XmpSidecar.ReaderVersion), (await FailuresAsync(), (await RecordAsync(id)).SidecarReader));

        // three in a row: it counts as read – nothing waits for it – with its development and key, unconfirmed; the change feed tells the apps so
        await AsAfterTheUpdateAsync();
        var revision = await WithDbAsync(db => AppLibrary.RevisionAsync(db, _storage.Id));
        for (var scan = 0; scan < MarkService.MaxSidecarFailures; scan++)
        {
            await SyncAsync(Failing(new StorageException(StorageError.Locked, "STATUS_SHARING_VIOLATION")));
        }

        Assert.Equal((key, XmpSidecar.ReaderVersion), ((await RecordAsync(id)).DevelopHash, (await RecordAsync(id)).SidecarReader));
        Assert.Equal(MarkService.MaxSidecarFailures, await FailuresAsync());
        Assert.Empty(await WithDbAsync(db => MarkService.OutdatedAsync(db, CancellationToken.None)));
        var changed = Assert.Single((await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={revision}"))).Items);
        Assert.Equal((develop, false), (changed.Develop, changed.DevelopRead));

        // failing again changes nothing; read: confirmed, and the change feed tells that too
        await SyncAsync(Failing(new IOException("Input/output error")));
        Assert.Equal(MarkService.MaxSidecarFailures, await FailuresAsync());
        var unconfirmed = await WithDbAsync(db => AppLibrary.RevisionAsync(db, _storage.Id));
        await SyncAsync(connections.Create(_storage));
        Assert.Equal(0, await FailuresAsync());
        var confirmed = Assert.Single((await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={unconfirmed}"))).Items);
        Assert.Equal((develop, true), (confirmed.Develop, confirmed.DevelopRead));

        // a sidecar gone since the scan listed it is not read: counted like any failure; the next scan records that it is gone
        await AsAfterTheUpdateAsync();
        File.Delete(Path.Combine(Photos, Summer, "IMG_2047.JPG.xmp"));
        await SyncAsync(connections.Create(_storage));
        Assert.Equal((key, 0, 1), ((await RecordAsync(id)).DevelopHash, (await RecordAsync(id)).SidecarReader, await FailuresAsync()));
        await ScanAsync();
        Assert.Empty(await WithDbAsync(db => MarkService.OutdatedAsync(db, CancellationToken.None)));
        var gone = await MediaAsync(api, "IMG_2047.JPG");
        Assert.Equal((null, true), (gone.Develop, gone.DevelopRead));
        Assert.Equal(0, await FailuresAsync());
    }

    [DbFact]
    public async Task A_reread_whose_scans_fail_every_time_ends_after_a_few_tries()
    {
        var scanner = _factory!.Services.GetRequiredService<LibraryScanner>();
        var connections = _factory.Services.GetRequiredService<StorageConnections>();
        await WithDbAsync(db => db.Storages.Where(s => s.Id == _storage.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.ScanIntervalMinutes, 0)));
        await LightroomSummerAsync();
        await OldReadingAsync("IMG_2041.JPG");
        connections.Report(_storage.Id, new StorageStatus(true, DateTime.UtcNow));
        Assert.Contains(_storage.Id, await scanner.DueAsync(atStart: true, CancellationToken.None));

        // the listing of one folder fails every time (a WebDAV server answers 500): every scan fails; the library is tried again 5, 15, 60 minutes later, then
        // hourly – but not for ever
        using (Faults(path => path == Harz ? new StorageException(StorageError.Remote, "500 Internal Server Error") : null))
        {
            for (var scan = 1; scan <= LibraryScanner.MaxRereadTries; scan++)
            {
                Assert.Equal("failed", (await scanner.ScanAsync(_storage.Id, CancellationToken.None)).Phase);
                if (scan < LibraryScanner.MaxRereadTries)
                {
                    Assert.Equal(scan, scanner.RereadTries(_storage.Id));
                    await ScannedMinutesAgoAsync((int)LibraryScanner.RereadWait(scan).TotalMinutes - 1);
                    Assert.DoesNotContain(_storage.Id, await scanner.DueAsync(atStart: false, CancellationToken.None));
                    await ScannedMinutesAgoAsync((int)LibraryScanner.RereadWait(scan).TotalMinutes + 1);
                    Assert.Contains(_storage.Id, await scanner.DueAsync(atStart: false, CancellationToken.None));
                }
            }
        }

        // the re-read of this run has ended: the library scanned by hand waits for a scan somebody starts (or the next start)
        Assert.Null(scanner.RereadTries(_storage.Id));
        await ScannedMinutesAgoAsync(24 * 60);
        Assert.DoesNotContain(_storage.Id, await scanner.DueAsync(atStart: false, CancellationToken.None));
        Assert.Equal(0, await ReaderOfAsync("IMG_2041.JPG"));
        await ScanAsync();
        Assert.Equal(XmpSidecar.ReaderVersion, await ReaderOfAsync("IMG_2041.JPG"));
    }

    [DbFact]
    public async Task One_photo_trashed_paired_or_moved_while_its_sidecar_is_read_is_never_answered_as_read()
    {
        using var api = Client(await SignInAsync(_anna));
        using var other = Client(await SignInAsync(_anna));
        await LightroomSummerAsync();
        var photo = await MediaAsync(api, "IMG_2041.JPG");
        var id = long.Parse(photo.Id, System.Globalization.CultureInfo.InvariantCulture);
        var old = new Develop { Exposure = 0.2 };

        // moved into another album while its sidecar is read: the answer is the record as it is now – still the old reading, so it says so
        await OldReadingAsync("IMG_2041.JPG");
        var first = true;
        using (SidecarsRead(async (_, bytes) =>
        {
            if (first)
            {
                first = false;
                await ReadAsync<List<MediaDto>>(await other.PostAsJsonAsync($"libraries/{Library}/media/move", new { ids = new[] { photo.Id }, albumPath = Harz }, Json));
            }

            return bytes;
        }))
        {
            var moved = await ReadAsync<MediaDto>(await api.GetAsync($"libraries/{Library}/media/{photo.Id}"));
            Assert.Equal((Harz, old, false), (moved.AlbumPath, moved.Develop, moved.DevelopRead));
        }

        // the video of a Live Photo now (what a page does not show): 404
        await OldReadingAsync("IMG_2041.JPG");
        first = true;
        using (SidecarsRead(async (_, bytes) =>
        {
            if (first)
            {
                first = false;
                await WithDbAsync(db => db.Media.Where(m => m.Id == id).ExecuteUpdateAsync(u => u.SetProperty(m => m.Traits, m => m.Traits | MediaTraits.LiveVideo)));
            }

            return bytes;
        }))
        {
            await ErrorAsync(await api.GetAsync($"libraries/{Library}/media/{photo.Id}"), HttpStatusCode.NotFound);
        }

        await WithDbAsync(db => db.Media.Where(m => m.Id == id).ExecuteUpdateAsync(u => u.SetProperty(m => m.Traits, m => m.Traits & ~MediaTraits.LiveVideo)));

        // into the trash while its sidecar is read: 404, as for a page
        await OldReadingAsync("IMG_2041.JPG");
        first = true;
        using (SidecarsRead(async (_, bytes) =>
        {
            if (first)
            {
                first = false;
                Assert.True((await other.PostAsJsonAsync($"libraries/{Library}/media/trash", new { ids = new[] { photo.Id } }, Json)).IsSuccessStatusCode);
            }

            return bytes;
        }))
        {
            await ErrorAsync(await api.GetAsync($"libraries/{Library}/media/{photo.Id}"), HttpStatusCode.NotFound);
        }

        await ErrorAsync(await api.GetAsync($"libraries/{Library}/media/{photo.Id}"), HttpStatusCode.NotFound);
    }

    [DbFact]
    public async Task At_the_start_every_development_gets_the_key_of_the_engine_of_now_also_in_the_trash()
    {
        using var api = Client(await SignInAsync(_anna));

        // the start of this MatPhoto did it already (the migration leaves the revision of the keys empty)
        Assert.Equal(DevelopSettings.KeyRevision, await WithDbAsync(db => db.SystemSettings.Where(s => s.Id == 1).Select(s => s.DevelopKeys).FirstAsync()));

        // two photos with a development the engine draws otherwise now (grain); one of them in the trash
        var photo = await MediaAsync(api, "IMG_2047.JPG");
        var trashed = await MediaAsync(api, "IMG_2041.JPG");
        var id = long.Parse(photo.Id, System.Globalization.CultureInfo.InvariantCulture);
        var trashedId = long.Parse(trashed.Id, System.Globalization.CultureInfo.InvariantCulture);
        await ReadAsync<MediaDto>(await api.PutAsJsonAsync($"libraries/{Library}/media/{photo.Id}/develop", new Develop { Exposure = 0.3, Grain = 35 }, Json));
        await ReadAsync<MediaDto>(await api.PutAsJsonAsync($"libraries/{Library}/media/{trashed.Id}/develop", new Develop { Exposure = 0.4, Grain = 20 }, Json));
        Assert.True((await api.PostAsJsonAsync($"libraries/{Library}/media/trash", new { ids = new[] { trashed.Id } }, Json)).IsSuccessStatusCode);
        var (content, key, _) = await RecordAsync(id);
        var trashedRow = await WithDbAsync(db => db.Media.IgnoreQueryFilters().AsNoTracking().FirstAsync(m => m.Id == trashedId));
        var trashedKey = trashedRow.DevelopHash;
        var keyOfThen = MarksTests.KeyOfTheFirstTools(content, new DevelopSettings { Exposure = 0.3, Grain = 35 });
        var trashedKeyOfThen = MarksTests.KeyOfTheFirstTools(trashedRow.ContentHash, new DevelopSettings { Exposure = 0.4, Grain = 20 });

        // the records as the build of then left them: the keys of then; the sidecar of the one not read again yet (another key's matter), no revision of the keys
        Task<int> AsBeforeTheUpdateAsync() => WithDbAsync(async db =>
            await db.Media.IgnoreQueryFilters().Where(m => m.Id == id).ExecuteUpdateAsync(u => u.SetProperty(m => m.DevelopHash, keyOfThen).SetProperty(m => m.SidecarReader, 0))
            + await db.Media.IgnoreQueryFilters().Where(m => m.Id == trashedId).ExecuteUpdateAsync(u => u.SetProperty(m => m.DevelopHash, trashedKeyOfThen))
            + await db.SystemSettings.Where(s => s.Id == 1).ExecuteUpdateAsync(u => u.SetProperty(s => s.DevelopKeys, (string?)null)));
        await AsBeforeTheUpdateAsync();
        var revision = await WithDbAsync(db => AppLibrary.RevisionAsync(db, _storage.Id));

        // the start makes every key again – apart from the sidecars, which are read again by the scan: the pictures follow the engine at once, also in the trash
        Assert.Equal(2, await WithDbAsync(db => MarkService.RekeyAsync(db)));
        Assert.Equal((key, 0), ((await RecordAsync(id)).DevelopHash, (await RecordAsync(id)).SidecarReader));
        Assert.Equal(trashedKey, await WithDbAsync(db => db.Media.IgnoreQueryFilters().Where(m => m.Id == trashedId).Select(m => m.DevelopHash).FirstAsync()));
        var rekeyed = Assert.Single((await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={revision}"))).Items);
        Assert.Equal((photo.Id, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key!)))[..16]), (rekeyed.Id, rekeyed.PictureVersion));

        // once for each revision of the keys: the next start leaves them
        await WithDbAsync(db => db.Media.Where(m => m.Id == id).ExecuteUpdateAsync(u => u.SetProperty(m => m.DevelopHash, keyOfThen)));
        Assert.Equal(0, await WithDbAsync(db => MarkService.RekeyAsync(db)));
        Assert.Equal(keyOfThen, (await RecordAsync(id)).DevelopHash);

        // a photo that comes back from the trash gets the key of now too
        await WithDbAsync(db => db.Media.IgnoreQueryFilters().Where(m => m.Id == trashedId).ExecuteUpdateAsync(u => u.SetProperty(m => m.DevelopHash, trashedKeyOfThen)));
        var item = Assert.Single(await ReadAsync<List<TrashDto>>(await api.GetAsync($"libraries/{Library}/trash")));
        var restored = Assert.Single(await ReadAsync<List<MediaDto>>(await api.PostAsJsonAsync($"libraries/{Library}/trash/restore", new { ids = new[] { item.Id } }, Json)));
        Assert.Equal(trashed.Id, restored.Id);
        Assert.Equal(trashedKey, await WithDbAsync(db => db.Media.Where(m => m.Id == trashedId).Select(m => m.DevelopHash).FirstAsync()));
    }

    [DbFact]
    public async Task A_developed_picture_that_cannot_be_made_now_is_answered_undeveloped_and_kept_by_nobody()
    {
        using var api = Client(await SignInAsync(_anna));
        var photo = await MediaAsync(api, "IMG_2047.JPG");
        var id = long.Parse(photo.Id, System.Globalization.CultureInfo.InvariantCulture);

        // ThixPhoto developed it on the NAS: the scan reads the sidecar, its developed pictures are made when they are first asked for
        await File.WriteAllTextAsync(Path.Combine(Photos, Summer, "IMG_2047.JPG.xmp"), XmpSidecar.Write(null, PhotoMarks.Empty, new DevelopSettings { Exposure = 0.7 }));
        await ScanAsync();
        var (content, key, _) = await RecordAsync(id);
        Assert.NotNull(key);
        var cache = _factory!.Services.GetRequiredService<ThumbnailCache>();
        var album = await WithDbAsync(db => db.Albums.FirstAsync(a => a.Path == Summer));
        var share = await WithDbAsync(db => ShareService.CreateAsync(db, _anna.Id, new ShareTarget(true, album.Id, album.Name), new ShareInput(null, null, null, false),
            DateOnly.FromDateTime(DateTime.Today)));
        var token = (await WithDbAsync(db => ShareService.GetAsync(db, _anna.Id, false, share.Id!.Value)))!.Token;
        using var web = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var addresses = new[]
        {
            ($"libraries/{Library}/media/{photo.Id}/thumb", ThumbKind.Thumb, api), ($"libraries/{Library}/media/{photo.Id}/preview", ThumbKind.Preview, api),
            ($"/s/{token}/media/{photo.Id}/thumb?v={key![..16]}", ThumbKind.Thumb, web), ($"/s/{token}/media/{photo.Id}/preview?v={key[..16]}", ThumbKind.Preview, web),
        };

        // the original cannot be read just now (the NAS does not answer in time): the picture as it is, marked so and kept by nobody – not under the
        // pictureVersion of the developed one, not by the browser or its service worker
        using (Faults(path => path == $"{Summer}/IMG_2047.JPG" ? new StorageException(StorageError.Timeout) : null))
        {
            foreach (var (address, kind, client) in addresses)
            {
                var response = await client.GetAsync(address);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal("undeveloped", Assert.Single(response.Headers.GetValues(LibraryEndpoints.PictureHeader)));
                Assert.True(response.Headers.CacheControl?.NoStore, address);
                Assert.Null(response.Headers.ETag);
                Assert.Equal(await cache.ReadAsync(content, kind, CancellationToken.None), await response.Content.ReadAsByteArrayAsync());
            }
        }

        // the next request gets the developed picture, which may be kept
        foreach (var (address, kind, client) in addresses)
        {
            var response = await client.GetAsync(address);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.False(response.Headers.Contains(LibraryEndpoints.PictureHeader), address);
            Assert.False(response.Headers.CacheControl?.NoStore ?? false, address);
            Assert.NotNull(response.Headers.ETag);
            Assert.Equal(await cache.ReadAsync(key, kind, CancellationToken.None), await response.Content.ReadAsByteArrayAsync());
        }
    }

    [DbFact]
    public async Task The_picture_version_changes_with_the_pictures_and_never_with_the_marks()
    {
        using var api = Client(await SignInAsync(_anna));
        var photo = await MediaAsync(api, "IMG_2041.JPG");
        var id = long.Parse(photo.Id, System.Globalization.CultureInfo.InvariantCulture);
        static string Short(string text) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

        // a photo as it is: by its content
        var (content, _, _) = await RecordAsync(id);
        Assert.Equal(Short(content), photo.PictureVersion);
        Assert.Contains("\"pictureVersion\":", await api.GetStringAsync($"libraries/{Library}/media?limit=1"), StringComparison.Ordinal);

        // the marks change the version, never the version of the pictures
        var starred = await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/marks", JsonBody(Marks(4, "pick", "green", ["Sommer"], "Am See"))));
        Assert.NotEqual(photo.Version, starred.Version);
        Assert.Equal(photo.PictureVersion, starred.PictureVersion);

        // a development: by the key of its developed pictures; a star after it keeps that
        var developed = await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/develop", JsonBody("""{"exposure":0.3}""")));
        var key = (await RecordAsync(id)).DevelopHash!;
        Assert.Equal(Short(key), developed.PictureVersion);
        Assert.Equal(developed.PictureVersion, (await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/marks", JsonBody(Marks(2))))).PictureVersion);
        Assert.Equal(developed.PictureVersion, (await ReadAsync<MediaDto>(await api.GetAsync($"libraries/{Library}/media/{photo.Id}"))).PictureVersion);

        // the engine draws it otherwise (another key, the same development): another version of the pictures, through the change feed
        var revision = await WithDbAsync(db => AppLibrary.RevisionAsync(db, _storage.Id));
        await WithDbAsync(db => db.Media.Where(m => m.Id == id).ExecuteUpdateAsync(u => u.SetProperty(m => m.DevelopHash, "0123456789abcdef0123456789abcdef")));
        var redrawn = Assert.Single((await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={revision}"))).Items);
        Assert.Equal(Short("0123456789abcdef0123456789abcdef"), redrawn.PictureVersion);

        // no development any more: the picture as it is again
        Assert.Equal(photo.PictureVersion, (await ReadAsync<MediaDto>(await api.PutAsJsonAsync($"libraries/{Library}/media/{photo.Id}/develop", new Develop(), Json))).PictureVersion);
    }

    [DbFact]
    public async Task A_new_key_of_the_developed_pictures_comes_through_the_change_feed_with_another_version()
    {
        using var api = Client(await SignInAsync(_anna));
        var photo = await MediaAsync(api, "IMG_2047.JPG");
        var id = long.Parse(photo.Id, System.Globalization.CultureInfo.InvariantCulture);
        var develop = new Develop { Exposure = 0.3, Grain = 35 };
        var developed = await ReadAsync<MediaDto>(await api.PutAsJsonAsync($"libraries/{Library}/media/{photo.Id}/develop", develop, Json));
        var (content, key, _) = await RecordAsync(id);
        var revision = (await ReadAsync<MediaPage>(await api.GetAsync($"libraries/{Library}/media"))).Revision;

        // only the key of the developed pictures changes (here back to the one of the engine of then): the apps learn of it, with another version
        var keyOfThen = MarksTests.KeyOfTheFirstTools(content, new DevelopSettings { Exposure = 0.3, Grain = 35 });
        Assert.NotEqual(key, keyOfThen);
        await WithDbAsync(db => db.Media.Where(m => m.Id == id).ExecuteUpdateAsync(u => u.SetProperty(m => m.DevelopHash, keyOfThen)));
        var changes = await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={revision}"));
        var then = Assert.Single(changes.Items);
        Assert.Equal(develop, then.Develop);
        Assert.NotEqual(developed.Version, then.Version);

        // its sidecar read again gives the key of now: in the change feed once more, with the version of now
        await WithDbAsync(db => db.Media.Where(m => m.Id == id).ExecuteUpdateAsync(u => u.SetProperty(m => m.SidecarReader, 0)));
        await ScanAsync();
        var now = Assert.Single((await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={changes.Revision}"))).Items);
        Assert.Equal((developed.Version, key), (now.Version, (await RecordAsync(id)).DevelopHash));

        // a photo without a development keeps the version it had before the key was part of it
        var plain = await MediaAsync(api, "P1050101.JPG");
        Assert.Null(plain.Develop);
        Assert.Equal(VersionBefore(await WithDbAsync(db => db.Media.FirstAsync(m => m.FileName == "P1050101.JPG"))), plain.Version);
    }

    /// <summary>The version of a photo as MatPhoto made it before the key of the developed pictures was part of it (the code of then).</summary>
    private static string VersionBefore(Media m)
    {
        var text = string.Join('\n', m.ContentHash, m.Size.ToString(System.Globalization.CultureInfo.InvariantCulture),
            m.FileModified.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture), m.Rating.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ((int)m.Flag).ToString(System.Globalization.CultureInfo.InvariantCulture), ((int)m.Label).ToString(System.Globalization.CultureInfo.InvariantCulture),
            string.Join('\u001f', m.Keywords ?? []), m.Title, m.Caption, m.Creator, m.Copyright, m.Develop, m.Width.ToString(System.Globalization.CultureInfo.InvariantCulture),
            m.Height.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }

    [DbFact]
    public async Task A_raw_with_only_lightrooms_colour_noise_reduction_is_not_developed()
    {
        using var api = Client(await SignInAsync(_anna));
        var photo = await MediaAsync(api, "P1050101.JPG");
        var id = long.Parse(photo.Id, System.Globalization.CultureInfo.InvariantCulture);

        // Lightroom writes its colour noise reduction of 25 into the sidecar of every RAW it saw; nothing else is set
        await File.WriteAllTextAsync(Path.Combine(Photos, Harz, "P1050101.xmp"), """
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
            <rdf:Description rdf:about="" xmlns:crs="http://ns.adobe.com/camera-raw-settings/1.0/" crs:ColorNoiseReduction="25" crs:ColorNoiseReductionDetail="50"
              crs:Sharpness="0"/></rdf:RDF></x:xmpmeta>
            """);
        await ScanAsync();
        Assert.Null((await MediaAsync(api, "P1050101.JPG")).Develop);
        var record = await WithDbAsync(db => db.Media.Where(m => m.Id == id).Select(m => new { m.Develop, m.DevelopHash, m.SidecarReader }).FirstAsync());
        Assert.Equal((null, null, XmpSidecar.ReaderVersion), (record.Develop, record.DevelopHash, record.SidecarReader));

        // a star keeps the 25 in the file, and the photo stays undeveloped
        Assert.Null((await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/marks", JsonBody(Marks(4))))).Develop);
        var own = await File.ReadAllTextAsync(Path.Combine(Photos, Harz, "P1050101.JPG.xmp"));
        foreach (var property in new[] { "crs:ColorNoiseReduction=\"25\"", "crs:ColorNoiseReductionDetail=\"50\"", "xmp:Rating=\"4\"" })
        {
            Assert.Contains(property, own, StringComparison.Ordinal);
        }

        Assert.Null((await RecordAsync(id)).DevelopHash);

        // developed on top of it: the 25 stays and comes with the development, whose key is the one of the basic panel
        var developed = await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photo.Id}/develop", JsonBody("""{"exposure":0.3}""")));
        Assert.Equal(new Develop { Exposure = 0.3, ColorNoiseReduction = 25 }, developed.Develop);
        var (content, key, _) = await RecordAsync(id);
        Assert.Equal(MarksTests.KeyBefore(content, new DevelopSettings { Exposure = 0.3 }), key);
    }

    [DbFact]
    public async Task The_key_of_a_development_follows_the_engine_also_when_its_sidecar_cannot_be_read()
    {
        using var api = Client(await SignInAsync(_anna));
        var photo = await MediaAsync(api, "IMG_2047.JPG");
        var id = long.Parse(photo.Id, System.Globalization.CultureInfo.InvariantCulture);
        var develop = new Develop { Exposure = 0.3, Texture = 20, Grain = 35 };
        Assert.Equal(develop, (await ReadAsync<MediaDto>(await api.PutAsJsonAsync($"libraries/{Library}/media/{photo.Id}/develop", develop, Json))).Develop);

        // the engine draws the grain otherwise than when the new tools came: a key of its own, not the one of then
        var (content, key, _) = await RecordAsync(id);
        var settings = new DevelopSettings { Exposure = 0.3, Texture = 20, Grain = 35 };
        var keyOfThen = MarksTests.KeyOfTheFirstTools(content, settings);
        Assert.Equal(settings.CacheKey(content), key);
        Assert.NotEqual(keyOfThen, key);

        // the record as the build of then left it, and its sidecar broken meanwhile: the development stays, the key becomes the one of now
        await WithDbAsync(db => db.Media.Where(m => m.Id == id).ExecuteUpdateAsync(u => u.SetProperty(m => m.DevelopHash, keyOfThen).SetProperty(m => m.SidecarReader, 0)));
        await File.WriteAllTextAsync(Path.Combine(Photos, Summer, "IMG_2047.JPG.xmp"), "<x:xmpmeta");
        await ScanAsync();
        Assert.Equal(develop, (await MediaAsync(api, "IMG_2047.JPG")).Develop);
        Assert.Equal((key, XmpSidecar.ReaderVersion), ((await RecordAsync(id)).DevelopHash, (await RecordAsync(id)).SidecarReader));
    }

    [DbFact]
    public async Task A_sidecar_another_program_wrote_is_read_by_the_scan()
    {
        using var api = Client(await SignInAsync(_anna));
        var photo = await MediaAsync(api, "P1050101.JPG");
        var revision = (await ReadAsync<MediaPage>(await api.GetAsync($"libraries/{Library}/media"))).Revision;

        // ThixPhoto on another computer writes into the folder on the NAS
        var file = Path.Combine(Photos, Harz, "P1050101.JPG.xmp");
        await File.WriteAllTextAsync(file, XmpSidecar.Write(null, new PhotoMarks { Rating = 5, Label = ColorLabel.Red, Keywords = ["Harz"] }, new DevelopSettings { Grayscale = true }));
        await ScanAsync();
        var changes = await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={revision}"));
        var changed = Assert.Single(changes.Items);
        Assert.Equal(photo.Id, changed.Id);
        Assert.Equal((5, "red", "Harz"), (changed.Marks!.Rating, changed.Marks.Label, changed.Marks.Keywords.Single()));
        Assert.True(changed.Develop!.Grayscale);

        // the sidecar removed: so are the marks
        File.Delete(file);
        await ScanAsync();
        Assert.Equal(0, (await MediaAsync(api, "P1050101.JPG")).Marks!.Rating);
    }

    // ---- albums, moving, the trash, the upload ------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Albums_are_made_renamed_and_trashed_by_their_path()
    {
        using var api = Client(await SignInAsync(_anna));
        var before = await AllMediaAsync(api);
        var revision = (await ReadAsync<MediaPage>(await api.GetAsync($"libraries/{Library}/media"))).Revision;

        Assert.True((await api.PostAsJsonAsync($"libraries/{Library}/albums", new { path = "2026/2026.12.24 Weihnachten" }, Json)).IsSuccessStatusCode);
        Assert.True(Directory.Exists(Path.Combine(Photos, "2026", "2026.12.24 Weihnachten")));
        await ErrorAsync(await api.PostAsJsonAsync($"libraries/{Library}/albums", new { path = "2026/2026.12.24 Weihnachten" }, Json), HttpStatusCode.Conflict);
        Assert.Equal("path", (await ErrorAsync(await api.PostAsJsonAsync($"libraries/{Library}/albums", new { path = "../aus" }, Json), HttpStatusCode.BadRequest)).Field);
        await ErrorAsync(await api.PostAsJsonAsync($"libraries/{Library}/albums", new { path = ".matphoto-trash/x" }, Json), HttpStatusCode.BadRequest);
        Assert.Contains(new AlbumDto("2026/2026.12.24 Weihnachten", 0), await ReadAsync<List<AlbumDto>>(await api.GetAsync($"libraries/{Library}/albums")));

        // a part no file system takes (more than 255 characters): the request is wrong (400), not the storage (500), and nothing is made
        Assert.Equal("path", (await ErrorAsync(await api.PostAsJsonAsync($"libraries/{Library}/albums", new { path = "2027/" + new string('a', 300) }, Json),
            HttpStatusCode.BadRequest)).Field);
        Assert.False(Directory.Exists(Path.Combine(Photos, "2027")));

        // renamed (and moved to another year): the photos keep their ids and come in the change feed with their new album
        const string renamed = "2024/2024.07.14 Sommer am Plöner See";
        Assert.True((await api.PostAsJsonAsync($"libraries/{Library}/albums/rename", new { path = Summer, newPath = renamed }, Json)).IsSuccessStatusCode);
        Assert.True(File.Exists(Path.Combine(Photos, renamed, "IMG_2041.JPG")));
        var changes = await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={revision}"));
        Assert.Equal(before.Where(m => m.AlbumPath == Summer).Select(m => m.Id).Order(), changes.Items.Select(m => m.Id).Order());
        Assert.All(changes.Items, m => Assert.Equal(renamed, m.AlbumPath));
        Assert.Contains(renamed, changes.Albums);
        await ErrorAsync(await api.PostAsJsonAsync($"libraries/{Library}/albums/rename", new { path = renamed, newPath = Harz }, Json), HttpStatusCode.Conflict);
        Assert.Equal("newPath", (await ErrorAsync(await api.PostAsJsonAsync($"libraries/{Library}/albums/rename", new { path = renamed, newPath = renamed + "/Tag 1" }, Json),
            HttpStatusCode.BadRequest)).Field);
        await ErrorAsync(await api.PostAsJsonAsync($"libraries/{Library}/albums/rename", new { path = "gibt es nicht", newPath = "x" }, Json), HttpStatusCode.NotFound);
        Assert.Equal("newPath", (await ErrorAsync(await api.PostAsJsonAsync($"libraries/{Library}/albums/rename", new { path = renamed, newPath = "2024/" + new string('a', 300) }, Json),
            HttpStatusCode.BadRequest)).Field);
        Assert.Equal("newPath", (await ErrorAsync(await api.PostAsJsonAsync($"libraries/{Library}/albums/rename", new { path = renamed, newPath = "2024/" + new string('ü', 200) }, Json),
            HttpStatusCode.BadRequest)).Field); // 200 characters, 400 bytes: too long for ext4, refused as always
        Assert.True(File.Exists(Path.Combine(Photos, renamed, "IMG_2041.JPG")));

        // into the trash: the album and its photos; every photo can come back
        Assert.True((await api.PostAsJsonAsync($"libraries/{Library}/albums/trash", new { path = renamed }, Json)).IsSuccessStatusCode);
        Assert.False(Directory.Exists(Path.Combine(Photos, renamed)));
        var gone = await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={changes.Revision}"));
        Assert.Equal(2, gone.Deleted.Count);
        var trash = await ReadAsync<List<TrashDto>>(await api.GetAsync($"libraries/{Library}/trash"));
        Assert.Equal(2, trash.Count);
        Assert.All(trash, t => Assert.StartsWith(renamed + "/", t.OriginalPath, StringComparison.Ordinal));
        var restored = await ReadAsync<List<MediaDto>>(await api.PostAsJsonAsync($"libraries/{Library}/trash/restore", new { ids = trash.Select(t => t.Id) }, Json));
        Assert.Equal(gone.Deleted.Order(), restored.Select(m => m.Id).Order());
        Assert.All(restored, m => Assert.Equal(renamed, m.AlbumPath));
        Assert.True(File.Exists(Path.Combine(Photos, renamed, "IMG_2047.JPG")));
    }

    [DbFact]
    public async Task Photos_move_between_albums_with_their_sidecars_and_keep_their_ids()
    {
        using var api = Client(await SignInAsync(_anna));
        var photo = await MediaAsync(api, "IMG_2041.JPG");
        await api.PutAsync($"libraries/{Library}/media/{photo.Id}/marks", JsonBody(Marks(5)));

        // a file of the same name is in the album already: " (2)"
        File.Copy(Path.Combine(Photos, Harz, "P1050101.JPG"), Path.Combine(Photos, Harz, "IMG_2041.JPG"));
        var moved = Assert.Single(await ReadAsync<List<MediaDto>>(await api.PostAsJsonAsync($"libraries/{Library}/media/move", new { ids = new[] { photo.Id }, albumPath = Harz }, Json)));
        Assert.Equal((photo.Id, Harz, "IMG_2041 (2).JPG", 5), (moved.Id, moved.AlbumPath, moved.FileName, moved.Marks!.Rating));
        Assert.True(File.Exists(Path.Combine(Photos, Harz, "IMG_2041 (2).JPG.xmp")));
        Assert.False(File.Exists(Path.Combine(Photos, Summer, "IMG_2041.JPG")));
        Assert.False(File.Exists(Path.Combine(Photos, Summer, "IMG_2041.JPG.xmp")));

        // into an album that does not exist yet: it is made
        var again = Assert.Single(await ReadAsync<List<MediaDto>>(await api.PostAsJsonAsync($"libraries/{Library}/media/move", new { ids = new[] { photo.Id }, albumPath = "Neu" }, Json)));
        Assert.Equal("Neu", again.AlbumPath);
        Assert.Contains(await ReadAsync<List<AlbumDto>>(await api.GetAsync($"libraries/{Library}/albums")), a => a.Path == "Neu" && a.PhotoCount == 1);
        await ErrorAsync(await api.PostAsJsonAsync($"libraries/{Library}/media/move", new { ids = new[] { "999999" }, albumPath = "Neu" }, Json), HttpStatusCode.NotFound);

        // into a folder no file system takes (more than 255 characters): 400, and nothing is made
        Assert.Equal("albumPath", (await ErrorAsync(await api.PostAsJsonAsync($"libraries/{Library}/media/move",
            new { ids = new[] { photo.Id }, albumPath = "2027/" + new string('a', 300) }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.False(Directory.Exists(Path.Combine(Photos, "2027")));
        Assert.Equal("Neu", (await AllMediaAsync(api)).Single(m => m.Id == photo.Id).AlbumPath);
    }

    /// <summary>A scan makes an album of every folder with photos, also of one MatPhoto would never name so; the apps list it and send that name back.</summary>
    [DbFact]
    public async Task An_album_a_scan_made_is_filled_renamed_and_trashed_whatever_its_name()
    {
        // two spaces, as a person typed them on the NAS; elsewhere than on Windows, which takes them off, a dot at the end and a colon
        var odd = OperatingSystem.IsWindows() ? "2019/Reisen  2019" : "2019/Urlaub 24.12.";
        var other = OperatingSystem.IsWindows() ? "2018/Oma  80" : "2018/Oma: 80";
        Picture(Path.Combine(Photos, odd, "DSC_0100.JPG"), "#ff2040-#20ffa0", new DateTime(2019, 12, 24, 12, 0, 0));
        Picture(Path.Combine(Photos, other, "DSC_0080.JPG"), "#20ff40-#a020ff", new DateTime(2018, 3, 1, 12, 0, 0));
        await ScanAsync();
        using var api = Client(await SignInAsync(_anna));
        Assert.Contains(new AlbumDto(odd, 1), await ReadAsync<List<AlbumDto>>(await api.GetAsync($"libraries/{Library}/albums")));

        // a photo moved into it, one uploaded into it
        var photo = await MediaAsync(api, "IMG_2041.JPG");
        var moved = Assert.Single(await ReadAsync<List<MediaDto>>(await api.PostAsJsonAsync($"libraries/{Library}/media/move", new { ids = new[] { photo.Id }, albumPath = odd }, Json)));
        Assert.Equal((photo.Id, odd), (moved.Id, moved.AlbumPath));
        Assert.True(File.Exists(Path.Combine(Photos, odd, "IMG_2041.JPG")));
        var source = Path.Combine(_root, "card", "DSC_0101.JPG");
        Picture(source, "#101010-#f0f0f0", new DateTime(2019, 12, 25, 9, 0, 0));
        await using (var stream = File.OpenRead(source))
        {
            using var content = new MultipartFormDataContent
            {
                { new StringContent(odd), "albumPath" },
                { new StringContent("2019-12-25T09:00:00.0000000Z"), "modified" },
                { new StreamContent(stream), "file", "DSC_0101.JPG" },
            };
            Assert.Equal(odd, (await ReadAsync<MediaDto>(await api.PostAsync($"libraries/{Library}/media", content))).AlbumPath);
        }

        // an album inside it is made and renamed
        Assert.True((await api.PostAsJsonAsync($"libraries/{Library}/albums", new { path = odd + "/Tag 1" }, Json)).IsSuccessStatusCode);
        Assert.True((await api.PostAsJsonAsync($"libraries/{Library}/albums/rename", new { path = odd + "/Tag 1", newPath = odd + "/Tag eins" }, Json)).IsSuccessStatusCode);
        Assert.True(Directory.Exists(Path.Combine(Photos, odd, "Tag eins")));

        // a new album still gets no such name, also not inside it, and no path leaves the library
        Assert.Equal("path", (await ErrorAsync(await api.PostAsJsonAsync($"libraries/{Library}/albums", new { path = "2019/Ostern  2019" }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("albumPath", (await ErrorAsync(await api.PostAsJsonAsync($"libraries/{Library}/media/move",
            new { ids = new[] { photo.Id }, albumPath = odd + "/Tag  2" }, Json), HttpStatusCode.BadRequest)).Field);
        await ErrorAsync(await api.PostAsJsonAsync($"libraries/{Library}/media/move", new { ids = new[] { photo.Id }, albumPath = odd + "/../../../aus" }, Json), HttpStatusCode.BadRequest);

        // renamed to a name of MatPhoto's; the other one goes into the trash
        const string renamed = "2019/2019.12.24 Weihnachtsurlaub";
        Assert.True((await api.PostAsJsonAsync($"libraries/{Library}/albums/rename", new { path = odd, newPath = renamed }, Json)).IsSuccessStatusCode);
        Assert.True(File.Exists(Path.Combine(Photos, renamed, "DSC_0100.JPG")));
        Assert.True((await api.PostAsJsonAsync($"libraries/{Library}/albums/trash", new { path = other }, Json)).IsSuccessStatusCode);
        Assert.False(File.Exists(Path.Combine(Photos, other, "DSC_0080.JPG")));
        Assert.DoesNotContain(await ReadAsync<List<AlbumDto>>(await api.GetAsync($"libraries/{Library}/albums")), a => a.Path == other || a.Path == odd);
    }

    /// <summary>An empty album that is gone has no photo and no name in the change feed: the feed says that the albums changed.</summary>
    [DbFact]
    public async Task The_change_feed_says_that_an_empty_album_is_gone()
    {
        using var api = Client(await SignInAsync(_anna));
        Assert.True((await api.PostAsJsonAsync($"libraries/{Library}/albums", new { path = "Leer" }, Json)).IsSuccessStatusCode);
        var revision = (await ReadAsync<MediaPage>(await api.GetAsync($"libraries/{Library}/media"))).Revision;
        Assert.False((await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={revision}"))).AlbumsChanged);

        Assert.True((await api.PostAsJsonAsync($"libraries/{Library}/albums/trash", new { path = "Leer" }, Json)).IsSuccessStatusCode);
        var changes = await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={revision}"));
        Assert.True(changes.AlbumsChanged);
        Assert.Empty(changes.Items);
        Assert.Empty(changes.Albums);
        Assert.DoesNotContain(await ReadAsync<List<AlbumDto>>(await api.GetAsync($"libraries/{Library}/albums")), a => a.Path == "Leer");
    }

    [DbFact]
    public async Task The_trash_lists_restores_and_empties()
    {
        using var api = Client(await SignInAsync(_anna));
        var photo = await MediaAsync(api, "IMG_2047.JPG");
        await api.PutAsync($"libraries/{Library}/media/{photo.Id}/marks", JsonBody(Marks(2)));
        var revision = (await ReadAsync<MediaPage>(await api.GetAsync($"libraries/{Library}/media"))).Revision;

        Assert.True((await api.PostAsJsonAsync($"libraries/{Library}/media/trash", new { ids = new[] { photo.Id } }, Json)).IsSuccessStatusCode);
        Assert.False(File.Exists(Path.Combine(Photos, Summer, "IMG_2047.JPG")));
        Assert.Equal(photo.Id, Assert.Single((await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={revision}"))).Deleted));
        var item = Assert.Single(await ReadAsync<List<TrashDto>>(await api.GetAsync($"libraries/{Library}/trash")));
        Assert.Equal(($"{Summer}/IMG_2047.JPG", "IMG_2047.JPG", photo.Size, "photo"), (item.OriginalPath, item.FileName, item.Size, item.Kind));

        // back where it was, with its id and its marks (the sidecar went with it)
        var restored = Assert.Single(await ReadAsync<List<MediaDto>>(await api.PostAsJsonAsync($"libraries/{Library}/trash/restore", new { ids = new[] { item.Id } }, Json)));
        Assert.Equal((photo.Id, Summer, "IMG_2047.JPG", 2), (restored.Id, restored.AlbumPath, restored.FileName, restored.Marks!.Rating));
        Assert.True(File.Exists(Path.Combine(Photos, Summer, "IMG_2047.JPG.xmp")));
        Assert.Empty(await ReadAsync<List<TrashDto>>(await api.GetAsync($"libraries/{Library}/trash")));

        // emptied: the files are gone for good
        await api.PostAsJsonAsync($"libraries/{Library}/media/trash", new { ids = new[] { photo.Id } }, Json);
        Assert.True((await api.PostAsJsonAsync($"libraries/{Library}/trash/empty", new { }, Json)).IsSuccessStatusCode);
        Assert.Empty(await ReadAsync<List<TrashDto>>(await api.GetAsync($"libraries/{Library}/trash")));
        var trashFolder = Path.Combine(Photos, MediaFormats.TrashFolder);
        Assert.True(!Directory.Exists(trashFolder) || Directory.GetFiles(trashFolder, "*", SearchOption.AllDirectories).Length == 0);
    }

    /// <summary>An app that stops waiting while a trash is emptied (a locked phone): the rest goes all the same, nothing stays listed whose file is gone.</summary>
    [DbFact]
    public async Task The_trash_is_emptied_to_its_end_also_when_the_app_no_longer_waits()
    {
        using var api = Client(await SignInAsync(_anna));
        var photos = await AllMediaAsync(api);
        Assert.True((await api.PostAsJsonAsync($"libraries/{Library}/media/trash", new { ids = photos.Select(p => p.Id) }, Json)).IsSuccessStatusCode);
        Assert.Equal(photos.Count, (await ReadAsync<List<TrashDto>>(await api.GetAsync($"libraries/{Library}/trash"))).Count);

        using var left = new CancellationTokenSource();
        using (Wrap(inner => new Faulty(inner, _ => null, deleting: _ => left.Cancel())))
        {
            var connections = _factory!.Services.GetRequiredService<StorageConnections>();
            var emptied = await WithDbAsync(db => TrashService.EmptyAsync(db, connections, _anna.Id, _storage.Id, left.Token));
            Assert.Equal((true, photos.Count), (emptied.Ok, emptied.Value));
        }

        Assert.True(left.IsCancellationRequested);
        Assert.Empty(await ReadAsync<List<TrashDto>>(await api.GetAsync($"libraries/{Library}/trash")));
        var trashFolder = Path.Combine(Photos, MediaFormats.TrashFolder);
        Assert.True(!Directory.Exists(trashFolder) || Directory.GetFiles(trashFolder, "*", SearchOption.AllDirectories).Length == 0);
    }

    [DbFact]
    public async Task An_upload_is_imported_into_its_album()
    {
        using var api = Client(await SignInAsync(_anna));
        var source = Path.Combine(_root, "card", "DSC_0001.JPG");
        Picture(source, "#ffffff-#000000", new DateTime(2026, 12, 24, 18, 0, 0));
        var modified = new DateTimeOffset(2026, 12, 24, 18, 0, 5, TimeSpan.Zero);
        var revision = (await ReadAsync<MediaPage>(await api.GetAsync($"libraries/{Library}/media"))).Revision;

        // the request of ThixPhoto's UploadAsync
        await using var stream = File.OpenRead(source);
        using var content = new MultipartFormDataContent
        {
            { new StringContent("2026/2026.12.24 Weihnachten"), "albumPath" },
            { new StringContent(modified.UtcDateTime.ToString("O")), "modified" },
            { new StreamContent(stream), "file", "DSC_0001.JPG" },
        };
        var media = await ReadAsync<MediaDto>(await api.PostAsync($"libraries/{Library}/media", content));
        Assert.Equal(("2026/2026.12.24 Weihnachten", "DSC_0001.JPG", new DateTime(2026, 12, 24, 18, 0, 0)), (media.AlbumPath, media.FileName, media.TakenDate));
        var target = Path.Combine(Photos, "2026", "2026.12.24 Weihnachten", "DSC_0001.JPG");
        Assert.Equal(await File.ReadAllBytesAsync(source), await File.ReadAllBytesAsync(target));
        Assert.Equal(modified.UtcDateTime, File.GetLastWriteTimeUtc(target));
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(source))), media.ContentHash);
        Assert.Equal(media.ContentHash, (await MediaAsync(api, "DSC_0001.JPG")).ContentHash);
        Assert.Contains(media.Id, (await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={revision}"))).Items.Select(m => m.Id));
        Assert.Equal(200, (int)(await api.GetAsync($"libraries/{Library}/media/{media.Id}/thumb")).StatusCode);

        // a scan finds nothing new or changed
        await ScanAsync();
        Assert.Equal(4, (await AllMediaAsync(api)).Count);

        using var text = new MultipartFormDataContent { { new StringContent("2026"), "albumPath" }, { new StringContent("hello"), "file", "notes.txt" } };
        Assert.Equal("file", (await ErrorAsync(await api.PostAsync($"libraries/{Library}/media", text), HttpStatusCode.BadRequest)).Field);

        // into a folder no file system takes (more than 255 characters): 400 on the album, and nothing is made
        await using var second = File.OpenRead(source);
        using var tooLong = new MultipartFormDataContent
        {
            { new StringContent("2027/" + new string('a', 300)), "albumPath" },
            { new StreamContent(second), "file", "DSC_0002.JPG" },
        };
        Assert.Equal("albumPath", (await ErrorAsync(await api.PostAsync($"libraries/{Library}/media", tooLong), HttpStatusCode.BadRequest)).Field);
        Assert.False(Directory.Exists(Path.Combine(Photos, "2027")));
    }

    /// <summary>The request of ThixPhoto's import: the text fields, the file, then its sidecar (optional).</summary>
    private static MultipartFormDataContent Upload(string album, byte[] file, string fileName, string? sidecar = null, string? sidecarName = null, string? duplicates = null)
    {
        var content = new MultipartFormDataContent { { new StringContent(album), "albumPath" } };
        if (duplicates is not null)
        {
            content.Add(new StringContent(duplicates), "duplicates");
        }

        content.Add(new ByteArrayContent(file), "file", fileName);
        if (sidecar is not null)
        {
            content.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(sidecar)), "sidecar", sidecarName ?? fileName + ".xmp");
        }

        return content;
    }

    [DbFact]
    public async Task An_upload_carries_its_sidecar_and_a_duplicate_is_answered_with_the_photo_there()
    {
        using var api = Client(await SignInAsync(_anna));
        var source = Path.Combine(_root, "card", "IMG_1.JPG");
        Picture(source, "#ff0000-#00ff00", new DateTime(2026, 8, 1, 12, 0, 0));
        var bytes = await File.ReadAllBytesAsync(source);
        var sidecar = XmpSidecar.Write(null, new PhotoMarks { Rating = 4, Keywords = ["Strand"] }, new DevelopSettings { Exposure = 0.5 });

        // with Adobe's name of the sidecar: written beside the file under MatPhoto's name, its marks in the answer
        using (var content = Upload("2026/2026.08.01 Meer", bytes, "IMG_1.JPG", sidecar, "IMG_1.xmp"))
        {
            var response = await api.PostAsync($"libraries/{Library}/media", content);
            Assert.False(response.Headers.Contains(AppApiEndpoints.DuplicateHeader));
            var media = await ReadAsync<MediaDto>(response);
            Assert.Equal((4, "Strand", 0.5), (media.Marks!.Rating, media.Marks.Keywords.Single(), media.Develop!.Exposure));
            Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), media.ContentHash);
        }

        var folder = Path.Combine(Photos, "2026", "2026.08.01 Meer");
        Assert.True(File.Exists(Path.Combine(folder, "IMG_1.JPG.xmp")));
        var first = await MediaAsync(api, "IMG_1.JPG");

        // a scan agrees: the sidecar counts as read, nothing changes
        var revision = (await ReadAsync<MediaPage>(await api.GetAsync($"libraries/{Library}/media"))).Revision;
        await ScanAsync();
        Assert.Empty((await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={revision}"))).Items);
        Assert.Equal((4, first.Version), ((await MediaAsync(api, "IMG_1.JPG")).Marks!.Rating, (await MediaAsync(api, "IMG_1.JPG")).Version));

        // the same file again, into another album and with another sidecar: the photo there, nothing written
        using (var again = Upload("2026/2026.08.02 Anders", bytes, "IMG_1.JPG", XmpSidecar.Write(null, new PhotoMarks { Rating = 1 }, DevelopSettings.Default)))
        {
            var response = await api.PostAsync($"libraries/{Library}/media", again);
            Assert.Equal("true", Assert.Single(response.Headers.GetValues(AppApiEndpoints.DuplicateHeader)));
            var duplicate = await ReadAsync<MediaDto>(response);
            Assert.Equal((first.Id, "2026/2026.08.01 Meer", 4), (duplicate.Id, duplicate.AlbumPath, duplicate.Marks!.Rating));
        }

        Assert.False(Directory.Exists(Path.Combine(Photos, "2026", "2026.08.02 Anders")));
        Assert.False(File.Exists(Path.Combine(folder, "IMG_1 (2).JPG")));
        Assert.Equal(4, (await MediaAsync(api, "IMG_1.JPG")).Marks!.Rating);

        // duplicates=keep: the person chose to import it again
        using (var keep = Upload("2026/2026.08.01 Meer", bytes, "IMG_1.JPG", duplicates: "keep"))
        {
            var response = await api.PostAsync($"libraries/{Library}/media", keep);
            Assert.False(response.Headers.Contains(AppApiEndpoints.DuplicateHeader));
            var kept = await ReadAsync<MediaDto>(response);
            Assert.NotEqual(first.Id, kept.Id);
            Assert.Equal("IMG_1 (2).JPG", kept.FileName);
        }

        Assert.True(File.Exists(Path.Combine(folder, "IMG_1 (2).JPG")));

        // a sidecar that is no XMP, or one with a DTD: 400 on the sidecar, nothing written
        var other = Path.Combine(_root, "card", "IMG_2.JPG");
        Picture(other, "#0000ff-#ffff00", new DateTime(2026, 8, 1, 13, 0, 0));
        var otherBytes = await File.ReadAllBytesAsync(other);
        foreach (var broken in new[] { "no xml at all <", "<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY a \"b\">]><x>&a;</x>" })
        {
            using var bad = Upload("2026/2026.08.01 Meer", otherBytes, "IMG_2.JPG", broken);
            Assert.Equal("sidecar", (await ErrorAsync(await api.PostAsync($"libraries/{Library}/media", bad), HttpStatusCode.BadRequest)).Field);
        }

        using (var large = Upload("2026/2026.08.01 Meer", otherBytes, "IMG_2.JPG", sidecar + new string(' ', 2 * 1024 * 1024)))
        {
            Assert.Equal("sidecar", (await ErrorAsync(await api.PostAsync($"libraries/{Library}/media", large), HttpStatusCode.BadRequest)).Field);
        }

        Assert.False(File.Exists(Path.Combine(folder, "IMG_2.JPG")));
    }

    // ---- collections -------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Collections_manual_and_smart()
    {
        using var api = Client(await SignInAsync(_anna));
        var photos = await AllMediaAsync(api);
        var revision = (await ReadAsync<MediaPage>(await api.GetAsync($"libraries/{Library}/media"))).Revision;
        var book = Guid.NewGuid().ToString("D");
        var collection = new CollectionDto(book, "Fotobuch 2025", "Für Oma", [photos[2].Id, photos[0].Id], null, DateTimeOffset.UtcNow);
        Assert.True((await api.PutAsJsonAsync($"libraries/{Library}/collections/{book}", collection, Json)).IsSuccessStatusCode);

        var smart = Guid.NewGuid().ToString("D");
        var filter = new Filter { MinRating = 4, Flag = Flag.Pick, Label = Label.Green, TakenFrom = new DateOnly(2024, 1, 1) };
        Assert.True((await api.PutAsJsonAsync($"libraries/{Library}/collections/{smart}", new CollectionDto(smart, "Die besten", "", [], filter, DateTimeOffset.UtcNow), Json))
            .IsSuccessStatusCode);
        var raw = await api.GetStringAsync($"libraries/{Library}/collections");
        Assert.Contains("\"flag\":\"pick\"", raw, StringComparison.Ordinal);
        Assert.Contains("\"takenFrom\":\"2024-01-01\"", raw, StringComparison.Ordinal);

        var listed = await ReadAsync<List<CollectionDto>>(await api.GetAsync($"libraries/{Library}/collections"));
        var manual = listed.Single(c => c.Id == book);
        Assert.Equal(("Fotobuch 2025", "Für Oma"), (manual.Name, manual.Description));
        Assert.Equal([photos[2].Id, photos[0].Id], manual.MediaIds);
        Assert.Equal(filter, listed.Single(c => c.Id == smart).SmartFilter);
        Assert.True((await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={revision}"))).CollectionsChanged);

        // replaced: the photos as the device sends them; the smart list shows in the web what matches
        Assert.True((await api.PutAsJsonAsync($"libraries/{Library}/collections/{book}", collection with { Name = "Fotobuch", MediaIds = [photos[1].Id] }, Json)).IsSuccessStatusCode);
        var again = (await ReadAsync<List<CollectionDto>>(await api.GetAsync($"libraries/{Library}/collections"))).Single(c => c.Id == book);
        Assert.Equal(("Fotobuch", photos[1].Id), (again.Name, again.MediaIds.Single()));

        await api.PutAsync($"libraries/{Library}/media/{photos[0].Id}/marks", JsonBody(Marks(5, "pick", "green")));
        var listId = await WithDbAsync(db => db.Collections.Where(c => c.Uid == Guid.Parse(smart)).Select(c => c.Id).FirstAsync());
        var web = await WithDbAsync(db => LibraryService.BucketsAsync(db, _anna.Id, new MediaScope("list", listId)));
        Assert.Equal(1, Assert.Single(web!).Count);

        Assert.True((await api.DeleteAsync($"libraries/{Library}/collections/{book}")).IsSuccessStatusCode);
        Assert.DoesNotContain(await ReadAsync<List<CollectionDto>>(await api.GetAsync($"libraries/{Library}/collections")), c => c.Id == book);
        await ErrorAsync(await api.DeleteAsync($"libraries/{Library}/collections/{book}"), HttpStatusCode.NotFound);
        Assert.Equal("id", (await ErrorAsync(await api.PutAsJsonAsync($"libraries/{Library}/collections/abc", collection, Json), HttpStatusCode.BadRequest)).Field);
    }

    /// <summary>A list made in the web belongs to no library: the apps have it with the photos of theirs, change only those and learn of every change of it.</summary>
    [DbFact]
    public async Task A_list_made_in_the_web_is_there_in_the_apps()
    {
        using var api = Client(await SignInAsync(_anna));
        var photos = await AllMediaAsync(api);
        long Number(string id) => long.Parse(id, System.Globalization.CultureInfo.InvariantCulture);
        async Task<long> RevisionAsync() => (await ReadAsync<MediaPage>(await api.GetAsync($"libraries/{Library}/media"))).Revision;
        async Task<bool> ListsChangedAsync(long since) => (await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={since}"))).CollectionsChanged;
        async Task<List<CollectionDto>> ListsAsync(HttpClient client) => await ReadAsync<List<CollectionDto>>(await client.GetAsync($"libraries/{Library}/collections"));

        // a second library of Anna's with one photo
        var garden = Path.Combine(_root, "garten");
        Picture(Path.Combine(garden, "Beete", "G_0001.JPG"), "#10ff40-#401080", new DateTime(2025, 6, 1, 8, 0, 0));
        var second = await WithDbAsync(async db =>
        {
            var storage = new Storage { Name = "Garten", Kind = StorageKind.Local, RootPath = garden, ForEveryone = false, IsLibrary = true };
            db.Storages.Add(storage);
            await db.SaveChangesAsync();
            db.StorageAccess.Add(new StorageAccessEntry { StorageId = storage.Id, UserId = _anna.Id, Role = AccessRole.Editor });
            await db.SaveChangesAsync();
            return storage.Id;
        });
        Assert.Equal("done", (await _factory!.Services.GetRequiredService<LibraryScanner>().ScanAsync(second, CancellationToken.None)).Phase);
        var elsewhere = await WithDbAsync(db => db.Media.Where(m => m.StorageId == second).Select(m => m.Id).SingleAsync());

        // made in the web and still empty: it is there
        var revision = await RevisionAsync();
        var (list, errors) = await WithDbAsync(db => CollectionService.SaveAsync(db, _anna.Id, null, new CollectionInput("Fotobuch", null, null, false, null)));
        Assert.Empty(errors);
        Assert.True(await ListsChangedAsync(revision));
        var made = Assert.Single(await ListsAsync(api));
        Assert.Equal(("Fotobuch", 0), (made.Name, made.MediaIds.Count));

        // photos of both libraries put on it in the web: the app hears of it and gets those of its library
        revision = await RevisionAsync();
        Assert.Equal(2, await WithDbAsync(db => CollectionService.AddAsync(db, _anna.Id, list!.Value, [Number(photos[0].Id), elsewhere])));
        Assert.True(await ListsChangedAsync(revision));
        Assert.Equal([photos[0].Id], Assert.Single(await ListsAsync(api)).MediaIds);

        // replaced by the app: the photo of the other library stays on it
        Assert.True((await api.PutAsJsonAsync($"libraries/{Library}/collections/{made.Id}", made with { MediaIds = [photos[1].Id] }, Json)).IsSuccessStatusCode);
        var items = await WithDbAsync(db => db.CollectionItems.Where(i => i.CollectionId == list!.Value).Select(i => i.MediaId).ToListAsync());
        Assert.Equal(new[] { Number(photos[1].Id), elsewhere }.Order(), items.Order());

        // nobody else sees a list that is not shared; shared and no longer shared, both are told
        using var ben = Client(await SignInAsync(_ben));
        Assert.Empty(await ListsAsync(ben));
        await WithDbAsync(db => CollectionService.SaveAsync(db, _anna.Id, list, new CollectionInput("Fotobuch", null, null, true, null)));
        Assert.Single(await ListsAsync(ben));
        revision = await RevisionAsync();
        await WithDbAsync(db => CollectionService.SaveAsync(db, _anna.Id, list, new CollectionInput("Fotobuch", null, null, false, null)));
        Assert.True((await ReadAsync<Changes>(await ben.GetAsync($"libraries/{Library}/changes?since={revision}"))).CollectionsChanged);
        Assert.Empty(await ListsAsync(ben));

        // taken off in the web: only a photo of the other library is left on it, so this library has no such list
        revision = await RevisionAsync();
        Assert.Equal(1, await WithDbAsync(db => CollectionService.RemoveAsync(db, _anna.Id, list!.Value, [Number(photos[1].Id)])));
        Assert.True(await ListsChangedAsync(revision));
        Assert.Empty(await ListsAsync(api));
    }

    // ---- permissions -------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_viewer_reads_but_every_change_is_403_and_a_stranger_sees_nothing()
    {
        using var ben = Client(await SignInAsync(_ben));
        var library = Assert.Single(await ReadAsync<List<LibraryDto>>(await ben.GetAsync("libraries")));
        Assert.False(library.CanWrite);
        var photo = await MediaAsync(ben, "IMG_2041.JPG");
        Assert.Equal(HttpStatusCode.OK, (await ben.GetAsync($"libraries/{Library}/media/{photo.Id}/thumb")).StatusCode);

        await ErrorAsync(await ben.PutAsync($"libraries/{Library}/media/{photo.Id}/marks", JsonBody(Marks(5))), HttpStatusCode.Forbidden);
        await ErrorAsync(await ben.PutAsJsonAsync($"libraries/{Library}/media/{photo.Id}/develop", new Develop { Exposure = 1 }, Json), HttpStatusCode.Forbidden);
        await ErrorAsync(await ben.PostAsJsonAsync($"libraries/{Library}/albums", new { path = "Neu" }, Json), HttpStatusCode.Forbidden);
        await ErrorAsync(await ben.PostAsJsonAsync($"libraries/{Library}/albums/rename", new { path = Summer, newPath = "x" }, Json), HttpStatusCode.Forbidden);
        await ErrorAsync(await ben.PostAsJsonAsync($"libraries/{Library}/albums/trash", new { path = Summer }, Json), HttpStatusCode.Forbidden);
        await ErrorAsync(await ben.PostAsJsonAsync($"libraries/{Library}/media/move", new { ids = new[] { photo.Id }, albumPath = Harz }, Json), HttpStatusCode.Forbidden);
        await ErrorAsync(await ben.PostAsJsonAsync($"libraries/{Library}/media/trash", new { ids = new[] { photo.Id } }, Json), HttpStatusCode.Forbidden);
        await ErrorAsync(await ben.PostAsJsonAsync($"libraries/{Library}/trash/restore", new { ids = new[] { "1" } }, Json), HttpStatusCode.Forbidden);
        await ErrorAsync(await ben.PostAsJsonAsync($"libraries/{Library}/trash/empty", new { }, Json), HttpStatusCode.Forbidden);
        var id = Guid.NewGuid().ToString("D");
        await ErrorAsync(await ben.PutAsJsonAsync($"libraries/{Library}/collections/{id}", new CollectionDto(id, "x", "", [], null, DateTimeOffset.UtcNow), Json), HttpStatusCode.Forbidden);
        using var upload = new MultipartFormDataContent { { new StringContent("Neu"), "albumPath" }, { new ByteArrayContent([1, 2, 3]), "file", "a.jpg" } };
        await ErrorAsync(await ben.PostAsync($"libraries/{Library}/media", upload), HttpStatusCode.Forbidden);
        Assert.False(File.Exists(Path.Combine(Photos, Summer, "IMG_2041.JPG.xmp")));
        Assert.True(File.Exists(Path.Combine(Photos, Summer, "IMG_2041.JPG")));

        using var carl = Client(await SignInAsync(_carl));
        Assert.Empty(await ReadAsync<List<LibraryDto>>(await carl.GetAsync("libraries")));
        await ErrorAsync(await carl.GetAsync($"libraries/{Library}/media"), HttpStatusCode.NotFound);
        await ErrorAsync(await carl.GetAsync($"libraries/{Library}/media/{photo.Id}/original"), HttpStatusCode.NotFound);
        await ErrorAsync(await carl.PutAsync($"libraries/{Library}/media/{photo.Id}/marks", JsonBody(Marks(5))), HttpStatusCode.NotFound);
    }

    // ---- the web ---------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task The_web_sets_marks_for_a_selection_and_filters_by_them()
    {
        var ids = await WithDbAsync(db => db.Media.OrderByDescending(m => m.Path).Select(m => m.Id).ToListAsync());
        var (changed, refused, errors) = await WithDbAsync(db => MarkService.ChangeManyAsync(db, _factory!.Services.GetRequiredService<StorageConnections>(),
            _anna.Id, ids.Take(2).ToList(), m => m with { Rating = 3, Label = ColorLabel.Blue, Keywords = [.. m.Keywords, "Urlaub|See"] }));
        Assert.Equal((2, 0), (changed, refused));
        Assert.Empty(errors);
        Assert.Contains("Urlaub|See", await File.ReadAllTextAsync(Path.Combine(Photos, Harz, "P1050101.JPG.xmp")));

        // a viewer changes nothing
        var viewer = await WithDbAsync(db => MarkService.ChangeManyAsync(db, _factory!.Services.GetRequiredService<StorageConnections>(),
            _ben.Id, ids, m => m with { Rating = 1 }));
        Assert.Equal((0, 3), (viewer.Changed, viewer.Refused));

        var filtered = await WithDbAsync(db => LibraryService.BucketsAsync(db, _anna.Id, MediaScope.All, default, new MarkFilter { MinRating = 3, Label = ColorLabel.Blue }));
        Assert.Equal(2, filtered!.Sum(b => b.Count));
        var keyword = await WithDbAsync(db => LibraryService.BucketsAsync(db, _anna.Id, MediaScope.All, default, new MarkFilter { Keyword = "urlaub" }));
        Assert.Equal(2, keyword!.Sum(b => b.Count));
        var search = await WithDbAsync(db => LibraryService.BucketsAsync(db, _anna.Id, new MediaScope("search", Value: "urlaub")));
        Assert.Equal(2, search!.Sum(b => b.Count));
        Assert.Equal(["Urlaub|See"], await WithDbAsync(db => LibraryService.KeywordsAsync(db, _anna.Id, "url")));
        var none = await WithDbAsync(db => LibraryService.BucketsAsync(db, _anna.Id, MediaScope.All, default, new MarkFilter { Flag = PhotoFlag.Pick }));
        Assert.Empty(none!);
    }

    // ---- MatPhoto for iOS: favourites, people, the import, Explore -------------------------------------------------------------------------------

    /// <summary>A second library only Anna sees, with one photo of 2026 (scanned).</summary>
    private async Task<(Storage Storage, long Photo)> PrivateLibraryAsync()
    {
        var folder = Path.Combine(_root, "privat");
        Picture(Path.Combine(folder, "2026", "SECRET.JPG"), "#e0e0e0-#101010", new DateTime(2026, 1, 1, 9, 0, 0));
        var storage = new Storage { Name = "Privat", Kind = StorageKind.Local, RootPath = folder, ForEveryone = false, IsLibrary = true };
        await WithDbAsync(async db =>
        {
            db.Storages.Add(storage);
            await db.SaveChangesAsync();
            db.StorageAccess.Add(new StorageAccessEntry { StorageId = storage.Id, UserId = _anna.Id, Role = AccessRole.Editor });
            return await db.SaveChangesAsync();
        });
        Assert.Equal("done", (await _factory!.Services.GetRequiredService<LibraryScanner>().ScanAsync(storage.Id, CancellationToken.None)).Phase);
        return (storage, await WithDbAsync(db => db.Media.Where(m => m.StorageId == storage.Id).Select(m => m.Id).SingleAsync()));
    }

    private async Task<Dictionary<string, long>> PhotoIdsAsync() =>
        await WithDbAsync(db => db.Media.Where(m => m.StorageId == _storage.Id).ToDictionaryAsync(m => m.FileName, m => m.Id));

    private void Faces(bool on) => _factory!.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting { FacesEnabled = on });

    [DbFact]
    public async Task A_favorite_is_the_accounts_comes_with_every_photo_and_through_the_change_feed()
    {
        using var api = Client(await SignInAsync(_anna));
        using var viewer = Client(await SignInAsync(_ben));
        var photo = await MediaAsync(api, "IMG_2041.JPG");
        var harz = await MediaAsync(api, "P1050101.JPG");
        Assert.False(photo.Favorite);
        var since = (await ReadAsync<MediaPage>(await api.GetAsync($"libraries/{Library}/media"))).Revision;
        var url = $"libraries/{Library}/media/{photo.Id}/favorite";

        // set: the answer, the page, one photo and the change feed say it; the version is the same for every account
        var set = await ReadAsync<MediaDto>(await api.PutAsync(url, JsonBody("""{"favorite":true}""")));
        Assert.True(set.Favorite);
        Assert.Equal(photo.Version, set.Version);
        Assert.True((await MediaAsync(api, "IMG_2041.JPG")).Favorite);
        Assert.False((await MediaAsync(api, "IMG_2047.JPG")).Favorite);
        Assert.True((await ReadAsync<MediaDto>(await api.GetAsync($"libraries/{Library}/media/{photo.Id}"))).Favorite);
        var changes = await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={since}"));
        Assert.True(Assert.Single(changes.Items, m => m.Id == photo.Id).Favorite);
        Assert.Single(changes.Items);
        Assert.True(changes.Revision > since);
        Assert.Equal(1, (await WithDbAsync(db => LibraryService.BucketsAsync(db, _anna.Id, new MediaScope("favorites"))))!.Sum(b => b.Count));

        // the heart is the account's: Ben gets the photo in his feed without one, and a Viewer may set his own
        Assert.False(Assert.Single((await ReadAsync<Changes>(await viewer.GetAsync($"libraries/{Library}/changes?since={since}"))).Items).Favorite);
        Assert.False((await MediaAsync(viewer, "IMG_2041.JPG")).Favorite);
        Assert.True((await ReadAsync<MediaDto>(await viewer.PutAsync(url, JsonBody("""{"Favorite":true}""")))).Favorite);
        Assert.True(await WithDbAsync(db => db.Favorites.AnyAsync(f => f.UserId == _ben.Id && f.MediaId == long.Parse(photo.Id))));

        // taken away: through the feed again; the web's heart too
        since = changes.Revision;
        Assert.False((await ReadAsync<MediaDto>(await api.PutAsync(url, JsonBody("""{"favorite":false}""")))).Favorite);
        changes = await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={since}"));
        Assert.False(Assert.Single(changes.Items).Favorite);
        since = changes.Revision;
        await WithDbAsync(db => LibraryService.SetFavoriteAsync(db, _anna.Id, [long.Parse(harz.Id)], true));
        changes = await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={since}"));
        var hearted = Assert.Single(changes.Items);
        Assert.Equal((harz.Id, true), (hearted.Id, hearted.Favorite == true));
        Assert.Equal(harz.Version, hearted.Version);

        // a body that says no flag: 400 on the field; a photo nobody of the account sees: 404
        foreach (var body in new[] { """{"favorite":"ja"}""", "{}", "[true]", "true", "kein JSON", """{"favorite":true,"FAVORITE":false}""" })
        {
            Assert.Equal("favorite", (await ErrorAsync(await api.PutAsync(url, JsonBody(body)), HttpStatusCode.BadRequest)).Field);
        }

        await ErrorAsync(await api.PutAsync($"libraries/{Library}/media/999999/favorite", JsonBody("""{"favorite":true}""")), HttpStatusCode.NotFound);
        using var carl = Client(await SignInAsync(_carl));
        await ErrorAsync(await carl.PutAsync(url, JsonBody("""{"favorite":true}""")), HttpStatusCode.NotFound);
        var (privat, secret) = await PrivateLibraryAsync();
        await ErrorAsync(await api.PutAsync($"libraries/{Library}/media/{secret}/favorite", JsonBody("""{"favorite":true}""")), HttpStatusCode.NotFound);
        Assert.True((await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{privat.Id}/media/{secret}/favorite", JsonBody("""{"favorite":true}""")))).Favorite);

        // a photo with a heart goes into the trash and comes back with it (the answer of the restore says it)
        since = (await ReadAsync<MediaPage>(await api.GetAsync($"libraries/{Library}/media"))).Revision;
        await ReadAsync<JsonElement>(await api.PostAsJsonAsync($"libraries/{Library}/media/trash", new { ids = new[] { harz.Id } }, Json));
        Assert.Equal([harz.Id], (await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={since}"))).Deleted);
        var trashed = Assert.Single(await ReadAsync<List<TrashDto>>(await api.GetAsync($"libraries/{Library}/trash")));
        var restored = Assert.Single(await ReadAsync<List<MediaDto>>(await api.PostAsJsonAsync($"libraries/{Library}/trash/restore", new { ids = new[] { trashed.Id } }, Json)));
        Assert.Equal((harz.Id, true), (restored.Id, restored.Favorite == true));
    }

    [DbFact]
    public async Task People_are_listed_shown_named_and_their_faces_named_as_in_the_web()
    {
        var (privat, secret) = await PrivateLibraryAsync();
        var photos = await PhotoIdsAsync();
        long s1 = photos["IMG_2041.JPG"], s2 = photos["IMG_2047.JPG"], harz = photos["P1050101.JPG"];
        var (lena, someone, poster, geheim, lenaFace, lenaSecret, nobody) = await WithDbAsync(async db =>
        {
            var people = new[] { new Person { Name = "Lena" }, new Person(), new Person { Name = "Plakat", IsHidden = true }, new Person { Name = "Geheim" } };
            db.People.AddRange(people);
            await db.SaveChangesAsync();
            Face Add(long media, Person? person, float x)
            {
                var face = new Face { MediaId = media, PersonId = person?.Id, X = x, Y = 0.1f, Width = 0.2f, Height = 0.25f, Score = 0.9f, Embedding = new float[128], Clustered = true };
                db.Faces.Add(face);
                return face;
            }

            var first = Add(s1, people[0], 0.1f);
            Add(s2, people[0], 0.1f);
            Add(harz, people[0], 0.1f);
            var hidden = Add(secret, people[0], 0.1f);
            Add(s1, people[1], 0.4f);
            Add(harz, people[1], 0.4f);
            Add(s2, people[2], 0.6f);
            var stranger = Add(s1, null, 0.7f);
            Add(secret, people[3], 0.5f);
            await db.SaveChangesAsync();
            people[0].CoverFaceId = first.Id;
            await db.SaveChangesAsync();
            return (people[0].Id, people[1].Id, people[2].Id, people[3].Id, first.Id, hidden.Id, stranger.Id);
        });

        using var api = Client(await SignInAsync(_anna));
        using var viewer = Client(await SignInAsync(_ben));
        using var carl = Client(await SignInAsync(_carl));

        // switched off: nobody
        Faces(false);
        Assert.Empty(await ReadAsync<List<PersonDto>>(await api.GetAsync("people")));
        Faces(true);

        // the list: named first, then the most photos; a person only on the photos the account sees; the hidden ones only when asked for
        var list = await ReadAsync<List<PersonDto>>(await api.GetAsync("people"));
        Assert.Equal([("Lena", 4), ("Geheim", 1), ((string?)null, 2)], list.Select(p => (p.Name, p.PhotoCount)));
        Assert.Equal(new PersonDto(lena.ToString(), "Lena", 4, lenaFace.ToString(), false), list[0]);
        Assert.All(list, p => Assert.False(p.Hidden));
        var all = await ReadAsync<List<PersonDto>>(await api.GetAsync("people?hidden=true"));
        Assert.Equal(4, all.Count);
        Assert.True(Assert.Single(all, p => p.Id == poster.ToString()).Hidden);
        Assert.Equal([("Lena", 3), ((string?)null, 2)], (await ReadAsync<List<PersonDto>>(await viewer.GetAsync("people"))).Select(p => (p.Name, p.PhotoCount)));
        Assert.Empty(await ReadAsync<List<PersonDto>>(await carl.GetAsync("people")));

        // one person and its photos, newest first, with their libraries
        Assert.Equal(4, (await ReadAsync<PersonDto>(await api.GetAsync($"people/{lena}"))).PhotoCount);
        Assert.Equal(3, (await ReadAsync<PersonDto>(await viewer.GetAsync($"people/{lena}"))).PhotoCount);
        Assert.Equal([new MediaRefDto(privat.Id.ToString(), secret.ToString()), new MediaRefDto(Library, harz.ToString()), new MediaRefDto(Library, s2.ToString()),
            new MediaRefDto(Library, s1.ToString())], await ReadAsync<List<MediaRefDto>>(await api.GetAsync($"people/{lena}/media")));
        Assert.Equal([harz.ToString(), s2.ToString(), s1.ToString()], (await ReadAsync<List<MediaRefDto>>(await viewer.GetAsync($"people/{lena}/media"))).Select(m => m.Id));
        await ErrorAsync(await carl.GetAsync($"people/{lena}"), HttpStatusCode.NotFound);
        await ErrorAsync(await carl.GetAsync($"people/{lena}/media"), HttpStatusCode.NotFound);
        await ErrorAsync(await viewer.GetAsync($"people/{geheim}"), HttpStatusCode.NotFound);
        await ErrorAsync(await api.GetAsync("people/abc"), HttpStatusCode.NotFound);

        // the picture of a face: the web's crop; 404 for a face on a photo the account may not see
        var picture = await api.GetAsync($"faces/{lenaFace}/picture");
        Assert.Equal(HttpStatusCode.OK, picture.StatusCode);
        Assert.Equal("image/jpeg", picture.Content.Headers.ContentType?.MediaType);
        using (var crop = new MagickImage(await picture.Content.ReadAsByteArrayAsync()))
        {
            Assert.Equal((192u, 192u), (crop.Width, crop.Height));
        }

        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"faces/{lenaFace}/picture")).StatusCode);
        await ErrorAsync(await viewer.GetAsync($"faces/{lenaSecret}/picture"), HttpStatusCode.NotFound);
        await ErrorAsync(await carl.GetAsync($"faces/{lenaFace}/picture"), HttpStatusCode.NotFound);

        // the faces on a photo as the viewer's info shows them: the people once (not the hidden ones), the faces of nobody, left to right
        var onSummer = await ReadAsync<List<PhotoFaceDto>>(await api.GetAsync($"libraries/{Library}/media/{s1}/people"));
        Assert.Equal([lena.ToString(), someone.ToString(), null], onSummer.Select(f => f.PersonId));
        Assert.Equal(new PhotoFaceDto(lenaFace.ToString(), lena.ToString(), "Lena", 0.1, 0.1, 0.2, 0.25), onSummer[0]);
        Assert.Equal(nobody.ToString(), onSummer[2].FaceId);
        Assert.Equal(["Lena"], (await ReadAsync<List<PhotoFaceDto>>(await viewer.GetAsync($"libraries/{Library}/media/{s2}/people"))).Select(f => f.Name));
        Assert.Equal(["Lena", "Geheim"], (await ReadAsync<List<PhotoFaceDto>>(await api.GetAsync($"libraries/{privat.Id}/media/{secret}/people"))).Select(f => f.Name));
        await ErrorAsync(await api.GetAsync($"libraries/{Library}/media/{secret}/people"), HttpStatusCode.NotFound);
        await ErrorAsync(await carl.GetAsync($"libraries/{Library}/media/{s1}/people"), HttpStatusCode.NotFound);

        // a name and hidden or not: a Viewer may, as in the web; a name left out stays
        var max = await ReadAsync<PersonDto>(await viewer.PutAsJsonAsync($"people/{someone}", new { name = "  Max " }, Json));
        Assert.Equal(new PersonDto(someone.ToString(), "Max", 2, max.CoverFaceId, false), max);
        var hiddenMax = await ReadAsync<PersonDto>(await viewer.PutAsJsonAsync($"people/{someone}", new { hidden = true }, Json));
        Assert.Equal((true, "Max"), (hiddenMax.Hidden, hiddenMax.Name));
        Assert.Equal(["Lena"], (await ReadAsync<List<PersonDto>>(await viewer.GetAsync("people"))).Select(p => p.Name));
        Assert.Contains((await ReadAsync<List<PersonDto>>(await viewer.GetAsync("people?hidden=true"))), p => p.Name == "Max" && p.Hidden);

        // the refusals: the name of a person the account may not change (nothing changes), too long, of the wrong kind; nobody of the account's: 404
        var denied = await ErrorAsync(await viewer.PutAsJsonAsync($"people/{lena}", new { name = "Geheim", hidden = true }, Json), HttpStatusCode.Forbidden);
        Assert.Equal("name", denied.Field);
        Assert.Equal(new PersonDto(lena.ToString(), "Lena", 3, lenaFace.ToString(), false), await ReadAsync<PersonDto>(await viewer.GetAsync($"people/{lena}")));
        Assert.Equal("name", (await ErrorAsync(await viewer.PutAsJsonAsync($"people/{someone}", new { name = new string('x', 201) }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("name", (await ErrorAsync(await viewer.PutAsync($"people/{someone}", JsonBody("""{"name":5}""")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("hidden", (await ErrorAsync(await viewer.PutAsync($"people/{someone}", JsonBody("""{"hidden":"ja"}""")), HttpStatusCode.BadRequest)).Field);
        await ErrorAsync(await carl.PutAsJsonAsync($"people/{lena}", new { name = "Carla" }, Json), HttpStatusCode.NotFound);
        await ErrorAsync(await api.PutAsJsonAsync("people/999999", new { name = "Niemand" }, Json), HttpStatusCode.NotFound);

        // a name another person has joins the two: the answer is the person that remains
        var joined = await ReadAsync<PersonDto>(await api.PutAsJsonAsync($"people/{someone}", new { name = "lena" }, Json));
        Assert.Equal((lena.ToString(), "Lena", 4, false), (joined.Id, joined.Name, joined.PhotoCount, joined.Hidden));
        await ErrorAsync(await api.GetAsync($"people/{someone}"), HttpStatusCode.NotFound);

        // a face named on its photo (a name nobody has makes a person): the faces of the photo come back; "nobody to name" takes a face away
        var named = await ReadAsync<List<PhotoFaceDto>>(await viewer.PutAsJsonAsync($"faces/{nobody}/person", new { name = "Oma Erna" }, Json));
        var erna = Assert.Single(named, f => f.FaceId == nobody.ToString());
        Assert.Equal("Oma Erna", erna.Name);
        Assert.NotNull(erna.PersonId);
        Assert.Equal("Oma Erna", (await ReadAsync<PersonDto>(await viewer.GetAsync($"people/{erna.PersonId}"))).Name);
        Assert.Equal("name", (await ErrorAsync(await viewer.PutAsJsonAsync($"faces/{nobody}/person", new { name = "  " }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("name", (await ErrorAsync(await viewer.PutAsJsonAsync($"faces/{nobody}/person", new { name = new string('x', 201) }, Json), HttpStatusCode.BadRequest)).Field);
        await ErrorAsync(await viewer.PutAsJsonAsync($"faces/{lenaSecret}/person", new { name = "Ben" }, Json), HttpStatusCode.NotFound);
        await ErrorAsync(await carl.PutAsJsonAsync($"faces/{nobody}/person", new { name = "Carl" }, Json), HttpStatusCode.NotFound);
        await ErrorAsync(await carl.PostAsync($"faces/{nobody}/ignore", null), HttpStatusCode.NotFound);
        Assert.Equal(HttpStatusCode.OK, (await viewer.PostAsync($"faces/{nobody}/ignore", null)).StatusCode);
        Assert.DoesNotContain(await ReadAsync<List<PhotoFaceDto>>(await viewer.GetAsync($"libraries/{Library}/media/{s1}/people")), f => f.FaceId == nobody.ToString());
        await ErrorAsync(await viewer.GetAsync($"people/{erna.PersonId}"), HttpStatusCode.NotFound);
    }

    [DbFact]
    public async Task A_folder_of_a_storage_is_imported_through_its_review_as_in_the_web()
    {
        // the inbox a phone syncs to: a photo near the summer album, one of Christmas in a folder, and a copy of a photo of the library
        var inbox = Path.Combine(_root, "inbox");
        Picture(Path.Combine(inbox, "Eingang", "IMG_A.JPG"), "#e08020-#2080e0", new DateTime(2024, 7, 15, 12, 0, 0));
        Picture(Path.Combine(inbox, "Eingang", "2026", "IMG_B.JPG"), "#80e020-#e02080", new DateTime(2026, 12, 24, 18, 0, 0));
        File.Copy(Path.Combine(Photos, Summer, "IMG_2041.JPG"), Path.Combine(inbox, "Eingang", "Kopie.JPG"));
        var source = new Storage { Name = "NAS Eingang", Kind = StorageKind.Local, RootPath = inbox, ForEveryone = false, IsLibrary = false };
        await WithDbAsync(async db =>
        {
            db.Storages.Add(source);
            await db.SaveChangesAsync();
            db.StorageAccess.Add(new StorageAccessEntry { StorageId = source.Id, UserId = _anna.Id, Role = AccessRole.Editor });
            db.StorageAccess.Add(new StorageAccessEntry { StorageId = source.Id, UserId = _ben.Id, Role = AccessRole.Viewer });
            return await db.SaveChangesAsync();
        });
        _factory!.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        var worker = _factory.Services.GetRequiredService<ImportWorker>();
        using var api = Client(await SignInAsync(_anna));
        using var viewer = Client(await SignInAsync(_ben));
        using var carl = Client(await SignInAsync(_carl));
        var inboxId = source.Id.ToString();

        // what the page offers; somebody who may change no library may not import at all
        var choices = await ReadAsync<ImportSourcesDto>(await api.GetAsync("import/sources"));
        Assert.Contains(new ImportSourceDto(inboxId, "NAS Eingang", true), choices.Sources);
        Assert.Contains(new ImportSourceDto(Library, "Familie", true), choices.Sources);
        Assert.Equal([new ImportTargetDto(Library, "Familie")], choices.Targets);
        Assert.Null((await ErrorAsync(await viewer.GetAsync("import/sources"), HttpStatusCode.Forbidden)).Field);
        await ErrorAsync(await carl.GetAsync("import/sources"), HttpStatusCode.Forbidden);

        // the folders to pick the source folder from
        Assert.Equal([new FolderDto("Eingang", "Eingang")], await ReadAsync<List<FolderDto>>(await api.GetAsync($"import/sources/{inboxId}/folders")));
        Assert.Equal([new FolderDto("2026", "Eingang/2026")], await ReadAsync<List<FolderDto>>(await api.GetAsync($"import/sources/{inboxId}/folders?path=Eingang")));
        Assert.Equal("path", (await ErrorAsync(await api.GetAsync($"import/sources/{inboxId}/folders?path=../x"), HttpStatusCode.BadRequest)).Field);
        await ErrorAsync(await carl.GetAsync($"import/sources/{inboxId}/folders"), HttpStatusCode.NotFound);

        // the start: the refusals of the page on their fields
        Assert.Equal("storage", (await ErrorAsync(await api.PostAsJsonAsync("import", new { storage = "abc", path = "Eingang" }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("storage", (await ErrorAsync(await api.PostAsJsonAsync("import", new { storage = "999999", path = "Eingang" }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("path", (await ErrorAsync(await api.PostAsJsonAsync("import", new { storage = inboxId, path = "../x" }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("storage", (await ErrorAsync(await api.PostAsync("import", JsonBody("""{"storage":3}""")), HttpStatusCode.BadRequest)).Field);
        await ErrorAsync(await viewer.PostAsJsonAsync("import", new { storage = inboxId, path = "Eingang" }, Json), HttpStatusCode.Forbidden);
        var token = (await ReadAsync<ImportTokenDto>(await api.PostAsJsonAsync("import", new { storage = inboxId, path = "Eingang", move = true }, Json))).Token;
        Assert.Equal("analyzing", (await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"))).State);

        // the analysis (the worker: the host of these tests runs no background service) and the review
        var session = await WithDbAsync(db => db.ImportSessions.Where(s => s.Token == Guid.Parse(token)).Select(s => s.Id).SingleAsync());
        await worker.RunAsync(session, CancellationToken.None);
        var review = await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"));
        Assert.Equal(("review", 3, 1, 0), (review.State, review.Total, review.Skipped, review.Failed));
        Assert.Equal(new ImportFromDto(inboxId, "NAS Eingang", "Eingang", true), review.Source);
        Assert.Null(review.Target.Library);
        Assert.Equal(2, review.Groups.Count);
        var summer = review.Groups[0];
        var christmas = review.Groups[1];
        Assert.Equal((1, 2), (summer.Position, christmas.Position));
        var a = Assert.Single(summer.Items);
        Assert.Equal(("IMG_A.JPG", "photo", new DateTime(2024, 7, 15, 12, 0, 0), false, "ready"), (a.FileName, a.Kind, a.TakenDate!.Value, a.Duplicate, a.State));
        Assert.Equal(1, summer.ItemCount);
        Assert.Equal("IMG_B.JPG", Assert.Single(christmas.Items).FileName);
        Assert.Equal(("month", "Rest des Monats"), (summer.Reason, summer.ReasonText));
        Assert.Equal(new DateTime(2024, 7, 15, 12, 0, 0), summer.StartDate);
        Assert.Null(summer.ExistingAlbum);
        var duplicate = Assert.Single(review.Duplicates!);
        Assert.Equal(("Kopie.JPG", true), (duplicate.FileName, duplicate.Duplicate));
        var album = Assert.Single(review.AlbumChoices, c => c.Path == Summer);
        Assert.Equal((Library, "2024.07.14 Sommer am See", new DateTime(2024, 7, 14)), (album.Library, album.Name, album.StartDate?.Date ?? default));

        // the thumbnail of a file of the review; another account sees nothing of the import
        var thumb = await api.GetAsync($"import/{token}/items/{a.Id}/thumb");
        Assert.Equal(HttpStatusCode.OK, thumb.StatusCode);
        Assert.Equal("image/jpeg", thumb.Content.Headers.ContentType?.MediaType);
        await ErrorAsync(await api.GetAsync($"import/{token}/items/999999/thumb"), HttpStatusCode.NotFound);
        await ErrorAsync(await viewer.GetAsync($"import/{token}/items/{a.Id}/thumb"), HttpStatusCode.NotFound);
        await ErrorAsync(await viewer.GetAsync($"import/{token}"), HttpStatusCode.NotFound);
        await ErrorAsync(await carl.GetAsync($"import/{token}"), HttpStatusCode.NotFound);
        await ErrorAsync(await api.GetAsync("import/kein-token"), HttpStatusCode.NotFound);

        // the decisions: the refusals of the review page on their fields (a group: "group:<id>")
        var decide = $"import/{token}/decide";
        Assert.Equal($"group:{christmas.Id}", (await ErrorAsync(await api.PostAsJsonAsync(decide, new { groups = new[] { new { id = christmas.Id, name = " ", include = true } } }, Json),
            HttpStatusCode.BadRequest)).Field);
        Assert.Equal($"group:{summer.Id}", (await ErrorAsync(await api.PostAsJsonAsync(decide,
            new { target = new { library = Library }, groups = new[] { new { id = summer.Id, include = true, existingAlbum = "999999" } } }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("target.library", (await ErrorAsync(await api.PostAsJsonAsync(decide, new { target = new { library = "abc" } }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("target.library", (await ErrorAsync(await api.PostAsJsonAsync(decide, new { target = new { library = inboxId } }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("target.folder", (await ErrorAsync(await api.PostAsJsonAsync(decide, new { target = new { library = Library, folder = "../x" } }, Json),
            HttpStatusCode.BadRequest)).Field);
        Assert.Equal("groups", (await ErrorAsync(await api.PostAsJsonAsync(decide, new
        {
            target = new { library = Library, folder = "" },
            groups = new[] { new { id = summer.Id, include = false }, new { id = christmas.Id, include = false } },
            start = true,
        }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("groups", (await ErrorAsync(await api.PostAsJsonAsync(decide, new { groups = new[] { new { id = "x" } } }, Json), HttpStatusCode.BadRequest)).Field);
        await ErrorAsync(await viewer.PostAsJsonAsync(decide, new { start = true }, Json), HttpStatusCode.NotFound);

        // saved for later (no start), then started: the summer photo into the summer album, Christmas into a new album at the top of the library
        var saved = await ReadAsync<ImportDto>(await api.PostAsJsonAsync(decide, new
        {
            target = new { library = Library, folder = "" },
            groups = new object[]
            {
                new { id = summer.Id, name = summer.Name, include = true, existingAlbum = album.Id },
                new { id = christmas.Id, name = "2026.12.24 Weihnachten", include = true, existingAlbum = (string?)null },
            },
            start = false,
        }, Json));
        Assert.Equal(("review", Library, ""), (saved.State, saved.Target.Library, saved.Target.Folder));
        Assert.Equal(new AlbumRefDto(album.Id, Library, Summer), saved.Groups[0].ExistingAlbum);
        Assert.Equal(("2026.12.24 Weihnachten", true), (saved.Groups[1].Name, saved.Groups[1].Include));
        var started = await ReadAsync<ImportDto>(await api.PostAsJsonAsync(decide, new { start = true }, Json));
        Assert.Equal("importing", started.State);
        Assert.Equal(new AlbumRefDto(album.Id, Library, Summer), started.Groups[0].ExistingAlbum);
        await ErrorAsync(await api.PostAsJsonAsync(decide, new { start = true }, Json), HttpStatusCode.Conflict);
        await ErrorAsync(await api.PostAsync($"import/{token}/cancel", null), HttpStatusCode.Conflict);

        // the run: the files moved into their albums, the copy of a photo of the library stays in the inbox
        await worker.RunAsync(session, CancellationToken.None);
        var done = await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"));
        Assert.Equal(("done", 2, 1, 0), (done.State, done.Imported, done.Skipped, done.Failed));
        Assert.All(done.Groups.SelectMany(g => g.Items), i => Assert.Equal("imported", i.State));
        Assert.Empty(done.AlbumChoices);
        Assert.True(File.Exists(Path.Combine(Photos, Summer, "IMG_A.JPG")));
        Assert.True(File.Exists(Path.Combine(Photos, "2026.12.24 Weihnachten", "IMG_B.JPG")));
        Assert.False(File.Exists(Path.Combine(inbox, "Eingang", "IMG_A.JPG")));
        Assert.True(File.Exists(Path.Combine(inbox, "Eingang", "Kopie.JPG")));

        // a second import, copied, cancelled in its review; the history newest first
        var copy = (await ReadAsync<ImportTokenDto>(await api.PostAsJsonAsync("import", new { storage = inboxId, path = "" }, Json))).Token;
        await worker.RunAsync(await WithDbAsync(db => db.ImportSessions.Where(s => s.Token == Guid.Parse(copy)).Select(s => s.Id).SingleAsync()), CancellationToken.None);
        Assert.False((await ReadAsync<ImportDto>(await api.GetAsync($"import/{copy}"))).Source.Move);
        await ErrorAsync(await viewer.PostAsync($"import/{copy}/cancel", null), HttpStatusCode.NotFound);
        Assert.Equal(HttpStatusCode.OK, (await api.PostAsync($"import/{copy}/cancel", null)).StatusCode);
        Assert.Equal("cancelled", (await ReadAsync<ImportDto>(await api.GetAsync($"import/{copy}"))).State);
        var history = await ReadAsync<List<ImportRowDto>>(await api.GetAsync("import/history"));
        Assert.Equal([(copy, "cancelled"), (token, "done")], history.Select(h => (h.Token, h.State)));
        Assert.Equal(("NAS Eingang", 3, 2, 1, 0), (history[1].Source, history[1].Total, history[1].Imported, history[1].Skipped, history[1].Failed));

        // the folder each one read (the top of the storage: empty) and the library its files go into (none chosen for the copy it cancelled)
        Assert.Equal([("", null), ("Eingang", Library)], history.Select(h => (h.Path, h.Library)));
        Assert.NotNull(history[1].FinishedDate);
        Assert.True(history[0].CreateDate >= history[1].CreateDate);
        Assert.Empty(await ReadAsync<List<ImportRowDto>>(await viewer.GetAsync("import/history")));
    }

    [DbFact]
    public async Task Explore_has_the_automatic_albums_of_the_web_and_their_photos()
    {
        var photos = await PhotoIdsAsync();
        using var api = Client(await SignInAsync(_anna));
        using var carl = Client(await SignInAsync(_carl));

        // the cards: no places (no positions), the photos without a place, the camera, the years newest first; no people while the recognition is off
        var explore = await ReadAsync<ExploreDto>(await api.GetAsync("explore"));
        Assert.Empty(explore.Places);
        Assert.Empty(explore.Countries);
        Assert.Empty(explore.People);
        var newest = new MediaRefDto(Library, photos.Values.Max().ToString());
        Assert.Equal(new ExploreCardDto("camera:Canon EOS R6", "Canon EOS R6", "Canon", 3, "camera", newest), Assert.Single(explore.Cameras));
        Assert.Equal(new ExploreCardDto("noplace", "Ohne Ort", null, 3, "map-pin", newest), Assert.Single(explore.Types));
        Assert.Equal([("year:2025", "2025", 1), ("year:2024", "2024", 2)], explore.Years.Select(y => (y.Scope, y.Title, y.Count)));
        Assert.Equal(new MediaRefDto(Library, photos["P1050101.JPG"].ToString()), explore.Years[0].Cover);

        // the people of Explore while the recognition is on
        var lena = await WithDbAsync(async db =>
        {
            var person = new Person { Name = "Lena" };
            db.People.Add(person);
            await db.SaveChangesAsync();
            db.Faces.Add(new Face { MediaId = photos["IMG_2041.JPG"], PersonId = person.Id, X = 0.1f, Y = 0.1f, Width = 0.2f, Height = 0.2f, Score = 0.9f, Embedding = new float[128] });
            await db.SaveChangesAsync();
            return person.Id;
        });
        Faces(true);
        Assert.Equal([("Lena", 1)], (await ReadAsync<ExploreDto>(await api.GetAsync("explore"))).People.Select(p => (p.Name, p.PhotoCount)));

        // the photos of a card, newest first; the favourites and the people too
        var url = (string scope) => $"explore/media?scope={Uri.EscapeDataString(scope)}";
        Assert.Equal([photos["IMG_2047.JPG"].ToString(), photos["IMG_2041.JPG"].ToString()], (await ReadAsync<List<MediaRefDto>>(await api.GetAsync(url("year:2024")))).Select(m => m.Id));
        Assert.Equal(3, (await ReadAsync<List<MediaRefDto>>(await api.GetAsync(url("camera:Canon EOS R6")))).Count);
        Assert.All(await ReadAsync<List<MediaRefDto>>(await api.GetAsync(url("noplace"))), m => Assert.Equal(Library, m.Library));
        Assert.Empty(await ReadAsync<List<MediaRefDto>>(await api.GetAsync(url("videos"))));
        Assert.Empty(await ReadAsync<List<MediaRefDto>>(await api.GetAsync(url("favorites"))));
        await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photos["P1050101.JPG"]}/favorite", JsonBody("""{"favorite":true}""")));
        Assert.Equal([new MediaRefDto(Library, photos["P1050101.JPG"].ToString())], await ReadAsync<List<MediaRefDto>>(await api.GetAsync(url("favorites"))));
        Assert.Equal([new MediaRefDto(Library, photos["IMG_2041.JPG"].ToString())], await ReadAsync<List<MediaRefDto>>(await api.GetAsync(url($"person:{lena}"))));
        Assert.Empty(await ReadAsync<List<MediaRefDto>>(await api.GetAsync(url("place:DE/Hamburg"))));
        await ErrorAsync(await api.GetAsync(url("person:999999")), HttpStatusCode.NotFound);

        // what is no automatic album: 400 on the field
        foreach (var scope in new[] { "album:1", "list:1", "search:see", "all", "year:abc", "unsinn", "" })
        {
            Assert.Equal("scope", (await ErrorAsync(await api.GetAsync(url(scope)), HttpStatusCode.BadRequest)).Field);
        }

        Assert.Equal("scope", (await ErrorAsync(await api.GetAsync("explore/media"), HttpStatusCode.BadRequest)).Field);

        // somebody who sees nothing has nothing to explore
        var empty = await ReadAsync<ExploreDto>(await carl.GetAsync("explore"));
        Assert.Empty(empty.Years);
        Assert.Empty(empty.Cameras);
        Assert.Empty(await ReadAsync<List<MediaRefDto>>(await carl.GetAsync(url("year:2024"))));
        Assert.Empty((await ReadAsync<ExploreDto>(await carl.GetAsync("explore?all=true"))).Places);
    }

    [DbFact]
    public async Task Explore_names_its_places_in_German_and_keeps_their_keys()
    {
        var photos = await PhotoIdsAsync();
        using var api = Client(await SignInAsync(_anna));

        // two photos in Munich as the scan stores them: the names of GeoNames
        await WithDbAsync(db => db.Media.Where(m => m.Id == photos["IMG_2041.JPG"] || m.Id == photos["IMG_2047.JPG"]).ExecuteUpdateAsync(u => u.SetProperty(m => m.City, "Munich")
            .SetProperty(m => m.Region, "Bavaria").SetProperty(m => m.Country, "Germany").SetProperty(m => m.CountryCode, "DE")));

        // the words of the cards in the API's language, the scopes as stored – and they find the photos
        var explore = await ReadAsync<ExploreDto>(await api.GetAsync("explore"));
        var newest = new MediaRefDto(Library, Math.Max(photos["IMG_2041.JPG"], photos["IMG_2047.JPG"]).ToString()); // the cover: the last one read
        Assert.Equal(new ExploreCardDto("place:DE/Munich", "München", "Deutschland", 2, "map-pin", newest), Assert.Single(explore.Places));
        Assert.Equal(new ExploreCardDto("place:DE", "Deutschland", null, 2, "globe", newest), Assert.Single(explore.Countries));
        Assert.Equal(2, (await ReadAsync<List<MediaRefDto>>(await api.GetAsync("explore/media?scope=" + Uri.EscapeDataString("place:DE/Munich")))).Count);
        Assert.Equal(2, (await ReadAsync<List<MediaRefDto>>(await api.GetAsync("explore/media?scope=place:DE"))).Count);
        Assert.Empty(await ReadAsync<List<MediaRefDto>>(await api.GetAsync("explore/media?scope=" + Uri.EscapeDataString("place:DE/München"))));
        Assert.Equal(["Munich", "Munich"], await WithDbAsync(db => db.Media.Where(m => m.City != null).Select(m => m.City!).ToListAsync()));
    }

    [DbFact]
    public async Task Explore_all_has_every_place_and_camera_not_only_those_with_the_most_photos()
    {
        var photos = await PhotoIdsAsync();
        using var api = Client(await SignInAsync(_anna));

        // 50 towns and 30 cameras, each a copy of a photo: the town 01 has two photos and comes first
        await WithDbAsync(async db =>
        {
            var model = await db.Media.AsNoTracking().FirstAsync(m => m.Id == photos["IMG_2041.JPG"]);
            for (var i = 1; i <= 50; i++)
            {
                var copy = await db.Media.AsNoTracking().FirstAsync(m => m.Id == model.Id);
                copy.Id = 0;
                copy.Path = $"Kopien/Kopie {i:00}.jpg";
                copy.FileName = $"Kopie {i:00}.jpg";
                copy.City = $"Ort {(i == 50 ? 1 : i):00}";
                copy.Country = "Deutschland";
                copy.CountryCode = "DE";
                copy.CameraModel = $"Kamera {Math.Min(i, 30):00}";
                db.Media.Add(copy);
            }

            await db.SaveChangesAsync();
            return 0;
        });

        // the page Explore: the 48 towns and the 24 cameras with the most photos
        var shown = await ReadAsync<ExploreDto>(await api.GetAsync("explore"));
        Assert.Equal(48, shown.Places.Count);
        Assert.Equal(("place:DE/Ort 01", 2), (shown.Places[0].Scope, shown.Places[0].Count));
        Assert.Equal(24, shown.Cameras.Count);

        // all of them: every town and every camera, the same order; the types and years as always
        var all = await ReadAsync<ExploreDto>(await api.GetAsync("explore?all=true"));
        Assert.Equal(49, all.Places.Count);
        Assert.Equal(shown.Places.Select(p => p.Scope), all.Places.Take(48).Select(p => p.Scope));
        Assert.Equal(31, all.Cameras.Count);
        Assert.Contains(all.Cameras, c => c.Title == "Canon EOS R6");
        Assert.Equal(shown.Years, all.Years);
        Assert.Equal(shown.Types, all.Types);
        Assert.Equal(all.Places.Count, (await ReadAsync<ExploreDto>(await api.GetAsync("explore?all=True"))).Places.Count);
        Assert.Equal(48, (await ReadAsync<ExploreDto>(await api.GetAsync("explore?all=false"))).Places.Count);
    }

    // ---- the backup of devices (docs/DEVICE-BACKUP.md) ---------------------------------------------------------------------------------------

    /// <summary>A client of a device: the token of the account and the id the device made for itself (the header X-Mat-Device).</summary>
    private HttpClient Device(string token, string key)
    {
        var client = Client(token);
        client.DefaultRequestHeaders.Add(AppApiEndpoints.DeviceHeader, key);
        return client;
    }

    /// <summary>A JPEG of a phone with the time it was taken.</summary>
    private static byte[] Jpeg(string colours, DateTime taken, uint width = 320, uint height = 240)
    {
        using var image = new MagickImage($"plasma:{colours}", width, height);
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.DateTimeOriginal, taken.ToString("yyyy:MM:dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
        image.SetProfile(exif);
        image.Format = MagickFormat.Jpeg;
        return image.ToByteArray();
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));

    /// <summary>One file of a backup as MatPhoto for iOS sends it (multipart: asset, resource, takenDate, modified, file).</summary>
    private static MultipartFormDataContent BackupFile(string asset, string resource, byte[] bytes, string fileName, string? taken = null, string? modified = null)
    {
        var content = new MultipartFormDataContent { { new StringContent(asset), "asset" }, { new StringContent(resource), "resource" } };
        if (taken is not null)
        {
            content.Add(new StringContent(taken), "takenDate");
        }

        if (modified is not null)
        {
            content.Add(new StringContent(modified), "modified");
        }

        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", fileName);
        return content;
    }

    private Task<long> SessionIdAsync(string token) => WithDbAsync(db => db.ImportSessions.Where(s => s.Token == Guid.Parse(token)).Select(s => s.Id).SingleAsync());

    [DbFact]
    public async Task A_rejection_has_its_moment_leaves_explore_and_has_a_scope_of_its_own()
    {
        var photos = await PhotoIdsAsync();
        using var api = Client(await SignInAsync(_anna));
        var library = Assert.Single(await ReadAsync<List<LibraryDto>>(await api.GetAsync("libraries")));
        Assert.Equal(0, library.RejectedTrashDays);
        await WithDbAsync(db => db.Storages.Where(s => s.Id == _storage.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.RejectedTrashDays, 30)));
        Assert.Equal(30, Assert.Single(await ReadAsync<List<LibraryDto>>(await api.GetAsync("libraries"))).RejectedTrashDays);

        // PUT …/marks with flag reject: the server sets the moment, in the answer, the sidecar and the change feed
        var photo = await MediaAsync(api, "IMG_2047.JPG");
        Assert.Null(photo.Marks!.RejectedAt);
        var since = (await ReadAsync<MediaPage>(await api.GetAsync($"libraries/{Library}/media"))).Revision;
        var url = $"libraries/{Library}/media/{photo.Id}/marks";
        var rejected = await ReadAsync<MediaDto>(await api.PutAsync(url, JsonBody(Marks(0, flag: "reject"))));
        var at = rejected.Marks!.RejectedAt;
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$", at);
        Assert.InRange(DateTimeOffset.Parse(at!, System.Globalization.CultureInfo.InvariantCulture), DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.NotEqual(photo.Version, rejected.Version);
        Assert.Contains($"thixphoto:RejectedAt=\"{at}\"", await File.ReadAllTextAsync(Path.Combine(Photos, Summer, "IMG_2047.JPG.xmp")));
        var feed = await ReadAsync<Changes>(await api.GetAsync($"libraries/{Library}/changes?since={since}"));
        Assert.Equal(at, Assert.Single(feed.Items, m => m.Id == photo.Id).Marks!.RejectedAt);

        // the iOS app sends every mark it has, the moment too: no 400, and the server alone decides it (kept while it stays reject, whatever is sent)
        await Task.Delay(1100);
        var body = JsonSerializer.Serialize(new MarksDto(2, "reject", "none", [], "", "", "", "", null, "2020-01-01T00:00:00Z"), Json);
        var starred = await ReadAsync<MediaDto>(await api.PutAsync(url, JsonBody(body)));
        Assert.Equal((2, at), (starred.Marks!.Rating, starred.Marks.RejectedAt));
        Assert.Equal(at, (await ReadAsync<MediaDto>(await api.PutAsync(url, JsonBody("""{"rating":2,"flag":"reject","rejectedAt":12}""")))).Marks!.RejectedAt);
        Assert.Equal(at, (await ReadAsync<MediaDto>(await api.GetAsync($"libraries/{Library}/media/{photo.Id}"))).Marks!.RejectedAt);

        // media and the change feed answer every photo; Explore and its photos leave it out; explore/media?scope=rejected has the rejected ones, newest first
        Assert.Equal(3, (await AllMediaAsync(api)).Count);
        var explore = await ReadAsync<ExploreDto>(await api.GetAsync("explore"));
        Assert.Equal(2, Assert.Single(explore.Cameras).Count);
        Assert.Equal([("year:2025", 1), ("year:2024", 1)], explore.Years.Select(y => (y.Scope, y.Count)));
        var explored = (string scope) => $"explore/media?scope={Uri.EscapeDataString(scope)}";
        Assert.Equal([photos["IMG_2041.JPG"].ToString()], (await ReadAsync<List<MediaRefDto>>(await api.GetAsync(explored("year:2024")))).Select(m => m.Id));
        Assert.Equal([new MediaRefDto(Library, photo.Id)], await ReadAsync<List<MediaRefDto>>(await api.GetAsync(explored("rejected"))));
        await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{photos["P1050101.JPG"]}/marks", JsonBody(Marks(-1))));
        Assert.Equal([photos["P1050101.JPG"].ToString(), photo.Id], (await ReadAsync<List<MediaRefDto>>(await api.GetAsync(explored("rejected")))).Select(m => m.Id));

        // out of reject: the moment goes
        var back = await ReadAsync<MediaDto>(await api.PutAsync(url, JsonBody(Marks(2))));
        Assert.Equal(("none", (string?)null), (back.Marks!.Flag, back.Marks.RejectedAt));
        Assert.DoesNotContain("RejectedAt", await File.ReadAllTextAsync(Path.Combine(Photos, Summer, "IMG_2047.JPG.xmp")));
        Assert.Equal([photos["P1050101.JPG"].ToString()], (await ReadAsync<List<MediaRefDto>>(await api.GetAsync(explored("rejected")))).Select(m => m.Id));
    }

    [DbFact]
    public async Task A_device_is_made_at_its_first_call_and_kept_by_its_id()
    {
        var token = await SignInAsync(_anna);
        using var bare = Client(token);
        Assert.Equal("device", (await ErrorAsync(await bare.GetAsync("backup/device"), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("device", (await ErrorAsync(await bare.PostAsJsonAsync("backup/known", new { items = Array.Empty<object>() }, Json), HttpStatusCode.BadRequest)).Field);
        using (var spaces = Device(token, "a b"))
        {
            Assert.Equal("device", (await ErrorAsync(await spaces.GetAsync("backup/device"), HttpStatusCode.BadRequest)).Field);
        }

        // made at its first call, named as its connection named itself, without a library, sorted by itself
        using var api = Device(token, "6F1C2A80-anna-iphone");
        var made = await ReadAsync<DeviceDto>(await api.GetAsync("backup/device"));
        Assert.Equal(("ThixPhoto auf ANNA-PC", "thixphoto", null, null, new BackupCountsDto(0, 0, 0), null, true, true),
            (made.Name, made.App, made.Library, made.Folder, made.Counts, made.LastBackup, made.AutoSort, made.Current));

        // it names itself, its library (its folder there) and what it backs up
        var put = await ReadAsync<DeviceDto>(await api.PutAsync("backup/device", JsonBody($$$"""
            {"name":"iPhone","app":"matmobile","library":"{{{Library}}}","selection":{"albums":null,"videos":true,"screenshots":false,"since":"2024-01-01","wifiOnly":true}}
            """)));
        Assert.Equal((made.Id, "iPhone", "matmobile", Library, "Imports/Backup Anna iPhone", true), (put.Id, put.Name, put.App, put.Library, put.Folder, put.AutoSort));
        Assert.False(put.Selection!.Value.GetProperty("screenshots").GetBoolean());
        Assert.Equal("2024-01-01", put.Selection.Value.GetProperty("since").GetString());
        Assert.False((await ReadAsync<DeviceDto>(await api.PatchAsync("backup/device", JsonBody("""{"autoSort":false}""")))).AutoSort);
        var patched = await ReadAsync<DeviceDto>(await api.PatchAsync("backup/device", JsonBody("""{"autoSort":true}""")));
        Assert.Equal(("iPhone", Library, "Imports/Backup Anna iPhone", true), (patched.Name, patched.Library, patched.Folder, patched.AutoSort));
        Assert.True((await ReadAsync<DeviceDto>(await api.GetAsync("backup/device"))).Selection!.Value.GetProperty("wifiOnly").GetBoolean());

        // the refusals on their fields; nothing is changed
        Assert.Equal("name", (await ErrorAsync(await api.PatchAsync("backup/device", JsonBody("""{"name":5}""")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("name", (await ErrorAsync(await api.PatchAsync("backup/device", JsonBody("""{"name":"  "}""")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("selection.videos", (await ErrorAsync(await api.PatchAsync("backup/device", JsonBody("""{"selection":{"videos":"ja"}}""")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("selection.since", (await ErrorAsync(await api.PatchAsync("backup/device", JsonBody("""{"selection":{"since":"gestern"}}""")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("autoSort", (await ErrorAsync(await api.PatchAsync("backup/device", JsonBody("""{"autoSort":"yes"}""")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("autoSort", (await ErrorAsync(await api.PatchAsync("backup/device", JsonBody("""{"autoSort":true,"AUTOSORT":false}""")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("library", (await ErrorAsync(await api.PatchAsync("backup/device", JsonBody("""{"library":"999999"}""")), HttpStatusCode.NotFound)).Field);
        Assert.Equal("library", (await ErrorAsync(await api.PatchAsync("backup/device", JsonBody("""{"library":"abc"}""")), HttpStatusCode.BadRequest)).Field);

        // a library without an import folder: 409; a Viewer may not back up into a library: 403
        var archive = Path.Combine(_root, "archive");
        Directory.CreateDirectory(archive);
        var plain = await WithDbAsync(async db =>
        {
            var storage = new Storage { Name = "Archiv", Kind = StorageKind.Local, RootPath = archive, ForEveryone = false, IsLibrary = true, ImportPath = "" };
            db.Storages.Add(storage);
            await db.SaveChangesAsync();
            db.StorageAccess.Add(new StorageAccessEntry { StorageId = storage.Id, UserId = _anna.Id, Role = AccessRole.Editor });
            await db.SaveChangesAsync();
            return storage.Id;
        });
        Assert.Equal("library", (await ErrorAsync(await api.PatchAsync("backup/device", JsonBody($$"""{"name":"Neu","library":{{plain}}}""")), HttpStatusCode.Conflict)).Field);
        Assert.Equal(("iPhone", Library), ((await ReadAsync<DeviceDto>(await api.GetAsync("backup/device"))).Name, (await ReadAsync<DeviceDto>(await api.GetAsync("backup/device"))).Library));
        using var viewer = Device(await SignInAsync(_ben), "ben-phone");
        Assert.Equal("library", (await ErrorAsync(await viewer.PatchAsync("backup/device", JsonBody($$"""{"library":"{{Library}}"}""")), HttpStatusCode.Forbidden)).Field);

        // connected again (a new sign-in) with the same id: the same device; the same id of another person is another device, and neither sees the other's
        using var again = Device(await SignInAsync(_anna), "6F1C2A80-anna-iphone");
        var kept = await ReadAsync<DeviceDto>(await again.GetAsync("backup/device"));
        Assert.Equal((made.Id, "iPhone", true, Library), (kept.Id, kept.Name, kept.AutoSort, kept.Library));
        using var carl = Device(await SignInAsync(_carl), "6F1C2A80-anna-iphone");
        var other = await ReadAsync<DeviceDto>(await carl.GetAsync("backup/device"));
        Assert.NotEqual(made.Id, other.Id);
        Assert.Null(other.Library);
        Assert.Equal([other.Id], (await ReadAsync<List<DeviceDto>>(await carl.GetAsync("backup/devices"))).Select(d => d.Id));
        var mine = await ReadAsync<List<DeviceDto>>(await again.GetAsync("backup/devices"));
        Assert.Equal([(made.Id, true)], mine.Select(d => (d.Id, d.Current)));
        Assert.Equal(1, await WithDbAsync(db => db.Devices.CountAsync(d => d.UserId == _anna.Id)));
    }

    [DbFact]
    public async Task A_backup_whose_transfer_breaks_off_is_408_and_the_same_file_goes_whole_afterwards()
    {
        // iOS uploads a large video in the background as it pleases; a body that ends halfway (the multipart without its end) is no bad
        // request – the app would leave the video out for good – but 408: nothing was written, it sends the file again
        using var api = Device(await SignInAsync(_anna), "anna-iphone");
        await ReadAsync<DeviceDto>(await api.PutAsync("backup/device", JsonBody($$"""{"name":"iPhone","app":"matmobile","library":"{{Library}}"}""")));
        var movie = Encoding.ASCII.GetBytes("....ftypqt  ").Concat(Enumerable.Repeat((byte)7, 300_000)).ToArray();
        const string boundary = "matmobile-boundary";
        var head = Encoding.UTF8.GetBytes(
            $"--{boundary}\r\nContent-Disposition: form-data; name=\"asset\"\r\n\r\nasset-9\r\n" +
            $"--{boundary}\r\nContent-Disposition: form-data; name=\"resource\"\r\n\r\nvideo\r\n" +
            $"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"IMG_7310.MOV\"\r\nContent-Type: video/quicktime\r\n\r\n");
        var broken = new ByteArrayContent([.. head, .. movie.Take(100_000)]);
        broken.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}");
        Assert.Equal("file", (await ErrorAsync(await api.PostAsync("backup/files", broken), HttpStatusCode.RequestTimeout)).Field);
        Assert.Equal(0, await WithDbAsync(db => db.BackupItems.CountAsync(b => b.Asset == "asset-9")));
        var folder = Path.Combine(Photos, "Imports", "Backup Anna iPhone");
        Assert.False(Directory.Exists(folder) && Directory.EnumerateFiles(folder, "IMG_7310*", SearchOption.AllDirectories).Any());

        var item = await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-9", "video", movie, "IMG_7310.MOV", "2026-12-01T10:00:00Z")));
        Assert.Equal(("waiting", (long)movie.Length), (item.State, item.Size));
    }

    [DbFact]
    public async Task A_device_backs_up_each_file_once_into_its_folder()
    {
        using var api = Device(await SignInAsync(_anna), "anna-iphone");
        await ReadAsync<DeviceDto>(await api.PutAsync("backup/device", JsonBody($$"""{"name":"iPhone","app":"matmobile","library":"{{Library}}"}""")));
        var folder = Path.Combine(Photos, "Imports", "Backup Anna iPhone");
        var december = Path.Combine(folder, "2026", "2026.12");

        // into the folder of the device, a folder per year and month, with its name and the time it was taken
        var one = Jpeg("#e04040-#4040e0", new DateTime(2026, 12, 1, 11, 0, 0));
        var item = await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-1", "photo", one, "IMG_0001.JPG", "2026-12-01T10:00:00Z", "2026-12-02T08:00:00Z")));
        Assert.Equal(("asset-1", "photo", "IMG_0001.JPG", "waiting", "Imports/Backup Anna iPhone/2026/2026.12/IMG_0001.JPG", Library, null, (long)one.Length, Hash(one)),
            (item.Asset, item.Resource, item.FileName, item.State, item.Path, item.Library, item.MediaId, item.Size, item.Hash));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), item.TakenDate);
        Assert.Equal(one, await File.ReadAllBytesAsync(Path.Combine(december, "IMG_0001.JPG")));
        Assert.Equal(new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc), File.GetLastWriteTimeUtc(Path.Combine(december, "IMG_0001.JPG")));

        // sent again (the background upload retried): the same record, nothing written twice
        Assert.Equal(item.Id, (await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-1", "photo", one, "IMG_0001.JPG", "2026-12-01T10:00:00Z")))).Id);
        Assert.Single(Directory.GetFiles(december));

        // a name taken gets (2); the video of that Live Photo keeps the base name of its photo (taken 23:30 UTC on 30 November: 1 December for Anna)
        var two = Jpeg("#40e040-#e0e040", new DateTime(2026, 12, 1, 0, 30, 0));
        var clash = await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-2", "photo", two, "IMG_0001.JPG", "2026-11-30T23:30:00Z")));
        Assert.Equal("Imports/Backup Anna iPhone/2026/2026.12/IMG_0001 (2).JPG", clash.Path);
        var movie = new byte[4096];
        new Random(7).NextBytes(movie);
        var video = await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-2", "pairedVideo", movie, "IMG_0001.MOV", "2026-11-30T23:30:00Z")));
        Assert.Equal(("waiting", "Imports/Backup Anna iPhone/2026/2026.12/IMG_0001 (2).MOV"), (video.State, video.Path));

        // what the person's library has is not written (there, with its photo); nor what a waiting file has (there, with that file)
        var photos = await PhotoIdsAsync();
        var library = await File.ReadAllBytesAsync(Path.Combine(Photos, Summer, "IMG_2041.JPG"));
        var there = await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-3", "photo", library, "IMG_2041.JPG", "2024-07-14T08:12:05Z")));
        Assert.Equal(("there", null, photos["IMG_2041.JPG"].ToString(), Library), (there.State, there.Path, there.MediaId, there.Library));
        Assert.False(Directory.Exists(Path.Combine(folder, "2024")));
        var twin = await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-4", "photo", one, "Kopie.JPG")));
        Assert.Equal(("there", item.Path, null), (twin.State, twin.Path, twin.MediaId));
        Assert.Equal(3, Directory.GetFiles(december).Length);

        // the refusals on their fields
        Assert.Equal("asset", (await ErrorAsync(await api.PostAsync("backup/files", BackupFile("", "photo", one, "a.JPG")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("resource", (await ErrorAsync(await api.PostAsync("backup/files", BackupFile("asset-5", "raw", one, "a.JPG")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("file", (await ErrorAsync(await api.PostAsync("backup/files", BackupFile("asset-5", "photo", one, "a.txt")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("takenDate", (await ErrorAsync(await api.PostAsync("backup/files", BackupFile("asset-5", "photo", one, "a.JPG", "gestern")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("file", (await ErrorAsync(await api.PostAsync("backup/files", new MultipartFormDataContent { { new StringContent("asset-5"), "asset" }, { new StringContent("photo"), "resource" } }),
            HttpStatusCode.BadRequest)).Field);
        Assert.Equal("file", (await ErrorAsync(await api.PostAsync("backup/files", JsonBody("{}")), HttpStatusCode.BadRequest)).Field);

        // a device without a library: 409; a Viewer backs up nothing: 403
        using var fresh = Device(await SignInAsync(_anna), "anna-ipad");
        Assert.Equal("library", (await ErrorAsync(await fresh.PostAsync("backup/files", BackupFile("asset-1", "photo", one, "IMG_0001.JPG")), HttpStatusCode.Conflict)).Field);
        using var viewer = Device(await SignInAsync(_ben), "ben-phone");
        await ReadAsync<DeviceDto>(await viewer.GetAsync("backup/device"));
        await WithDbAsync(db => db.Devices.Where(d => d.Key == "ben-phone").ExecuteUpdateAsync(u => u.SetProperty(d => d.LibraryId, _storage.Id)));
        await ErrorAsync(await viewer.PostAsync("backup/files", BackupFile("b-1", "photo", Jpeg("#202020-#e0e0e0", DateTime.Now), "IMG_9.JPG")), HttpStatusCode.Forbidden);

        // what the server knows: by the device's ids, by the content (any case of the hash), nothing of what it never saw
        var known = await ReadAsync<List<KnownDto>>(await api.PostAsJsonAsync("backup/known", new
        {
            items = new object[]
            {
                new { asset = "asset-1", resource = "photo" },
                new { asset = "asset-2", resource = "pairedVideo" },
                new { asset = "asset-3", resource = "photo" },
                new { asset = "elsewhere", resource = "photo", hash = Hash(library).ToUpperInvariant(), size = library.Length },
                new { asset = "elsewhere", resource = "photo", hash = Hash(library), size = 5 },
                new { asset = "asset-1", resource = "video" },
            },
        }, Json));
        Assert.Equal([("asset-1", "waiting"), ("asset-2", "waiting"), ("asset-3", "there"), ("elsewhere", "there"), ("elsewhere", "unknown"), ("asset-1", "unknown")],
            known.Select(k => (k.Asset, k.State)));
        Assert.Equal([null, null, photos["IMG_2041.JPG"].ToString(), photos["IMG_2041.JPG"].ToString(), null, null], known.Select(k => k.MediaId));
        Assert.Equal("items", (await ErrorAsync(await api.PostAsJsonAsync("backup/known", new { items = new[] { new { asset = "a", resource = "raw" } } }, Json),
            HttpStatusCode.BadRequest)).Field);
        Assert.Equal("items", (await ErrorAsync(await api.PostAsJsonAsync("backup/known", new { items = new[] { new { asset = "a", resource = "photo", hash = "abc" } } }, Json),
            HttpStatusCode.BadRequest)).Field);
        Assert.Equal("items", (await ErrorAsync(await api.PostAsJsonAsync("backup/known",
            new { items = Enumerable.Range(0, 1001).Select(i => new { asset = $"a{i}", resource = "photo" }) }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("items", (await ErrorAsync(await api.PostAsync("backup/known", JsonBody("""{"items":5}""")), HttpStatusCode.BadRequest)).Field);

        // a second app on the same phone (another device of the person) knows them by the same ids; another person knows nothing
        using var second = Device(await SignInAsync(_anna), "anna-iphone-other-app");
        Assert.Equal("waiting", (await ReadAsync<List<KnownDto>>(await second.PostAsJsonAsync("backup/known", new { items = new[] { new { asset = "asset-1", resource = "photo" } } }, Json)))[0].State);
        using var carl = Device(await SignInAsync(_carl), "carl-phone");
        Assert.Equal("unknown", (await ReadAsync<List<KnownDto>>(await carl.PostAsJsonAsync("backup/known", new { items = new[] { new { asset = "asset-1", resource = "photo" } } }, Json)))[0].State);

        // the waiting files, newest first, a page at a time, with their thumbnails
        var page = await ReadAsync<BackupPageDto>(await api.GetAsync("backup/waiting?limit=2"));
        Assert.Equal(3, page.Total);
        Assert.Equal([item.Id, video.Id], page.Items.Select(i => i.Id));
        var rest = await ReadAsync<BackupPageDto>(await api.GetAsync($"backup/waiting?limit=2&cursor={Uri.EscapeDataString(page.Next!)}"));
        Assert.Equal([clash.Id], rest.Items.Select(i => i.Id));
        Assert.Null(rest.Next);
        var thumb = await api.GetAsync($"backup/waiting/{item.Id}/thumb");
        Assert.Equal(HttpStatusCode.OK, thumb.StatusCode);
        Assert.Equal("image/jpeg", thumb.Content.Headers.ContentType?.MediaType);
        await ErrorAsync(await carl.GetAsync($"backup/waiting/{item.Id}/thumb"), HttpStatusCode.NotFound);
        await ErrorAsync(await api.GetAsync($"backup/waiting/{there.Id}/thumb"), HttpStatusCode.NotFound);
        await ErrorAsync(await api.GetAsync("backup/waiting/abc/thumb"), HttpStatusCode.NotFound);

        // discarded: into the trash of the storage, never asked for again (a file sent again is not written)
        Assert.Equal("items", (await ErrorAsync(await api.PostAsJsonAsync("backup/discard", new { items = new[] { there.Id } }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("items", (await ErrorAsync(await carl.PostAsJsonAsync("backup/discard", new { items = new[] { item.Id } }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("items", (await ErrorAsync(await api.PostAsJsonAsync("backup/discard", new { }, Json), HttpStatusCode.BadRequest)).Field);
        using (var discarded = JsonDocument.Parse(await (await api.PostAsJsonAsync("backup/discard", new { items = new object[] { clash.Id, long.Parse(video.Id) } }, Json)).Content.ReadAsStringAsync()))
        {
            Assert.Equal(2, discarded.RootElement.GetProperty("discarded").GetInt32());
        }

        Assert.Equal(["IMG_0001.JPG"], Directory.GetFiles(december).Select(Path.GetFileName));
        Assert.Single(Directory.GetFiles(Path.Combine(Photos, MediaFormats.TrashFolder), "IMG_0001 (2).JPG", SearchOption.AllDirectories));
        Assert.Equal(["there", "there"], (await ReadAsync<List<KnownDto>>(await api.PostAsJsonAsync("backup/known",
            new { items = new[] { new { asset = "asset-2", resource = "photo" }, new { asset = "asset-2", resource = "pairedVideo" } } }, Json))).Select(k => k.State));
        Assert.Equal("discarded", (await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-2", "photo", two, "IMG_0001.JPG")))).State);
        Assert.Equal(["IMG_0001.JPG"], Directory.GetFiles(december).Select(Path.GetFileName));
        var device = await ReadAsync<DeviceDto>(await api.GetAsync("backup/device"));
        Assert.Equal(new BackupCountsDto(4, 1, 0), device.Counts); // with "elsewhere", which it never sent: it was told "there" and relies on it
        Assert.NotNull(device.LastBackup);

        // never in the library: the import folder is not scanned
        await ScanAsync();
        Assert.Equal(photos.Count, (await PhotoIdsAsync()).Count);

        // removed (Settings → Devices), its folder kept: disconnected, its records gone, its files wait for the person under "Wartet auf dich"
        var connections = _factory!.Services.GetRequiredService<StorageConnections>();
        var deviceId = long.Parse(device.Id, System.Globalization.CultureInfo.InvariantCulture);
        Assert.True((await WithDbAsync(db => BackupService.RemoveAsync(db, connections, _carl.Id, deviceId, DeviceFolderChoice.Keep))).NotAllowed);
        Assert.True((await WithDbAsync(db => BackupService.RemoveAsync(db, connections, _anna.Id, deviceId, DeviceFolderChoice.Keep))).Ok);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.GetAsync("backup/device")).StatusCode);
        Assert.False(await WithDbAsync(db => db.BackupItems.AnyAsync(b => b.DeviceId == deviceId)));
        var kept = Assert.Single(await ReadAsync<List<WaitingFolderDto>>(await second.GetAsync("import/waiting")));
        Assert.Equal(("Imports/Backup Anna iPhone", "device", null, 1, true), (kept.Path, kept.Kind, kept.Device, kept.Count, kept.Owned));
    }

    [DbFact]
    public async Task Sorting_a_device_is_the_smart_import_and_runs_by_itself_when_asked()
    {
        var worker = _factory!.Services.GetRequiredService<ImportWorker>();
        _factory.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        using var api = Device(await SignInAsync(_anna), "anna-iphone");
        using var carl = Device(await SignInAsync(_carl), "carl-phone");
        await ReadAsync<DeviceDto>(await api.PutAsync("backup/device", JsonBody($$"""{"name":"iPhone","app":"matmobile","library":"{{Library}}","autoSort":false}""")));
        var folder = Path.Combine(Photos, "Imports", "Backup Anna iPhone");
        var item = await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files",
            BackupFile("asset-1", "photo", Jpeg("#e08020-#2080e0", new DateTime(2026, 12, 1, 11, 0, 0)), "IMG_0001.JPG", "2026-12-01T10:00:00Z")));

        // what waits for the person: the top of the page Import
        var waiting = Assert.Single(await ReadAsync<List<WaitingFolderDto>>(await api.GetAsync("import/waiting")));
        Assert.Equal((Library, "Familie", "Imports/Backup Anna iPhone", "Backup Anna iPhone", "device", "iPhone", 1, true),
            (waiting.Library, waiting.LibraryName, waiting.Path, waiting.Name, waiting.Kind, waiting.DeviceName, waiting.Count, waiting.Owned));
        Assert.Empty(await ReadAsync<List<WaitingFolderDto>>(await carl.GetAsync("import/waiting")));

        // sorted: an import of exactly the waiting files, reviewed through import/{token} as every import
        Assert.Equal("items", (await ErrorAsync(await api.PostAsJsonAsync("backup/sort", new { items = new[] { "999999" } }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("items", (await ErrorAsync(await carl.PostAsJsonAsync("backup/sort", new { items = new[] { item.Id } }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("items", (await ErrorAsync(await carl.PostAsync("backup/sort", null), HttpStatusCode.Conflict)).Field);
        var started = await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", null));
        var token = started.Token;
        Assert.False(started.Reopened);

        // sorted again while its review is open: that review again (never a second import, never a dead end); the folder waits with its review
        Assert.Equal(new ImportTokenDto(token, true), await ReadAsync<ImportTokenDto>(await api.PostAsJsonAsync("backup/sort", new { items = new[] { item.Id } }, Json)));
        Assert.Equal(new ImportTokenDto(token, true), await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", null)));
        var held = Assert.Single(await ReadAsync<List<WaitingFolderDto>>(await api.GetAsync("import/waiting")));
        Assert.Equal(("Imports/Backup Anna iPhone", 0, 1, token), (held.Path, held.Count, held.Held, held.Review));
        Assert.Equal("analyzing", (await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"))).State);
        var session = await SessionIdAsync(token);
        await worker.RunAsync(session, CancellationToken.None);
        var review = await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"));
        Assert.Equal(("review", 1, "Imports/Backup Anna iPhone", true, Library), (review.State, review.Total, review.Source.Path, review.Source.Move, review.Target.Library));
        var group = Assert.Single(review.Groups);
        Assert.Equal("month", group.Reason);
        Assert.Equal((true, true, 0, true), (review.Inbox, review.CanSkip, review.Waiting, Assert.Single(group.Items).HasThumb));
        var importing = await ReadAsync<ImportDto>(await api.PostAsJsonAsync($"import/{token}/decide", new { target = new { library = Library, folder = "" }, start = true }, Json));
        Assert.Equal("importing", importing.State);
        await worker.RunAsync(session, CancellationToken.None);
        Assert.Equal(("done", 1), ((await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"))).State, (await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"))).Imported));

        // moved within the storage into its album, in the folder of its year as the other albums of the library; the folder of the device stays, its month folders left empty go
        Assert.True(File.Exists(Path.Combine(Photos, "2026", group.Name, "IMG_0001.JPG")));
        Assert.True(Directory.Exists(folder));
        Assert.False(Directory.Exists(Path.Combine(folder, "2026")));

        // imported: the server knows it with its photo once the scan recorded it
        await ScanAsync();
        var photo = (await PhotoIdsAsync())["IMG_0001.JPG"];
        var known = Assert.Single(await ReadAsync<List<KnownDto>>(await api.PostAsJsonAsync("backup/known", new { items = new[] { new { asset = "asset-1", resource = "photo" } } }, Json)));
        Assert.Equal(("imported", photo.ToString(), Library), (known.State, known.MediaId, known.Library));
        Assert.Equal(new BackupCountsDto(1, 0, 1), (await ReadAsync<DeviceDto>(await api.GetAsync("backup/device"))).Counts);
        Assert.Equal("items", (await ErrorAsync(await api.PostAsync("backup/sort", null), HttpStatusCode.Conflict)).Field);

        // by itself: 30 minutes after the last upload of its month, with the suggestions as they are – an import of the history marked automatic
        await ReadAsync<DeviceDto>(await api.PatchAsync("backup/device", JsonBody("""{"autoSort":true}""")));
        await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files",
            BackupFile("asset-5", "photo", Jpeg("#20e0e0-#e02020", new DateTime(2026, 12, 3, 9, 0, 0)), "IMG_0005.JPG", "2026-12-03T08:00:00Z")));
        Assert.Equal(0, await worker.AutoSortAsync(DateTime.UtcNow, CancellationToken.None));
        Assert.Equal(1, await worker.AutoSortAsync(DateTime.UtcNow.AddMinutes(31), CancellationToken.None));
        var automatic = await WithDbAsync(db => db.ImportSessions.Where(s => s.Automatic).Select(s => new { s.Id, s.Token }).SingleAsync());
        await worker.RunAsync(automatic.Id, CancellationToken.None);
        Assert.Equal(ImportState.Importing, await WithDbAsync(db => db.ImportSessions.Where(s => s.Id == automatic.Id).Select(s => s.State).SingleAsync()));
        await worker.RunAsync(automatic.Id, CancellationToken.None);
        var history = await ReadAsync<List<ImportRowDto>>(await api.GetAsync("import/history"));
        Assert.Equal([(automatic.Token.ToString("n"), "done", true, 1), (token, "done", false, 1)], history.Select(h => (h.Token, h.State, h.Automatic, h.Imported)));
        Assert.All(history, h => Assert.Equal(("Imports/Backup Anna iPhone", Library), (h.Path, h.Library)));
        Assert.Empty(Directory.GetFiles(folder, "*", SearchOption.AllDirectories));
        Assert.Equal(0, await worker.AutoSortAsync(DateTime.UtcNow.AddMinutes(45), CancellationToken.None));
    }

    [DbFact]
    public async Task The_rules_of_the_inbox_decide_what_the_review_suggests_rejects_and_discards()
    {
        var worker = _factory!.Services.GetRequiredService<ImportWorker>();
        _factory.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        using var api = Device(await SignInAsync(_anna), "anna-iphone");
        using var ben = Client(await SignInAsync(_ben));
        using var carl = Client(await SignInAsync(_carl));

        // the default: screenshots are suggested; a Viewer reads, may not change; somebody who does not see the library gets 404
        var rules = await ReadAsync<InboxRulesDto>(await api.GetAsync($"libraries/{Library}/inbox-rules"));
        Assert.Equal((1, false, true), (rules.Version, rules.Custom, rules.CanChange));
        var rule = Assert.Single(rules.Rules);
        Assert.Equal(("screenshots", "suggest", true), (string.Join(",", rule.When.Kinds), rule.Then, rule.Enabled));
        Assert.False((await ReadAsync<InboxRulesDto>(await ben.GetAsync($"libraries/{Library}/inbox-rules"))).CanChange);
        Assert.Equal(HttpStatusCode.Forbidden, (await ben.PutAsync($"libraries/{Library}/inbox-rules", JsonBody("""{"rules":null}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await carl.GetAsync($"libraries/{Library}/inbox-rules")).StatusCode);

        // refused on the field it is about, nothing saved
        Assert.Equal("rules[0].when.kinds", (await ErrorAsync(await api.PutAsync($"libraries/{Library}/inbox-rules",
            JsonBody("""{"rules":[{"when":{"kinds":["receipts"]},"then":"reject"}]}""")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("rules[1].when", (await ErrorAsync(await api.PutAsync($"libraries/{Library}/inbox-rules",
            JsonBody("""{"rules":[{"when":{"kinds":["videos"]},"then":"reject"},{"when":{},"then":"reject"}]}""")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("rules[0].then", (await ErrorAsync(await api.PutAsync($"libraries/{Library}/inbox-rules",
            JsonBody("""{"rules":[{"when":{"kinds":["videos"]},"then":"later"}]}""")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("rules[0].when.to", (await ErrorAsync(await api.PutAsync($"libraries/{Library}/inbox-rules",
            JsonBody("""{"rules":[{"when":{"from":"2026-12-02","to":"2026-12-01"},"then":"reject"}]}""")), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("rules", (await ErrorAsync(await api.PutAsync($"libraries/{Library}/inbox-rules", JsonBody("""{"rule":[]}""")), HttpStatusCode.BadRequest)).Field);
        Assert.False((await ReadAsync<InboxRulesDto>(await api.GetAsync($"libraries/{Library}/inbox-rules"))).Custom);

        // the rules of the library: in order, the first that fits wins
        var saved = await ReadAsync<InboxRulesDto>(await api.PutAsync($"libraries/{Library}/inbox-rules", JsonBody("""
            {"rules":[
              {"name":"","when":{"kinds":["screenshots"]},"then":"suggest"},
              {"name":"Zettel","when":{"aspects":["tall"]},"then":"discard"},
              {"name":"","when":{"from":"2026-12-02","to":"2026-12-02"},"then":"reject"},
              {"name":"Aus","enabled":false,"when":{"kinds":["videos"]},"then":"discard"}
            ]}
            """)));
        Assert.Equal((true, 4), (saved.Custom, saved.Rules.Count));
        Assert.Equal(("tall", "discard", "Zettel"), (string.Join(",", saved.Rules[1].When.Aspects), saved.Rules[1].Then, saved.Rules[1].Name));
        Assert.Equal(("2026-12-02", "2026-12-02", false), (saved.Rules[2].When.From, saved.Rules[2].When.To, saved.Rules[3].Enabled));

        // a backup: a screenshot, a receipt (tall), a photo of the 2nd and a photo of the 1st
        await ReadAsync<DeviceDto>(await api.PutAsync("backup/device", JsonBody($$"""{"name":"iPhone","app":"matmobile","library":"{{Library}}"}""")));
        await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-s", "photo",
            Jpeg("#ffffff-#e0e0e0", new DateTime(2026, 12, 1, 9, 0, 0)), "Screenshot_20261201-090000.jpg", "2026-12-01T08:00:00Z")));
        await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-z", "photo",
            Jpeg("#f0f0e0-#a0a0a0", new DateTime(2026, 12, 1, 9, 30, 0), 120, 320), "IMG_0002.JPG", "2026-12-01T08:30:00Z")));
        await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-d", "photo",
            Jpeg("#20e020-#2020e0", new DateTime(2026, 12, 2, 12, 0, 0)), "IMG_0003.JPG", "2026-12-02T11:00:00Z")));
        await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-k", "photo",
            Jpeg("#e08020-#2080e0", new DateTime(2026, 12, 1, 11, 0, 0)), "IMG_0004.JPG", "2026-12-01T10:00:00Z")));
        var token = (await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", null))).Token;
        var session = await SessionIdAsync(token);
        await worker.RunAsync(session, CancellationToken.None);
        var review = await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"));
        var files = review.Groups.SelectMany(g => g.Items).ToDictionary(i => i.FileName);
        Assert.Equal(("Bildschirmfotos", "suggest", false, null), (files["Screenshot_20261201-090000.jpg"].Rule?.Reason, files["Screenshot_20261201-090000.jpg"].Rule?.Then,
            files["Screenshot_20261201-090000.jpg"].Rule?.Dismissed, files["Screenshot_20261201-090000.jpg"].Fate));
        Assert.Equal(("Zettel", "discard", "discard"), (files["IMG_0002.JPG"].Rule?.Reason, files["IMG_0002.JPG"].Rule?.Then, files["IMG_0002.JPG"].Fate));
        Assert.Equal(("reject", "reject"), (files["IMG_0003.JPG"].Rule?.Then, files["IMG_0003.JPG"].Fate));
        Assert.Null(files["IMG_0004.JPG"].Rule);
        Assert.Equal(new[] { "IMG_0002.JPG", "IMG_0003.JPG", "Screenshot_20261201-090000.jpg" },
            review.Cleanup!.Select(id => files.Values.Single(f => f.Id == id).FileName).Order(StringComparer.Ordinal));

        // the refusals of a fate, on their fields; nothing decided
        var group = review.Groups.First(g => g.Items.Any(i => i.FileName == "IMG_0004.JPG"));
        Assert.Equal("item:" + files["IMG_0004.JPG"].Id, (await ErrorAsync(await api.PostAsJsonAsync($"import/{token}/decide",
            new { items = new[] { new { id = files["IMG_0004.JPG"].Id, fate = "later" } } }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("items", (await ErrorAsync(await api.PostAsJsonAsync($"import/{token}/decide",
            new { items = new[] { new { id = "999999", fate = "reject" } } }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("group:" + group.Id, (await ErrorAsync(await api.PostAsJsonAsync($"import/{token}/decide",
            new { groups = new[] { new { id = group.Id, fate = "later" } } }, Json), HttpStatusCode.BadRequest)).Field);

        // the person: the screenshot rejected, the photo of the 2nd taken back out of "Aufräumen?" (imported as its group says); the receipt stays discarded
        var decided = await ReadAsync<ImportDto>(await api.PostAsJsonAsync($"import/{token}/decide", new
        {
            target = new { library = Library, folder = "" },
            items = new object[]
            {
                new { id = files["Screenshot_20261201-090000.jpg"].Id, fate = "reject" },
                new { id = files["IMG_0003.JPG"].Id, fate = (string?)null, dismissed = true },
            },
        }, Json));
        var now = decided.Groups.SelectMany(g => g.Items).ToDictionary(i => i.FileName);
        Assert.Equal(("reject", null, true), (now["Screenshot_20261201-090000.jpg"].Fate, now["IMG_0003.JPG"].Fate, now["IMG_0003.JPG"].Rule!.Dismissed));
        Assert.Equal(2, decided.Cleanup!.Count);
        await ReadAsync<ImportDto>(await api.PostAsJsonAsync($"import/{token}/decide", new { start = true }, Json));
        await worker.RunAsync(session, CancellationToken.None);
        var done = await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"));
        Assert.Equal(("done", 3, 1, 1), (done.State, done.Imported, done.Rejected, done.Discarded));
        Assert.Equal("discarded", done.Groups.SelectMany(g => g.Items).Single(i => i.FileName == "IMG_0002.JPG").State);

        // the receipt in the trash of the storage and never uploaded again; the screenshot in its album and rejected (sidecar, then the record)
        Assert.Single(Directory.GetFiles(Path.Combine(Photos, MediaFormats.TrashFolder), "IMG_0002.JPG", SearchOption.AllDirectories));
        Assert.Equal("there", Assert.Single(await ReadAsync<List<KnownDto>>(await api.PostAsJsonAsync("backup/known",
            new { items = new[] { new { asset = "asset-z", resource = "photo" } } }, Json))).State);
        Assert.Equal(BackupState.Discarded, await WithDbAsync(db => db.BackupItems.Where(b => b.Asset == "asset-z").Select(b => b.State).SingleAsync()));
        var screenshot = Assert.Single(Directory.GetFiles(Photos, "Screenshot_20261201-090000.jpg", SearchOption.AllDirectories), f => !f.Contains(MediaFormats.TrashFolder));
        var sidecar = XmpSidecar.Read(await File.ReadAllTextAsync(screenshot + ".xmp"))!;
        Assert.Equal(PhotoFlag.Reject, sidecar.Marks.Flag);
        Assert.NotNull(sidecar.Marks.RejectedAt);
        await ScanAsync();
        var ids = await PhotoIdsAsync();
        var records = await WithDbAsync(db => db.Media.Where(m => m.StorageId == _storage.Id).ToDictionaryAsync(m => m.FileName, m => new { m.Flag, m.RejectedAt }));
        Assert.Equal(PhotoFlag.Reject, records["Screenshot_20261201-090000.jpg"].Flag);
        Assert.NotNull(records["Screenshot_20261201-090000.jpg"].RejectedAt);
        Assert.Equal((PhotoFlag.None, PhotoFlag.None), (records["IMG_0003.JPG"].Flag, records["IMG_0004.JPG"].Flag));
        Assert.False(records.ContainsKey("IMG_0002.JPG"));
        Assert.Contains("IMG_0004.JPG", ids.Keys);

        // the automatic sorting: a rule that discards acts by itself, one that suggests does not (the screenshot is imported as usual)
        await ReadAsync<DeviceDto>(await api.PatchAsync("backup/device", JsonBody("""{"autoSort":true}""")));
        await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-z2", "photo",
            Jpeg("#a0f0e0-#a0a0f0", new DateTime(2026, 12, 3, 9, 30, 0), 110, 300), "IMG_0012.JPG", "2026-12-03T08:30:00Z")));
        await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-s2", "photo",
            Jpeg("#ffffff-#d0d0d0", new DateTime(2026, 12, 3, 9, 0, 0)), "Screenshot_20261203-090000.jpg", "2026-12-03T08:00:00Z")));
        Assert.Equal(1, await worker.AutoSortAsync(DateTime.UtcNow.AddMinutes(31), CancellationToken.None));
        var automatic = await WithDbAsync(db => db.ImportSessions.Where(s => s.Automatic).Select(s => new { s.Id, s.Token }).SingleAsync());
        await worker.RunAsync(automatic.Id, CancellationToken.None);
        await worker.RunAsync(automatic.Id, CancellationToken.None);
        var sorted = await ReadAsync<ImportDto>(await api.GetAsync($"import/{automatic.Token:n}"));
        Assert.Equal(("done", 1, 0, 1), (sorted.State, sorted.Imported, sorted.Rejected, sorted.Discarded));
        var second = Assert.Single(Directory.GetFiles(Photos, "Screenshot_20261203-090000.jpg", SearchOption.AllDirectories), f => !f.Contains(MediaFormats.TrashFolder));
        Assert.False(File.Exists(second + ".xmp") && XmpSidecar.Read(await File.ReadAllTextAsync(second + ".xmp"))!.Marks.Flag == PhotoFlag.Reject);

        // back to the default
        Assert.False((await ReadAsync<InboxRulesDto>(await api.PutAsync($"libraries/{Library}/inbox-rules", JsonBody("""{"rules":null}""")))).Custom);
    }

    [DbFact]
    public async Task A_backup_of_two_years_is_sorted_year_by_year_over_the_api_and_on_the_page()
    {
        using var api = await DeviceOfAnnaAsync();
        await BackUpAsync(api, "asset-a", "#e04040-#4040e0", new DateTime(2025, 11, 5, 9, 0, 0), "IMG_0001.JPG");
        await BackUpAsync(api, "asset-b", "#40e040-#e0e040", new DateTime(2026, 2, 1, 9, 0, 0), "IMG_0002.JPG");
        await BackUpAsync(api, "asset-c", "#4040e0-#e04040", new DateTime(2026, 11, 5, 9, 0, 0), "IMG_0003.JPG");

        // the years wait each for itself, the newest first; what an older app reads is as before
        async Task<JsonElement> WaitingAsync() => Assert.Single((await api.GetFromJsonAsync<JsonElement>("import/waiting")).EnumerateArray().ToList());
        static List<(int, int, string?, int)> Periods(JsonElement row) =>
            [.. row.GetProperty("periods").EnumerateArray().Select(p => (p.GetProperty("year").GetInt32(), p.GetProperty("count").GetInt32(), p.GetProperty("review").GetString(), p.GetProperty("held").GetInt32()))];
        var row = await WaitingAsync();
        Assert.Equal((3, false, JsonValueKind.Null), (row.GetProperty("count").GetInt32(), row.GetProperty("autoSort").GetBoolean(), row.GetProperty("review").ValueKind));
        Assert.Equal([(2026, 2, null, 0), (2025, 1, null, 0)], Periods(row));

        // a year that is none, a year beside chosen files, a year with nothing in it
        var item = (await BackupItemsAsync())["IMG_0001.JPG"].Id;
        foreach (var wrong in new[] { """{"year":"2026"}""", """{"year":20260}""", """{"year":2026.5}""", $$"""{"year":2026,"items":[{{item}}]}""" })
        {
            Assert.Equal("year", (await ErrorAsync(await api.PostAsync("backup/sort", JsonBody(wrong)), HttpStatusCode.BadRequest)).Field);
        }

        Assert.Equal("items", (await ErrorAsync(await api.PostAsync("backup/sort", JsonBody("""{"year":2019}""")), HttpStatusCode.Conflict)).Field);

        // the review of 2026 holds only its files; asked again it opens the same one, 2025 goes beside it
        var sorted = await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", JsonBody("""{"year":2026}""")));
        Assert.Equal([(2026, 0, sorted.Token, 2), (2025, 1, null, 0)], Periods(await WaitingAsync()));
        Assert.Equal(sorted.Token, (await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", JsonBody("""{"year":2026}""")))).Token);
        var other = (await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", JsonBody("""{"year":2025}""")))).Token;
        Assert.NotEqual(sorted.Token, other);

        // the page: what waits in one line with the button for all of it, a line per year
        using var web = await WebAsync(_anna);
        var page = WebUtility.HtmlDecode(await web.GetStringAsync("/Import"));
        Assert.Contains("handler=Auto", page, StringComparison.Ordinal);
        Assert.Contains($"/Import/Review/{sorted.Token}", page, StringComparison.Ordinal);
        Assert.Contains($"/Import/Review/{other}", page, StringComparison.Ordinal);

        // the review: two months, two albums; into the folders of their years, as the library has one already
        var worker = _factory!.Services.GetRequiredService<ImportWorker>();
        await worker.RunAsync(await SessionIdAsync(sorted.Token), CancellationToken.None);
        var review = await api.GetFromJsonAsync<JsonElement>($"import/{sorted.Token}");
        Assert.True(review.GetProperty("target").GetProperty("yearFolders").GetBoolean());
        Assert.Equal(["month", "month"], review.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("reason").GetString()));
        Assert.Contains("name=\"YearFolders\"", await web.GetStringAsync($"/Import/Review/{sorted.Token}"), StringComparison.Ordinal);

        // an app that knows nothing of it leaves it as it is; one that says no gets the albums at the top
        var kept = await (await api.PostAsync($"import/{sorted.Token}/decide", JsonBody("""{"target":{"folder":""}}"""))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(kept.GetProperty("target").GetProperty("yearFolders").GetBoolean());
        await ReadAsync<ImportDto>(await api.PostAsync($"import/{sorted.Token}/decide", JsonBody("""{"target":{"yearFolders":false},"start":true}""")));
        await worker.RunAsync(await SessionIdAsync(sorted.Token), CancellationToken.None);
        foreach (var group in review.GetProperty("groups").EnumerateArray())
        {
            Assert.Single(Directory.GetFiles(Path.Combine(Photos, group.GetProperty("name").GetString()!), "*.JPG"));
        }

        // the button for all of it: the device sorts by itself from now on
        var form = System.Text.RegularExpressions.Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        var device = await WithDbAsync(db => db.Devices.Where(d => d.UserId == _anna.Id).Select(d => d.Id).SingleAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await web.PostAsync("/Import?handler=Auto", new FormUrlEncodedContent([new("id", $"{device}"), new("__RequestVerificationToken", form)]))).StatusCode);
        Assert.True((await WaitingAsync()).GetProperty("autoSort").GetBoolean());
        Assert.DoesNotContain("handler=Auto", await web.GetStringAsync("/Import"), StringComparison.Ordinal);
    }

    /// <summary>A person signed in to the web by the page itself.</summary>
    private async Task<HttpClient> WebAsync(User user)
    {
        await WithDbAsync(db => db.Users.Where(u => u.Id == user.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.PasswordHash, _factory!.Services.GetRequiredService<MatPhoto.Services.PasswordService>().Hash("Start12345"))));
        var web = _factory!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var form = System.Text.RegularExpressions.Regex.Match(await web.GetStringAsync("/Account/Login"), "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        var answer = await web.PostAsync("/Account/Login", new FormUrlEncodedContent([new("Email", user.Email), new("Password", "Start12345"), new("__RequestVerificationToken", form)]));
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        return web;
    }

    [DbFact]
    public async Task A_device_tells_what_it_never_backs_up_and_the_web_says_so()
    {
        using var api = Device(await SignInAsync(_anna), "anna-iphone");
        var photos = string.Join(',', Enumerable.Range(0, 3000).Select(i => $"\"A{i:D8}-0000-4000-8000-000000000000/L0/001\""));
        var body = """{"name":"iPhone","app":"matmobile","library":""" + "\"" + Library + "\"" + ""","selection":{"albums":null,"videos":true,"screenshots":true,"since":null,"wifiOnly":true,"notBackedUp":{"albums":["Nicht sichern"],"photos":[""" + photos + """],"photoCount":3000,"hidden":true,"later":1}}}""";
        Assert.True(body.Length > 16000, "more than the column of before took");
        await ReadAsync<DeviceDto>(await api.PutAsync("backup/device", JsonBody(body)));
        var stored = await WithDbAsync(db => db.Devices.Where(d => d.UserId == _anna.Id).Select(d => d.Selection).SingleAsync());
        using (var selection = JsonDocument.Parse(stored!))
        {
            var never = selection.RootElement.GetProperty("notBackedUp");
            Assert.Equal((3000, 3000, true, 1), (never.GetProperty("photos").GetArrayLength(), never.GetProperty("photoCount").GetInt32(), never.GetProperty("hidden").GetBoolean(),
                never.GetProperty("later").GetInt32()));
        }

        Assert.Equal("Alle Fotos · nur WLAN · ohne „Nicht sichern“ · 3000 Fotos ausgeschlossen · ohne ausgeblendete", DevicesText(stored));

        // refused on its field, nothing changed: a photo that is no text, a count that is no number, too many photos
        Assert.Equal("selection.notBackedUp", (await ErrorAsync(await api.PatchAsync("backup/device", JsonBody("""{"selection":{"notBackedUp":{"photos":[7]}}}""")),
            HttpStatusCode.BadRequest)).Field);
        Assert.Equal("selection.notBackedUp", (await ErrorAsync(await api.PatchAsync("backup/device", JsonBody("""{"selection":{"notBackedUp":{"photoCount":"viele"}}}""")),
            HttpStatusCode.BadRequest)).Field);
        var many = string.Join(',', Enumerable.Range(0, AppLibrary.MaxNotBackedUp + 1).Select(i => $"\"{i}\""));
        Assert.Equal("selection.notBackedUp", (await ErrorAsync(await api.PatchAsync("backup/device", JsonBody("""{"selection":{"notBackedUp":{"photos":[""" + many + "]}}}")),
            HttpStatusCode.BadRequest)).Field);
        Assert.Equal(stored, await WithDbAsync(db => db.Devices.Where(d => d.UserId == _anna.Id).Select(d => d.Selection).SingleAsync()));

        // an older app sends none: as before
        await ReadAsync<DeviceDto>(await api.PatchAsync("backup/device", JsonBody("""{"selection":{"albums":["Familie"],"videos":false}}""")));
        Assert.Equal("1 Alben · ohne Videos", DevicesText(
            await WithDbAsync(db => db.Devices.Where(d => d.UserId == _anna.Id).Select(d => d.Selection).SingleAsync())));
    }

    /// <summary>The line of Settings → Geräte in German, whatever language the computer running the tests speaks (CI runs in English).</summary>
    private static string DevicesText(string? selection)
    {
        var culture = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("de-DE");
        try
        {
            return MatPhoto.Pages.Account.DevicesModel.SelectionText(selection);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = culture;
        }
    }

    [DbFact]
    public async Task The_image_model_discards_what_looks_like_a_photo_rejected_before()
    {
        var model = _factory!.Services.GetRequiredService<MatPhoto.Services.Images.ImageModel>();
        if (!model.IsAvailable)
        {
            return; // without the files of the model (node scripts/models.js): skipped
        }

        var worker = _factory.Services.GetRequiredService<ImportWorker>();
        var looker = _factory.Services.GetRequiredService<MatPhoto.Services.Images.ImageEmbeddingWorker>();
        _factory.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        using var api = Device(await SignInAsync(_anna), "anna-iphone");
        using var ben = Client(await SignInAsync(_ben));

        // off by default; a Viewer may not switch it on; the library's rule: what looks like a rejected photo is discarded
        Assert.False((await ReadAsync<InboxRulesDto>(await api.GetAsync($"libraries/{Library}/inbox-rules"))).ImageModel!.Enabled);
        Assert.Equal(HttpStatusCode.Forbidden, (await ben.PutAsync($"libraries/{Library}/inbox-rules", JsonBody("""{"imageModel":true}"""))).StatusCode);
        Assert.Equal("imageModel", (await ErrorAsync(await api.PutAsync($"libraries/{Library}/inbox-rules", JsonBody("""{"imageModel":"yes"}""")), HttpStatusCode.BadRequest)).Field);
        var on = await ReadAsync<InboxRulesDto>(await api.PutAsync($"libraries/{Library}/inbox-rules", JsonBody("""
            {"imageModel":true,"rules":[{"name":"","when":{"similar":"normal"},"then":"discard"}]}
            """)));
        Assert.Equal((true, true, "normal"), (on.ImageModel!.Enabled, on.ImageModel.Available, on.Rules[0].When.Similar));

        // a receipt comes in and is rejected; the image model looks at the library
        await ReadAsync<DeviceDto>(await api.PutAsync("backup/device", JsonBody($$"""{"name":"iPhone","app":"matmobile","library":"{{Library}}"}""")));
        await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-r1", "photo", ImageModelTests.Receipt(0), "IMG_R1.JPG", "2026-12-01T08:00:00Z")));
        var first = (await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", null))).Token;
        await worker.RunAsync(await SessionIdAsync(first), CancellationToken.None);
        Assert.Null(Assert.Single((await ReadAsync<ImportDto>(await api.GetAsync($"import/{first}"))).Groups.SelectMany(g => g.Items)).Rule); // no example yet
        await ReadAsync<ImportDto>(await api.PostAsJsonAsync($"import/{first}/decide", new { target = new { library = Library, folder = "" }, start = true }, Json));
        await worker.RunAsync(await SessionIdAsync(first), CancellationToken.None);
        await ScanAsync();
        var receipt = (await PhotoIdsAsync())["IMG_R1.JPG"];
        await ReadAsync<MediaDto>(await api.PutAsync($"libraries/{Library}/media/{receipt}/marks", JsonBody(Marks(-1))));
        while (await looker.RunOnceAsync(CancellationToken.None) > 0)
        {
        }

        Assert.NotNull(await WithDbAsync(db => db.Media.Where(m => m.Id == receipt).Select(m => m.ImageEmbedding).SingleAsync()));
        var state = (await ReadAsync<InboxRulesDto>(await api.GetAsync($"libraries/{Library}/inbox-rules"))).ImageModel!;
        Assert.True(state.Done == state.Total && state.Total > 1, $"{state.Done} of {state.Total}");

        // the next backup: another receipt is discarded by the rule, the colourful photo stays
        await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-r2", "photo", ImageModelTests.Receipt(1), "IMG_R2.JPG", "2026-12-02T08:00:00Z")));
        await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-p", "photo", Jpeg("#e08020-#2080e0", new DateTime(2026, 12, 2, 10, 0, 0)), "IMG_P.JPG", "2026-12-02T09:00:00Z")));
        var second = (await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", null))).Token;
        await worker.RunAsync(await SessionIdAsync(second), CancellationToken.None);
        var files = (await ReadAsync<ImportDto>(await api.GetAsync($"import/{second}"))).Groups.SelectMany(g => g.Items).ToDictionary(i => i.FileName);
        Assert.Equal(("discard", "discard"), (files["IMG_R2.JPG"].Rule?.Then, files["IMG_R2.JPG"].Fate));
        Assert.Contains("abgelehnte", files["IMG_R2.JPG"].Rule!.Reason);
        Assert.Null(files["IMG_P.JPG"].Rule);

        // switched off: no rule of the image model fits any more
        Assert.Equal(HttpStatusCode.OK, (await api.PostAsync($"import/{second}/cancel", null)).StatusCode);
        Assert.False((await ReadAsync<InboxRulesDto>(await api.PutAsync($"libraries/{Library}/inbox-rules", JsonBody("""{"imageModel":false}""")))).ImageModel!.Enabled);
        var third = (await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", null))).Token;
        await worker.RunAsync(await SessionIdAsync(third), CancellationToken.None);
        Assert.All((await ReadAsync<ImportDto>(await api.GetAsync($"import/{third}"))).Groups.SelectMany(g => g.Items), item => Assert.Null(item.Rule));
    }

    // ---- sorting an import: skip, move, merge, the open review (15.12.2026) ---------------------------------------------------------------------------

    /// <summary>Backs up a photo of a phone taken at <paramref name="taken"/> (UTC: the clock of the photo one hour later, as in Germany in winter).</summary>
    private static async Task<BackupItemDto> BackUpAsync(HttpClient api, string asset, string colours, DateTime taken, string fileName)
        => await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files",
            BackupFile(asset, "photo", Jpeg(colours, taken.AddHours(1)), fileName, taken.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture))));

    /// <summary>A device of Anna that backs up into the library (<paramref name="autoSort"/>: its files are sorted by themselves).</summary>
    private async Task<HttpClient> DeviceOfAnnaAsync(bool autoSort = false)
    {
        var api = Device(await SignInAsync(_anna), "anna-iphone");
        await ReadAsync<DeviceDto>(await api.PutAsync("backup/device",
            JsonBody($$"""{"name":"iPhone","app":"matmobile","library":"{{Library}}","autoSort":{{(autoSort ? "true" : "false")}}}""")));
        return api;
    }

    private Task<Dictionary<string, BackupItem>> BackupItemsAsync() =>
        WithDbAsync(db => db.BackupItems.AsNoTracking().ToDictionaryAsync(b => b.FileName));

    /// <summary>The files a storage cannot read while the result is not disposed (the analysis finds them unreadable).</summary>
    private IDisposable Unreadable(params string[] names) =>
        Faults(path => names.Any(n => path.EndsWith("/" + n, StringComparison.Ordinal)) ? new StorageException(StorageError.Worded, "Die Datei ist beschädigt.") : null);

    [DbFact]
    public async Task A_file_skipped_in_the_review_stays_waiting_and_only_a_person_sorts_it_again()
    {
        var worker = _factory!.Services.GetRequiredService<ImportWorker>();
        _factory.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        using var api = await DeviceOfAnnaAsync(autoSort: true);
        var month = Path.Combine(Photos, "Imports", "Backup Anna iPhone", "2026");

        // two photos of the 1st of February, one of the 5th of November, one of the 10th of December (an album per month) and one the analysis cannot read
        await BackUpAsync(api, "asset-a", "#e04040-#4040e0", new DateTime(2026, 2, 1, 9, 0, 0), "IMG_0001.JPG");
        await BackUpAsync(api, "asset-b", "#40e040-#e0e040", new DateTime(2026, 2, 1, 10, 0, 0), "IMG_0002.JPG");
        await BackUpAsync(api, "asset-c", "#4040e0-#e04040", new DateTime(2026, 11, 5, 9, 0, 0), "IMG_0003.JPG");
        await BackUpAsync(api, "asset-d", "#e0e040-#40e0e0", new DateTime(2026, 12, 10, 9, 0, 0), "IMG_0004.JPG");
        await BackUpAsync(api, "asset-x", "#202020-#e0e0e0", new DateTime(2026, 12, 11, 9, 0, 0), "IMG_0005.JPG");
        string token;
        using (Unreadable("IMG_0005.JPG"))
        {
            token = (await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", null))).Token;
            await worker.RunAsync(await SessionIdAsync(token), CancellationToken.None);
        }

        var review = await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"));
        Assert.Equal(("review", true, true, 0), (review.State, review.Inbox, review.CanSkip, review.Waiting));
        Assert.Equal("IMG_0005.JPG", Assert.Single(review.Unreadable!).FileName);
        Assert.Equal([2, 1, 1], review.Groups.Select(g => g.Items.Count));
        var (first, fifth, tenth) = (review.Groups[0], review.Groups[1], review.Groups[2]);
        var skipped = first.Items.Single(i => i.FileName == "IMG_0002.JPG");
        var lone = Assert.Single(fifth.Items);

        // a group is skipped by include false (its fate stays import, reject or discard); a fate not known is refused; nothing is saved
        var decide = $"import/{token}/decide";
        Assert.Equal("group:" + fifth.Id, (await ErrorAsync(await api.PostAsJsonAsync(decide, new { groups = new[] { new { id = fifth.Id, fate = "skip" } } }, Json),
            HttpStatusCode.BadRequest)).Field);
        Assert.Equal("item:" + skipped.Id, (await ErrorAsync(await api.PostAsJsonAsync(decide, new { items = new[] { new { id = skipped.Id, fate = "later" } } }, Json),
            HttpStatusCode.BadRequest)).Field);

        // the second photo of the 1st skipped, the photo of the 5th skipped (its album needs no name then), the 10th switched off
        var decided = await ReadAsync<ImportDto>(await api.PostAsJsonAsync(decide, new
        {
            target = new { library = Library, folder = "" },
            groups = new object[] { new { id = fifth.Id, name = " ", include = true }, new { id = tenth.Id, include = false } },
            items = new[] { new { id = skipped.Id, fate = "skip" }, new { id = lone.Id, fate = "skip" } },
        }, Json));
        Assert.Equal(("skip", "skip", fifth.Name), (decided.Groups[0].Items.Single(i => i.Id == skipped.Id).Fate, decided.Groups[1].Items[0].Fate, decided.Groups[1].Name));
        await ReadAsync<ImportDto>(await api.PostAsJsonAsync(decide, new { start = true }, Json));
        await worker.RunAsync(await SessionIdAsync(token), CancellationToken.None);

        // imported one, four wait: in the folder of the device, as waiting files of the device and under "Wartet auf dich"; no folder made for the 5th
        var done = await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"));
        Assert.Equal(("done", 1, 4), (done.State, done.Imported, done.Waiting));
        Assert.Equal("skip", done.Groups[0].Items.Single(i => i.Id == skipped.Id).Fate);
        Assert.Equal(["IMG_0002.JPG", "IMG_0003.JPG", "IMG_0004.JPG", "IMG_0005.JPG"], Directory.GetFiles(month, "*", SearchOption.AllDirectories).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.True(File.Exists(Path.Combine(Photos, "2026", first.Name, "IMG_0001.JPG")));
        Assert.False(Directory.Exists(Path.Combine(Photos, "2026", fifth.Name)));
        Assert.Equal(4, (await ReadAsync<BackupPageDto>(await api.GetAsync("backup/waiting"))).Total);
        var waiting = Assert.Single(await ReadAsync<List<WaitingFolderDto>>(await api.GetAsync("import/waiting")));
        Assert.Equal((4, 0, (string?)null), (waiting.Count, waiting.Held, waiting.Review));
        var items = await BackupItemsAsync();
        Assert.Equal((BackupState.Imported, (DateTime?)null), (items["IMG_0001.JPG"].State, items["IMG_0001.JPG"].SkippedDate));
        Assert.All(new[] { "IMG_0002.JPG", "IMG_0003.JPG", "IMG_0004.JPG", "IMG_0005.JPG" }, name =>
            Assert.Equal((BackupState.Waiting, true), (items[name].State, items[name].SkippedDate is not null)));

        // the automatic sorting leaves what a person skipped, switched off or could not read
        Assert.Equal(0, await worker.AutoSortAsync(DateTime.UtcNow.AddMinutes(31), CancellationToken.None));

        // a person sorts them: all four, imported this time
        var again = await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", null));
        Assert.False(again.Reopened);
        await worker.RunAsync(await SessionIdAsync(again.Token), CancellationToken.None);
        Assert.Equal(4, (await ReadAsync<ImportDto>(await api.GetAsync($"import/{again.Token}"))).Groups.Sum(g => g.Items.Count));
        await ReadAsync<ImportDto>(await api.PostAsJsonAsync($"import/{again.Token}/decide", new { target = new { library = Library, folder = "" }, start = true }, Json));
        await worker.RunAsync(await SessionIdAsync(again.Token), CancellationToken.None);
        Assert.Equal(("done", 4, 0), ((await ReadAsync<ImportDto>(await api.GetAsync($"import/{again.Token}"))).State,
            (await ReadAsync<ImportDto>(await api.GetAsync($"import/{again.Token}"))).Imported, (await ReadAsync<ImportDto>(await api.GetAsync($"import/{again.Token}"))).Waiting));
        Assert.All((await BackupItemsAsync()).Values, b => Assert.Equal((BackupState.Imported, (DateTime?)null), (b.State, b.SkippedDate)));

        // an automatic import leaves a file it cannot read waiting once: no new import of it every hour
        await BackUpAsync(api, "asset-y", "#a0a0a0-#202020", new DateTime(2026, 12, 12, 9, 0, 0), "IMG_0006.JPG");
        using (Unreadable("IMG_0006.JPG"))
        {
            Assert.Equal(1, await worker.AutoSortAsync(DateTime.UtcNow.AddMinutes(31), CancellationToken.None));
            var automatic = await WithDbAsync(db => db.ImportSessions.Where(s => s.Automatic).Select(s => s.Id).SingleAsync());
            await worker.RunAsync(automatic, CancellationToken.None);
            await worker.RunAsync(automatic, CancellationToken.None);
            Assert.Equal(ImportState.Done, await WithDbAsync(db => db.ImportSessions.Where(s => s.Id == automatic).Select(s => s.State).SingleAsync()));
        }

        Assert.NotNull((await BackupItemsAsync())["IMG_0006.JPG"].SkippedDate);
        Assert.Equal(0, await worker.AutoSortAsync(DateTime.UtcNow.AddHours(3), CancellationToken.None));
    }

    [DbFact]
    public async Task Photos_move_into_another_album_or_a_new_one_and_albums_merge_in_the_review()
    {
        var worker = _factory!.Services.GetRequiredService<ImportWorker>();
        _factory.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        using var api = await DeviceOfAnnaAsync();
        using var carl = Client(await SignInAsync(_carl));
        await BackUpAsync(api, "asset-a", "#e04040-#4040e0", new DateTime(2026, 2, 1, 9, 0, 0), "IMG_A.JPG");
        await BackUpAsync(api, "asset-b", "#40e040-#e0e040", new DateTime(2026, 2, 1, 10, 0, 0), "IMG_B.JPG");
        await BackUpAsync(api, "asset-c", "#4040e0-#e04040", new DateTime(2026, 11, 5, 9, 0, 0), "IMG_C.JPG");
        await BackUpAsync(api, "asset-d", "#e0e040-#40e0e0", new DateTime(2026, 11, 5, 10, 0, 0), "IMG_D.JPG");
        await BackUpAsync(api, "asset-e", "#40e0e0-#e040e0", new DateTime(2026, 12, 10, 9, 0, 0), "IMG_E.JPG");
        await BackUpAsync(api, "asset-x", "#202020-#e0e0e0", new DateTime(2026, 12, 11, 9, 0, 0), "IMG_X.JPG");
        string token;
        using (Unreadable("IMG_X.JPG"))
        {
            token = (await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", null))).Token;
            await worker.RunAsync(await SessionIdAsync(token), CancellationToken.None);
        }

        // the town of D as GeoNames names it (the analysis read none: the photos have no position) – the API speaks German: "München"; D rejected of its own
        await WithDbAsync(db => db.ImportItems.Where(i => i.FileName == "IMG_D.JPG").ExecuteUpdateAsync(u => u.SetProperty(i => i.City, "Munich").SetProperty(i => i.Country, "Germany")));
        var review = await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"));
        var file = review.Groups.SelectMany(g => g.Items).ToDictionary(i => i.FileName, i => i.Id);
        Assert.Equal("München", review.Groups.SelectMany(g => g.Items).Single(i => i.FileName == "IMG_D.JPG").City);
        var unreadable = Assert.Single(review.Unreadable!).Id;
        Assert.Equal(3, review.Groups.Count);
        var (first, fifth, tenth) = (review.Groups[0], review.Groups[1], review.Groups[2]);

        // a review a week old stays alive while it is edited (the housekeeping cancels a review a week after its last change)
        var session = await SessionIdAsync(token);
        var weekAgo = DateTime.UtcNow.AddDays(-8);
        Task<DateTime> ChangedAsync() => WithDbAsync(db => db.ImportSessions.Where(s => s.Id == session).Select(s => s.UpdateDate).SingleAsync());
        await WithDbAsync(db => db.ImportSessions.Where(s => s.Id == session).ExecuteUpdateAsync(u => u.SetProperty(s => s.UpdateDate, weekAgo)));
        await ReadAsync<ImportDto>(await api.PostAsJsonAsync($"import/{token}/decide", new { items = new[] { new { id = file["IMG_D.JPG"], fate = "reject" } } }, Json));
        Assert.True(await ChangedAsync() > DateTime.UtcNow.AddMinutes(-5));

        // the refusals on their fields; another account's import is not found
        var move = $"import/{token}/move";
        var merge = $"import/{token}/merge";
        await ErrorAsync(await carl.PostAsJsonAsync(move, new { items = new[] { file["IMG_B.JPG"] }, group = fifth.Id }, Json), HttpStatusCode.NotFound);
        Assert.Equal("items", (await ErrorAsync(await api.PostAsJsonAsync(move, new { items = Array.Empty<string>(), group = fifth.Id }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("items", (await ErrorAsync(await api.PostAsJsonAsync(move, new { items = new[] { "999999" }, group = fifth.Id }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("items", (await ErrorAsync(await api.PostAsJsonAsync(move, new { items = new[] { unreadable }, group = fifth.Id }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("group", (await ErrorAsync(await api.PostAsJsonAsync(move, new { items = new[] { file["IMG_B.JPG"] }, group = "abc" }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("group", (await ErrorAsync(await api.PostAsJsonAsync(move, new { items = new[] { file["IMG_B.JPG"] }, group = "999999" }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("group", (await ErrorAsync(await api.PostAsJsonAsync(merge, new { group = fifth.Id, into = fifth.Id }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("group", (await ErrorAsync(await api.PostAsJsonAsync(merge, new { group = "999999", into = fifth.Id }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("into", (await ErrorAsync(await api.PostAsJsonAsync(merge, new { group = fifth.Id, into = "999999" }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal("into", (await ErrorAsync(await api.PostAsJsonAsync(merge, new { group = fifth.Id }, Json), HttpStatusCode.BadRequest)).Field);
        await ErrorAsync(await carl.PostAsJsonAsync(merge, new { group = fifth.Id, into = first.Id }, Json), HttpStatusCode.NotFound);

        // B into the album of the 5th: both albums get their dates and place anew, their names stay; the review stays alive
        await WithDbAsync(db => db.ImportSessions.Where(s => s.Id == session).ExecuteUpdateAsync(u => u.SetProperty(s => s.UpdateDate, weekAgo)));
        var moved = await ReadAsync<ImportDto>(await api.PostAsJsonAsync(move, new { items = new[] { file["IMG_B.JPG"] }, group = fifth.Id }, Json));
        Assert.Equal([(first.Id, 1, first.Name), (fifth.Id, 2, fifth.Name), (tenth.Id, 3, tenth.Name)], moved.Groups.Select(g => (g.Id, g.Position, g.Name)));
        Assert.Equal((new DateTime(2026, 2, 1, 10, 0, 0), new DateTime(2026, 2, 1, 10, 0, 0), (string?)null, "month"),
            (moved.Groups[0].StartDate!.Value, moved.Groups[0].EndDate!.Value, moved.Groups[0].Place, moved.Groups[0].Reason));
        Assert.Equal((new DateTime(2026, 2, 1, 11, 0, 0), new DateTime(2026, 11, 5, 11, 0, 0), "München", "month", 3),
            (moved.Groups[1].StartDate!.Value, moved.Groups[1].EndDate!.Value, moved.Groups[1].Place, moved.Groups[1].Reason, moved.Groups[1].ItemCount));
        Assert.True(await ChangedAsync() > DateTime.UtcNow.AddMinutes(-5));

        // C and D into a new album "Oma 80", right after the album of C; D keeps its fate
        var created = await ReadAsync<ImportDto>(await api.PostAsJsonAsync(move, new { items = new[] { file["IMG_C.JPG"], file["IMG_D.JPG"] }, group = (string?)null, name = "Oma 80" }, Json));
        Assert.Equal([first.Name, fifth.Name, "Oma 80", tenth.Name], created.Groups.Select(g => g.Name));
        Assert.Equal([1, 2, 3, 4], created.Groups.Select(g => g.Position));
        var oma = created.Groups[2];
        Assert.Equal(("place", "München", new DateTime(2026, 11, 5, 10, 0, 0), true, "import"), (oma.Reason, oma.Place, oma.StartDate!.Value, oma.Include, oma.Fate));
        Assert.Equal(["Munich"], await WithDbAsync(db => db.ImportGroups.Where(g => g.Name == "Oma 80").Select(g => g.Place!).ToListAsync())); // stored as GeoNames names it
        Assert.Equal(new (string, string?)[] { ("IMG_C.JPG", null), ("IMG_D.JPG", "reject") }, oma.Items.Select(i => (i.FileName, i.Fate)).OrderBy(x => x.FileName));
        Assert.Equal(["IMG_B.JPG"], created.Groups[1].Items.Select(i => i.FileName));

        // A (in Munich too) into a new album without a name: named as the analysis would, in the person's language; its album is left empty and goes
        await WithDbAsync(db => db.ImportItems.Where(i => i.FileName == "IMG_A.JPG").ExecuteUpdateAsync(u => u.SetProperty(i => i.City, "Munich").SetProperty(i => i.Country, "Germany")));
        var named = await ReadAsync<ImportDto>(await api.PostAsJsonAsync(move, new { items = new[] { file["IMG_A.JPG"] } }, Json));
        Assert.Equal(["2026.02.01 München", fifth.Name, "Oma 80", tenth.Name], named.Groups.Select(g => g.Name));
        Assert.DoesNotContain(named.Groups, g => g.Id == first.Id);
        Assert.Equal([1, 2, 3, 4], named.Groups.Select(g => g.Position));

        // the album of B merged into the 10th: B goes there, the album is gone
        var merged = await ReadAsync<ImportDto>(await api.PostAsJsonAsync(merge, new { group = fifth.Id, into = tenth.Id }, Json));
        Assert.Equal(["2026.02.01 München", "Oma 80", tenth.Name], merged.Groups.Select(g => g.Name));
        Assert.Equal([1, 2, 3], merged.Groups.Select(g => g.Position));
        Assert.Equal((new DateTime(2026, 2, 1, 11, 0, 0), new DateTime(2026, 12, 10, 10, 0, 0), 2), (merged.Groups[2].StartDate!.Value, merged.Groups[2].EndDate!.Value,
            merged.Groups[2].ItemCount));

        // the picture of a file large (the viewer of the apps); none of a file that could not be read, nothing for another account
        var preview = await api.GetAsync($"import/{token}/items/{file["IMG_A.JPG"]}/preview");
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Equal("image/jpeg", preview.Content.Headers.ContentType?.MediaType);
        using (var picture = new MagickImage(await preview.Content.ReadAsByteArrayAsync()))
        {
            Assert.True(picture.Width > 200);
        }

        await ErrorAsync(await api.GetAsync($"import/{token}/items/{unreadable}/preview"), HttpStatusCode.NotFound);
        await ErrorAsync(await api.GetAsync($"import/{token}/items/999999/preview"), HttpStatusCode.NotFound);
        await ErrorAsync(await carl.GetAsync($"import/{token}/items/{file["IMG_A.JPG"]}/preview"), HttpStatusCode.NotFound);

        // the folder of the device waits with this review: started again (the web's Einsortieren, the desktop's POST import), this review again
        var row = Assert.Single(await ReadAsync<List<WaitingFolderDto>>(await api.GetAsync("import/waiting")));
        Assert.Equal((0, 6, token), (row.Count, row.Held, row.Review));
        Assert.Equal(new ImportTokenDto(token, true), await ReadAsync<ImportTokenDto>(await api.PostAsJsonAsync("import",
            new { storage = Library, path = "Imports/Backup Anna iPhone", move = true }, Json)));

        // imported as the albums are now
        await ReadAsync<ImportDto>(await api.PostAsJsonAsync($"import/{token}/decide", new { target = new { library = Library, folder = "" }, start = true }, Json));
        await ErrorAsync(await api.PostAsJsonAsync(move, new { items = new[] { file["IMG_A.JPG"] }, group = tenth.Id }, Json), HttpStatusCode.Conflict);
        await ErrorAsync(await api.PostAsJsonAsync(merge, new { group = tenth.Id, into = oma.Id }, Json), HttpStatusCode.Conflict);
        await worker.RunAsync(session, CancellationToken.None);
        Assert.Equal(("done", 5), ((await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"))).State, (await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"))).Imported));
        Assert.Equal(["IMG_C.JPG", "IMG_D.JPG"], Directory.GetFiles(Path.Combine(Photos, "2026", "Oma 80"), "*.JPG").Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.True(File.Exists(Path.Combine(Photos, "2026", "2026.02.01 München", "IMG_A.JPG")));
        Assert.Equal(["IMG_B.JPG", "IMG_E.JPG"], Directory.GetFiles(Path.Combine(Photos, "2026", tenth.Name), "*.JPG").Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(PhotoFlag.Reject, XmpSidecar.Read(await File.ReadAllTextAsync(Path.Combine(Photos, "2026", "Oma 80", "IMG_D.JPG.xmp")))!.Marks.Flag);
    }

    [DbFact]
    public async Task A_cancel_during_the_analysis_wins_and_a_kept_file_stays_out_of_alle_verwerfen()
    {
        var worker = _factory!.Services.GetRequiredService<ImportWorker>();
        _factory.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        using var api = await DeviceOfAnnaAsync();
        await BackUpAsync(api, "asset-a", "#e04040-#4040e0", new DateTime(2026, 12, 1, 9, 0, 0), "IMG_0001.JPG");

        // cancelled while the analysis reads the file: it stays cancelled, its file is free again
        var token = (await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", null))).Token;
        var session = await SessionIdAsync(token);
        using (Faults(path =>
        {
            if (path.EndsWith("/IMG_0001.JPG", StringComparison.Ordinal))
            {
                using var scope = _factory.Services.CreateScope();
                scope.ServiceProvider.GetRequiredService<AppDbContext>().ImportSessions.Where(s => s.Id == session && s.State == ImportState.Analyzing)
                    .ExecuteUpdate(u => u.SetProperty(s => s.State, ImportState.Cancelled));
            }

            return null;
        }))
        {
            await worker.RunAsync(session, CancellationToken.None);
        }

        Assert.Equal("cancelled", (await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"))).State);
        var waiting = Assert.Single(await ReadAsync<List<WaitingFolderDto>>(await api.GetAsync("import/waiting")));
        Assert.Equal((1, 0, (string?)null), (waiting.Count, waiting.Held, waiting.Review));

        // "Aufräumen?" (the default rule suggests screenshots): one kept and one skipped in the viewer, then "Alle verwerfen" – they stay as the person said
        await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-s1", "photo",
            Jpeg("#ffffff-#e0e0e0", new DateTime(2026, 12, 1, 9, 0, 0)), "Screenshot_20261201-090000.jpg", "2026-12-01T08:00:00Z")));
        await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-s2", "photo",
            Jpeg("#f0f0ff-#d0d0d0", new DateTime(2026, 12, 1, 9, 5, 0)), "Screenshot_20261201-090500.jpg", "2026-12-01T08:05:00Z")));
        await ReadAsync<BackupItemDto>(await api.PostAsync("backup/files", BackupFile("asset-s3", "photo",
            Jpeg("#fff0f0-#d0c0c0", new DateTime(2026, 12, 1, 9, 10, 0)), "Screenshot_20261201-091000.jpg", "2026-12-01T08:10:00Z")));
        var second = (await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", null))).Token;
        await worker.RunAsync(await SessionIdAsync(second), CancellationToken.None);
        var review = await ReadAsync<ImportDto>(await api.GetAsync($"import/{second}"));
        var files = review.Groups.SelectMany(g => g.Items).ToDictionary(i => i.FileName, i => long.Parse(i.Id, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(3, review.Cleanup!.Count);
        var kept = files["Screenshot_20261201-090000.jpg"];
        var other = files["Screenshot_20261201-090500.jpg"];
        var skipped = files["Screenshot_20261201-091000.jpg"];
        var (found, errors) = await WithDbAsync(async db =>
        {
            var view = (await ImportService.GetAsync(db, _anna.Id, Guid.Parse(second)))!;
            return await ImportService.DecideAsync(db, _anna.Id, Guid.Parse(second), new ImportDecision(_storage.Id, string.Empty,
                view.Groups.Select(g => new ImportGroupDecision(g.Id, g.Name, g.Include, g.ExistingAlbumId, g.Fate)).ToList(),
                [new ImportItemDecision(kept, null, Dismissed: true), new ImportItemDecision(skipped, ImportFate.Skip), new ImportItemDecision(other, null)], ImportCleanup.Discard),
                start: false);
        });
        Assert.True(found);
        Assert.Empty(errors);
        var after = (await ReadAsync<ImportDto>(await api.GetAsync($"import/{second}"))).Groups.SelectMany(g => g.Items).ToDictionary(i => i.FileName);
        Assert.Equal((null, true), (after["Screenshot_20261201-090000.jpg"].Fate, after["Screenshot_20261201-090000.jpg"].Rule!.Dismissed));
        Assert.Equal(("discard", false), (after["Screenshot_20261201-090500.jpg"].Fate, after["Screenshot_20261201-090500.jpg"].Rule!.Dismissed));
        Assert.Equal(("skip", false), (after["Screenshot_20261201-091000.jpg"].Fate, after["Screenshot_20261201-091000.jpg"].Rule!.Dismissed));
        Assert.Equal(new[] { other, skipped }.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)).Order(),
            (await ReadAsync<ImportDto>(await api.GetAsync($"import/{second}"))).Cleanup!.Order());
    }

    [DbFact]
    public async Task A_run_that_fails_halfway_settles_what_it_moved_and_a_file_in_an_album_of_another_library_is_known_there()
    {
        var worker = _factory!.Services.GetRequiredService<ImportWorker>();
        _factory.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());

        // a second library with an album
        var archive = Path.Combine(_root, "archive");
        Picture(Path.Combine(archive, "2026.02.01 Fasching", "ALT.JPG"), "#a0a0a0-#2020a0", new DateTime(2026, 2, 1, 8, 0, 0));
        var other = await WithDbAsync(async db =>
        {
            var storage = new Storage { Name = "Archiv", Kind = StorageKind.Local, RootPath = archive, ForEveryone = false, IsLibrary = true };
            db.Storages.Add(storage);
            await db.SaveChangesAsync();
            db.StorageAccess.Add(new StorageAccessEntry { StorageId = storage.Id, UserId = _anna.Id, Role = AccessRole.Editor });
            await db.SaveChangesAsync();
            return storage.Id;
        });
        Assert.Equal("done", (await _factory.Services.GetRequiredService<LibraryScanner>().ScanAsync(other, CancellationToken.None)).Phase);
        var fasching = await WithDbAsync(db => db.Albums.Where(a => a.StorageId == other && a.Path == "2026.02.01 Fasching").Select(a => a.Id).SingleAsync());

        // the photo of the 1st into the album of the archive, the photo of the 5th into a new album – whose library is gone when it runs
        using var api = await DeviceOfAnnaAsync();
        await BackUpAsync(api, "asset-a", "#e04040-#4040e0", new DateTime(2026, 2, 1, 9, 0, 0), "IMG_0001.JPG");
        await BackUpAsync(api, "asset-c", "#4040e0-#e04040", new DateTime(2026, 12, 5, 9, 0, 0), "IMG_0003.JPG");
        var token = (await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", null))).Token;
        var session = await SessionIdAsync(token);
        await worker.RunAsync(session, CancellationToken.None);
        var review = await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"));
        Assert.Contains(review.AlbumChoices, c => c.Id == fasching.ToString(System.Globalization.CultureInfo.InvariantCulture) && c.Library == other.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await ReadAsync<ImportDto>(await api.PostAsJsonAsync($"import/{token}/decide", new
        {
            target = new { library = Library, folder = "" },
            groups = new object[]
            {
                new { id = review.Groups[0].Id, include = true, existingAlbum = fasching.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                new { id = review.Groups[1].Id, include = true },
            },
            start = true,
        }, Json));
        await WithDbAsync(db => db.ImportSessions.Where(s => s.Id == session).ExecuteUpdateAsync(u => u.SetProperty(s => s.TargetStorageId, 999999)));
        await Assert.ThrowsAsync<StorageException>(() => worker.RunAsync(session, CancellationToken.None));

        // the file it moved is imported – in the archive, where it lies now; the other one waits where it was (no skip: the automatic sorting may take it)
        Assert.True(File.Exists(Path.Combine(archive, "2026.02.01 Fasching", "IMG_0001.JPG")));
        var items = await BackupItemsAsync();
        Assert.Equal((BackupState.Imported, other, "2026.02.01 Fasching/IMG_0001.JPG"), (items["IMG_0001.JPG"].State, items["IMG_0001.JPG"].StorageId, items["IMG_0001.JPG"].Path));
        Assert.Equal((BackupState.Waiting, (DateTime?)null), (items["IMG_0003.JPG"].State, items["IMG_0003.JPG"].SkippedDate));
        Assert.True(File.Exists(Path.Combine(Photos, items["IMG_0003.JPG"].Path!)));

        // the viewer of the import shows the imported file from the archive
        var imported = await WithDbAsync(db => db.ImportItems.Where(i => i.ImportSessionId == session && i.FileName == "IMG_0001.JPG").Select(i => new { i.Id, i.TargetStorageId }).SingleAsync());
        Assert.Equal(other, imported.TargetStorageId);
        var original = await WithDbAsync(db => ImportService.FileAsync(db, _anna.Id, Guid.Parse(token), imported.Id, Path.Combine(_root, "data")));
        Assert.Equal((other, "2026.02.01 Fasching/IMG_0001.JPG"), (original!.Storage!.Id, original.Path));
    }

    [DbFact]
    public async Task An_automatic_run_that_fails_halfway_leaves_its_files_to_the_next_automatic_sorting()
    {
        var worker = _factory!.Services.GetRequiredService<ImportWorker>();
        _factory.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        using var api = await DeviceOfAnnaAsync(autoSort: true);
        await BackUpAsync(api, "asset-a", "#e04040-#4040e0", new DateTime(2026, 12, 1, 9, 0, 0), "IMG_0001.JPG");
        await BackUpAsync(api, "asset-c", "#4040e0-#e04040", new DateTime(2026, 12, 5, 9, 0, 0), "IMG_0003.JPG");
        await BackUpAsync(api, "asset-x", "#202020-#e0e0e0", new DateTime(2026, 12, 11, 9, 0, 0), "IMG_0005.JPG");

        // the automatic sorting decides as suggested – and the library cannot take the first album when it runs (the NAS away, read-only for a moment)
        var now = DateTime.UtcNow.AddMinutes(31);
        Assert.Equal(1, await worker.AutoSortAsync(now, CancellationToken.None));
        var automatic = await WithDbAsync(db => db.ImportSessions.Where(s => s.Automatic).Select(s => s.Id).SingleAsync());
        using (Unreadable("IMG_0005.JPG"))
        {
            await worker.RunAsync(automatic, CancellationToken.None);
        }

        Assert.Equal(ImportState.Importing, await WithDbAsync(db => db.ImportSessions.Where(s => s.Id == automatic).Select(s => s.State).SingleAsync()));
        await WithDbAsync(db => db.ImportSessions.Where(s => s.Id == automatic).ExecuteUpdateAsync(u => u.SetProperty(s => s.TargetStorageId, 999999)));
        await Assert.ThrowsAsync<StorageException>(() => worker.RunAsync(automatic, CancellationToken.None));
        await WithDbAsync(db => db.ImportSessions.Where(s => s.Id == automatic).ExecuteUpdateAsync(u => u.SetProperty(s => s.State, ImportState.Failed))); // as the worker marks it

        // the photos it did not reach wait for the next automatic sorting; only the file nobody can read is left to the person
        var items = await BackupItemsAsync();
        Assert.All(new[] { "IMG_0001.JPG", "IMG_0003.JPG" }, name => Assert.Equal((BackupState.Waiting, (DateTime?)null), (items[name].State, items[name].SkippedDate)));
        Assert.Equal((BackupState.Waiting, true), (items["IMG_0005.JPG"].State, items["IMG_0005.JPG"].SkippedDate is not null));
        Assert.Equal(1, await worker.AutoSortAsync(now.AddMinutes(61), CancellationToken.None));
        var again = await WithDbAsync(db => db.ImportSessions.Where(s => s.Automatic && s.Id != automatic).Select(s => s.Id).SingleAsync());
        Assert.Equal(["IMG_0001.JPG", "IMG_0003.JPG"],
            await WithDbAsync(db => db.ImportItems.Where(i => i.ImportSessionId == again).Select(i => i.FileName).OrderBy(n => n).ToListAsync()));
    }

    [DbFact]
    public async Task A_photo_the_person_discarded_that_the_trash_refuses_waits_for_the_person()
    {
        var worker = _factory!.Services.GetRequiredService<ImportWorker>();
        _factory.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        using var api = await DeviceOfAnnaAsync(autoSort: true);
        await BackUpAsync(api, "asset-a", "#e04040-#4040e0", new DateTime(2026, 2, 1, 9, 0, 0), "IMG_0001.JPG");
        await BackUpAsync(api, "asset-b", "#40e040-#e0e040", new DateTime(2026, 2, 1, 10, 0, 0), "IMG_0002.JPG");
        await BackUpAsync(api, "asset-c", "#4040e0-#e04040", new DateTime(2026, 12, 5, 9, 0, 0), "IMG_0003.JPG");
        var token = (await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", null))).Token;
        await worker.RunAsync(await SessionIdAsync(token), CancellationToken.None);
        var review = await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"));
        Assert.Equal([2, 1], review.Groups.Select(g => g.Items.Count));

        // the first photo discarded, the album of the 5th Verwerfen – the share is locked, the trash refuses both
        await ReadAsync<ImportDto>(await api.PostAsJsonAsync($"import/{token}/decide", new
        {
            target = new { library = Library, folder = "" },
            groups = new object[] { new { id = review.Groups[1].Id, include = true, fate = "discard" } },
            items = new[] { new { id = review.Groups[0].Items.Single(i => i.FileName == "IMG_0001.JPG").Id, fate = "discard" } },
            start = true,
        }, Json));
        using (Unmovable("IMG_0001.JPG", "IMG_0003.JPG"))
        {
            await worker.RunAsync(await SessionIdAsync(token), CancellationToken.None);
        }

        // they wait – for the person, never imported by the automatic sorting
        var done = await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"));
        Assert.Equal(("done", 1, 2, 2), (done.State, done.Imported, done.Failed, done.Waiting));
        var items = await BackupItemsAsync();
        Assert.Equal(BackupState.Imported, items["IMG_0002.JPG"].State);
        Assert.All(new[] { "IMG_0001.JPG", "IMG_0003.JPG" }, name => Assert.Equal((BackupState.Waiting, true), (items[name].State, items[name].SkippedDate is not null)));
        Assert.Equal(0, await worker.AutoSortAsync(DateTime.UtcNow.AddMinutes(31), CancellationToken.None));
    }

    [DbFact]
    public async Task A_review_that_skips_every_album_runs_and_a_photo_imported_out_of_an_album_skipped_is_imported()
    {
        var worker = _factory!.Services.GetRequiredService<ImportWorker>();
        _factory.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        using var api = await DeviceOfAnnaAsync(autoSort: true);
        await BackUpAsync(api, "asset-a", "#e04040-#4040e0", new DateTime(2026, 2, 1, 9, 0, 0), "IMG_0001.JPG");
        await BackUpAsync(api, "asset-b", "#40e040-#e0e040", new DateTime(2026, 2, 1, 10, 0, 0), "IMG_0002.JPG");
        await BackUpAsync(api, "asset-c", "#4040e0-#e04040", new DateTime(2026, 12, 5, 9, 0, 0), "IMG_0003.JPG");
        var token = (await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", null))).Token;
        await worker.RunAsync(await SessionIdAsync(token), CancellationToken.None);
        var review = await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"));

        // every album skipped: the import runs, imports nothing and leaves every file to the person – the automatic sorting takes none of them
        Assert.Equal("importing", (await ReadAsync<ImportDto>(await api.PostAsJsonAsync($"import/{token}/decide", new
        {
            target = new { library = Library, folder = "" },
            groups = review.Groups.Select(g => new { id = g.Id, include = false }).ToArray(),
            start = true,
        }, Json))).State);
        await worker.RunAsync(await SessionIdAsync(token), CancellationToken.None);
        var done = await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"));
        Assert.Equal(("done", 0, 3), (done.State, done.Imported, done.Waiting));
        Assert.All((await BackupItemsAsync()).Values, b => Assert.Equal((BackupState.Waiting, true), (b.State, b.SkippedDate is not null)));
        Assert.Equal(0, await worker.AutoSortAsync(DateTime.UtcNow.AddMinutes(31), CancellationToken.None));

        // sorted again: the album of the 1st skipped, but its first photo imported – out of the album skipped, into an album that needs a name then
        var again = await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", null));
        Assert.False(again.Reopened);
        await worker.RunAsync(await SessionIdAsync(again.Token), CancellationToken.None);
        review = await ReadAsync<ImportDto>(await api.GetAsync($"import/{again.Token}"));
        var (first, fifth) = (review.Groups[0], review.Groups[1]);
        var photo = first.Items.Single(i => i.FileName == "IMG_0001.JPG");
        var decide = $"import/{again.Token}/decide";
        Assert.Equal("group:" + first.Id, (await ErrorAsync(await api.PostAsJsonAsync(decide, new
        {
            target = new { library = Library, folder = "" },
            groups = new object[] { new { id = first.Id, name = " ", include = false }, new { id = fifth.Id, include = false } },
            items = new[] { new { id = photo.Id, fate = "import" } },
            start = true,
        }, Json), HttpStatusCode.BadRequest)).Field);
        await ReadAsync<ImportDto>(await api.PostAsJsonAsync(decide, new
        {
            target = new { library = Library, folder = "" },
            groups = new object[] { new { id = first.Id, name = "2026.12.01 Nikolaus", include = false }, new { id = fifth.Id, include = false } },
            items = new[] { new { id = photo.Id, fate = "import" } },
            start = true,
        }, Json));
        await worker.RunAsync(await SessionIdAsync(again.Token), CancellationToken.None);
        done = await ReadAsync<ImportDto>(await api.GetAsync($"import/{again.Token}"));
        Assert.Equal(("done", 1, 2), (done.State, done.Imported, done.Waiting));
        Assert.True(File.Exists(Path.Combine(Photos, "2026", "2026.12.01 Nikolaus", "IMG_0001.JPG")));
        var items = await BackupItemsAsync();
        Assert.Equal(BackupState.Imported, items["IMG_0001.JPG"].State);
        Assert.All(new[] { "IMG_0002.JPG", "IMG_0003.JPG" }, name => Assert.Equal((BackupState.Waiting, true), (items[name].State, items[name].SkippedDate is not null)));
    }

    [DbFact]
    public async Task A_decision_waits_for_a_cancel_or_a_merge_and_a_cancel_for_a_start_none_overwrites_the_other()
    {
        var worker = _factory!.Services.GetRequiredService<ImportWorker>();
        _factory.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        using var api = await DeviceOfAnnaAsync();
        await BackUpAsync(api, "asset-a", "#e04040-#4040e0", new DateTime(2026, 2, 1, 9, 0, 0), "IMG_0001.JPG");
        await BackUpAsync(api, "asset-c", "#4040e0-#e04040", new DateTime(2026, 12, 5, 9, 0, 0), "IMG_0003.JPG");
        async Task<(string Token, long Session, ImportDto Review)> ReviewAsync()
        {
            var token = (await ReadAsync<ImportTokenDto>(await api.PostAsync("backup/sort", null))).Token;
            var session = await SessionIdAsync(token);
            await worker.RunAsync(session, CancellationToken.None);
            return (token, session, await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}")));
        }

        // another request holds the import (a cancel, a merge, a decision that starts it) and commits while the request of the test waits for it
        async Task<HttpResponseMessage> WhileHeldAsync(Func<AppDbContext, Task> change, Func<Task<HttpResponseMessage>> request)
        {
            using var scope = _factory.Services.CreateScope();
            var other = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await using var held = await other.Database.BeginTransactionAsync();
            await change(other);
            var waiting = request();
            await Task.Delay(800);
            Assert.False(waiting.IsCompleted, "the request waits for the import");
            await held.CommitAsync();
            return await waiting;
        }

        var start = new { target = new { library = Library, folder = "" }, start = true };
        Task<ImportState> StateOf(long id) => WithDbAsync(db => db.ImportSessions.Where(s => s.Id == id).Select(s => s.State).SingleAsync());

        // a cancel first: the decision that starts the import is refused, the import stays cancelled
        var (token, session, _) = await ReviewAsync();
        await ErrorAsync(await WhileHeldAsync(db => db.ImportSessions.Where(s => s.Id == session).ExecuteUpdateAsync(u => u.SetProperty(s => s.State, ImportState.Cancelled)),
            () => api.PostAsJsonAsync($"import/{token}/decide", start, Json)), HttpStatusCode.Conflict);
        Assert.Equal(ImportState.Cancelled, await StateOf(session));

        // a merge first (the 5th into the 1st): the decision naming the album merged away is saved after it, no 500
        (token, session, var review) = await ReviewAsync();
        var (into, from) = (long.Parse(review.Groups[0].Id, System.Globalization.CultureInfo.InvariantCulture), long.Parse(review.Groups[1].Id, System.Globalization.CultureInfo.InvariantCulture));
        var decided = await ReadAsync<ImportDto>(await WhileHeldAsync(async db =>
            {
                await db.ImportSessions.Where(s => s.Id == session).ExecuteUpdateAsync(u => u.SetProperty(s => s.UpdateDate, DateTime.UtcNow));
                await db.ImportItems.Where(i => i.ImportGroupId == from).ExecuteUpdateAsync(u => u.SetProperty(i => i.ImportGroupId, into));
                await db.ImportGroups.Where(g => g.Id == from).ExecuteDeleteAsync();
            },
            () => api.PostAsJsonAsync($"import/{token}/decide", new { groups = new[] { new { id = from.ToString(System.Globalization.CultureInfo.InvariantCulture), name = "2026.12.05 Ausflug", include = true } } }, Json)));
        Assert.Equal(2, Assert.Single(decided.Groups).Items.Count);

        // a start first: the cancel is refused, the import runs
        var held = await WhileHeldAsync(db => db.ImportSessions.Where(s => s.Id == session).ExecuteUpdateAsync(u => u.SetProperty(s => s.State, ImportState.Importing)),
            () => api.PostAsync($"import/{token}/cancel", null));
        Assert.Equal(HttpStatusCode.Conflict, held.StatusCode);
        Assert.Equal(ImportState.Importing, await StateOf(session));
    }

    [DbFact]
    public async Task A_refused_decision_saves_nothing_the_album_chosen_is_offered_and_an_import_of_duplicates_can_be_finished()
    {
        var worker = _factory!.Services.GetRequiredService<ImportWorker>();
        _factory.Services.GetRequiredService<LibrarySettings>().Reload(new SystemSetting());
        var inbox = Path.Combine(_root, "inbox");
        Picture(Path.Combine(inbox, "Eingang", "IMG_B.JPG"), "#80e020-#e02080", new DateTime(2026, 12, 24, 18, 0, 0));
        Directory.CreateDirectory(Path.Combine(inbox, "Kopien"));
        File.Copy(Path.Combine(Photos, Summer, "IMG_2041.JPG"), Path.Combine(inbox, "Kopien", "Kopie.JPG"));
        var source = new Storage { Name = "NAS Eingang", Kind = StorageKind.Local, RootPath = inbox, ForEveryone = false, IsLibrary = false };
        await WithDbAsync(async db =>
        {
            db.Storages.Add(source);
            await db.SaveChangesAsync();
            db.StorageAccess.Add(new StorageAccessEntry { StorageId = source.Id, UserId = _anna.Id, Role = AccessRole.Editor });
            return await db.SaveChangesAsync();
        });
        using var api = Client(await SignInAsync(_anna));
        var token = (await ReadAsync<ImportTokenDto>(await api.PostAsJsonAsync("import", new { storage = source.Id.ToString(), path = "Eingang" }, Json))).Token;
        await worker.RunAsync(await SessionIdAsync(token), CancellationToken.None);
        var review = await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"));
        var group = Assert.Single(review.Groups);
        Assert.Equal((false, true), (review.Inbox, review.CanSkip));

        // refused (an album it cannot go into): nothing of the request is saved, neither the name nor the target
        var decide = $"import/{token}/decide";
        Assert.Equal("group:" + group.Id, (await ErrorAsync(await api.PostAsJsonAsync(decide, new
        {
            target = new { library = Library, folder = "Neu" },
            groups = new[] { new { id = group.Id, name = "2026.12.24 Weihnachten", include = true, existingAlbum = "999999" } },
        }, Json), HttpStatusCode.BadRequest)).Field);
        var unchanged = await ReadAsync<ImportDto>(await api.GetAsync($"import/{token}"));
        Assert.Equal((group.Name, (string?)null, review.Target.Folder), (unchanged.Groups[0].Name, unchanged.Target.Library, unchanged.Target.Folder));

        // an album far from the dates of the import, once chosen, stays among the choices
        var harz = (await ReadAsync<ImportDto>(await api.PostAsJsonAsync(decide, new
        {
            target = new { library = Library, folder = "" },
            groups = new[] { new { id = group.Id, include = true, existingAlbum = (await WithDbAsync(db => db.Albums.Where(a => a.Path == Harz).Select(a => a.Id).SingleAsync())).ToString() } },
        }, Json))).AlbumChoices;
        Assert.Contains(harz, c => c.Path == Harz);

        // a folder that is no import folder: an import of nothing is refused (what it does not import would wait nowhere)
        Assert.Equal("groups", (await ErrorAsync(await api.PostAsJsonAsync(decide, new
        {
            target = new { library = Library, folder = "" },
            groups = new[] { new { id = group.Id, include = false } },
            start = true,
        }, Json), HttpStatusCode.BadRequest)).Field);
        Assert.Equal(HttpStatusCode.OK, (await api.PostAsync($"import/{token}/cancel", null)).StatusCode);

        // a folder whose every file is in the library already: no album to choose, and the import can be finished all the same
        var copies = (await ReadAsync<ImportTokenDto>(await api.PostAsJsonAsync("import", new { storage = source.Id.ToString(), path = "Kopien" }, Json))).Token;
        await worker.RunAsync(await SessionIdAsync(copies), CancellationToken.None);
        var duplicates = await ReadAsync<ImportDto>(await api.GetAsync($"import/{copies}"));
        Assert.Equal((0, 1), (duplicates.Groups.Count, duplicates.Duplicates!.Count));
        Assert.Equal("importing", (await ReadAsync<ImportDto>(await api.PostAsJsonAsync($"import/{copies}/decide", new { start = true }, Json))).State);
        await worker.RunAsync(await SessionIdAsync(copies), CancellationToken.None);
        Assert.Equal(("done", 0), ((await ReadAsync<ImportDto>(await api.GetAsync($"import/{copies}"))).State, (await ReadAsync<ImportDto>(await api.GetAsync($"import/{copies}"))).Imported));

        // an upload into the data volume (a library without an import folder): a file not imported would be gone – it cannot be skipped
        var plain = Path.Combine(_root, "plain");
        Directory.CreateDirectory(plain);
        var plainId = await WithDbAsync(async db =>
        {
            var storage = new Storage { Name = "Ohne Import", Kind = StorageKind.Local, RootPath = plain, ForEveryone = false, IsLibrary = true, ImportPath = "" };
            db.Storages.Add(storage);
            await db.SaveChangesAsync();
            db.StorageAccess.Add(new StorageAccessEntry { StorageId = storage.Id, UserId = _anna.Id, Role = AccessRole.Editor });
            await db.SaveChangesAsync();
            return storage.Id;
        });
        var connections = _factory.Services.GetRequiredService<StorageConnections>();
        var upload = await WithDbAsync(db => ImportService.CreateUploadAsync(db, connections, _anna.Id, plainId));
        var bytes = Jpeg("#2080e0-#e08020", new DateTime(2026, 12, 2, 12, 0, 0));
        Assert.Null(await WithDbAsync(db => ImportService.AddUploadAsync(db, _anna.Id, upload, Path.Combine(_root, "data"), "UP.JPG", "UP.JPG", new MemoryStream(bytes), bytes.Length,
            _factory.Services.GetRequiredService<LibrarySettings>().Current, null, connections)));
        Assert.True(await WithDbAsync(db => ImportService.StartAnalysisAsync(db, _anna.Id, upload)));
        await worker.RunAsync(await SessionIdAsync(upload.ToString("n")), CancellationToken.None);
        var uploaded = await ReadAsync<ImportDto>(await api.GetAsync($"import/{upload:n}"));
        Assert.Equal((false, false), (uploaded.Inbox, uploaded.CanSkip));
        var up = Assert.Single(Assert.Single(uploaded.Groups).Items);
        Assert.Equal("item:" + up.Id, (await ErrorAsync(await api.PostAsJsonAsync($"import/{upload:n}/decide", new { items = new[] { new { id = up.Id, fate = "skip" } } }, Json),
            HttpStatusCode.BadRequest)).Field);
        Assert.Null(Assert.Single(Assert.Single((await ReadAsync<ImportDto>(await api.GetAsync($"import/{upload:n}"))).Groups).Items).Fate);
    }
}
