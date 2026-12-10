using MatPhoto.Data;
using MatPhoto.Localization;
using MatPhoto.Services.Accounts;
using MatPhoto.Services.Library;
using MatPhoto.Services.Storages;
using Microsoft.EntityFrameworkCore;

namespace MatPhoto.Services.Images;

/// <summary>The image model of a library as a page shows it: switched on, there at all, and how many of its photos it has looked at.</summary>
public sealed record ImageModelState(bool Enabled, bool Available, int Done, int Total, bool CanChange);

/// <summary>
/// The business layer of the image model (docs/INBOX-RULES.md, step 4): switching it on for a library, how far it is, and the examples a rule
/// "ähnlich wie abgelehnte Fotos" compares with. The pictures are looked at by <see cref="ImageEmbeddingWorker"/>.
/// </summary>
public static class ImageEmbeddings
{
    /// <summary>The most examples and counter-examples a decision reads (the newest).</summary>
    public const int MaxExamples = 2000;

    /// <summary>The photos the model looks at: photos (no videos – their poster is no photo of the person), not the video of a Live Photo.</summary>
    public static IQueryable<Media> Eligible(AppDbContext db, long storageId) =>
        db.Media.Where(m => m.StorageId == storageId && m.Type == MediaType.Photo && (m.Traits & MediaTraits.LiveVideo) == 0 && m.ContentHash != string.Empty);

    public static async Task<ImageModelState?> StateAsync(AppDbContext db, ImageModel model, long userId, long storageId, CancellationToken ct = default)
    {
        if (await InboxRuleService.GetAsync(db, userId, storageId, ct) is not { } set)
        {
            return null;
        }

        var enabled = await db.Storages.Where(s => s.Id == storageId).Select(s => s.ImageModel).FirstAsync(ct);
        var total = enabled ? await Eligible(db, storageId).CountAsync(ct) : 0;
        var done = enabled ? await Eligible(db, storageId).CountAsync(m => m.EmbeddingState != EmbeddingState.Pending, ct) : 0;
        return new ImageModelState(enabled, model.IsAvailable, done, total, set.CanChange);
    }

    /// <summary>Switches the image model of a library on or off (an Editor of it or an administrator). Off keeps what it saw (on again, it goes on).</summary>
    public static async Task<LibraryChange<bool>> SetAsync(AppDbContext db, long userId, long storageId, bool on, CancellationToken ct = default)
    {
        if (await InboxRuleService.GetAsync(db, userId, storageId, ct) is not { } set)
        {
            return LibraryChange<bool>.Fail(ChangeStatus.NotFound);
        }

        if (!set.CanChange)
        {
            return LibraryChange<bool>.Fail(ChangeStatus.Forbidden, Text.T("Inbox.Error.Forbidden"));
        }

        var storage = await db.Storages.FirstAsync(s => s.Id == storageId, ct);
        if (storage.ImageModel != on)
        {
            storage.ImageModel = on;
            ActivityLog.Add(db, userId, "setting", Text.T("Inbox.Model"), $"{storage.Name}: {(on ? "on" : "off")}", storageId: storage.Id);
            await db.SaveChangesAsync(ct);
        }

        return LibraryChange<bool>.Success(on);
    }

    /// <summary>
    /// What the rules of step 4 compare a file of an import into the library with: the examples – its photos rejected and the files of its imports discarded
    /// (each with an embedding, the newest <see cref="MaxExamples"/>) – and the counter-examples – the files of its imports taken back out of "Aufräumen?".
    /// The words through the model.
    /// </summary>
    public static async Task<InboxContext> ContextAsync(AppDbContext db, ImageModel model, long storageId, CancellationToken ct = default)
    {
        // only embeddings of the model of now (an older model's numbers mean nothing to it)
        var rejected = await db.Media.AsNoTracking().Where(m => m.StorageId == storageId && m.Flag == PhotoFlag.Reject && m.ImageEmbedding != null && m.EmbeddingModel == ImageModel.Name)
            .OrderByDescending(m => m.RejectedAt ?? m.UpdateDate).Take(MaxExamples).Select(m => m.ImageEmbedding!).ToListAsync(ct);
        var discarded = await db.ImportItems.AsNoTracking()
            .Where(i => i.ImportSession!.TargetStorageId == storageId && i.State == ImportItemState.Discarded && i.ImageEmbedding != null && i.ImageEmbedding.Length == ImageModel.Size)
            .OrderByDescending(i => i.Id).Take(MaxExamples).Select(i => i.ImageEmbedding!).ToListAsync(ct);
        var kept = await db.ImportItems.AsNoTracking()
            .Where(i => i.ImportSession!.TargetStorageId == storageId && i.RuleDismissed && i.ImageEmbedding != null && i.ImageEmbedding.Length == ImageModel.Size && i.State != ImportItemState.Discarded)
            .OrderByDescending(i => i.Id).Take(MaxExamples).Select(i => i.ImageEmbedding!).ToListAsync(ct);
        return new InboxContext([.. rejected, .. discarded], kept, model.IsAvailable ? model.EmbedText : null);
    }
}

/// <summary>
/// Looks at the photos of every library whose image model is on (<see cref="Storage.ImageModel"/>): the preview of the cache through the model, newest first,
/// a few at a time on two cores below the rest; a photo whose preview is not there yet waits for the next round. Woken when a library switches it on.
/// </summary>
public sealed class ImageEmbeddingWorker(IServiceScopeFactory scopes, ImageModel model, ThumbnailCache cache, ILogger<ImageEmbeddingWorker> log) : BackgroundService
{
    private const int Batch = 24;

    private readonly SemaphoreSlim _wake = new(0);
    private bool _olderReset;

    public void Wake()
    {
        if (_wake.CurrentCount == 0)
        {
            _wake.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            if (!model.IsAvailable)
            {
                log.LogInformation("The image model is not available: its files are not in {Folder}.", model.Folder);
                return;
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                var looked = 0;
                try
                {
                    looked = await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning(ex, "The image model failed for a moment; it tries again.");
                }

                if (looked == 0)
                {
                    await _wake.WaitAsync(TimeSpan.FromMinutes(2), stoppingToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // the app stops
        }
    }

    /// <summary>One round: up to <see cref="Batch"/> photos of the libraries with the model on. Answers how many it looked at (the tests call it).</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (!_olderReset)
        {
            // once per start: what another model saw is looked at again (a swap of the model; its numbers are no use to this one)
            await db.Media.Where(m => m.EmbeddingState != EmbeddingState.Pending && m.EmbeddingModel != ImageModel.Name)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.ImageEmbedding, (float[]?)null).SetProperty(m => m.EmbeddingState, EmbeddingState.Pending)
                    .SetProperty(m => m.EmbeddingModel, (string?)null), ct);
            _olderReset = true;
        }

        var libraries = await db.Storages.Where(s => s.ImageModel && s.IsLibrary && s.IsActive).Select(s => s.Id).ToListAsync(ct);
        var looked = 0;
        foreach (var library in libraries)
        {
            var photos = await ImageEmbeddings.Eligible(db, library).Where(m => m.EmbeddingState == EmbeddingState.Pending && m.ThumbState == ThumbState.Ready)
                .OrderByDescending(m => m.SortDate).Take(Batch).Select(m => new { m.Id, m.ContentHash }).ToListAsync(ct);
            foreach (var photo in photos)
            {
                ct.ThrowIfCancellationRequested();
                float[]? embedding = null;
                var state = EmbeddingState.Failed;
                try
                {
                    if (await cache.ReadAsync(photo.ContentHash, ThumbKind.Preview, ct) is { } preview)
                    {
                        embedding = await Task.Run(() => model.Embed(preview), ct);
                        state = EmbeddingState.Done;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogInformation("The image model could not look at photo {Id}: {Message}", photo.Id, ex.Message);
                }

                await db.Media.Where(m => m.Id == photo.Id)
                    .ExecuteUpdateAsync(u => u.SetProperty(m => m.ImageEmbedding, embedding).SetProperty(m => m.EmbeddingState, state)
                        .SetProperty(m => m.EmbeddingModel, state == EmbeddingState.Done ? ImageModel.Name : null), ct);
                looked++;
            }
        }

        return looked;
    }
}
