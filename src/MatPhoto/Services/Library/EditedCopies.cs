using System.Text;
using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Library;

/// <summary>What an editor gets of a photo: the JPEG made for it, or (null) the original as it is, with the type its bytes say.</summary>
public sealed record EditorPicture(Media Media, byte[]? Jpeg, string MimeType);

/// <summary>Which copy a save goes on with: the one of a session at MatPixel, or the one an app names (its id); neither, or one that is not there any more: a new copy.</summary>
public readonly record struct EditedCopyOf(Guid? Session = null, long? Copy = null);

/// <summary>
/// A photo out to an editor and its finished copy back in – the same for MatPixel in the browser (<see cref="ImageEditService"/>, <see cref="EditEndpoints"/>) and for
/// the apps (<c>…/developed</c>, <c>…/edited</c>). The original never changes. The copy lies in the album the original lies in now, named <c>IMG_2041 (bearbeitet).jpg</c>,
/// with the date, the camera and the place of the original in its EXIF (<see cref="PictureExif"/>) and its title, caption, keywords, creator and copyright in a sidecar
/// of its own; the development, the stars, the flag and the colour stay with the original. Which copy belongs to which photo is kept in <see cref="EditedCopy"/>:
/// the next save replaces the file of that copy where it lies then (its record, id, album and marks stay) – never a file somebody else made or changed.
/// </summary>
public static class EditedCopies
{
    /// <summary>The quality of a photo developed for an editor: it is encoded once more at the end.</summary>
    private const int Quality = 95;

    /// <summary>The longest name (bytes in UTF-8) an original gives its copy: with the words of the copy, a number and the ending of the sidecar it stays below 255.</summary>
    private const int StemBytes = 200;

    /// <summary>One photo in full size at a time: the original, its pixels and the JPEG are several hundred megabytes in memory (beside the gate of the thumbnails).</summary>
    private static readonly SemaphoreSlim One = new(1, 1);

    /// <summary>
    /// A photo a person may make a copy of: NotFound when it is gone (or a video), Forbidden when the person has no account any more or may not change the library
    /// (any more). The caller of an app has checked that the person sees the library.
    /// </summary>
    public static async Task<LibraryChange<Media>> OpenAsync(AppDbContext db, long userId, long mediaId, CancellationToken ct = default)
    {
        var media = await db.Media.AsNoTracking().Include(m => m.Storage).Include(m => m.Album).FirstOrDefaultAsync(m => m.Id == mediaId, ct);
        if (media is not { Type: MediaType.Photo, Storage: not null })
        {
            return LibraryChange<Media>.Fail(ChangeStatus.NotFound);
        }

        return await db.Users.AnyAsync(u => u.Id == userId && u.IsActive, ct)
            && await StorageAccess.FindAsync(db, userId, media.StorageId, AccessRole.Editor, ct) is { Storage.IsLibrary: true }
            ? LibraryChange<Media>.Success(media)
            : LibraryChange<Media>.Fail(ChangeStatus.Forbidden, Text.T("Marks.Error.ReadOnly"));
    }

    /// <summary>
    /// The photo in full size, upright, as it is shown: a JPEG, PNG or WebP without a development is the original itself, everything else a JPEG made for this request
    /// (kept nowhere). Invalid when the photo cannot be drawn.
    /// </summary>
    public static async Task<LibraryChange<EditorPicture>> PictureAsync(DevelopRenderer renderer, StorageConnections connections, Media media, CancellationToken ct = default)
    {
        try
        {
            if (media.DevelopHash is null && MediaFormats.Of(media.FileName) is { IsRaw: false })
            {
                await using var original = await connections.Create(media.Storage!).OpenReadAsync(media.Path, 0, ct);
                if (await ExtensionOfAsync(original, ct) is { } extension)
                {
                    return LibraryChange<EditorPicture>.Success(new EditorPicture(media, null, MediaFormats.Of("x" + extension)!.MimeType));
                }
            }

            await One.WaitAsync(ct);
            try
            {
                return await renderer.FullAsync(media, ct, Quality, whole: true) is { } jpeg
                    ? LibraryChange<EditorPicture>.Success(new EditorPicture(media, jpeg, "image/jpeg"))
                    : LibraryChange<EditorPicture>.Fail(ChangeStatus.Invalid, Text.T("Edit.Error.Unreadable"));
            }
            finally
            {
                One.Release();
            }
        }
        catch (StorageException ex) when (ex.Code == StorageError.NotFound)
        {
            // taken away on the drive itself, and no scan has seen it yet
            return LibraryChange<EditorPicture>.Fail(ChangeStatus.NotFound, StorageErrors.Message(ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return LibraryChange<EditorPicture>.Failed(ex);
        }
    }

    /// <summary>The name of the album a copy lies in, as the viewer shows it.</summary>
    public static async Task<string> PlaceOfAsync(AppDbContext db, Media copy, CancellationToken ct = default)
        => await db.Albums.Where(a => a.Id == copy.AlbumId).Select(a => a.Name).FirstOrDefaultAsync(ct) ?? string.Empty;

    /// <summary>The name of the copy of a photo without an ending, in the language of now: <c>IMG_2041 (bearbeitet)</c>.</summary>
    public static string TitleOf(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        while (Encoding.UTF8.GetByteCount(stem) > StemBytes)
        {
            stem = stem[..^(char.IsLowSurrogate(stem[^1]) ? 2 : 1)];
        }

        return Text.T("Edit.CopyName", stem);
    }

    /// <summary>
    /// Takes the finished copy of a photo (<paramref name="picture"/>: a JPEG or PNG in the data volume, as its bytes say) into the library: a new photo beside the
    /// original, or the new file of the copy made before (<paramref name="known"/>). Checks the right of the person again.
    /// </summary>
    public static async Task<LibraryChange<Media>> SaveAsync(AppDbContext db, StorageConnections connections, MediaIndexer indexer, long userId, long mediaId, string picture,
        EditedCopyOf known, CancellationToken ct = default)
    {
        var opened = await OpenAsync(db, userId, mediaId, ct);
        if (!opened.Ok)
        {
            return opened;
        }

        var original = opened.Value!;
        var storageId = original.StorageId;
        var written = picture + ".copy";
        try
        {
            string? extension;
            await using (var content = File.OpenRead(picture))
            {
                extension = await ExtensionOfAsync(content, ct);
            }

            if (extension is not (".jpg" or ".png"))
            {
                return NoPicture();
            }

            written += extension;
            await PictureExif.CopyAsync(picture, written, extension, PictureExif.Of(original), ct);
            var name = TitleOf(original.FileName) + extension;
            var facts = await indexer.IndexLocalAsync(written, name, null, ct);
            if (facts.ThumbError is not null)
            {
                return NoPicture(); // broken or cut off: it never takes the place of a copy that is whole
            }

            var provider = connections.Create(original.Storage!);
            Media copy;
            var made = false;
            using (var change = await LibraryChanges.BeginAsync(db, storageId, ct))
            {
                // where the original is now: it may have moved since the photo went out, or while this waited
                if (await db.Media.AsNoTracking().Where(m => m.Id == mediaId && m.StorageId == storageId).Select(m => new { m.Path, m.AlbumId }).FirstOrDefaultAsync(ct) is not { } now)
                {
                    return LibraryChange<Media>.Fail(ChangeStatus.NotFound);
                }

                // looked up while the storage is held: two first saves of a session at once make one copy
                var kept = known.Session is { } session ? await db.EditedCopies.FirstOrDefaultAsync(c => c.Session == session && c.OriginalMediaId == mediaId, ct)
                    : known.Copy is { } id ? await db.EditedCopies.FirstOrDefaultAsync(c => c.CopyMediaId == id && c.OriginalMediaId == mediaId, ct)
                    : null;
                if (await ReplaceableAsync(db, provider, storageId, kept, ct) is { } before)
                {
                    copy = before;
                    await ReplaceAsync(db, provider, change, copy, written, extension, ct);
                }
                else
                {
                    var folder = AlbumNames.ParentOf(now.Path);
                    var target = await TrashService.FreePathAsync(db, provider, storageId, folder.Length == 0 ? name : $"{folder}/{name}", ct);
                    change.Touch(target);
                    await using (var content = File.OpenRead(written))
                    {
                        await ImportFolders.WriteWholeAsync(provider, target, content, content.Length, null, ct);
                    }

                    copy = new Media { StorageId = storageId, AlbumId = now.AlbumId, Path = target, FileName = AlbumNames.FolderName(target), CreateUserId = userId };
                    made = true;
                }

                // written: from here it is finished, whoever stops waiting (a file without its record would be read again by the next scan, as a stranger)
                var entry = await provider.GetAsync(copy.Path, CancellationToken.None) ?? throw new StorageException(StorageError.NotFound);
                facts.ApplyTo(copy);
                copy.FileModified = DateTime.SpecifyKind(entry.Modified, DateTimeKind.Utc);
                copy.UpdateUserId = userId;
                if (made)
                {
                    await WriteMarksAsync(provider, copy, original);
                    db.Media.Add(copy);
                }

                ActivityLog.Add(db, userId, "edited", copy.FileName, storageId: storageId, albumId: copy.AlbumId);
                kept ??= db.EditedCopies.Add(new EditedCopy { OriginalMediaId = mediaId, Session = known.Session, CreateUserId = userId }).Entity;
                kept.CopyMedia = copy;
                kept.ContentHash = copy.ContentHash;
                await db.SaveChangesAsync(CancellationToken.None);
            }

            // the numbers of the albums once the storage is free again
            await LibraryScanner.RecountAlbumsAsync(db, storageId, CancellationToken.None);
            return LibraryChange<Media>.Success(copy);
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or OverflowException)
        {
            return NoPicture();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return LibraryChange<Media>.Failed(ex, "file");
        }
        finally
        {
            File.Delete(written);
        }
    }

    private static LibraryChange<Media> NoPicture() => LibraryChange<Media>.Fail(ChangeStatus.Invalid, Text.T("Edit.Error.Picture"), "file");

    /// <summary>
    /// The copy made before when its file may be replaced: it is in the library (not in the trash) and its file is the one MatPhoto wrote. Gone, or changed by
    /// somebody since – also when no scan has seen that yet –: null, the save makes a new copy.
    /// </summary>
    private static async Task<Media?> ReplaceableAsync(AppDbContext db, IStorageProvider provider, long storageId, EditedCopy? kept, CancellationToken ct)
    {
        if (kept is null || await db.Media.FirstOrDefaultAsync(m => m.Id == kept.CopyMediaId && m.StorageId == storageId, ct) is not { } copy || copy.ContentHash != kept.ContentHash)
        {
            return null;
        }

        return await provider.GetAsync(copy.Path, ct) is { IsFolder: false } entry && entry.Size == copy.Size ? copy : null;
    }

    /// <summary>Puts the new file in the place of the one of the copy; a PNG after a JPEG (or the other way round) gets its own ending, and the sidecar goes with it.</summary>
    private static async Task ReplaceAsync(AppDbContext db, IStorageProvider provider, LibraryChanges.Change change, Media copy, string written, string extension, CancellationToken ct)
    {
        change.Touch(copy.Path);
        if (MediaFormats.Of(copy.FileName)?.MimeType == MediaFormats.Of("x" + extension)!.MimeType)
        {
            await ImportFolders.ReplaceWholeAsync(provider, copy.Path, () => File.OpenRead(written), ct);
            return;
        }

        var before = copy.Path;
        var target = await TrashService.FreePathAsync(db, provider, copy.StorageId, before[..^Path.GetExtension(before).Length] + extension, ct);
        change.Touch(target);
        await using (var content = File.OpenRead(written))
        {
            await ImportFolders.WriteWholeAsync(provider, target, content, content.Length, null, ct);
        }

        await MarkService.MoveSidecarAsync(provider, before, target, CancellationToken.None);
        await provider.DeleteAsync(before, CancellationToken.None);
        (copy.Path, copy.FileName) = (target, AlbumNames.FolderName(target));
    }

    /// <summary>What a person wrote on the original – title, caption, keywords, creator, copyright – into the sidecar and the record of its new copy.</summary>
    private static async Task WriteMarksAsync(IStorageProvider provider, Media copy, Media original)
    {
        var of = PhotoMarks.Of(original);
        var marks = new PhotoMarks { Title = of.Title, Caption = of.Caption, Keywords = of.Keywords, Creator = of.Creator, Copyright = of.Copyright };
        if (marks.IsEmpty)
        {
            return;
        }

        var path = XmpSidecar.SidecarOf(copy.Path);
        var text = XmpSidecar.Write(null, marks, DevelopSettings.Default, (copy.Width, copy.Height));
        try
        {
            await MarkService.WriteTextAsync(provider, path, text, CancellationToken.None);
            MarkService.ApplySidecar(copy, await provider.GetAsync(path, CancellationToken.None), XmpSidecar.Read(text));
        }
        catch (StorageException ex)
        {
            StorageErrors.Log?.LogInformation("The sidecar of {Path} could not be written: {Message}", copy.Path, ex.Message);
        }
    }

    private static async Task<string?> ExtensionOfAsync(Stream content, CancellationToken ct)
    {
        var start = new byte[PictureExif.SniffBytes];
        var read = await content.ReadAtLeastAsync(start, start.Length, throwOnEndOfStream: false, ct);
        return PictureExif.ExtensionOf(start.AsSpan(0, read));
    }
}
