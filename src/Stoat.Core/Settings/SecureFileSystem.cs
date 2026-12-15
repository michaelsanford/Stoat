using System.Text;

namespace Stoat.Core.Settings;

/// <summary>
/// File-system helpers that enforce restrictive Unix permissions (<c>0700</c> directories, <c>0600</c> files),
/// bound untrusted reads, and clean up temporary files without masking primary exceptions.
/// </summary>
internal static class SecureFileSystem
{
    public const int DefaultBufferSize = 4096;

    public static void CreateDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }

        const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var info = Directory.CreateDirectory(path, OwnerOnly);

        // CreateDirectory leaves an existing folder's mode alone: tighten one an older version or another tool made.
        if ((info.UnixFileMode & ~OwnerOnly) != 0)
        {
            try
            {
                info.UnixFileMode = OwnerOnly;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not ours to change (another owner); the files inside are still created 0600.
            }
        }
    }

    public static FileStreamOptions CreateFileStreamOptions(
        FileMode mode,
        FileAccess access,
        FileShare share,
        bool useAsync = true,
        int bufferSize = DefaultBufferSize)
    {
        var options = new FileStreamOptions
        {
            Mode = mode,
            Access = access,
            Share = share,
            BufferSize = bufferSize,
            Options = useAsync ? FileOptions.Asynchronous : FileOptions.None,
        };

        if (!OperatingSystem.IsWindows() &&
            (access.HasFlag(FileAccess.Write) || mode is FileMode.Create or FileMode.CreateNew or FileMode.OpenOrCreate or FileMode.Append))
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return options;
    }

    public static FileStream OpenStream(
        string path,
        FileMode mode,
        FileAccess access,
        FileShare share,
        bool useAsync = true,
        int bufferSize = DefaultBufferSize) =>
        new(path, CreateFileStreamOptions(mode, access, share, useAsync, bufferSize));

    public static void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort temp-file cleanup; a locked or already-removed file is harmless.
        }
    }

    public static async Task<byte[]> ReadBytesBoundedAsync(Stream stream, int maxBytes, CancellationToken cancellationToken)
    {
        if (stream.CanSeek && stream.Length > maxBytes)
        {
            throw new IOException($"File exceeds the {maxBytes} byte safety limit.");
        }

        var capacity = stream.CanSeek ? (int)Math.Min(stream.Length, maxBytes) : 4096;
        using var memory = new MemoryStream(capacity);
        var buffer = new byte[Math.Min(maxBytes, 64 * 1024)];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (memory.Length + read > maxBytes)
            {
                throw new IOException($"File exceeds the {maxBytes} byte safety limit.");
            }

            memory.Write(buffer, 0, read);
        }

        return memory.ToArray();
    }

    public static async Task<string> ReadTextBoundedAsync(
        Stream stream,
        int maxBytes,
        bool detectEncodingFromByteOrderMarks,
        CancellationToken cancellationToken)
    {
        var bytes = await ReadBytesBoundedAsync(stream, maxBytes, cancellationToken).ConfigureAwait(false);
        using var memory = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(memory, Encoding.UTF8, detectEncodingFromByteOrderMarks);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }
}
