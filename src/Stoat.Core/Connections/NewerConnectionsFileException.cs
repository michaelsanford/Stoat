namespace Stoat.Core.Connections;

/// <summary>
/// The saved connections were written by a newer version of Stoat. They load, but saving is refused so the fields this
/// version does not know are never dropped.
/// </summary>
public sealed class NewerConnectionsFileException : InvalidOperationException
{
    public NewerConnectionsFileException()
        : this(0)
    {
    }

    public NewerConnectionsFileException(string message)
        : base(message)
    {
    }

    public NewerConnectionsFileException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception for a file of format <paramref name="schemaVersion"/>.</summary>
    public NewerConnectionsFileException(int schemaVersion)
        : base($"The connections file has format version {schemaVersion}, newer than this version of Stoat can write.")
    {
        SchemaVersion = schemaVersion;
    }

    /// <summary>Format version of the file on disk.</summary>
    public int SchemaVersion { get; }
}
