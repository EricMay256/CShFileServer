using TestProject.Configuration;
using TestProject.FileSystem;
using TestProject.Tests.Support;
using Xunit;

namespace TestProject.Tests.Unit;

/// <summary>
/// Upload failure paths that HTTP can't reach deterministically (the framework buffers the body before the action
/// runs): cancellation and IO errors mid-copy, and what the temp file looks like while it is being written.
/// </summary>
public sealed class FileSystemServiceTests : IDisposable
{
    private readonly TempTree _t = new();
    private readonly string _root;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public FileSystemServiceTests() => _root = _t.Dir("root");

    public void Dispose() => _t.Dispose();

    private FileSystemService Service(bool readOnly = false)
        => new(new PathGuard(_root), new FileBrowserOptions { RootPath = _root, ReadOnly = readOnly });

    private string[] AllFiles() => FileBrowserHost.AllFiles(_root);

    [Fact]
    public async Task Cancellation_mid_copy_leaves_neither_the_file_nor_the_temp_file()
    {
        using var cts = new CancellationTokenSource();
        var content = new CallbackStream(onRead: _ => cts.Cancel());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Service().SaveFileAsync("", "x.txt", content, CallbackStream.Size, cts.Token));

        Assert.Empty(AllFiles());
    }

    [Fact]
    public async Task An_io_error_mid_copy_leaves_neither_the_file_nor_the_temp_file()
    {
        var content = new CallbackStream(onRead: n => { if (n == 2) throw new IOException("client went away"); });

        await Assert.ThrowsAsync<IOException>(() => Service().SaveFileAsync("", "x.txt", content, CallbackStream.Size, Ct));

        Assert.Empty(AllFiles());
    }

    [Fact]
    public async Task While_being_written_the_temp_file_is_hidden_and_dot_prefixed()
    {
        FileAttributes? seen = null;
        string? seenName = null;
        var content = new CallbackStream(onRead: n =>
        {
            if (n != 2) return;
            var temp = Assert.Single(AllFiles());
            seenName = Path.GetFileName(temp);
            seen = File.GetAttributes(temp);
        });

        var saved = await Service().SaveFileAsync("", "x.txt", content, CallbackStream.Size, Ct);

        Assert.StartsWith(".", seenName);
        Assert.EndsWith(".upload", seenName);
        Assert.True(seen!.Value.HasFlag(FileAttributes.Hidden));
        Assert.Equal("x.txt", saved.Path);
        Assert.False(File.GetAttributes(Path.Combine(_root, "x.txt")).HasFlag(FileAttributes.Hidden) && OperatingSystem.IsWindows());
        Assert.Equal(CallbackStream.Size, new FileInfo(Path.Combine(_root, "x.txt")).Length);
    }

    [Fact]
    public async Task Read_only_fails_before_touching_the_disk_or_the_stream()
    {
        var content = new CallbackStream(onRead: _ => throw new InvalidOperationException("must not be read"));

        await Assert.ThrowsAsync<ReadOnlyModeException>(
            () => Service(readOnly: true).SaveFileAsync("", "x.txt", content, CallbackStream.Size, Ct));

        Assert.Empty(AllFiles());
    }

    [Fact]
    public async Task A_cancelled_copy_leaves_neither_the_copy_nor_a_temp_entry()
    {
        _t.File("root/big.bin", new string('b', 100_000));
        _t.File("root/folder/inside.txt", "i");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Service().CopyAsync("big.bin", "", "copy.bin", new CancellationToken(canceled: true)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Service().CopyAsync("folder", "", "folder2", new CancellationToken(canceled: true)));

        Assert.Equal(["big.bin", "folder"], Directory.GetFileSystemEntries(_root).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void A_cancelled_listing_throws()
    {
        _t.File("root/a.txt");
        Assert.ThrowsAny<OperationCanceledException>(() => Service().List("", new CancellationToken(canceled: true)));
    }

    /// <summary>Serves <see cref="Size"/> bytes in 4 KB reads, calling back before each read with its 1-based number.</summary>
    private sealed class CallbackStream(Action<int> onRead) : Stream
    {
        public const int Size = 64 * 1024;
        private int _position;
        private int _reads;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            onRead(++_reads);
            var n = Math.Min(Math.Min(buffer.Length, 4096), Size - _position);
            buffer[..n].Fill((byte)'z');
            _position += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => Size;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
