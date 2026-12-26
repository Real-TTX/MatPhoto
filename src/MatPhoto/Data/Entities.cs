namespace MatPhoto.Data;

/// <summary>What every record has: an Id (BIGINT) and who created and changed it, and when (the columns are filled by <see cref="AppDbContext"/>).</summary>
public abstract class Entity
{
    public long Id { get; set; }

    public DateTime CreateDate { get; set; }

    public long? CreateUserId { get; set; }

    public DateTime UpdateDate { get; set; }

    public long? UpdateUserId { get; set; }
}

/// <summary>A record that supports soft delete: 0 = deleted, 1 = created, 2 = updated. A deleted record is hidden by a query filter.</summary>
public abstract class SoftEntity : Entity
{
    public const short Deleted = 0;
    public const short Created = 1;
    public const short Updated = 2;

    public short UpdateState { get; set; } = Created;
}

public enum UserRole
{
    Admin = 1,
    User = 2,
}

/// <summary>What a person may do with the photos of a storage.</summary>
public enum AccessRole
{
    None = 0,

    /// <summary>May look at the photos and videos, download them, mark favourites and put them on lists.</summary>
    Viewer = 1,

    /// <summary>May also import into the storage, create, rename and remove albums and move photos into the trash folder.</summary>
    Editor = 2,
}

public sealed class User : SoftEntity
{
    /// <summary>The address to sign in with; unique, stored in lower case.</summary>
    public string Email { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string PasswordHash { get; set; } = string.Empty;

    public UserRole Role { get; set; } = UserRole.User;

    public bool IsActive { get; set; } = true;

    /// <summary>The IANA time zone dates are shown in.</summary>
    public string TimeZone { get; set; } = "Europe/Berlin";

    /// <summary>The language of the interface: en or de; empty = the language of the browser.</summary>
    public string Language { get; set; } = string.Empty;

    public int FailedLogins { get; set; }

    public DateTime? LockoutUntil { get; set; }

    public DateTime? LastLoginDate { get; set; }

    /// <summary>system, light or dark.</summary>
    public string Theme { get; set; } = "system";

    /// <summary>standard, paper, contrast or oled.</summary>
    public string Scheme { get; set; } = "standard";

    /// <summary>The person of MatIdentity (the claim <c>sub</c>) this account is linked with; null = a local account only.</summary>
    public string? ExternalSubject { get; set; }
}

/// <summary>A signed-in browser. The cookie carries the <see cref="Token"/>; the session lives in the database.</summary>
public sealed class UserSession : Entity
{
    public Guid Token { get; set; } = Guid.NewGuid();

    public long UserId { get; set; }

    public User? User { get; set; }

    public DateTime LastSeenDate { get; set; }

    public DateTime ExpiresDate { get; set; }

    public bool IsRevoked { get; set; }

    public string? UserAgent { get; set; }

    public string? IpAddress { get; set; }

    /// <summary>The ID token of a sign-in through MatIdentity (for the sign-out there); null for a local sign-in. A secret: never exported.</summary>
    public string? IdentityToken { get; set; }

    /// <summary>The session of MatIdentity (the claim <c>sid</c>) this session started with: the back-channel logout ends it by this.</summary>
    public string? IdentitySessionId { get; set; }
}

public enum StorageKind
{
    /// <summary>A folder of the server (a bind mount of the NAS below /storage).</summary>
    Local = 1,
    Smb = 2,
    Sftp = 3,
    Ftp = 4,
    WebDav = 5,
}

/// <summary>
/// A storage: a folder of the server or a share of another machine (a NAS over SMB, WebDAV, SFTP, FTP). A storage that is a <see cref="IsLibrary">library</see> is
/// scanned: every folder with photos or videos in it is an <see cref="Album"/> (the physical place of the files, e.g. <c>2023.11.09 Hochzeit Julius</c>). A storage
/// can also hold the cache of the thumbnails (<see cref="SystemSetting.CacheStorageId"/>) or be the source of an import.
/// </summary>
public sealed class Storage : SoftEntity
{
    public string Name { get; set; } = string.Empty;

    public StorageKind Kind { get; set; }

    /// <summary>The folder (local: inside the container, e.g. /storage/photos; remote: the path on the server).</summary>
    public string RootPath { get; set; } = "/";

    public string? Host { get; set; }

    public int? Port { get; set; }

    /// <summary>The share of an SMB server.</summary>
    public string? Share { get; set; }

    public string? Username { get; set; }

    /// <summary>The password, encrypted with the keys of the data volume (DataProtection). Never sent to a browser. With a private key (SFTP) it is the passphrase of the key.</summary>
    public string? SecretProtected { get; set; }

    /// <summary>The domain of an SMB account (empty: the account of the server itself).</summary>
    public string? Domain { get; set; }

    /// <summary>The address of a WebDAV share (https://cloud.example.com/remote.php/dav/files/anna).</summary>
    public string? Url { get; set; }

    /// <summary>FTP: an encrypted connection (FTPS, explicit TLS).</summary>
    public bool UseTls { get; set; }

    /// <summary>FTPS and WebDAV over https: accept a certificate that is not trusted (a NAS with a certificate of its own).</summary>
    public bool AcceptAnyCertificate { get; set; }

    /// <summary>SFTP: the private key (OpenSSH or PEM), encrypted like the password. Never sent to a browser.</summary>
    public string? PrivateKeyProtected { get; set; }

    /// <summary>MatPhoto never writes here: no import, no new album, no trash.</summary>
    public bool IsReadOnly { get; set; }

    public bool IsActive { get; set; } = true;

    /// <summary>The photos of this storage are scanned and shown (the albums are its folders). False: only a target of the cache or a source of an import.</summary>
    public bool IsLibrary { get; set; } = true;

    /// <summary>How often the storage is scanned for new, changed and removed files (minutes; 0 = only when somebody starts it).</summary>
    public int ScanIntervalMinutes { get; set; } = 60;

    /// <summary>Folder names that are never scanned besides the built-in ones (<c>@eaDir</c>, <c>#recycle</c> …), separated by semicolons.</summary>
    public string? ExcludeFolders { get; set; }

    public DateTime? LastScanDate { get; set; }

    /// <summary>What the last scan found, in words (counts or the error).</summary>
    public string? LastScanResult { get; set; }

    /// <summary>Every person may see it (with <see cref="EveryoneRole"/>); otherwise only the people in <see cref="Access"/>.</summary>
    public bool ForEveryone { get; set; } = true;

    public AccessRole EveryoneRole { get; set; } = AccessRole.Viewer;

    public string? Note { get; set; }

    /// <summary>The import folder a library gets unless an administrator names another or switches it off.</summary>
    public const string DefaultImportPath = "Imports";

    /// <summary>
    /// The import folder of a library (relative, <c>Imports</c>): the uploads of the web and the backups of devices lie there until they are sorted into albums
    /// (<see cref="ImportFolder"/>, <c>Services.Library.ImportFolders</c>). It is never scanned. Empty = none: the uploads of the web wait in the data volume.
    /// A storage that is no library or is read-only has none, whatever this says.
    /// </summary>
    public string? ImportPath { get; set; } = DefaultImportPath;

    /// <summary>The days a rejected photo of this library may stay before the background moves it into the trash.</summary>
    public static readonly int[] RejectedTrashChoices = [0, 7, 30, 90];

    /// <summary>
    /// After how many days a rejected photo (<see cref="Media.RejectedAt"/>) goes into the trash by itself (<c>Services.Library.RejectedService</c>, recorded,
    /// restorable): 0 = never (the default), 7, 30 or 90. A reject without its moment – Lightroom's, or of before – never goes by the timer.
    /// </summary>
    public int RejectedTrashDays { get; set; }

    /// <summary>
    /// The rules of the inbox of this library (docs/INBOX-RULES.md, <c>Services.Library.InboxRules</c>): their JSON, as the API and ThixPhoto's
    /// <c>.thixphoto/inbox-rules.json</c> write it. Null = none of its own: the default (screenshots are suggested).
    /// </summary>
    public string? InboxRules { get; set; }

    /// <summary>
    /// The image model works for this library (docs/INBOX-RULES.md, step 4): every photo gets an embedding (<see cref="Media.ImageEmbedding"/>), and the rules
    /// "ähnlich wie abgelehnte Fotos" and "Inhalt" decide the files of its imports. Off by default.
    /// </summary>
    public bool ImageModel { get; set; }

    public ICollection<StorageAccessEntry> Access { get; set; } = [];
}

public sealed class StorageAccessEntry : Entity
{
    public long StorageId { get; set; }

    public Storage? Storage { get; set; }

    public long UserId { get; set; }

    public User? User { get; set; }

    public AccessRole Role { get; set; } = AccessRole.Viewer;
}

/// <summary>
/// An album: a folder of a library storage with photos or videos in it. The album IS the folder: renaming it renames the folder, the photos lie in it. The name
/// follows the pattern of the installation (<c>yyyy.MM.dd Title</c>); <see cref="AlbumDate"/> and <see cref="Title"/> are read from it.
/// </summary>
public sealed class Album : SoftEntity
{
    public long StorageId { get; set; }

    public Storage? Storage { get; set; }

    /// <summary>The folder relative to the storage, with slashes and without a leading one (<c>2023/2023.11.09 Hochzeit Julius</c>; the top of the storage is empty).</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>The name of the folder.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The name without the date at its start (<c>Hochzeit Julius</c>).</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>The date at the start of the name, if it has one.</summary>
    public DateOnly? AlbumDate { get; set; }

    /// <summary>The first and the last photo (when they were taken).</summary>
    public DateTime? StartDate { get; set; }

    public DateTime? EndDate { get; set; }

    public int MediaCount { get; set; }

    public long Bytes { get; set; }

    /// <summary>The photo shown on the card; null = the first one.</summary>
    public long? CoverMediaId { get; set; }

    public string? Description { get; set; }

    /// <summary>
    /// For a record the trash of an album deleted (<c>AlbumService.DeleteAsync</c>): the album the album trashed lay in then – the nearest album above it, not
    /// the top of the storage –, the same for every record that trash took; null when it lay in none, and for a record deleted otherwise (a scan found its
    /// folder gone). A move of an album takes along the deleted records below it whose album then is it or one that goes along (<c>AlbumService.MovePathsAsync</c>):
    /// what it trashed while it lay elsewhere comes with it, what the old album of the place it moved onto trashed stays where it was.
    /// </summary>
    public long? TrashedInId { get; set; }

    /// <summary>The revision of its last change of path or existence (set by the database; the change feed of the app API).</summary>
    public long Revision { get; set; }
}

public enum MediaType
{
    Photo = 1,
    Video = 2,
}

/// <summary>What the scan recognised about a photo or video (the automatic albums of Explore).</summary>
[Flags]
public enum MediaTraits
{
    None = 0,
    Screenshot = 1,
    Selfie = 2,
    Panorama = 4,
    Raw = 8,
    Animated = 16,

    /// <summary>A photo with a short video of the same name next to it (Live Photo).</summary>
    LivePhoto = 32,

    /// <summary>The video part of a Live Photo: it is played with the photo and not shown on its own.</summary>
    LiveVideo = 64,
}

/// <summary>How far the image model is with a photo.</summary>
public enum EmbeddingState : short
{
    Pending = 0,
    Done = 1,
    Failed = 2,
}

public enum ThumbState
{
    Pending = 0,
    Ready = 1,
    Failed = 2,
}

/// <summary>Where the date of a photo came from.</summary>
public enum DateSource
{
    None = 0,
    Exif = 1,
    FileName = 2,
    FileDate = 3,
    Folder = 4,

    /// <summary>The phone said it with the backup: the file itself has none.</summary>
    Device = 5,
}

/// <summary>
/// A photo or a video in a library. The file stays where it is (<see cref="Path"/> in its storage); the record holds what was read from it (the date it was taken,
/// the camera, the place) and the keys of its thumbnails in the cache (<see cref="ContentHash"/>).
/// </summary>
public sealed class Media : SoftEntity
{
    public long StorageId { get; set; }

    public Storage? Storage { get; set; }

    public long AlbumId { get; set; }

    public Album? Album { get; set; }

    /// <summary>The file relative to the storage (<c>2023/2023.11.09 Hochzeit Julius/IMG_0001.HEIC</c>).</summary>
    public string Path { get; set; } = string.Empty;

    public string FileName { get; set; } = string.Empty;

    public MediaType Type { get; set; }

    public MediaTraits Traits { get; set; }

    public string MimeType { get; set; } = string.Empty;

    public long Size { get; set; }

    /// <summary>When the file was changed last (UTC): a scan reads a file again only when this or the size changed.</summary>
    public DateTime FileModified { get; set; }

    /// <summary>SHA-256 of the bytes (hex; a large video: of its size, start and end). The key of the thumbnails and of the exact duplicates.</summary>
    public string ContentHash { get; set; } = string.Empty;

    /// <summary>A 64-bit picture hash (dHash) of the thumbnail: similar photos differ in few bits.</summary>
    public long? PerceptualHash { get; set; }

    /// <summary>The width and height as shown (the orientation of the camera applied).</summary>
    public int Width { get; set; }

    public int Height { get; set; }

    /// <summary>When it was taken, the local time of the camera (no time zone).</summary>
    public DateTime? TakenDate { get; set; }

    public DateSource DateSource { get; set; }

    /// <summary>What the timeline sorts by: <see cref="TakenDate"/>, else the date of the file.</summary>
    public DateTime SortDate { get; set; }

    public string? CameraMake { get; set; }

    public string? CameraModel { get; set; }

    public string? LensModel { get; set; }

    public double? FNumber { get; set; }

    /// <summary>The exposure time in seconds.</summary>
    public double? ExposureTime { get; set; }

    public int? Iso { get; set; }

    public double? FocalLength { get; set; }

    public double? Latitude { get; set; }

    public double? Longitude { get; set; }

    public double? Altitude { get; set; }

    /// <summary>The place nearby (offline from GeoNames: a town of 15,000 people or more).</summary>
    public string? City { get; set; }

    public string? Region { get; set; }

    public string? Country { get; set; }

    public string? CountryCode { get; set; }

    /// <summary>The length of a video in milliseconds.</summary>
    public int? DurationMs { get; set; }

    public string? VideoCodec { get; set; }

    /// <summary>The codec of the first sound of a video (ffprobe's name: <c>aac</c>, <c>amr_nb</c> …); null = no sound, or not known yet.</summary>
    public string? AudioCodec { get; set; }

    /// <summary>The average frames per second of a video.</summary>
    public float? FrameRate { get; set; }

    /// <summary>How a browser gets the video (<see cref="Services.Library.VideoPlayback.Decide"/>): the original, or a rendition made by ffmpeg.</summary>
    public PlayMode PlayMode { get; set; }

    /// <summary>Whether the rendition of a video is made (<see cref="Services.Library.VideoWorker"/>); a photo is <see cref="PlayState.None"/>.</summary>
    public PlayState PlayState { get; set; }

    /// <summary>The codecs of the original as a browser asks for them (RFC 6381: <c>hvc1.1.6.L93.B0,mp4a.40.2</c>), for <see cref="PlayMode.Browser"/>.</summary>
    public string? PlayCodecs { get; set; }

    /// <summary>Why the rendition could not be made (the last line of ffmpeg, or what MatPhoto says).</summary>
    public string? PlayError { get; set; }

    /// <summary>The bytes of the rendition in the cache.</summary>
    public long? PlayBytes { get; set; }

    /// <summary>When the rendition was played last (UTC, written at most hourly): the least used go first when the cache is full.</summary>
    public DateTime? PlayUsedDate { get; set; }

    /// <summary>
    /// What a person set on a video (<see cref="Services.Library.VideoEdit"/> as JSON: the range, the cover picture, the sound removed), as its sidecar says; null =
    /// nothing. Its turn and mirror are in <see cref="Develop"/>.
    /// </summary>
    public string? VideoEdit { get; set; }

    /// <summary>Whether the timeline pictures of a video are made (<c>b/ab/&lt;key&gt;.jpg</c> in the cache, the seek bar of the player).</summary>
    public StripState StripState { get; set; }

    /// <summary>The video of a Live Photo (a <see cref="MediaTraits.LiveVideo"/> beside it).</summary>
    public long? LiveVideoId { get; set; }

    public ThumbState ThumbState { get; set; }

    public string? ThumbError { get; set; }

    /// <summary>Whether the faces of the photo were looked for (people); a changed file starts again.</summary>
    public FaceState FaceState { get; set; }

    /// <summary>What the image model sees in the photo (docs/INBOX-RULES.md, step 4; 768 numbers of length 1), made from the preview while the library's image model works.</summary>
    public float[]? ImageEmbedding { get; set; }

    /// <summary>Whether the image model looked at it: Pending (also for a library without it), Done, Failed (the preview could not be read).</summary>
    public EmbeddingState EmbeddingState { get; set; }

    /// <summary>The model and revision <see cref="ImageEmbedding"/> was made by (<c>Images.ImageModel.Name</c>): one made by another model is made again.</summary>
    public string? EmbeddingModel { get; set; }

    // ---- the marks and the development: a copy of the XMP sidecar beside the file (IMG_0001.JPG.xmp), which is the truth ----------------------------------------

    /// <summary>0 (none) to 5 stars.</summary>
    public short Rating { get; set; }

    public PhotoFlag Flag { get; set; }

    /// <summary>
    /// When the photo was rejected (UTC, <c>thixphoto:RejectedAt</c> of the sidecar): set in the write that makes the flag reject, kept while it stays reject, gone
    /// when it leaves reject. Null for a reject without it (Lightroom's, or of before) – rejected all the same, but never trashed by the timer of its library
    /// (<see cref="Storage.RejectedTrashDays"/>).
    /// </summary>
    public DateTime? RejectedAt { get; set; }

    public ColorLabel Label { get; set; }

    /// <summary>The keywords; a hierarchy is written with <c>|</c> (<c>Familie|Julius</c>).</summary>
    public string[] Keywords { get; set; } = [];

    public string? Title { get; set; }

    public string? Caption { get; set; }

    public string? Creator { get; set; }

    public string? Copyright { get; set; }

    /// <summary>The face regions the sidecar names (MWG, <see cref="Services.Library.FaceRegion"/>) as JSON; null = none.</summary>
    public string? FaceRegions { get; set; }

    /// <summary>
    /// The face regions the faces of the photo were brought in line with (<see cref="Services.Faces.PeopleSidecars"/>): another value than <see cref="FaceRegions"/>
    /// means the sidecar changed (another app, a scan) and the faces follow it.
    /// </summary>
    public string? FaceRegionsApplied { get; set; }

    /// <summary>A name of the faces of the photo changed in MatPhoto: its sidecar is written (<see cref="Services.Faces.PeopleSidecars"/>, in the background).</summary>
    public bool FaceRegionsWanted { get; set; }

    /// <summary>The non-destructive development as JSON (<see cref="Services.Library.DevelopSettings"/>); null = none.</summary>
    public string? Develop { get; set; }

    /// <summary>The key of the developed thumbnails in the cache (a hash of the content and the development); null = the photo is shown as it is.</summary>
    public string? DevelopHash { get; set; }

    /// <summary>The size and time of the sidecar when it was read last: a scan reads it again only when they change.</summary>
    public long? SidecarSize { get; set; }

    public DateTime? SidecarModified { get; set; }

    /// <summary>
    /// The <see cref="Services.Library.XmpSidecar.ReaderVersion"/> that read the sidecar (0 = none, or read before there were versions): a scan reads a sidecar
    /// again that an older reader read, also when it did not change.
    /// </summary>
    public int SidecarReader { get; set; }

    /// <summary>
    /// The scans in a row that could not read a sidecar an older reader read (a lock, an error of the file, no permission …); 0 after every read. At
    /// <see cref="Services.Library.MarkService.MaxSidecarFailures"/> the record counts as read by the reader of now (no start and no re-read waits for it any
    /// more), but its development stays unconfirmed (<c>developRead</c> false in the API) until a read of its sidecar succeeds.
    /// </summary>
    public int SidecarFailures { get; set; }

    /// <summary>The revision of the last change that matters to an app (set by the database: the sequence <c>LibraryRevision</c>); the change feed of the app API.</summary>
    public long Revision { get; set; }
}

/// <summary>The flag of a photo (like Lightroom's pick and reject).</summary>
public enum PhotoFlag : short
{
    None = 0,
    Pick = 1,
    Reject = 2,
}

/// <summary>The colour label of a photo (the five labels of Lightroom and Bridge, <c>xmp:Label</c>).</summary>
public enum ColorLabel : short
{
    None = 0,
    Red = 1,
    Yellow = 2,
    Green = 3,
    Blue = 4,
    Purple = 5,
}

/// <summary>
/// A file MatPhoto moved into the trash folder of its storage (<c>.matphoto-trash/…</c>): where it was and where it lies now, so it can be put back (the record of the
/// photo stays, deleted softly, and comes back with it) or deleted for good when somebody empties the trash.
/// </summary>
public sealed class TrashItem : Entity
{
    public long StorageId { get; set; }

    public Storage? Storage { get; set; }

    /// <summary>The photo (its record is deleted softly while it lies in the trash).</summary>
    public long? MediaId { get; set; }

    /// <summary>The path it had (relative to the storage).</summary>
    public string OriginalPath { get; set; } = string.Empty;

    /// <summary>The path in the trash folder.</summary>
    public string TrashPath { get; set; } = string.Empty;

    public string FileName { get; set; } = string.Empty;

    public long Size { get; set; }

    public MediaType Type { get; set; }

    /// <summary>The sidecar moved with it (<c>…/IMG_0001.JPG.xmp</c> in the trash).</summary>
    public bool HasSidecar { get; set; }
}

/// <summary>
/// An app a person connected (ThixPhoto on a computer): it calls the API for apps (<c>/api/apps/v1</c>) with a bearer token, with the rights of the person. Only the
/// hash of the token is kept; the person can disconnect it under "Connected apps".
/// </summary>
public sealed class AppToken : Entity
{
    public long UserId { get; set; }

    public User? User { get; set; }

    /// <summary>The app (<c>thixphoto</c>).</summary>
    public string Client { get; set; } = string.Empty;

    /// <summary>The name the device gave itself (<c>ThixPhoto auf ANNA-PC</c>).</summary>
    public string DeviceName { get; set; } = string.Empty;

    /// <summary>SHA-256 of the token (hex); the token itself is shown once to the device.</summary>
    public string TokenHash { get; set; } = string.Empty;

    public DateTime? LastUsedDate { get; set; }

    public string? LastIpAddress { get; set; }

    public bool IsRevoked { get; set; }
}

public enum DeviceLinkState : short
{
    Pending = 0,
    Approved = 1,
    Denied = 2,

    /// <summary>The device fetched its token.</summary>
    Done = 3,
}

/// <summary>
/// The sign-in of a device: the device asks for a code (<see cref="UserCode"/>), the person confirms it in the browser, the device polls with its secret
/// <see cref="DeviceCodeHash">device code</see> and gets a token once.
/// </summary>
public sealed class DeviceLink : Entity
{
    /// <summary>SHA-256 of the secret the device polls with (hex).</summary>
    public string DeviceCodeHash { get; set; } = string.Empty;

    /// <summary>What the person sees and confirms (<c>WXYZ-1234</c>).</summary>
    public string UserCode { get; set; } = string.Empty;

    public string Client { get; set; } = string.Empty;

    public string DeviceName { get; set; } = string.Empty;

    public DeviceLinkState State { get; set; }

    /// <summary>The person who confirmed (or denied) it.</summary>
    public long? UserId { get; set; }

    public DateTime ExpiresDate { get; set; }

    public long? AppTokenId { get; set; }
}

/// <summary>How a browser gets a video: the original as it is, or a rendition ffmpeg makes (an H.264 MP4 every browser plays).</summary>
public enum PlayMode : short
{
    /// <summary>Not probed yet (a record of before, or ffprobe was missing): the worker probes it.</summary>
    Unknown = 0,

    /// <summary>The original plays in every browser (H.264 8 bit 4:2:0 in MP4/MOV/3GP with AAC, MP3 or no sound).</summary>
    Direct = 1,

    /// <summary>The original plays in a browser that knows its codecs (HEVC, VP8/VP9, AV1); another browser gets a rendition.</summary>
    Browser = 2,

    /// <summary>The video is copied into an MP4 (the sound converted to AAC when needed): H.264 in MKV, MTS, AVI, or with PCM, AC-3, AMR sound.</summary>
    Remux = 3,

    /// <summary>The video is converted to H.264 (H.263, MPEG-4, WMV, MJPEG, interlaced or 10-bit H.264 …).</summary>
    Transcode = 4,

    /// <summary>Nothing to play: no video or sound stream, or ffprobe cannot read the file.</summary>
    None = 5,
}

/// <summary>The state of the rendition of a video.</summary>
public enum PlayState : short
{
    /// <summary>None is made, and none is wanted now (the original plays).</summary>
    None = 0,

    /// <summary>Wanted: the worker makes it (in the background, or at once when somebody plays it).</summary>
    Pending = 1,

    Ready = 2,

    /// <summary>ffmpeg failed (<see cref="Media.PlayError"/>); tried again when the file changes or an administrator asks.</summary>
    Failed = 3,

    /// <summary>Taken out of the full cache: made again only when somebody plays it (the background never makes it again).</summary>
    Evicted = 4,
}

/// <summary>The pictures of the timeline of a video (a sprite of small frames).</summary>
public enum StripState : short
{
    None = 0,

    Ready = 1,

    /// <summary>ffmpeg could not make them (made again when the file changes).</summary>
    Failed = 2,
}

/// <summary>Which videos the worker prepares before anybody plays them.</summary>
public enum VideoPrepare
{
    /// <summary>None: a rendition is made when somebody plays the video.</summary>
    None = 0,

    /// <summary>Those no browser plays (Remux, Transcode).</summary>
    Unplayable = 1,

    /// <summary>All of them, HEVC, VP9 and AV1 too (for browsers that do not play those).</summary>
    All = 2,
}

public enum FaceState : short
{
    /// <summary>Not looked for yet (or the file changed).</summary>
    Pending = 0,

    Done = 1,

    /// <summary>The preview could not be read; looked for again when its thumbnails are made again.</summary>
    Failed = 2,
}

/// <summary>
/// A person whose face is on photos: made by the recognition when several faces look alike (then without a name: "who is this?"), named by a person of the
/// installation. The faces are linked to it (<see cref="Face.PersonId"/>); every person of the installation sees a person only on the photos they may see.
/// </summary>
public sealed class Person : SoftEntity
{
    /// <summary>The name; null = not named yet.</summary>
    public string? Name { get; set; }

    /// <summary>Not shown among the people (someone in the background, a poster).</summary>
    public bool IsHidden { get; set; }

    /// <summary>The face that shows the person (the clearest one, or the one chosen).</summary>
    public long? CoverFaceId { get; set; }
}

/// <summary>
/// A face found on a photo: where it is (relative to the picture, 0 to 1, so it fits every size of preview), how sure the detector was, and its features (128 numbers
/// of SFace, of length 1: two faces of the same person have a large dot product).
/// </summary>
public sealed class Face : Entity
{
    public long MediaId { get; set; }

    public Media? Media { get; set; }

    public long? PersonId { get; set; }

    public Person? Person { get; set; }

    public float X { get; set; }

    public float Y { get; set; }

    public float Width { get; set; }

    public float Height { get; set; }

    public float Score { get; set; }

    public float[] Embedding { get; set; } = [];

    /// <summary>
    /// How far its five points lay from those of a face looking straight ahead (<see cref="Services.Faces.FaceEngine.AlignError"/>, pixels of 112): a face turned
    /// aside or half hidden needs more to join a person and starts none. Null: found before it was measured (looked at again once, <c>FaceQuality</c>).
    /// </summary>
    public float? AlignError { get; set; }

    /// <summary>The grouping looked at it (a new face is looked at once; it may still be without a person).</summary>
    public bool Clustered { get; set; }

    /// <summary>A person said it belongs to nobody worth naming (the person was "forgotten"): never grouped again.</summary>
    public bool IsIgnored { get; set; }

    /// <summary>A person put it to its person by hand: the grouping never changes it.</summary>
    public bool IsConfirmed { get; set; }
}

/// <summary>A person said this face is not this person: the grouping never puts it there again.</summary>
public sealed class FaceRejection : Entity
{
    public long FaceId { get; set; }

    public long PersonId { get; set; }
}

/// <summary>A photo a person marked as a favourite.</summary>
public sealed class MediaFavorite : Entity
{
    public long UserId { get; set; }

    public long MediaId { get; set; }

    public Media? Media { get; set; }
}

/// <summary>
/// A list (a "linked" album): photos from any album put together for a project, e.g. "Girlande Max Geburtstag". It holds links only; the files stay in their albums.
/// </summary>
public sealed class Collection : SoftEntity
{
    public long OwnerId { get; set; }

    public User? Owner { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>A colour the person chose (#rrggbb), shown as a mark next to the name.</summary>
    public string? Colour { get; set; }

    /// <summary>Every person of the installation sees the list (each only the photos of the storages they may see) and may add to it.</summary>
    public bool IsShared { get; set; }

    public long? CoverMediaId { get; set; }

    public ICollection<CollectionItem> Items { get; set; } = [];

    /// <summary>The id an app knows the list by (ThixPhoto's collections are GUIDs made on the device).</summary>
    public Guid Uid { get; set; } = Guid.NewGuid();

    /// <summary>The library the list belongs to (a collection of an app); null = a list of the web over every library.</summary>
    public long? StorageId { get; set; }

    /// <summary>A smart list: the filter as JSON (<see cref="Services.Library.MarkFilter"/>); it shows every photo that matches instead of its items.</summary>
    public string? SmartFilter { get; set; }

    /// <summary>The revision of its last change (set by the database; the change feed of the app API).</summary>
    public long Revision { get; set; }
}

public sealed class CollectionItem : Entity
{
    public long CollectionId { get; set; }

    public Collection? Collection { get; set; }

    public long MediaId { get; set; }

    public Media? Media { get; set; }

    /// <summary>The order on the list (the order they were added in).</summary>
    public int Position { get; set; }
}

/// <summary>
/// A secret link (<c>/s/{Token}</c>) that shows one album or one list to people without an account: what the person who made it may see of it, while they may see it,
/// until the link expires or is withdrawn (deleted). Nothing else of the library is reachable through it.
/// </summary>
public sealed class Share : SoftEntity
{
    /// <summary>The secret of the address: 32 characters of base64url (24 random bytes).</summary>
    public string Token { get; set; } = string.Empty;

    public long OwnerId { get; set; }

    public User? Owner { get; set; }

    /// <summary>The album shared, or null when it is a list.</summary>
    public long? AlbumId { get; set; }

    public Album? Album { get; set; }

    /// <summary>The list shared, or null when it is an album.</summary>
    public long? CollectionId { get; set; }

    public Collection? Collection { get; set; }

    /// <summary>The title the visitors see; null = the name of the album or the list.</summary>
    public string? Title { get; set; }

    /// <summary>A few words for the visitors (shown under the title).</summary>
    public string? Message { get; set; }

    /// <summary>The last day the link works (in the time zone of the person who made it); null = until it is withdrawn.</summary>
    public DateOnly? ExpiresDate { get; set; }

    /// <summary>The visitors may download the originals (one by one and all as a ZIP); without it they see the previews and play the videos.</summary>
    public bool AllowDownload { get; set; }

    public int ViewCount { get; set; }

    public DateTime? LastViewedDate { get; set; }
}

/// <summary>Two photos a person said are not duplicates of each other (they are not offered again).</summary>
public sealed class DuplicateDismissal : Entity
{
    /// <summary>The smaller of the two ids.</summary>
    public long FirstMediaId { get; set; }

    public long SecondMediaId { get; set; }
}

/// <summary>
/// A copy that came back from an editor (MatPixel in the browser, an app) for a photo (<see cref="Services.Library.EditedCopies"/>): the next save of the same
/// session, or of the app that names the copy, replaces its file. Only a copy listed here is ever replaced, and only while its content is the one MatPhoto wrote.
/// </summary>
public sealed class EditedCopy : Entity
{
    public long OriginalMediaId { get; set; }

    public Media? OriginalMedia { get; set; }

    public long CopyMediaId { get; set; }

    public Media? CopyMedia { get; set; }

    /// <summary>The session at MatPixel that made it; null for one an app sent.</summary>
    public Guid? Session { get; set; }

    /// <summary>The content written last (<see cref="Media.ContentHash"/>): a copy somebody changed since is theirs.</summary>
    public string ContentHash { get; set; } = string.Empty;
}

public enum ImportSource
{
    /// <summary>Files sent from the browser (into a folder of the data volume until they are imported).</summary>
    Upload = 1,

    /// <summary>A folder of a storage (an inbox the phone syncs to, a card reader).</summary>
    Storage = 2,
}

public enum ImportState
{
    Collecting = 1,
    Analyzing = 2,
    Review = 3,
    Importing = 4,
    Done = 5,
    Failed = 6,
    Cancelled = 7,
}

/// <summary>
/// An import: files are collected (uploaded or a folder of a storage), analysed (date, place, type, duplicates) and grouped into suggested albums; the person checks the
/// names and MatPhoto copies (or moves) the files into the folders of the target storage.
/// </summary>
public sealed class ImportSession : Entity
{
    /// <summary>The key of the address (<c>/Import/Review/{token}</c>) and of the folder of the uploads.</summary>
    public Guid Token { get; set; } = Guid.NewGuid();

    public long UserId { get; set; }

    public ImportSource Source { get; set; }

    public long? SourceStorageId { get; set; }

    /// <summary>The folder of the source storage (relative).</summary>
    public string? SourcePath { get; set; }

    /// <summary>Move the files out of the source folder (a storage source only); false = copy.</summary>
    public bool MoveFiles { get; set; }

    public ImportState State { get; set; } = ImportState.Collecting;

    public long? TargetStorageId { get; set; }

    /// <summary>The folder of the target storage the new albums are made in (relative; empty = the top).</summary>
    public string TargetFolder { get; set; } = string.Empty;

    public int TotalCount { get; set; }

    public int DoneCount { get; set; }

    public int ImportedCount { get; set; }

    public int SkippedCount { get; set; }

    public int FailedCount { get; set; }

    public string? Message { get; set; }

    public DateTime? FinishedDate { get; set; }

    /// <summary>
    /// The files lie in the import folder of the library (<see cref="Storage.ImportPath"/>): an upload of the web, a backup of a device, a folder somebody put there.
    /// They are new – grouped by time and place (their folders name no album), moved within the storage, never sorted "in place".
    /// </summary>
    public bool Inbox { get; set; }

    /// <summary>Started by the automatic sorting of a device: its suggestions are imported unchanged.</summary>
    public bool Automatic { get; set; }

    /// <summary>
    /// The language the person saw when they started it (<c>en</c>, <c>de</c>; empty: started by nobody – the automatic sorting –, or before 16.12.2026): the
    /// worker names its albums in it when the person's account follows the browser (<see cref="ImportService.LanguageAsync"/>).
    /// </summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>The rules of the inbox the analysis applied (their JSON, a copy: the reasons of the review stay what they were when the library's rules change).</summary>
    public string? InboxRules { get; set; }

    /// <summary>Files imported as rejected (the fate Ablehnen).</summary>
    public int RejectedCount { get; set; }

    /// <summary>Files discarded: into the trash, never imported (the fate Verwerfen).</summary>
    public int DiscardedCount { get; set; }

    public ICollection<ImportGroup> Groups { get; set; } = [];

    public ICollection<ImportItem> Items { get; set; } = [];
}

/// <summary>A suggested album of an import: photos taken close together in time and place.</summary>
public sealed class ImportGroup : Entity
{
    public long ImportSessionId { get; set; }

    public ImportSession? ImportSession { get; set; }

    public int Position { get; set; }

    /// <summary>The name of the album folder (suggested, then as the person changed it).</summary>
    public string Name { get; set; } = string.Empty;

    public DateTime? StartDate { get; set; }

    public DateTime? EndDate { get; set; }

    /// <summary>The place most photos were taken at.</summary>
    public string? Place { get; set; }

    /// <summary>Why the photos are together (time, place, screenshots, no date): a key of the texts.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>Import this group (false: skipped – its files stay where they are, in an import folder they wait again).</summary>
    public bool Include { get; set; } = true;

    /// <summary>What becomes of its files (a file may have a fate of its own, <see cref="ImportItem.Fate"/>): imported, imported but rejected, or discarded.</summary>
    public ImportFate Fate { get; set; }

    /// <summary>Put the photos into this album that exists already instead of a new folder.</summary>
    public long? ExistingAlbumId { get; set; }

    public int ItemCount { get; set; }
}

public enum ImportItemState
{
    Pending = 0,
    Ready = 1,
    Imported = 2,
    Skipped = 3,
    Failed = 4,

    /// <summary>Discarded: into the trash of its storage (copied or uploaded into the data volume: just left out), never imported.</summary>
    Discarded = 5,
}

/// <summary>What the review decides for a group or a file of an import (docs/INBOX-RULES.md).</summary>
public enum ImportFate : short
{
    /// <summary>Imported into its album.</summary>
    Import = 0,

    /// <summary>Imported into its album, but rejected: out of the memories, the timer of the library counts.</summary>
    Reject = 1,

    /// <summary>Into the trash, never imported; a device never uploads it again.</summary>
    Discard = 2,

    /// <summary>
    /// Skipped (a file's own fate only; a group is skipped with <see cref="ImportGroup.Include"/> false): neither imported nor discarded – it stays where it is,
    /// in the import folder it waits again. Not for an upload into the data volume (<see cref="Library.ImportService.CanSkip"/>).
    /// </summary>
    Skip = 3,
}

public sealed class ImportItem : Entity
{
    public long ImportSessionId { get; set; }

    public ImportSession? ImportSession { get; set; }

    public long? ImportGroupId { get; set; }

    /// <summary>The file relative to the source (the upload folder or the folder of the source storage).</summary>
    public string SourcePath { get; set; } = string.Empty;

    public string FileName { get; set; } = string.Empty;

    /// <summary>The folder the file came from (an upload of a folder, a subfolder of the source): its name helps to name the album.</summary>
    public string? SourceFolder { get; set; }

    public long Size { get; set; }

    public DateTime FileModified { get; set; }

    public MediaType Type { get; set; }

    public MediaTraits Traits { get; set; }

    public string ContentHash { get; set; } = string.Empty;

    public int Width { get; set; }

    public int Height { get; set; }

    public DateTime? TakenDate { get; set; }

    public DateSource DateSource { get; set; }

    public double? Latitude { get; set; }

    public double? Longitude { get; set; }

    public string? City { get; set; }

    public string? Country { get; set; }

    public string? CameraModel { get; set; }

    /// <summary>The same file is in the library already.</summary>
    public long? DuplicateOfMediaId { get; set; }

    /// <summary>The same file came twice in this import (this one is skipped).</summary>
    public long? DuplicateOfItemId { get; set; }

    public ImportItemState State { get; set; }

    public string? Error { get; set; }

    /// <summary>Where it went (relative to <see cref="TargetStorageId"/>).</summary>
    public string? TargetPath { get; set; }

    /// <summary>The library it went to: the target of the import, or the library of the album its group went into (null: not imported, or before 15.12.2026).</summary>
    public long? TargetStorageId { get; set; }

    public bool HasThumb { get; set; }

    /// <summary>A fate of its own, decided in the review or by a rule (null: as its group).</summary>
    public ImportFate? Fate { get; set; }

    /// <summary>The rule of the inbox that fits it: its place in <see cref="ImportSession.InboxRules"/> (null: none) – the file is in "Aufräumen?".</summary>
    public int? RuleIndex { get; set; }

    /// <summary>The person took it back out of "Aufräumen?" (a counter-example of step 4); it is imported as its group says.</summary>
    public bool RuleDismissed { get; set; }

    /// <summary>What the image model sees in the file (768 numbers of length 1), made at the analysis when the library's image model works: rules of step 4,
    /// and later an example (discarded) or a counter-example (taken back out).</summary>
    public float[]? ImageEmbedding { get; set; }
}

/// <summary>What an import folder holds: the uploads of a person in the web on one day, or the backup of one of their devices.</summary>
public enum ImportFolderKind : short
{
    Web = 1,
    Device = 2,
}

/// <summary>
/// A folder below the import folder of a library that MatPhoto made and manages, and whose it is: <c>Imports/2026.12.07 Anna Web</c> (the uploads of a person
/// on a day), <c>Imports/Backup Anna iPhone</c> (the backup of a device). Only its person sees it and sorts it; a folder somebody made there by hand has no
/// record and belongs to nobody (only administrators are offered it).
/// </summary>
public sealed class ImportFolder : Entity
{
    public long StorageId { get; set; }

    public Storage? Storage { get; set; }

    /// <summary>The folder relative to the storage (<c>Imports/Backup Anna iPhone</c>).</summary>
    public string Path { get; set; } = string.Empty;

    public long UserId { get; set; }

    public User? User { get; set; }

    public ImportFolderKind Kind { get; set; }

    /// <summary>The device it is the backup of (null for the web, and for the folder of a device that was removed and kept).</summary>
    public long? DeviceId { get; set; }

    public Device? Device { get; set; }

    /// <summary>The day of the uploads of a web folder (in the time zone of its person).</summary>
    public DateOnly? Day { get; set; }

    /// <summary>An import of it ran: a later upload of the same day goes into a new folder (<c>… (2)</c>).</summary>
    public bool Imported { get; set; }
}

/// <summary>
/// A phone or tablet of a person that backs up its photos into a library (one installation of an app, signed in with the device sign-in): it names itself by a
/// stable id it made once (<see cref="Key"/>, the header <c>X-Mat-Device</c>), so connecting it again keeps it. Its files lie in its folder below the import
/// folder of the library (<see cref="ImportFolder"/>) until they are sorted into albums; what became of each is a <see cref="BackupItem"/>.
/// </summary>
public sealed class Device : Entity
{
    public long UserId { get; set; }

    public User? User { get; set; }

    /// <summary>The id the device made for itself (kept in its keychain).</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>The name it gave itself (<c>iPhone</c>).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The app (<c>matmobile</c> = MatPhoto for iOS, repository MatPhotoMobile; the wire value stays).</summary>
    public string App { get; set; } = string.Empty;

    /// <summary>The library it backs up into (its import folder); null = none chosen yet.</summary>
    public long? LibraryId { get; set; }

    public Storage? Library { get; set; }

    /// <summary>What it backs up, as the device chose it (JSON: albums, videos, screenshots, since, wifiOnly) – kept to be shown.</summary>
    public string? Selection { get; set; }

    /// <summary>Its new files are sorted into albums by themselves, with the suggestions unchanged (<c>AutoSorting</c>: whole months, the newest first).</summary>
    public bool AutoSort { get; set; }

    /// <summary>When it uploaded a file last (UTC).</summary>
    public DateTime? LastBackupDate { get; set; }

    /// <summary>When the automatic sorting could not start an import of it (UTC): it tries again an hour later.</summary>
    public DateTime? AutoSortDate { get; set; }

    /// <summary>The connection it called with last (<see cref="AppToken"/>): removing the device disconnects it.</summary>
    public long? AppTokenId { get; set; }
}

/// <summary>What became of a file a device backed up.</summary>
public enum BackupState : short
{
    /// <summary>It lies in the folder of the device and waits to be sorted.</summary>
    Waiting = 0,

    /// <summary>An import moved it into an album (<see cref="BackupItem.MediaId"/>).</summary>
    Imported = 1,

    /// <summary>The person's libraries had it already: nothing was written (<see cref="BackupItem.MediaId"/>), or an import found it twice.</summary>
    There = 2,

    /// <summary>The person discarded it: it went into the trash of the storage and the device never sends it again.</summary>
    Discarded = 3,
}

/// <summary>A file a device backed up: the device's own ids of it (the asset and its resource), its content, where it lies and what became of it.</summary>
public sealed class BackupItem : Entity
{
    public long DeviceId { get; set; }

    public Device? Device { get; set; }

    /// <summary>The device's id of the photo or video (<c>PHAsset.localIdentifier</c>).</summary>
    public string Asset { get; set; } = string.Empty;

    /// <summary><c>photo</c>, <c>video</c> or <c>pairedVideo</c> (the video of a Live Photo).</summary>
    public string Resource { get; set; } = string.Empty;

    /// <summary>The content hash with MatPhoto's rule (<see cref="Media.ContentHash"/>).</summary>
    public string ContentHash { get; set; } = string.Empty;

    public long Size { get; set; }

    /// <summary>The library it was written into or found in (null when it was found nowhere the person may see any more).</summary>
    public long? StorageId { get; set; }

    /// <summary>Where it lies (waiting: in the folder of the device) or where an import put it; null when nothing was written.</summary>
    public string? Path { get; set; }

    /// <summary>The name it came with.</summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>When it was taken, as the device said (UTC).</summary>
    public DateTime? TakenDate { get; set; }

    public BackupState State { get; set; }

    /// <summary>The photo of the library it became or was already (looked up by its path or content once a scan recorded it).</summary>
    public long? MediaId { get; set; }

    /// <summary>
    /// When an import left it waiting on purpose (UTC): a person's review skipped it or switched its group off, it could not be read, or an automatic import did
    /// not take it. The automatic sorting leaves it out; an import a person starts takes it, and the end of that run sets or clears it again.
    /// </summary>
    public DateTime? SkippedDate { get; set; }

    /// <summary>A favourite of the phone: its person's heart goes to the photo once the scan has recorded what an import made of it, then this is false again.</summary>
    public bool Favorite { get; set; }

    /// <summary>The person's own albums on the phone it is in, a JSON list of their names (null: none): the import names an album after the one most of its photos share.</summary>
    public string? Albums { get; set; }
}

/// <summary>What happened: a scan, an import, an album renamed, a photo moved into the trash … (the log of the administration).</summary>
public sealed class Activity : Entity
{
    public long? UserId { get; set; }

    public long? StorageId { get; set; }

    public long? AlbumId { get; set; }

    public long? MediaId { get; set; }

    /// <summary>scan, import, album, trash, collection, storage, setting …</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>The name of the item at the time (it may be gone later).</summary>
    public string? Target { get; set; }

    public string? Detail { get; set; }

    public DateTime OccurredDate { get; set; }
}

/// <summary>The settings of the whole installation (one row, Id 1).</summary>
public sealed class SystemSetting : Entity
{
    /// <summary>Whether anyone may create an account (the first account of an installation can always sign up and becomes the administrator).</summary>
    public bool RegistrationOpen { get; set; }

    /// <summary>The address the app is reached at from outside (links in mails); empty = the address of the request.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>The storage that holds the cache of the thumbnails; null = the data volume of MatPhoto (<c>/data/cache</c>).</summary>
    public long? CacheStorageId { get; set; }

    /// <summary>The folder of the cache in that storage (relative).</summary>
    public string CacheFolder { get; set; } = ".matphoto-cache";

    /// <summary>The height of a thumbnail of the grid in pixels (twice the largest tile, for sharp screens).</summary>
    public int ThumbnailHeight { get; set; } = 480;

    /// <summary>The longer side of the preview in the viewer in pixels.</summary>
    public int PreviewSize { get; set; } = 2048;

    /// <summary>JPEG quality of thumbnails and previews (50 to 95).</summary>
    public int ThumbnailQuality { get; set; } = 82;

    /// <summary>The date at the start of the name of a new album (.NET format): <c>yyyy.MM.dd</c> makes <c>2023.11.09 Hochzeit Julius</c>.</summary>
    public string AlbumDateFormat { get; set; } = "yyyy.MM.dd";

    /// <summary>An import starts a new album when this many hours lie between two photos.</summary>
    public int ImportGapHours { get; set; } = 8;

    /// <summary>An import starts a new album when two photos in a row were taken this far apart (km).</summary>
    public int ImportDistanceKm { get; set; } = 50;

    /// <summary>The storage an import goes to unless the person chooses another.</summary>
    public long? ImportStorageId { get; set; }

    /// <summary>The folder of that storage the new albums are made in.</summary>
    public string ImportFolder { get; set; } = string.Empty;

    /// <summary>Similar photos: the most bits two picture hashes may differ in (0 to 12).</summary>
    public int SimilarThreshold { get; set; } = 6;

    /// <summary>The largest file that may be uploaded (bytes; 0 = no limit).</summary>
    public long MaxUploadBytes { get; set; }

    /// <summary>Faces are looked for and grouped into people (on this server; off until an administrator switches it on: faces are biometric data).</summary>
    public bool FacesEnabled { get; set; }

    /// <summary>People may share an album or a list by a secret link with people without an account (on by default; off: every link stops working).</summary>
    public bool SharingEnabled { get; set; } = true;

    /// <summary>Which videos are converted for the browser before anybody plays them (<see cref="VideoPrepare.Unplayable"/>: those no browser plays).</summary>
    public VideoPrepare VideoPrepare { get; set; } = VideoPrepare.Unplayable;

    /// <summary>The space the renditions of the videos may take in the cache (GB); the least played go first.</summary>
    public int VideoCacheGb { get; set; } = 20;

    /// <summary>
    /// The revision of the keys of the developed pictures the records have (<see cref="Services.Library.DevelopSettings.KeyRevision"/>); null = never made. Another
    /// one at the start makes the key of every development again (<see cref="Services.Library.MarkService.RekeyAsync"/>).
    /// </summary>
    public string? DevelopKeys { get; set; }

    /// <summary>
    /// The revision of the grouping of faces the people were made with (<see cref="Services.Faces.FaceGrouping.Revision"/>); a lower one: the worker groups the
    /// people nobody decided about anew once the faces of before were looked at again.
    /// </summary>
    public int FaceGrouping { get; set; }
}
