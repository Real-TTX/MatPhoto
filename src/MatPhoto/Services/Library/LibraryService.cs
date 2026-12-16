using System.Globalization;
using MatPhoto.Data;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>One month of a grid (or the whole of a list): the key the browser asks for, and how many photos it holds.</summary>
public sealed record TimelineBucket(string Key, int Year, int Month, int Count);

/// <summary>
/// A tile of the grid: what the browser needs to lay it out and to show it. <see cref="Hash"/> is the key of its thumbnail (of the development when it has one), its
/// marks are shown on the tile.
/// </summary>
public sealed record GridItem(long Id, int Width, int Height, string Hash, MediaType Type, int? DurationMs, bool Live, bool Favorite, DateTime Date, bool HasThumb,
    int Rating = 0, PhotoFlag Flag = PhotoFlag.None, ColorLabel Label = ColorLabel.None);

/// <summary>Everything the info panel of the viewer shows about one photo.</summary>
public sealed record MediaDetail(
    long Id,
    string FileName,
    string Path,
    MediaType Type,
    MediaTraits Traits,
    string MimeType,
    long Size,
    int Width,
    int Height,
    DateTime? TakenDate,
    DateSource DateSource,
    DateTime SortDate,
    string? CameraMake,
    string? CameraModel,
    string? LensModel,
    double? FNumber,
    double? ExposureTime,
    int? Iso,
    double? FocalLength,
    double? Latitude,
    double? Longitude,
    double? Altitude,
    string? City,
    string? Region,
    string? Country,
    string? CountryCode,
    int? DurationMs,
    string? VideoCodec,
    long? LiveVideoId,
    string Hash,
    bool HasThumb,
    long AlbumId,
    string AlbumName,
    long StorageId,
    string StorageName,
    bool CanEdit,
    bool Favorite,
    IReadOnlyList<(long Id, string Name)> Lists,
    bool BrowserCanShow,
    IReadOnlyList<Faces.PhotoPerson> People,
    PhotoMarks? Marks = null,
    bool Developed = false,
    VideoPlay? Play = null);

/// <summary>How a video plays (the viewer's player): its sound, its frame rate and the way into the browser.</summary>
/// <paramref name="Edit"/>: <see cref="Media.VideoEdit"/>; <paramref name="Key"/>: the key of its rendition and strip (<see cref="VideoCache.KeyOf(Media)"/>).
public sealed record VideoPlay(string? AudioCodec, float? FrameRate, PlayMode Mode, PlayState State, string? Codecs, string? Error, string? Edit = null, int Rotation = 0,
    bool Flip = false, StripState Strip = StripState.None, string? Key = null);

/// <summary>A card of Explore: an automatic album with its number of photos and the photo on its cover.</summary>
public sealed record ExploreCard(string Scope, string Title, string? Subtitle, int Count, long? CoverId, string? CoverHash, string Icon);

public sealed record ExploreModel(IReadOnlyList<ExploreCard> Places, IReadOnlyList<ExploreCard> Countries, IReadOnlyList<ExploreCard> Types, IReadOnlyList<ExploreCard> Cameras, IReadOnlyList<ExploreCard> Years);

/// <summary>
/// A town the search of the header bar suggests: its stored key (<c>DE/Munich</c>), the town and its country in the UI language ("München", "Deutschland") and
/// the number of photos.
/// </summary>
public sealed record PlaceSuggestion(string Key, string Title, string Country, int Count)
{
    /// <summary>Explore's page of the town, by the stored scope (<c>place:DE/Munich</c>).</summary>
    public string Href => "/Explore/View?scope=" + Uri.EscapeDataString("place:" + Key);
}

/// <summary>What a grid does with the rejected photos (<see cref="PhotoFlag.Reject"/>: "not kept", docs/INBOX-RULES.md).</summary>
public enum RejectedPhotos
{
    /// <summary>As the scope says (<see cref="MediaScope.KeepsRejected"/>): an album and a list show them (dimmed), the view <c>rejected</c> only them, every other grid leaves them out.</summary>
    ByScope,

    /// <summary>Left out also of an album and a list: a shared link, the switch "Abgelehnte ausblenden" of an album or a list.</summary>
    Hidden,

    /// <summary>Shown in any grid: a grid filtered by the flag reject.</summary>
    Shown,
}

/// <summary>
/// The library as people see it: the grids (timeline, album, list, favourites, the automatic albums, the search) in months for endless scrolling, the details of one
/// photo, favourites, Explore. Every function first takes the storages the person may see (<see cref="StorageAccess.VisibleIdsAsync"/>); a photo outside of them, or of a
/// list that is not theirs, does not exist for them (null = 404). A rejected photo is no memory (<see cref="RejectedPhotos"/>): it leaves the timeline, the favourites,
/// Explore, the people and the search, and stays in its album and its lists.
/// </summary>
public static class LibraryService
{
    public const int MaxItemsPerCall = 1000;

    /// <summary>
    /// The photos of a scope the person may see (the video half of a Live Photo and the files not read yet left out); null when the scope is not theirs. The rejected
    /// photos as <paramref name="rejected"/> says (<see cref="RejectedPhotos"/>); a scope exists by all of its photos (a person with rejected photos alone is there).
    /// </summary>
    public static async Task<IQueryable<Media>?> QueryAsync(AppDbContext db, long userId, MediaScope scope, CancellationToken ct = default,
        RejectedPhotos rejected = RejectedPhotos.ByScope)
        => await ScopeAsync(db, userId, scope, ct) is { } query ? WithRejected(query, scope, rejected) : null;

    /// <summary>The rejected photos of a query as a grid of <paramref name="scope"/> shows them.</summary>
    public static IQueryable<Media> WithRejected(IQueryable<Media> query, MediaScope scope, RejectedPhotos rejected) =>
        scope.IsRejected || rejected == RejectedPhotos.Shown || (rejected == RejectedPhotos.ByScope && scope.KeepsRejected) ? query : Kept(query);

    /// <summary>The photos that are no rejected ones (the memories).</summary>
    public static IQueryable<Media> Kept(IQueryable<Media> query) => query.Where(m => m.Flag != PhotoFlag.Reject);

    /// <summary>What a grid with this filter does with the rejected photos: a filter by the flag reject asks for them.</summary>
    public static RejectedPhotos RejectedFor(MarkFilter? filter, RejectedPhotos rejected) => filter?.Flag == PhotoFlag.Reject ? RejectedPhotos.Shown : rejected;

    private static async Task<IQueryable<Media>?> ScopeAsync(AppDbContext db, long userId, MediaScope scope, CancellationToken ct)
    {
        var visible = await StorageAccess.VisibleIdsAsync(db, userId, ct);
        var query = Shown(db, visible);
        switch (scope.Kind)
        {
            case "album":
                if (!await db.Albums.AnyAsync(a => a.Id == scope.Id && visible.Contains(a.StorageId), ct))
                {
                    return null;
                }

                return query.Where(m => m.AlbumId == scope.Id);
            case "list":
                if (!await CollectionService.CanSeeAsync(db, userId, scope.Id ?? 0, ct))
                {
                    return null;
                }

                // a smart list (made in ThixPhoto) shows every photo of its library that matches its filter
                var smart = await db.Collections.Where(c => c.Id == scope.Id).Select(c => new { c.SmartFilter, c.StorageId }).FirstAsync(ct);
                if (MarkFilter.FromJson(smart.SmartFilter) is { } filter)
                {
                    return Filter(smart.StorageId is { } library ? query.Where(m => m.StorageId == library) : query, filter);
                }

                return query.Where(m => db.CollectionItems.Any(i => i.CollectionId == scope.Id && i.MediaId == m.Id));
            case "favorites":
                return query.Where(m => db.Favorites.Any(f => f.UserId == userId && f.MediaId == m.Id));
            case "person":
                // a person exists for the viewer only on the photos they may see
                var personId = scope.Id ?? 0;
                var photos = query.Where(m => db.Faces.Any(f => f.MediaId == m.Id && f.PersonId == personId && !f.IsIgnored));
                return await photos.AnyAsync(ct) ? photos : null;
            case "videos":
                return query.Where(m => m.Type == MediaType.Video);
            case "screenshots":
                return query.Where(m => (m.Traits & MediaTraits.Screenshot) != 0);
            case "selfies":
                return query.Where(m => (m.Traits & MediaTraits.Selfie) != 0);
            case "panoramas":
                return query.Where(m => (m.Traits & MediaTraits.Panorama) != 0);
            case "live":
                return query.Where(m => (m.Traits & MediaTraits.LivePhoto) != 0);
            case "animated":
                return query.Where(m => (m.Traits & MediaTraits.Animated) != 0);
            case "raw":
                return query.Where(m => (m.Traits & MediaTraits.Raw) != 0);
            case "nodate":
                return query.Where(m => m.DateSource == DateSource.FileDate);
            case "noplace":
                return query.Where(m => m.Latitude == null && m.Type == MediaType.Photo && (m.Traits & MediaTraits.Screenshot) == 0);
            case "place":
                var (country, city) = scope.Place;
                return city is null ? query.Where(m => m.CountryCode == country) : query.Where(m => m.CountryCode == country && m.City == city);
            case "camera":
                return query.Where(m => m.CameraModel == scope.Value);
            case "year":
                var year = (int)(scope.Id ?? 0);
                return query.Where(m => m.SortDate.Year == year);
            case "search":
                return Search(db, query, scope.Value ?? string.Empty);
            case "rejected":
                return query.Where(m => m.Flag == PhotoFlag.Reject);
            default:
                return query;
        }
    }

    /// <summary>
    /// The months of a grid with their numbers (a list: one bucket with all of it); <paramref name="filter"/> narrows it (stars, flag, colour …; the flag reject
    /// shows the rejected photos in any grid), <paramref name="rejected"/> says what becomes of the rejected photos otherwise.
    /// </summary>
    public static async Task<IReadOnlyList<TimelineBucket>?> BucketsAsync(AppDbContext db, long userId, MediaScope scope, CancellationToken ct = default, MarkFilter? filter = null,
        RejectedPhotos rejected = RejectedPhotos.ByScope)
    {
        var query = await QueryAsync(db, userId, scope, ct, RejectedFor(filter, rejected));
        if (query is null)
        {
            return null;
        }

        query = filter is null ? query : Filter(query, filter);

        if (scope.IsList)
        {
            var count = await query.CountAsync(ct);
            return count == 0 ? [] : [new TimelineBucket("all", 0, 0, count)];
        }

        var months = await query.GroupBy(m => new { m.SortDate.Year, m.SortDate.Month })
            .Select(g => new { g.Key.Year, g.Key.Month, Count = g.Count() })
            .ToListAsync(ct);
        var ordered = scope.Ascending ? months.OrderBy(m => m.Year).ThenBy(m => m.Month) : months.OrderByDescending(m => m.Year).ThenByDescending(m => m.Month);
        return ordered.Select(m => new TimelineBucket($"{m.Year:D4}-{m.Month:D2}", m.Year, m.Month, m.Count)).ToList();
    }

    /// <summary>The tiles of one bucket (a month <c>2023-11</c>, or <c>all</c> of a list), <paramref name="limit"/> at a time.</summary>
    public static async Task<IReadOnlyList<GridItem>?> ItemsAsync(AppDbContext db, long userId, MediaScope scope, string bucket, int offset, int limit, CancellationToken ct = default,
        MarkFilter? filter = null, RejectedPhotos rejected = RejectedPhotos.ByScope)
    {
        var query = await QueryAsync(db, userId, scope, ct, RejectedFor(filter, rejected));
        if (query is null)
        {
            return null;
        }

        query = filter is null ? query : Filter(query, filter);

        limit = Math.Clamp(limit, 1, MaxItemsPerCall);
        offset = Math.Max(0, offset);
        if (scope.IsList)
        {
            var listId = scope.Id ?? 0;
            query = query.OrderBy(m => db.CollectionItems.Where(i => i.CollectionId == listId && i.MediaId == m.Id).Select(i => i.Position).FirstOrDefault()).ThenBy(m => m.Id);
        }
        else
        {
            if (!TryMonth(bucket, out var from))
            {
                return [];
            }

            var to = from.AddMonths(1);
            query = query.Where(m => m.SortDate >= from && m.SortDate < to);
            query = scope.Ascending ? query.OrderBy(m => m.SortDate).ThenBy(m => m.Id) : query.OrderByDescending(m => m.SortDate).ThenByDescending(m => m.Id);
        }

        var rows = await query.Skip(offset).Take(limit)
            .Select(m => new { m.Id, m.Width, m.Height, m.ContentHash, m.DevelopHash, m.Type, m.DurationMs, m.Traits, m.SortDate, m.ThumbState, m.Rating, m.Flag, m.Label,
                VideoEdit = m.Type == MediaType.Video ? m.VideoEdit : null, Develop = m.Type == MediaType.Video ? m.Develop : null })
            .ToListAsync(ct);
        var ids = rows.Select(r => r.Id).ToList();
        var favorites = (await db.Favorites.Where(f => f.UserId == userId && ids.Contains(f.MediaId)).Select(f => f.MediaId).ToListAsync(ct)).ToHashSet();
        return rows.Select(r =>
        {
            // a video: the length of its range, the shape of its turn (its tile shows both)
            var turned = r.Develop is not null && DevelopSettings.FromJson(r.Develop).Rotation % 2 == 1;
            var length = r.VideoEdit is null ? r.DurationMs : VideoEdit.FromJson(r.VideoEdit).Length(r.DurationMs);
            return new GridItem(r.Id, turned ? r.Height : r.Width, turned ? r.Width : r.Height, r.DevelopHash ?? r.ContentHash, r.Type, length, (r.Traits & MediaTraits.LivePhoto) != 0,
                favorites.Contains(r.Id), r.SortDate, r.ThumbState == ThumbState.Ready, r.Rating, r.Flag, r.Label);
        }).ToList();
    }

    /// <summary>The details of one photo for the viewer; null when the person may not see it.</summary>
    public static async Task<MediaDetail?> DetailAsync(AppDbContext db, long userId, long mediaId, CancellationToken ct = default)
    {
        var grants = await StorageAccess.ListForPersonAsync(db, userId, ct);
        var visible = grants.Where(g => g.IsLibrary).Select(g => g.Id).ToArray();
        var m = await db.Media.AsNoTracking().Include(x => x.Album).Include(x => x.Storage).FirstOrDefaultAsync(x => x.Id == mediaId && visible.Contains(x.StorageId), ct);
        if (m is null)
        {
            return null;
        }

        var favorite = await db.Favorites.AnyAsync(f => f.UserId == userId && f.MediaId == mediaId, ct);
        var lists = await db.CollectionItems.Where(i => i.MediaId == mediaId && (i.Collection!.OwnerId == userId || i.Collection.IsShared))
            .OrderBy(i => i.Collection!.Name).Select(i => new { i.CollectionId, i.Collection!.Name }).ToListAsync(ct);
        var canEdit = grants.Any(g => g.Id == m.StorageId && g.Role >= AccessRole.Editor);
        var format = MediaFormats.Of(m.FileName);
        return new MediaDetail(m.Id, m.FileName, m.Path, m.Type, m.Traits, m.MimeType, m.Size, m.Width, m.Height, m.TakenDate, m.DateSource, m.SortDate, m.CameraMake, m.CameraModel,
            m.LensModel, m.FNumber, m.ExposureTime, m.Iso, m.FocalLength, m.Latitude, m.Longitude, m.Altitude, m.City, m.Region, m.Country, m.CountryCode, m.DurationMs, m.VideoCodec,
            m.LiveVideoId, m.DevelopHash ?? m.ContentHash, m.ThumbState == ThumbState.Ready, m.AlbumId, m.Album?.Name ?? string.Empty, m.StorageId, m.Storage?.Name ?? string.Empty,
            canEdit, favorite, lists.Select(l => (l.CollectionId, l.Name)).ToList(), format?.BrowserCanShow ?? false, await Faces.PeopleService.OnPhotoAsync(db, mediaId, ct),
            PhotoMarks.Of(m), m.DevelopHash is not null, m.Type == MediaType.Video ? new VideoPlay(m.AudioCodec, m.FrameRate, m.PlayMode, m.PlayState, m.PlayCodecs, m.PlayError, m.VideoEdit, DevelopSettings.FromJson(m.Develop).Rotation, DevelopSettings.FromJson(m.Develop).FlipHorizontal, m.StripState, VideoCache.KeyOf(m)) : null);
    }

    /// <summary>
    /// Narrows photos by their marks and what was read from them (a smart list, the filter of a grid): every word in the name, the folder, the keywords, the title,
    /// the caption, the creator or the camera; at least so many stars; a flag; a colour; a keyword (or one below it: <c>Familie</c> finds <c>Familie|Julius</c>); a
    /// camera; a time span of the day it was taken. ThixPhoto filters the same way.
    /// </summary>
    public static IQueryable<Media> Filter(IQueryable<Media> query, MarkFilter filter)
    {
        static string Like(string text) => text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
        foreach (var word in filter.Search.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(8))
        {
            var like = "%" + Like(word) + "%";
            query = query.Where(m => EF.Functions.ILike(m.Path, like) || EF.Functions.ILike(m.Title ?? string.Empty, like) || EF.Functions.ILike(m.Caption ?? string.Empty, like)
                || EF.Functions.ILike(m.Creator ?? string.Empty, like) || EF.Functions.ILike((m.CameraMake ?? string.Empty) + " " + (m.CameraModel ?? string.Empty), like)
                || EF.Functions.ILike(m.LensModel ?? string.Empty, like) || m.Keywords.Any(k => EF.Functions.ILike(k, like)));
        }

        if (filter.MinRating > 0)
        {
            var min = (short)Math.Clamp(filter.MinRating, 1, 5);
            query = query.Where(m => m.Rating >= min);
        }

        if (filter.Flag is { } flag)
        {
            query = query.Where(m => m.Flag == flag);
        }

        if (filter.Label is { } label)
        {
            query = query.Where(m => m.Label == label);
        }

        if (filter.Keyword.Length > 0)
        {
            var prefix = Like(filter.Keyword) + "%";
            query = query.Where(m => m.Keywords.Any(k => EF.Functions.ILike(k, prefix)));
        }

        if (filter.Camera.Length > 0)
        {
            var camera = "%" + Like(filter.Camera.Split(' ', StringSplitOptions.RemoveEmptyEntries).Last()) + "%";
            query = query.Where(m => EF.Functions.ILike((m.CameraMake ?? string.Empty) + " " + (m.CameraModel ?? string.Empty), camera));
        }

        if (filter.TakenFrom is { } from)
        {
            var start = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
            query = query.Where(m => m.SortDate >= start);
        }

        if (filter.TakenTo is { } to)
        {
            var end = to.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
            query = query.Where(m => m.SortDate < end);
        }

        return query;
    }

    /// <summary>
    /// Every photo of a scope as its grid shows it, newest first (an album from its first photo, a list in its order), only its library (storage) and its id: the
    /// photos of a person or of an automatic album for the API for apps. Null when the scope is not the person's (<see cref="QueryAsync"/>).
    /// </summary>
    public static async Task<IReadOnlyList<(long StorageId, long Id)>?> IdsAsync(AppDbContext db, long userId, MediaScope scope, CancellationToken ct = default)
    {
        var query = await QueryAsync(db, userId, scope, ct);
        if (query is null)
        {
            return null;
        }

        if (scope.IsList)
        {
            var listId = scope.Id ?? 0;
            query = query.OrderBy(m => db.CollectionItems.Where(i => i.CollectionId == listId && i.MediaId == m.Id).Select(i => i.Position).FirstOrDefault()).ThenBy(m => m.Id);
        }
        else
        {
            query = scope.Ascending ? query.OrderBy(m => m.SortDate).ThenBy(m => m.Id) : query.OrderByDescending(m => m.SortDate).ThenByDescending(m => m.Id);
        }

        var rows = await query.Select(m => new { m.StorageId, m.Id }).ToListAsync(ct);
        return rows.Select(r => (r.StorageId, r.Id)).ToList();
    }

    /// <summary>The record of a photo the person may see (to read its file or its thumbnail); null otherwise.</summary>
    public static async Task<Media?> FindAsync(AppDbContext db, long userId, long mediaId, CancellationToken ct = default)
    {
        var visible = await StorageAccess.VisibleIdsAsync(db, userId, ct);
        return await db.Media.AsNoTracking().Include(m => m.Storage).FirstOrDefaultAsync(m => m.Id == mediaId && visible.Contains(m.StorageId), ct);
    }

    /// <summary>The keywords on the photos the person sees, the most used first (those that start with <paramref name="prefix"/>; at most 30).</summary>
    public static async Task<IReadOnlyList<string>> KeywordsAsync(AppDbContext db, long userId, string? prefix, CancellationToken ct = default)
    {
        var visible = await StorageAccess.VisibleIdsAsync(db, userId, ct);
        var start = (prefix ?? string.Empty).Trim();
        var like = start.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        return await Shown(db, visible).Where(m => m.Keywords.Length > 0).SelectMany(m => m.Keywords).Where(k => EF.Functions.ILike(k, like))
            .GroupBy(k => k).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Select(g => g.Key).Take(30).ToListAsync(ct);
    }

    /// <summary>The content hashes of several photos the person may see (the thumbnails of a whole page in one query).</summary>
    public static async Task<Dictionary<long, string>> HashesAsync(AppDbContext db, long userId, IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        var visible = await StorageAccess.VisibleIdsAsync(db, userId, ct);
        return await db.Media.AsNoTracking().Where(m => ids.Contains(m.Id) && visible.Contains(m.StorageId)).ToDictionaryAsync(m => m.Id, m => m.DevelopHash ?? m.ContentHash, ct);
    }

    /// <summary>Marks or unmarks photos as favourites of the person (only photos they may see). Answers how many changed.</summary>
    public static async Task<int> SetFavoriteAsync(AppDbContext db, long userId, IReadOnlyCollection<long> mediaIds, bool favorite, CancellationToken ct = default)
    {
        var visible = await StorageAccess.VisibleIdsAsync(db, userId, ct);
        var ids = await db.Media.Where(m => mediaIds.Contains(m.Id) && visible.Contains(m.StorageId)).Select(m => m.Id).ToListAsync(ct);
        if (!favorite)
        {
            return await db.Favorites.Where(f => f.UserId == userId && ids.Contains(f.MediaId)).ExecuteDeleteAsync(ct);
        }

        var already = await db.Favorites.Where(f => f.UserId == userId && ids.Contains(f.MediaId)).Select(f => f.MediaId).ToListAsync(ct);
        var added = ids.Except(already).ToList();
        db.Favorites.AddRange(added.Select(id => new MediaFavorite { UserId = userId, MediaId = id }));
        await db.SaveChangesAsync(ct);
        return added.Count;
    }

    /// <summary>The most places and cameras of <see cref="ExploreAsync(AppDbContext, long, bool, CancellationToken)"/> with <c>all</c>: what a person's photos have, with room.</summary>
    public const int ExploreAllLimit = 2000;

    /// <summary>The automatic albums: places (towns and countries), types, cameras and years, each with its number of photos and a cover.</summary>
    public static Task<ExploreModel> ExploreAsync(AppDbContext db, long userId, CancellationToken ct = default) => ExploreAsync(db, userId, all: false, ct);

    /// <summary>
    /// The automatic albums: the 48 towns and countries and the 24 cameras with the most photos as the page Explore shows them, or with <paramref name="all"/>
    /// every one of them (up to <see cref="ExploreAllLimit"/>: the page of all places or cameras of an app); types and years are always all.
    /// </summary>
    public static async Task<ExploreModel> ExploreAsync(AppDbContext db, long userId, bool all, CancellationToken ct = default)
    {
        var visible = await StorageAccess.VisibleIdsAsync(db, userId, ct);
        var query = Kept(Shown(db, visible)); // a rejected photo is no memory: no card, no count, no cover
        var placeLimit = all ? ExploreAllLimit : 48;
        var cameraLimit = all ? ExploreAllLimit : 24;

        // a place by its key (a country another dump of GeoNames spells otherwise makes no second card of the same scope), named in the UI language
        var cities = await query.Where(m => m.City != null && m.CountryCode != null)
            .GroupBy(m => new { m.CountryCode, m.City })
            .Select(g => new { g.Key.CountryCode, g.Key.City, Country = g.Max(m => m.Country), Count = g.Count(), Cover = g.Max(m => m.Id) })
            .OrderByDescending(g => g.Count).ThenBy(g => g.City).Take(placeLimit).ToListAsync(ct);
        var countries = await query.Where(m => m.CountryCode != null)
            .GroupBy(m => m.CountryCode)
            .Select(g => new { CountryCode = g.Key, Country = g.Max(m => m.Country), Count = g.Count(), Cover = g.Max(m => m.Id) })
            .OrderByDescending(g => g.Count).ThenBy(g => g.CountryCode).Take(placeLimit).ToListAsync(ct);
        var cameras = await query.Where(m => m.CameraModel != null)
            .GroupBy(m => new { m.CameraModel, m.CameraMake })
            .Select(g => new { g.Key.CameraModel, g.Key.CameraMake, Count = g.Count(), Cover = g.Max(m => m.Id) })
            .OrderByDescending(g => g.Count).ThenBy(g => g.CameraModel).Take(cameraLimit).ToListAsync(ct);
        var years = await query.GroupBy(m => m.SortDate.Year)
            .Select(g => new { Year = g.Key, Count = g.Count(), Cover = g.Max(m => m.Id) })
            .OrderByDescending(g => g.Year).ToListAsync(ct);

        var types = new List<(string Kind, string Icon, int Count, long? Cover)>();
        foreach (var kind in MediaScope.TypeKinds)
        {
            var typed = await QueryAsync(db, userId, new MediaScope(kind), ct);
            var row = await typed!.GroupBy(_ => 1).Select(g => new { Count = g.Count(), Cover = g.Max(m => m.Id) }).FirstOrDefaultAsync(ct);
            if (row is { Count: > 0 })
            {
                types.Add((kind, TypeIcon(kind), row.Count, row.Cover));
            }
        }

        var covers = cities.Select(c => c.Cover).Concat(countries.Select(c => c.Cover)).Concat(cameras.Select(c => c.Cover)).Concat(years.Select(y => y.Cover))
            .Concat(types.Select(t => t.Cover ?? 0)).Distinct().ToList();
        var hashes = await db.Media.Where(m => covers.Contains(m.Id) && m.ThumbState == ThumbState.Ready).ToDictionaryAsync(m => m.Id, m => m.DevelopHash ?? m.ContentHash, ct);
        ExploreCard Card(string scope, string title, string? subtitle, int count, long? cover, string icon)
            => new(scope, title, subtitle, count, cover, cover is { } c && hashes.TryGetValue(c, out var h) ? h : null, icon);

        return new ExploreModel(
            cities.Select(c => Card($"place:{c.CountryCode}/{c.City}", GeoPlaces.CityName(c.CountryCode, c.City!), GeoPlaces.CountryName(c.CountryCode, c.Country), c.Count,
                c.Cover, "map-pin")).ToList(),
            countries.Select(c => Card($"place:{c.CountryCode}", GeoPlaces.CountryName(c.CountryCode, c.Country), null, c.Count, c.Cover, "globe")).ToList(),
            types.Select(t => Card(t.Kind, Localization.Text.T("Explore.Type." + t.Kind), null, t.Count, t.Cover, t.Icon)).ToList(),
            cameras.Select(c => Card($"camera:{c.CameraModel}", c.CameraModel!, c.CameraMake, c.Count, c.Cover, "camera")).ToList(),
            years.Select(y => Card($"year:{y.Year}", y.Year.ToString(CultureInfo.InvariantCulture), null, y.Count, y.Cover, "calendar")).ToList());
    }

    /// <summary>
    /// The towns the search of the header bar suggests for <paramref name="text"/>, the most photos first: those whose stored name holds it or whose German name
    /// does (<see cref="GeoPlaces.Matching"/>: "Mailand" finds Milan), named in the UI language, keyed as stored; nothing for less than two letters.
    /// </summary>
    public static async Task<IReadOnlyList<PlaceSuggestion>> SuggestPlacesAsync(AppDbContext db, long userId, string? text, int take, CancellationToken ct = default)
    {
        var word = (text ?? string.Empty).Trim();
        if (word.Length < GeoPlaces.MinMatchLength)
        {
            return [];
        }

        var visible = await StorageAccess.VisibleIdsAsync(db, userId, ct);
        var like = "%" + word.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        var towns = GeoPlaces.Matching(word).Cities.ToArray();
        var places = await Kept(Shown(db, visible))
            .Where(m => m.City != null && (EF.Functions.ILike(m.City, like) || towns.Contains(m.CountryCode + "/" + m.City)))
            .GroupBy(m => new { m.CountryCode, m.City }).Select(g => new { g.Key.CountryCode, g.Key.City, Country = g.Max(m => m.Country), Count = g.Count() })
            .OrderByDescending(g => g.Count).ThenBy(g => g.CountryCode).ThenBy(g => g.City).Take(take).ToListAsync(ct);
        return [.. places.Select(p => new PlaceSuggestion($"{p.CountryCode}/{p.City}", GeoPlaces.CityName(p.CountryCode, p.City!), GeoPlaces.CountryName(p.CountryCode, p.Country), p.Count))];
    }

    /// <summary>The title of a scope for the head of its page (an album and a list are named by their pages).</summary>
    public static string TitleOf(MediaScope scope) => scope.Kind switch
    {
        "favorites" => Localization.Text.T("Favorites.Title"),
        "rejected" => Localization.Text.T("Rejected.Title"),
        "place" => scope.Place.City is { } city ? GeoPlaces.CityName(scope.Place.Country, city) : GeoPlaces.CountryName(scope.Place.Country),
        "camera" => scope.Value ?? string.Empty,
        "year" => (scope.Id ?? 0).ToString(CultureInfo.InvariantCulture),
        "search" => Localization.Text.T("Search.ResultsFor", scope.Value ?? string.Empty),
        _ when MediaScope.TypeKinds.Contains(scope.Kind) => Localization.Text.T("Explore.Type." + scope.Kind),
        _ => Localization.Text.T("Photos.Title"),
    };

    public static string TypeIcon(string kind) => kind switch
    {
        "videos" => "video",
        "screenshots" => "screenshot",
        "selfies" => "selfie",
        "panoramas" => "panorama",
        "live" => "live",
        "animated" => "animated",
        "raw" => "aperture",
        "nodate" => "calendar",
        "noplace" => "map-pin",
        _ => "image",
    };

    /// <summary>How many photos and videos the person sees, and how many are still being read (the head of the timeline).</summary>
    public static async Task<(int Photos, int Videos, int Pending)> CountsAsync(AppDbContext db, long userId, CancellationToken ct = default)
    {
        var visible = await StorageAccess.VisibleIdsAsync(db, userId, ct);
        var shown = Kept(Shown(db, visible));
        var photos = await shown.CountAsync(m => m.Type == MediaType.Photo, ct);
        var videos = await shown.CountAsync(m => m.Type == MediaType.Video, ct);
        var pending = await db.Media.CountAsync(m => visible.Contains(m.StorageId) && m.ThumbState == ThumbState.Pending, ct);
        return (photos, videos, pending);
    }

    /// <summary>What the grids show of the storages <paramref name="visible"/>: no video half of a Live Photo, no file that was never read (one that waits for new thumbnails stays).</summary>
    internal static IQueryable<Media> Shown(AppDbContext db, long[] visible)
        => db.Media.AsNoTracking().Where(m => visible.Contains(m.StorageId) && (m.Traits & MediaTraits.LiveVideo) == 0 && (m.ThumbState != ThumbState.Pending || m.ContentHash != string.Empty));

    /// <summary>
    /// The search: every word must be found (a year, "video", "screenshot", "favourite" are understood); a word is looked for in the name of the file, of the album, the
    /// place – as stored and by its German name (<see cref="GeoPlaces.Matching"/>) –, the camera and the people on the photo.
    /// </summary>
    internal static IQueryable<Media> Search(AppDbContext db, IQueryable<Media> query, string text)
    {
        foreach (var raw in text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(8))
        {
            var word = raw.ToLowerInvariant();
            if (word.Length == 4 && int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var year) && year is >= 1800 and <= 2200)
            {
                query = query.Where(m => m.SortDate.Year == year);
                continue;
            }

            if (word is "video" or "videos")
            {
                query = query.Where(m => m.Type == MediaType.Video);
                continue;
            }

            if (word is "screenshot" or "screenshots" or "bildschirmfoto" or "bildschirmfotos")
            {
                query = query.Where(m => (m.Traits & MediaTraits.Screenshot) != 0);
                continue;
            }

            if (word is "selfie" or "selfies")
            {
                query = query.Where(m => (m.Traits & MediaTraits.Selfie) != 0);
                continue;
            }

            var like = "%" + word.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

            // a place by its German name too ("münchen" finds the photos of Munich): the stored keys of the places whose German name holds the word
            var german = GeoPlaces.Matching(word);
            var (towns, regions, countries) = (german.Cities.ToArray(), german.Regions.ToArray(), german.Countries.ToArray());
            query = query.Where(m => EF.Functions.ILike(m.FileName, like) || EF.Functions.ILike(m.Album!.Name, like) || EF.Functions.ILike(m.City ?? string.Empty, like)
                || EF.Functions.ILike(m.Country ?? string.Empty, like) || EF.Functions.ILike(m.Region ?? string.Empty, like) || EF.Functions.ILike(m.CameraModel ?? string.Empty, like)
                || towns.Contains(m.CountryCode + "/" + m.City) || regions.Contains(m.CountryCode + "/" + m.Region) || countries.Contains(m.CountryCode!)
                || EF.Functions.ILike(m.Title ?? string.Empty, like) || EF.Functions.ILike(m.Caption ?? string.Empty, like) || m.Keywords.Any(k => EF.Functions.ILike(k, like))
                || db.Faces.Any(f => f.MediaId == m.Id && !f.IsIgnored && f.Person!.Name != null && EF.Functions.ILike(f.Person.Name, like)));
        }

        return query;
    }

    private static bool TryMonth(string bucket, out DateTime from)
    {
        from = default;
        if (bucket.Length != 7 || bucket[4] != '-'
            || !int.TryParse(bucket[..4], NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            || !int.TryParse(bucket[5..], NumberStyles.None, CultureInfo.InvariantCulture, out var month) || month is < 1 or > 12 || year is < 1 or > 9998)
        {
            return false;
        }

        from = new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Unspecified);
        return true;
    }
}
