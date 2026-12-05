using Microsoft.Extensions.Logging;

namespace Stoat.Core.Logging;

/// <summary>Settings for <see cref="JsonLinesFileLoggerProvider"/>.</summary>
public sealed class JsonLinesFileLoggerOptions
{
    /// <summary>Least severe level written. Default <see cref="LogLevel.Information"/>.</summary>
    public LogLevel MinimumLevel { get; init; } = LogLevel.Information;

    /// <summary>A file rolls over to the next index before it would exceed this size. Default 10 MiB.</summary>
    public long MaxFileBytes { get; init; } = 10 * 1024 * 1024;

    /// <summary>Log files kept in the folder, newest first; older ones are deleted. Default 10.</summary>
    public int MaxRetainedFiles { get; init; } = 10;

    /// <summary>Entries buffered for the background writer; when full the oldest entry is dropped. Default 8192.</summary>
    public int QueueCapacity { get; init; } = 8192;

    /// <summary>File name prefix: files are <c>{prefix}-yyyy-MM-dd.jsonl</c>, then <c>{prefix}-yyyy-MM-dd.1.jsonl</c> and so on.</summary>
    public string FilePrefix { get; init; } = "stoat";

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxFileBytes, 1024, nameof(MaxFileBytes));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxRetainedFiles, 1, nameof(MaxRetainedFiles));
        ArgumentOutOfRangeException.ThrowIfLessThan(QueueCapacity, 1, nameof(QueueCapacity));
        ArgumentException.ThrowIfNullOrWhiteSpace(FilePrefix, nameof(FilePrefix));
        if (FilePrefix.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("The file prefix contains characters not allowed in a file name.", nameof(FilePrefix));
        }
    }
}
