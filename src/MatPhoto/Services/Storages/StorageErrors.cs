using MatPhoto.Localization;

namespace MatPhoto.Services.Storages;

/// <summary>
/// Errors of the locations as words for people (<c>Storages.Error.{Code}</c>). What a remote server said is added in brackets (it helps the administrator);
/// a local error never shows a path of the container. An error the providers did not expect is logged with its stack and shown as "the server answered with an error".
/// </summary>
public static class StorageErrors
{
    /// <summary>Set at the start of the app (the static business layer has no logger of its own).</summary>
    public static ILogger? Log { get; set; }

    /// <summary>Writes to <see cref="Log"/> where a failing log must not stop what it tells of (the folder of a move going back): a log that fails is left out.</summary>
    public static void Write(Action<ILogger> write)
    {
        if (Log is not { } log)
        {
            return;
        }

        try
        {
            write(log);
        }
        catch (Exception)
        {
            // a logger whose host stopped (the tests start and stop several): the message is lost, not the work around it
        }
    }

    public static (StorageError Code, string? Detail) Classify(Exception ex)
    {
        switch (ex)
        {
            case StorageException le:
                return (le.Code, le.Detail);
            case OperationCanceledException or TimeoutException:
                return (StorageError.Timeout, null);
            case UnauthorizedAccessException:
                return (StorageError.AccessDenied, null);
            case IOException io:
                return (IsFull(io) ? StorageError.Full : StorageError.Remote, null);
            default:
                Write(log => log.LogWarning(ex, "A storage location failed in an unexpected way."));
                return (StorageError.Remote, ex.Message);
        }
    }

    /// <summary>Whether a file could not be written because the disk or the quota is full: ENOSPC and EDQUOT (28, 122; macOS 69), the codes of Windows.</summary>
    public static bool IsFull(IOException ex)
        => OperatingSystem.IsWindows() ? (ex.HResult & 0xFFFF) is 112 or 39 or 1295 : ex.HResult is 28 or 122 || (OperatingSystem.IsMacOS() && ex.HResult == 69);

    /// <summary>
    /// The error of a write that failed: <see cref="StorageError.Full"/> when the server only said that it failed and has no room for so many bytes, else the
    /// error as it is.
    /// </summary>
    public static async Task<Exception> OfWriteAsync(IStorageProvider provider, Exception ex, long length)
    {
        if (ex is OperationCanceledException || Classify(ex).Code is not (StorageError.Remote or StorageError.TooLarge))
        {
            return ex;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            return await provider.SpaceAsync(timeout.Token) is { } space && space.Free < length ? new StorageException(StorageError.Full, null, ex) : ex;
        }
        catch (Exception)
        {
            return ex; // a storage that does not say how much is free: what it said about the write stands
        }
    }

    public static string Message(Exception ex)
    {
        var (code, detail) = Classify(ex);
        return Message(code, detail);
    }

    public static string Message(StorageError code, string? detail)
    {
        if (code == StorageError.Worded && !string.IsNullOrWhiteSpace(detail))
        {
            return detail;
        }

        var text = Text.T("Storages.Error." + code);
        return string.IsNullOrWhiteSpace(detail) || code is not (StorageError.Remote or StorageError.Unreachable or StorageError.AccessDenied or StorageError.TooLarge or StorageError.FolderMissing)
            ? text
            : Text.T("Storages.Error.WithDetail", text, Short(detail));
    }

    private static string Short(string detail)
    {
        var line = detail.ReplaceLineEndings(" ").Trim();
        return line.Length > 200 ? line[..200] + "…" : line;
    }
}
