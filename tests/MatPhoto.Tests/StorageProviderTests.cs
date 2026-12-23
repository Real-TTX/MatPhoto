using System.Text;
using MatPhoto.Localization;
using MatPhoto.Services.Storages;

namespace MatPhoto.Tests;

/// <summary>The local folder as a location (the same contract as the remote providers), the pool of connections, the rwx bits and the words of the errors.</summary>
public sealed class StorageProviderTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    /// <summary>A phone sends several photos at once into a month nobody has made yet: whoever is second finds the folder there, whatever words the server has for it.</summary>
    [Theory]
    [InlineData(StorageError.Conflict)]
    [InlineData(StorageError.Remote)] // SFTP: "Failure"
    [InlineData(StorageError.AccessDenied)] // FTP: 550
    public async Task A_folder_another_request_makes_at_the_same_moment_is_just_there(StorageError said)
    {
        using var bed = new TempFolder();
        var root = bed.Make("storage");
        var made = new List<string>();
        await StorageFolders.EnsureAsync(new Raced(new LocalProvider(root, null), said, makes: true), "Imports/2026/2026.12", None, made);
        Assert.True(Directory.Exists(Path.Combine(root, "Imports", "2026", "2026.12")));
        Assert.Empty(made); // the folders of the other request: never taken away again

        // nobody made it: what the server said stays the error
        var refusing = new Raced(new LocalProvider(bed.Make("refusing"), null), StorageError.Remote, makes: false);
        Assert.Equal(StorageError.Remote, (await Assert.ThrowsAsync<StorageException>(() => StorageFolders.EnsureAsync(refusing, "Imports", None))).Code);
    }

    /// <summary>A storage where another request makes each folder first, and the server refuses ours in its own words.</summary>
    private sealed class Raced(IStorageProvider inner, StorageError said, bool makes) : IStorageProvider
    {
        public MatPhoto.Data.StorageKind Kind => inner.Kind;

        public bool HasPermissions => inner.HasPermissions;

        public Task CheckAsync(CancellationToken ct) => inner.CheckAsync(ct);

        public Task<IReadOnlyList<StorageEntry>> ListAsync(string path, CancellationToken ct) => inner.ListAsync(path, ct);

        public Task<StorageEntry?> GetAsync(string path, CancellationToken ct) => inner.GetAsync(path, ct);

        public Task<Stream> OpenReadAsync(string path, long offset, CancellationToken ct) => inner.OpenReadAsync(path, offset, ct);

        public Task WriteAsync(string path, Stream content, long? length, bool overwrite, CancellationToken ct) => inner.WriteAsync(path, content, length, overwrite, ct);

        public async Task CreateFolderAsync(string path, CancellationToken ct)
        {
            if (makes)
            {
                await inner.CreateFolderAsync(path, ct);
            }

            throw new StorageException(said, "Failure");
        }

        public Task MoveAsync(string from, string to, bool overwrite, CancellationToken ct) => inner.MoveAsync(from, to, overwrite, ct);

        public Task DeleteAsync(string path, CancellationToken ct) => inner.DeleteAsync(path, ct);

        public Task<StorageSpace?> SpaceAsync(CancellationToken ct) => inner.SpaceAsync(ct);
    }

    [Fact]
    public async Task A_local_folder_lists_reads_writes_moves_copies_and_deletes()
    {
        using var bed = new TempFolder();
        var root = bed.Make("storage");
        var provider = new LocalProvider(root, null);
        await provider.CheckAsync(None);

        await provider.CreateFolderAsync("docs", None);
        await provider.WriteAsync("docs/a.txt", Text("hello world"), 11, overwrite: false, None);
        await provider.WriteAsync("docs/deep/er/b.txt", Text("b"), 1, overwrite: false, None); // the folders above are made
        await provider.WriteAsync(".hidden", Text("x"), 1, overwrite: false, None);

        var top = await provider.ListAsync(string.Empty, None);
        Assert.Contains(top, e => e is { Name: "docs", IsFolder: true });
        Assert.Contains(top, e => e is { Name: ".hidden", IsHidden: true });

        var a = await provider.GetAsync("docs/a.txt", None);
        Assert.NotNull(a);
        Assert.Equal(11, a.Size);
        Assert.Equal("docs/a.txt", a.Path);
        Assert.Null(await provider.GetAsync("docs/missing.txt", None));

        // a range: from the seventh byte
        await using (var stream = await provider.OpenReadAsync("docs/a.txt", 6, None))
        {
            Assert.Equal("world", await new StreamReader(stream).ReadToEndAsync());
        }

        // a name that is taken: refused unless replaced
        var taken = await Assert.ThrowsAsync<StorageException>(() => provider.WriteAsync("docs/a.txt", Text("again"), 5, overwrite: false, None));
        Assert.Equal(StorageError.Conflict, taken.Code);
        await provider.WriteAsync("docs/a.txt", Text("replaced"), 8, overwrite: true, None);
        Assert.Equal(8, (await provider.GetAsync("docs/a.txt", None))!.Size);

        await provider.MoveAsync("docs/a.txt", "docs/renamed.txt", overwrite: false, None);
        Assert.Null(await provider.GetAsync("docs/a.txt", None));
        Assert.True(await provider.TryCopyAsync("docs", "copy-of-docs", None));
        Assert.NotNull(await provider.GetAsync("copy-of-docs/deep/er/b.txt", None));

        await provider.DeleteAsync("docs", None);
        Assert.Null(await provider.GetAsync("docs", None));
        Assert.True(File.Exists(Path.Combine(root, "copy-of-docs", "renamed.txt")));

        // the top itself is never deleted or moved
        Assert.Equal(StorageError.InvalidPath, (await Assert.ThrowsAsync<StorageException>(() => provider.DeleteAsync("/", None))).Code);
        Assert.Equal(StorageError.InvalidPath, (await Assert.ThrowsAsync<StorageException>(() => provider.MoveAsync("", "x", false, None))).Code);
        Assert.Equal(StorageError.InvalidPath, (await Assert.ThrowsAsync<StorageException>(() => provider.ListAsync("../", None))).Code);
    }

    [Fact]
    public async Task A_local_folder_removes_an_empty_folder_and_nothing_else()
    {
        using var bed = new TempFolder();
        var root = bed.Make("storage");
        var provider = new LocalProvider(root, null);
        Directory.CreateDirectory(Path.Combine(root, "2024", "empty"));
        Directory.CreateDirectory(Path.Combine(root, "hidden-only"));
        await File.WriteAllTextAsync(Path.Combine(root, "hidden-only", ".DS_Store"), "x");
        await File.WriteAllTextAsync(Path.Combine(root, "file.txt"), "x");

        Assert.True(await provider.RemoveEmptyFolderAsync("2024/empty", None));
        Assert.False(Directory.Exists(Path.Combine(root, "2024", "empty")));
        Assert.True(await provider.RemoveEmptyFolderAsync("2024", None));

        // anything inside – a hidden file too – and it stays, with what is in it
        Assert.Equal(StorageError.Conflict, (await Assert.ThrowsAsync<StorageException>(() => provider.RemoveEmptyFolderAsync("hidden-only", None))).Code);
        Assert.True(File.Exists(Path.Combine(root, "hidden-only", ".DS_Store")));

        // a file is no folder, a missing one is not there, the top is never removed
        Assert.Equal(StorageError.InvalidPath, (await Assert.ThrowsAsync<StorageException>(() => provider.RemoveEmptyFolderAsync("file.txt", None))).Code);
        Assert.True(File.Exists(Path.Combine(root, "file.txt")));
        Assert.Equal(StorageError.NotFound, (await Assert.ThrowsAsync<StorageException>(() => provider.RemoveEmptyFolderAsync("missing", None))).Code);
        Assert.Equal(StorageError.InvalidPath, (await Assert.ThrowsAsync<StorageException>(() => provider.RemoveEmptyFolderAsync("", None))).Code);
    }

    [Fact]
    public async Task A_missing_folder_of_a_location_is_unreachable()
    {
        using var bed = new TempFolder();
        var provider = new LocalProvider(Path.Combine(bed.Root, "gone"), null);
        var ex = await Assert.ThrowsAsync<StorageException>(() => provider.CheckAsync(None));
        Assert.Equal(StorageError.Unreachable, ex.Code);
    }

    [Fact]
    public async Task The_data_folder_of_MatPhoto_is_never_part_of_a_location()
    {
        using var bed = new TempFolder();
        var data = bed.Make("data");
        File.WriteAllText(Path.Combine(data, "secret.db"), "secret");
        bed.Make("photos");
        var provider = new LocalProvider(bed.Root, data);

        var names = (await provider.ListAsync(string.Empty, None)).Select(e => e.Name).ToList();
        Assert.Contains("photos", names);
        Assert.DoesNotContain("data", names);
        Assert.Equal(StorageError.InvalidPath, (await Assert.ThrowsAsync<StorageException>(() => provider.OpenReadAsync("data/secret.db", 0, None))).Code);
        Assert.Equal(StorageError.InvalidPath, (await Assert.ThrowsAsync<StorageException>(() => provider.DeleteAsync("data", None))).Code);
    }

    [Fact]
    public void The_rwx_bits()
    {
        Assert.Equal("755", StoragePermissions.ToText(493));
        Assert.Equal("rwxr-xr-x", StoragePermissions.ToSymbols(493));
        Assert.Equal("rw-r-----", StoragePermissions.ToSymbols(Convert.ToInt32("640", 8)));
        Assert.Equal(Convert.ToInt32("640", 8), StoragePermissions.FromFlags(true, true, false, true, false, false, false, false, false));
        Assert.True(StoragePermissions.IsValid(511));
        Assert.False(StoragePermissions.IsValid(512)); // no special bits
        Assert.False(StoragePermissions.IsValid(-1));
    }

    [Fact]
    public void Every_error_has_words_in_both_languages()
    {
        foreach (var code in Enum.GetValues<StorageError>())
        {
            foreach (var language in Languages.Codes)
            {
                var text = Languages.In(language, () => StorageErrors.Message(code, null));
                Assert.False(string.IsNullOrWhiteSpace(text));
                Assert.DoesNotContain("Storages.Error", text, StringComparison.Ordinal);
            }
        }

        // what a server said comes along in brackets; a worded error is shown as it is
        Assert.Contains("530 Login incorrect", Languages.In("en", () => StorageErrors.Message(StorageError.AccessDenied, "530 Login incorrect")));
        Assert.Equal("Quota", StorageErrors.Message(StorageError.Worded, "Quota"));
        Assert.Equal(StorageError.Timeout, StorageErrors.Classify(new TimeoutException()).Code);
        Assert.Equal(StorageError.AccessDenied, StorageErrors.Classify(new UnauthorizedAccessException()).Code);
    }

    [Fact]
    public void A_lock_of_another_program_is_no_missing_right_and_an_ftp_550_says_which_it_is()
    {
        // a lock passes (SMB sharing violation, WebDAV 423): Locked, not AccessDenied
        Assert.Equal(StorageError.Locked, Assert.Throws<StorageException>(() => SmbProvider.Check(SMBLibrary.NTStatus.STATUS_SHARING_VIOLATION)).Code);
        Assert.Equal(StorageError.Locked, Assert.Throws<StorageException>(() => SmbProvider.Check(SMBLibrary.NTStatus.STATUS_FILE_LOCK_CONFLICT)).Code);
        Assert.Equal(StorageError.AccessDenied, Assert.Throws<StorageException>(() => SmbProvider.Check(SMBLibrary.NTStatus.STATUS_ACCESS_DENIED)).Code);
        using (var locked = new HttpResponseMessage((System.Net.HttpStatusCode)423))
        {
            Assert.Equal(StorageError.Locked, Assert.Throws<StorageException>(() => WebDavProvider.EnsureSuccess(locked)).Code);
        }

        using (var forbidden = new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden))
        {
            Assert.Equal(StorageError.AccessDenied, Assert.Throws<StorageException>(() => WebDavProvider.EnsureSuccess(forbidden)).Code);
        }

        // a full disk is no fault of the file: Full, while a file larger than the server takes stays TooLarge
        Assert.Equal(StorageError.Full, Assert.Throws<StorageException>(() => SmbProvider.Check(SMBLibrary.NTStatus.STATUS_DISK_FULL)).Code);
        using (var full = new HttpResponseMessage(System.Net.HttpStatusCode.InsufficientStorage))
        using (var large = new HttpResponseMessage(System.Net.HttpStatusCode.RequestEntityTooLarge))
        {
            Assert.Equal(StorageError.Full, Assert.Throws<StorageException>(() => WebDavProvider.EnsureSuccess(full)).Code);
            Assert.Equal(StorageError.TooLarge, Assert.Throws<StorageException>(() => WebDavProvider.EnsureSuccess(large)).Code);
        }

        // FTP: a 550 that names the missing right (in any words and case) is AccessDenied, any other one a file that is not there
        foreach (var denied in new[] { "Permission denied", "/fotos/IMG_1.xmp: Access is denied.", "ACCESS DENIED", "Not allowed to read this file", "permission problem" })
        {
            Assert.Equal(StorageError.AccessDenied, FtpProvider.CodeOf550(denied));
        }

        foreach (var missing in new[] { "Failed to open file.", "No such file or directory", "/fotos/IMG_1.xmp: not found", null })
        {
            Assert.Equal(StorageError.NotFound, FtpProvider.CodeOf550(missing));
        }
    }

    [Fact]
    public async Task The_pool_lends_one_connection_at_a_time_and_closes_broken_ones()
    {
        var closed = new List<int>();
        var made = 0;
        using var pool = new ConnectionPool<Box>(b => b.Alive, b => closed.Add(b.Number), perKey: 2);
        Task<Box> Create() => Task.FromResult(new Box(++made));

        var first = await pool.RentAsync("k", Create);
        var second = await pool.RentAsync("k", Create); // the first is lent: a new one
        Assert.NotSame(first.Client, second.Client);
        first.Dispose();
        second.Dispose();
        Assert.Equal(2, pool.IdleCount);

        var again = await pool.RentAsync("k", Create);
        Assert.Equal(2, made); // taken from the pool
        again.Broken = true;
        again.Dispose();
        Assert.Single(closed);
        Assert.Equal(1, pool.IdleCount);

        // a connection that died while it waited is not lent again
        var idle = await pool.RentAsync("k", Create);
        idle.Client.Alive = false;
        idle.Dispose();
        Assert.Equal(0, pool.IdleCount);

        // other keys (another server, another account) never share
        using var other = await pool.RentAsync("other", Create);
        Assert.Equal(3, made);
        Assert.NotEqual(ConnectionPool<Box>.KeyOf("sftp", "nas", "22", "anna", "pw1"), ConnectionPool<Box>.KeyOf("sftp", "nas", "22", "anna", "pw2"));
        Assert.DoesNotContain("pw1", ConnectionPool<Box>.KeyOf("sftp", "nas", "22", "anna", "pw1"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_ftp_file_that_is_there_but_refused_by_retr_may_not_be_read_and_one_that_is_not_there_is_not_found()
    {
        // vsftpd with a file of another user (mode 600): SIZE finds it, RETR answers "550 Failed to open file." – no word of a right
        await using var server = new TinyFtpServer("/fotos/IMG_1.JPG.xmp", "550 Failed to open file.");
        using var pool = new ConnectionPool<FluentFTP.AsyncFtpClient>(c => c.IsConnected, c => c.Dispose());
        var ftp = new FtpProvider(new StorageSettings(MatPhoto.Data.StorageKind.Ftp, "/fotos", Host: "127.0.0.1", Port: server.Port, Username: "anna", Password: "pw"), pool);

        var refused = await Assert.ThrowsAsync<StorageException>(() => ftp.OpenReadAsync("IMG_1.JPG.xmp", 0, None));
        Assert.Equal(StorageError.AccessDenied, refused.Code);
        Assert.Contains("RETR /fotos/IMG_1.JPG.xmp", server.Commands);

        // a file that is not there: SIZE says so, RETR is never sent
        var missing = await Assert.ThrowsAsync<StorageException>(() => ftp.OpenReadAsync("IMG_2.JPG.xmp", 0, None));
        Assert.Equal(StorageError.NotFound, missing.Code);
        Assert.DoesNotContain("RETR /fotos/IMG_2.JPG.xmp", server.Commands);
    }

    private static MemoryStream Text(string text) => new(Encoding.UTF8.GetBytes(text));

    /// <summary>
    /// An FTP server of a few lines on the loopback for one file: it signs in anybody, names SIZE and MDTM as its features, knows the size of <paramref name="file"/>
    /// (550 for any other) and answers RETR of it with <paramref name="retr"/> after the data connection (EPSV) was opened.
    /// </summary>
    private sealed class TinyFtpServer : IAsyncDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener = new(System.Net.IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly string _file;
        private readonly string _retr;
        private readonly Task _accepting;

        public TinyFtpServer(string file, string retr)
        {
            (_file, _retr) = (file, retr);
            _listener.Start();
            _accepting = AcceptAsync();
        }

        public int Port => ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;

        public System.Collections.Concurrent.ConcurrentQueue<string> Commands { get; } = new();

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = ServeAsync(client);
                }
            }
            catch (OperationCanceledException)
            {
                // stopped
            }
        }

        private async Task ServeAsync(System.Net.Sockets.TcpClient client)
        {
            using var _ = client;
            System.Net.Sockets.TcpListener? data = null;
            try
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
                await writer.WriteLineAsync("220 TinyFtp ready");
                while (await reader.ReadLineAsync(_stop.Token) is { } line)
                {
                    Commands.Enqueue(line);
                    var space = line.IndexOf(' ', StringComparison.Ordinal);
                    var (verb, argument) = space < 0 ? (line.ToUpperInvariant(), string.Empty) : (line[..space].ToUpperInvariant(), line[(space + 1)..]);
                    switch (verb)
                    {
                        case "USER":
                            await writer.WriteLineAsync("331 Password please");
                            break;
                        case "PASS":
                            await writer.WriteLineAsync("230 Signed in");
                            break;
                        case "FEAT":
                            await writer.WriteLineAsync("211-Features:\r\n SIZE\r\n MDTM\r\n EPSV\r\n211 End");
                            break;
                        case "SYST":
                            await writer.WriteLineAsync("215 UNIX Type: L8");
                            break;
                        case "PWD":
                            await writer.WriteLineAsync("257 \"/\" is the current directory");
                            break;
                        case "TYPE" or "OPTS" or "NOOP" or "CWD":
                            await writer.WriteLineAsync("200 OK");
                            break;
                        case "SIZE":
                            await writer.WriteLineAsync(argument == _file ? "213 120" : "550 Could not get file size.");
                            break;
                        case "MDTM":
                            await writer.WriteLineAsync(argument == _file ? "213 20261203120000" : "550 Could not get file modification time.");
                            break;
                        case "EPSV":
                            data?.Stop();
                            data = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                            data.Start();
                            await writer.WriteLineAsync($"229 Entering Extended Passive Mode (|||{((System.Net.IPEndPoint)data.LocalEndpoint).Port}|)");
                            break;
                        case "RETR" when data is not null:
                            using (await data.AcceptTcpClientAsync(_stop.Token))
                            {
                                await writer.WriteLineAsync(argument == _file ? _retr : "550 No such file.");
                            }

                            data.Stop();
                            data = null;
                            break;
                        case "QUIT":
                            await writer.WriteLineAsync("221 Bye");
                            return;
                        default:
                            await writer.WriteLineAsync("502 Not implemented");
                            break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or System.Net.Sockets.SocketException or ObjectDisposedException)
            {
                // the client went away, or the server stops
            }
            finally
            {
                data?.Stop();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _accepting;
            _stop.Dispose();
        }
    }

    public sealed class Box(int number)
    {
        public int Number { get; } = number;

        public bool Alive { get; set; } = true;
    }

    /// <summary>A stream that breaks after a few bytes (a connection that is cut during an upload).</summary>
    private sealed class BrokenStream : Stream
    {
        private int _reads;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => 0; set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (++_reads > 2)
            {
                throw new IOException("The connection was cut.");
            }

            buffer[offset] = 1;
            return 1;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
