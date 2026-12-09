using System.Globalization;
using Npgsql;
using Npgsql.PostgresTypes;
using Stoat.Core.Connections;
using Stoat.Core.Execution;
using Stoat.Data.Connections;
using ConnectionState = System.Data.ConnectionState;

namespace Stoat.Data.Execution;

/// <summary>Opens execution sessions against a DSQL data source. Replaced in unit tests.</summary>
internal interface IDsqlExecutionSource : IAsyncDisposable
{
    ConnectionProfile Connection { get; }

    bool RequiresReadOnlyTransactionWrapper { get; }

    ValueTask<IDsqlExecutionSession> OpenSessionAsync(CancellationToken cancellationToken);

    void RecordSessionReadOnly(bool verified);

    void ClearPool();
}

/// <summary>One pooled database connection for running a batch.</summary>
internal interface IDsqlExecutionSession : IAsyncDisposable
{
    bool IsOpen { get; }

    event Action<string, string, string>? NoticeReceived;

    Task ExecuteControlAsync(string sql, int timeoutSeconds, CancellationToken cancellationToken);

    Task<bool> IsReadOnlyAsync(CancellationToken cancellationToken);

    Task<IDsqlResultReader> ExecuteReaderAsync(string sql, CancellationToken cancellationToken);
}

/// <summary>Streams text-formatted rows and metadata from a single SQL command.</summary>
internal interface IDsqlResultReader : IAsyncDisposable
{
    IReadOnlyList<ResultColumn> ReadColumns(out ValueReader.ColumnParser[] parsers);

    Task<bool> ReadAsync(CancellationToken cancellationToken);

    bool IsDBNull(int ordinal);

    string GetString(int ordinal);

    Task<bool> NextResultAsync(CancellationToken cancellationToken);

    void Cancel();

    (StatementType Type, ulong Rows, uint Oid) GetStatementMetadata();
}

internal sealed class NpgsqlExecutionSource : IDsqlExecutionSource
{
    private readonly DsqlDataSource _dataSource;

    public NpgsqlExecutionSource(DsqlDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        _dataSource = dataSource;
    }

    public ConnectionProfile Connection => _dataSource.Connection;

    public bool RequiresReadOnlyTransactionWrapper => _dataSource.RequiresReadOnlyTransactionWrapper;

    public async ValueTask<IDsqlExecutionSession> OpenSessionAsync(CancellationToken cancellationToken)
    {
        var db = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return new NpgsqlExecutionSession(db);
    }

    public void RecordSessionReadOnly(bool verified) => _dataSource.RecordSessionReadOnly(verified);

    public void ClearPool() => _dataSource.ClearPool();

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();

    private sealed class NpgsqlExecutionSession : IDsqlExecutionSession
    {
        private readonly NpgsqlConnection _db;

        public NpgsqlExecutionSession(NpgsqlConnection db)
        {
            _db = db;
            _db.Notice += OnDbNotice;
        }

        public bool IsOpen => _db.FullState == ConnectionState.Open;

        public event Action<string, string, string>? NoticeReceived;

        public async Task ExecuteControlAsync(string sql, int timeoutSeconds, CancellationToken cancellationToken)
        {
            var command = new NpgsqlCommand(sql, _db) { CommandTimeout = timeoutSeconds };
            await using (command.ConfigureAwait(false))
            {
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public Task<bool> IsReadOnlyAsync(CancellationToken cancellationToken) =>
            ReadOnlySession.IsReadOnlyAsync(_db, cancellationToken);

        public async Task<IDsqlResultReader> ExecuteReaderAsync(string sql, CancellationToken cancellationToken)
        {
            var command = new NpgsqlCommand(sql, _db) { CommandTimeout = 0, AllResultTypesAreUnknown = true };
            try
            {
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                return new NpgsqlResultReader(command, reader);
            }
            catch
            {
                await command.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        public ValueTask DisposeAsync()
        {
            _db.Notice -= OnDbNotice;
            return _db.DisposeAsync();
        }

        private void OnDbNotice(object sender, NpgsqlNoticeEventArgs e) =>
            NoticeReceived?.Invoke(e.Notice.Severity, e.Notice.SqlState, e.Notice.MessageText);
    }

    private sealed class NpgsqlResultReader(NpgsqlCommand command, NpgsqlDataReader reader) : IDsqlResultReader
    {
        public IReadOnlyList<ResultColumn> ReadColumns(out ValueReader.ColumnParser[] parsers)
        {
            var columns = new List<ResultColumn>(reader.FieldCount);
            parsers = new ValueReader.ColumnParser[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
            {
                var type = reader.GetPostgresType(i);
                var dataType = type is UnknownBackendType
                    ? $"oid {reader.GetDataTypeOID(i).ToString(CultureInfo.InvariantCulture)}"
                    : reader.GetDataTypeName(i);
                var kind = ValueReader.KindOf(type);
                parsers[i] = kind == ResultValueKind.Array || type.Namespace != "pg_catalog"
                    ? ValueReader.ColumnParser.Text
                    : ValueReader.ParserOf(type.InternalName);
                columns.Add(new ResultColumn(reader.GetName(i), dataType, kind));
            }

            return columns;
        }

        public Task<bool> ReadAsync(CancellationToken cancellationToken) => reader.ReadAsync(cancellationToken);

        public bool IsDBNull(int ordinal) => reader.IsDBNull(ordinal);

        public string GetString(int ordinal) => reader.GetString(ordinal);

        public Task<bool> NextResultAsync(CancellationToken cancellationToken) => reader.NextResultAsync(cancellationToken);

        public void Cancel() => command.Cancel();

        public (StatementType Type, ulong Rows, uint Oid) GetStatementMetadata()
        {
            // A live view: Npgsql fills in the statement type and row count when the command completes.
#pragma warning disable CS0618 // Statements is obsolete in favour of NpgsqlBatch, which cannot request text results (AllResultTypesAreUnknown is internal there).
            var statementInfo = reader.Statements;
#pragma warning restore CS0618
            if (statementInfo.Count == 0)
            {
                return (StatementType.Unknown, 0, 0);
            }

            var info = statementInfo[0];
            return (info.StatementType, info.Rows, info.OID);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await command.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
