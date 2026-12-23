using MatPhoto.Services.Library;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatPhoto.Tests;

/// <summary>
/// The workers of the background when the database is away for a moment (it starts again, its disk hangs) or a request ran into its time limit: they try again.
/// An error that leaves such a worker ends the whole server, with every upload of a phone on its way.
/// </summary>
public sealed class WorkerTests
{
    /// <summary>Counts how often a worker asked for the database, and never gives it one.</summary>
    private sealed class NoDatabase(Func<Exception> error) : IServiceScopeFactory
    {
        private readonly SemaphoreSlim _asked = new(0);

        public IServiceScope CreateScope()
        {
            _asked.Release();
            throw error();
        }

        /// <summary>Whether it was asked that often before the worker ended.</summary>
        public async Task<bool> AskedAsync(int times, BackgroundService worker)
        {
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            for (var i = 0; i < times; i++)
            {
                var asked = _asked.WaitAsync(patience.Token);
                if (await Task.WhenAny(asked, worker.ExecuteTask!) != asked || asked.IsCanceled)
                {
                    return false;
                }
            }

            return true;
        }
    }

    public static TheoryData<string, Func<Exception>> Errors => new()
    {
        { "the connection is lost", () => new InvalidOperationException("terminating connection due to administrator command") },
        { "a request ran into its time limit", () => new TaskCanceledException("The request was canceled due to the configured timeout.") }
    };

    [Theory]
    [MemberData(nameof(Errors), DisableDiscoveryEnumeration = true)]
    public async Task The_imports_go_on_when_the_database_was_away(string what, Func<Exception> error)
    {
        var database = new NoDatabase(error);
        using var worker = new ImportWorker(database, null!, null!, null!, null!, new ConfigurationBuilder().Build(), NullLogger<ImportWorker>.Instance);
        for (var i = 0; i < 4; i++)
        {
            worker.Wake(); // no pause between its looks
        }

        await worker.StartAsync(CancellationToken.None);

        // the automatic sorting, the abandoned uploads, the next import – and that one again and again
        Assert.True(await database.AskedAsync(6, worker), what);
        Assert.False(worker.ExecuteTask!.IsCompleted, what);
        await worker.StopAsync(CancellationToken.None);
        Assert.True(worker.ExecuteTask.IsCompletedSuccessfully);
    }

    [Theory]
    [MemberData(nameof(Errors), DisableDiscoveryEnumeration = true)]
    public async Task The_scans_go_on_when_the_database_was_away(string what, Func<Exception> error)
    {
        var database = new NoDatabase(error);
        using var scanner = new LibraryScanner(database, null!, null!, NullLogger<LibraryScanner>.Instance) { FirstLook = TimeSpan.Zero };
        await scanner.StartAsync(CancellationToken.None);

        Assert.True(await database.AskedAsync(1, scanner), what);
        scanner.Request(1); // a scan somebody asks for: it fails as well, then the scanner looks again
        Assert.True(await database.AskedAsync(2, scanner), what);
        Assert.False(scanner.ExecuteTask!.IsCompleted, what);
        await scanner.StopAsync(CancellationToken.None);
        Assert.True(scanner.ExecuteTask.IsCompletedSuccessfully);
    }
}
