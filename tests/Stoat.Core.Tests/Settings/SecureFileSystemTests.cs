using System.Text;
using Stoat.Core.Settings;

namespace Stoat.Core.Tests.Settings;

public sealed class SecureFileSystemTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task ReadBytesBounded_succeeds_at_exact_limit_and_rejects_overflow_on_seekable_and_non_seekable_streams()
    {
        var payload = "0123456789"u8.ToArray();

        using var exactSeekable = new MemoryStream(payload);
        Assert.Equal(payload, await SecureFileSystem.ReadBytesBoundedAsync(exactSeekable, payload.Length, Ct));

        using var overSeekable = new MemoryStream(payload);
        await Assert.ThrowsAsync<IOException>(() => SecureFileSystem.ReadBytesBoundedAsync(overSeekable, payload.Length - 1, Ct));

        using var exactNonSeekable = new NonSeekableStream(payload);
        Assert.Equal(payload, await SecureFileSystem.ReadBytesBoundedAsync(exactNonSeekable, payload.Length, Ct));

        using var overNonSeekable = new NonSeekableStream(payload);
        await Assert.ThrowsAsync<IOException>(() => SecureFileSystem.ReadBytesBoundedAsync(overNonSeekable, payload.Length - 1, Ct));
    }

    [Fact]
    public async Task ReadTextBounded_respects_bom_and_limit()
    {
        var utf8Bom = Encoding.UTF8.GetPreamble().Concat("hello"u8.ToArray()).ToArray();
        using var stream = new NonSeekableStream(utf8Bom);

        var text = await SecureFileSystem.ReadTextBoundedAsync(stream, utf8Bom.Length, detectEncodingFromByteOrderMarks: true, Ct);

        Assert.Equal("hello", text);
    }

    [Fact]
    public void TryDeleteTempFile_deletes_existing_ignores_missing_and_swallows_lock_errors()
    {
        Directory.CreateDirectory(_dir.Path);
        var missing = Path.Join(_dir.Path, "missing.tmp");
        SecureFileSystem.TryDeleteTempFile(missing);

        var temp = Path.Join(_dir.Path, "temp.tmp");
        File.WriteAllText(temp, "data");
        SecureFileSystem.TryDeleteTempFile(temp);
        Assert.False(File.Exists(temp));

        // Directory at the target path causes UnauthorizedAccessException / IOException on File.Delete across platforms.
        var blocked = Path.Join(_dir.Path, "blocked.tmp");
        Directory.CreateDirectory(blocked);
        SecureFileSystem.TryDeleteTempFile(blocked);
        Assert.True(Directory.Exists(blocked));
    }

    [Fact]
    public void CreateDirectory_and_file_options_apply_restrictive_unix_modes_when_applicable()
    {
        var folder = Path.Join(_dir.Path, "restricted");
        SecureFileSystem.CreateDirectory(folder);
        Assert.True(Directory.Exists(folder));

        var writeOpts = SecureFileSystem.CreateFileStreamOptions(FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var readOpts = SecureFileSystem.CreateFileStreamOptions(FileMode.Open, FileAccess.Read, FileShare.Read);

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(folder));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, writeOpts.UnixCreateMode);
            Assert.Null(readOpts.UnixCreateMode);
        }
    }

    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private int _pos;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(count, data.Length - _pos);
            Array.Copy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
