using MatPhoto.Data;
using MatPhoto.Controls;
using MatPhoto.Localization;
using MatPhoto.Services;
using MatPhoto.Services.Faces;
using MatPhoto.Services.Library;
using MatPhoto.Services.Mail;
using MatPhoto.Services.Storages;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Pages.Admin;

/// <summary>
/// The settings of the installation in five tabs: General (registration, public address, the largest upload), Thumbnails (where the cache lies – the data volume or a
/// folder of a storage, e.g. the NAS – and the sizes and quality), Import (the date in album names, when a new album starts, the target, similar photos), Videos
/// (which videos are converted for the browser in advance, the space of their conversions, how far they are, the failed ones again), People (the
/// recognition of faces on this server: on or off, how far it is, delete what it learnt). Beside it what
/// is in the installation. The same values as the platform API; an address <c>MAT_PUBLIC_URL</c> sets is shown read-only.
/// </summary>
public sealed class SystemModel(InstanceService instance, MailService mail, AppDbContext db, FaceEngine engine, LibrarySettings library, VideoWorker videos, VideoTools tools)
    : AppPageModel
{
    private const long Mb = 1024L * 1024;

    public static readonly string[] Tabs = ["general", "thumbnails", "import", "videos", "people"];

    [BindProperty(SupportsGet = true)] public string Tab { get; set; } = "general";

    [BindProperty] public bool RegistrationOpen { get; set; }

    [BindProperty] public bool SharingEnabled { get; set; }

    [BindProperty] public string PublicUrl { get; set; } = string.Empty;

    [BindProperty] public long MaxUploadMb { get; set; }

    [BindProperty] public string CacheStorageId { get; set; } = string.Empty;

    [BindProperty] public string CacheFolder { get; set; } = ".matphoto-cache";

    [BindProperty] public int ThumbnailHeight { get; set; } = 480;

    [BindProperty] public int PreviewSize { get; set; } = 2048;

    [BindProperty] public int ThumbnailQuality { get; set; } = 82;

    [BindProperty] public string AlbumDateFormat { get; set; } = "yyyy.MM.dd";

    [BindProperty] public int ImportGapHours { get; set; } = 8;

    [BindProperty] public int ImportDistanceKm { get; set; } = 50;

    [BindProperty] public string ImportStorageId { get; set; } = string.Empty;

    [BindProperty] public string ImportFolder { get; set; } = string.Empty;

    [BindProperty] public int SimilarThreshold { get; set; } = 6;

    [BindProperty] public bool FacesEnabled { get; set; }

    [BindProperty] public string VideoPrepare { get; set; } = nameof(Data.VideoPrepare.Unplayable);

    [BindProperty] public int VideoCacheGb { get; set; } = 20;

    /// <summary>How far the conversions of the videos are (tab Videos).</summary>
    public VideoStatus? Videos { get; private set; }

    /// <summary>ffmpeg is there (else the videos play as they are).</summary>
    public bool VideoTools => tools.IsAvailable;

    public List<Choice> VideoPrepareChoices { get; } = [.. new[] { Data.VideoPrepare.Unplayable, Data.VideoPrepare.All, Data.VideoPrepare.None }
        .Select(p => new Choice(p.ToString(), Text.T("System.VideoPrepare." + p), Text.T("System.VideoPrepare." + p + ".Hint")))];

    /// <summary>How far the recognition of faces is (tab People).</summary>
    public PeopleStats? People { get; private set; }

    /// <summary><c>MAT_PUBLIC_URL</c> sets the public address.</summary>
    public bool PublicUrlFixed { get; private set; }

    public InstanceSnapshot Counts { get; private set; } = null!;

    public string Database { get; private set; } = string.Empty;

    public long FreeBytes { get; private set; }

    public List<Choice> CacheChoices { get; private set; } = [];

    public List<Choice> ImportChoices { get; private set; } = [];

    /// <summary>Where the mail goes (MatSMTP), or null when the installation sends none.</summary>
    public string? MailText => mail.Describe(Languages.Current);

    /// <summary>An example of a new album name with the format of the form.</summary>
    public string Example => Services.Library.AlbumNames.Compose(new DateOnly(2023, 11, 9), "Hochzeit Julius", AlbumDateFormat);

    public async Task OnGetAsync()
    {
        Tab = Tabs.Contains(Tab) ? Tab : "general";
        var s = await instance.SettingsAsync();
        RegistrationOpen = s.RegistrationOpen;
        SharingEnabled = s.SharingEnabled;
        PublicUrl = s.PublicUrl ?? string.Empty;
        MaxUploadMb = s.MaxUploadBytes / Mb;
        CacheStorageId = s.CacheStorageId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        CacheFolder = s.CacheFolder;
        ThumbnailHeight = s.ThumbnailHeight;
        PreviewSize = s.PreviewSize;
        ThumbnailQuality = s.ThumbnailQuality;
        AlbumDateFormat = s.AlbumDateFormat;
        ImportGapHours = s.ImportGapHours;
        ImportDistanceKm = s.ImportDistanceKm;
        ImportStorageId = s.ImportStorageId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        ImportFolder = s.ImportFolder;
        SimilarThreshold = s.SimilarThreshold;
        FacesEnabled = s.FacesEnabled;
        VideoPrepare = s.VideoPrepare.ToString();
        VideoCacheGb = s.VideoCacheGb;
        await LoadAsync();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        Tab = Tabs.Contains(Tab) ? Tab : "general";

        // each tab sends its own fields; the others stay as they are
        var change = Tab switch
        {
            "thumbnails" => new SettingsChange(CacheStorageId: long.TryParse(CacheStorageId, out var c) ? c : 0, CacheFolder: CacheFolder, ThumbnailHeight: ThumbnailHeight,
                PreviewSize: PreviewSize, ThumbnailQuality: ThumbnailQuality),
            "import" => new SettingsChange(AlbumDateFormat: AlbumDateFormat.Trim(), ImportGapHours: ImportGapHours, ImportDistanceKm: ImportDistanceKm,
                ImportStorageId: long.TryParse(ImportStorageId, out var i) ? i : 0, ImportFolder: ImportFolder, SimilarThreshold: SimilarThreshold),
            "people" => new SettingsChange(FacesEnabled: FacesEnabled),
            "videos" => new SettingsChange(VideoPrepare: Enum.TryParse<Data.VideoPrepare>(VideoPrepare, out var prepare) ? prepare : (Data.VideoPrepare)(-1), VideoCacheGb: VideoCacheGb),
            _ => new SettingsChange(RegistrationOpen: RegistrationOpen, SharingEnabled: SharingEnabled, PublicUrl: PublicUrl, MaxUploadBytes: Math.Max(0, MaxUploadMb) * Mb),
        };
        if (await instance.SaveSettingsAsync(change) is { } problem)
        {
            ModelState.AddModelError(problem.Field, problem.Message);
            await LoadAsync();
            return Page();
        }

        Services.Library.ActivityLog.Add(db, UserId, "setting", Text.T("System.Tab." + Tab));
        await db.SaveChangesAsync();
        if (Tab == "videos")
        {
            videos.Wake();
        }

        Flash(Text.T("Common.Saved"));
        return LocalRedirect("/Admin/System?tab=" + Tab);
    }

    /// <summary>Removes every face and every person (tab People).</summary>
    public async Task<IActionResult> OnPostDeleteFacesAsync()
    {
        await PeopleService.DeleteAllAsync(db, UserId, HttpContext.RequestAborted);
        Flash(Text.T("System.People.Deleted"));
        return LocalRedirect("/Admin/System?tab=people");
    }

    /// <summary>The failed conversions of the videos are made again (tab Videos).</summary>
    public async Task<IActionResult> OnPostRetryVideosAsync()
    {
        var count = await VideoService.RetryFailedAsync(db, HttpContext.RequestAborted);
        videos.ForgetWaits();
        Flash(Text.T("System.VideoRetried", count));
        return LocalRedirect("/Admin/System?tab=videos");
    }

    public async Task<IActionResult> OnPostCleanUpAsync()
    {
        var result = await instance.CleanUpAsync(HttpContext.RequestAborted);
        Flash(Text.T("System.CleanedUp", result.Sessions, result.Imports, result.Files));
        return LocalRedirect("/Admin/System");
    }

    private async Task LoadAsync()
    {
        Counts = await instance.SnapshotAsync();
        if (Tab == "videos")
        {
            Videos = await VideoService.StatusAsync(db, HttpContext.RequestAborted);
        }

        if (Tab == "people")
        {
            People = await PeopleService.StatsAsync(db, library.Current.FacesEnabled, engine.IsAvailable, HttpContext.RequestAborted);
        }

        Database = instance.DatabaseName();
        FreeBytes = instance.FreeSpace();
        var s = await instance.SettingsAsync();
        PublicUrlFixed = s.PublicUrlFixed;
        if (PublicUrlFixed)
        {
            PublicUrl = s.PublicUrl ?? string.Empty;
        }

        var storages = await db.Storages.AsNoTracking().Where(x => x.IsActive && !x.IsReadOnly).OrderBy(x => x.Name).Select(x => new { x.Id, x.Name, x.Kind, x.IsLibrary }).ToListAsync();
        CacheChoices = [new(string.Empty, Text.T("System.Cache.DataVolume"), Text.T("System.Cache.DataVolume.Hint")),
            .. storages.Select(x => new Choice(x.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), x.Name, StorageAdmin.KindName(x.Kind)))];
        ImportChoices = [new(string.Empty, Text.T("System.ImportStorage.Ask")),
            .. storages.Where(x => x.IsLibrary).Select(x => new Choice(x.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), x.Name, StorageAdmin.KindName(x.Kind)))];
    }
}
