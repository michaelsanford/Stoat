using Microsoft.Extensions.Logging;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Core.Execution;

namespace Stoat.Data;

/// <summary>
/// Every log message the data layer writes. Information level carries stages, outcomes, ids and codes only; debug adds
/// credential types. No message takes a token, password, connection string with credentials, SQL text or row data.
/// </summary>
internal static partial class Log
{
    // Credentials (debug only).
    [LoggerMessage(1001, LogLevel.Debug, "Resolved profile {Profile} to {CredentialType}")]
    public static partial void ProfileResolved(ILogger logger, string profile, string credentialType);

    [LoggerMessage(1002, LogLevel.Debug, "Profile {Profile} could not be turned into credentials: {ExceptionType}")]
    public static partial void ProfileInvalid(ILogger logger, string profile, string exceptionType);

    [LoggerMessage(1003, LogLevel.Debug, "Credentials available for profile {Profile} ({CredentialType})")]
    public static partial void CredentialsAvailable(ILogger logger, string profile, string credentialType);

    [LoggerMessage(1004, LogLevel.Debug, "Credential retrieval failed for profile {Profile}: {Kind} {Code}")]
    public static partial void CredentialsFailed(ILogger logger, string profile, AuthFailureKind kind, string code);

    [LoggerMessage(1005, LogLevel.Debug, "Credential cache cleared for {Profile}")]
    public static partial void CacheCleared(ILogger logger, string profile);

    // SSO.
    [LoggerMessage(1101, LogLevel.Information, "SSO sign-in started for profile {Profile}")]
    public static partial void SsoStarted(ILogger logger, string profile);

    [LoggerMessage(1102, LogLevel.Information, "SSO sign-in completed for profile {Profile}")]
    public static partial void SsoCompleted(ILogger logger, string profile);

    [LoggerMessage(1103, LogLevel.Information, "SSO sign-in failed for profile {Profile}: {Kind} {Code}")]
    public static partial void SsoFailed(ILogger logger, string profile, AuthFailureKind kind, string code);

    [LoggerMessage(1104, LogLevel.Information, "Could not open a browser for SSO sign-in of profile {Profile}")]
    public static partial void BrowserNotOpened(ILogger logger, string profile);

    [LoggerMessage(1105, LogLevel.Warning, "SSO verification URL for profile {Profile} is not an absolute https URL; not opening it")]
    public static partial void UnsafeVerificationUrl(ILogger logger, string profile);

    // Tokens.
    [LoggerMessage(1201, LogLevel.Information, "Generated {TokenKind} token for connection {ConnectionId}, expires {ExpiresAt:O}")]
    public static partial void TokenGenerated(ILogger logger, string tokenKind, Guid connectionId, DateTimeOffset expiresAt);

    [LoggerMessage(1202, LogLevel.Information, "Token generation failed for connection {ConnectionId}: {Kind} {Code}")]
    public static partial void TokenFailed(ILogger logger, Guid connectionId, AuthFailureKind kind, string code);

    // Clusters.
    [LoggerMessage(1301, LogLevel.Information, "Listing DSQL clusters for profile {Profile} in {Region}")]
    public static partial void ListingClusters(ILogger logger, string profile, string region);

    [LoggerMessage(1302, LogLevel.Information, "Found {Count} DSQL clusters for profile {Profile} in {Region}")]
    public static partial void ClustersListed(ILogger logger, int count, string profile, string region);

    [LoggerMessage(1303, LogLevel.Information, "Listing DSQL clusters failed for profile {Profile} in {Region}: {Kind} {Code}")]
    public static partial void ClustersFailed(ILogger logger, string profile, string region, AuthFailureKind kind, string code);

    [LoggerMessage(1304, LogLevel.Information, "{Action} denied for cluster {ClusterId} with profile {Profile}; listing it without details")]
    public static partial void GetClusterDenied(ILogger logger, string action, string clusterId, string profile);

    [LoggerMessage(1305, LogLevel.Debug, "Cluster {ClusterId} disappeared while listing")]
    public static partial void ClusterGone(ILogger logger, string clusterId);

    // Connections.
    [LoggerMessage(1401, LogLevel.Information, "Session-level read-only verified for connection {ConnectionId}")]
    public static partial void SessionReadOnlyVerified(ILogger logger, Guid connectionId);

    [LoggerMessage(1402, LogLevel.Warning, "Session-level read-only not available for connection {ConnectionId}; statements must run in read-only transactions")]
    public static partial void SessionReadOnlyUnavailable(ILogger logger, Guid connectionId);

    [LoggerMessage(1403, LogLevel.Information, "Testing connection {ConnectionId} ({Environment})")]
    public static partial void TestStarted(ILogger logger, Guid connectionId, EnvironmentKind environment);

    [LoggerMessage(1404, LogLevel.Information, "Connection test succeeded for {ConnectionId} in {LatencyMs} ms; session read-only {SessionReadOnly}")]
    public static partial void TestSucceeded(ILogger logger, Guid connectionId, long latencyMs, string sessionReadOnly);

    [LoggerMessage(1405, LogLevel.Information, "Connection test failed for {ConnectionId} at {Stage}: {Code}")]
    public static partial void TestFailed(ILogger logger, Guid connectionId, ConnectionTestStage stage, string? code);

    [LoggerMessage(1406, LogLevel.Debug, "Docker discovery finished with status {Status}: {Count} containers")]
    public static partial void DockerDiscoveryCompleted(ILogger logger, DockerDiscoveryStatus status, int count);

    [LoggerMessage(1407, LogLevel.Information, "Local PostgreSQL connection {ConnectionId} requires password authentication ({Code})")]
    public static partial void LocalPasswordRequired(ILogger logger, Guid connectionId, string code);

    // Schema introspection. Schema names, counts, durations and SQLSTATEs only: never SQL text or row data.
    [LoggerMessage(1501, LogLevel.Information, "Listed {Count} schemas for connection {ConnectionId} in {ElapsedMs} ms")]
    public static partial void SchemasListed(ILogger logger, int count, Guid connectionId, long elapsedMs);

    [LoggerMessage(1502, LogLevel.Information, "Listed {Count} tables in {Schema} for connection {ConnectionId} in {ElapsedMs} ms")]
    public static partial void TablesListed(ILogger logger, int count, string schema, Guid connectionId, long elapsedMs);

    [LoggerMessage(1503, LogLevel.Information, "Read {Tables} tables, {Columns} columns, {Indexes} indexes and {ForeignKeys} foreign-key columns in {Schema} for connection {ConnectionId} in {ElapsedMs} ms")]
    public static partial void SchemaDetailRead(ILogger logger, int tables, int columns, int indexes, int foreignKeys, string schema, Guid connectionId, long elapsedMs);

    [LoggerMessage(1504, LogLevel.Information, "Introspection {Operation} failed for connection {ConnectionId} (schema {Schema}): {Code}")]
    public static partial void IntrospectionFailed(ILogger logger, string operation, Guid connectionId, string schema, string code);

    [LoggerMessage(1505, LogLevel.Information, "Catalogue query {Query} not supported on connection {ConnectionId} ({SqlState}); using the simpler form")]
    public static partial void CatalogQueryDegraded(ILogger logger, string query, Guid connectionId, string sqlState);

    [LoggerMessage(1506, LogLevel.Information, "Foreign keys unavailable on connection {ConnectionId} ({SqlState}); continuing without them")]
    public static partial void ForeignKeysUnavailable(ILogger logger, Guid connectionId, string sqlState);

    // Query execution. Counts, durations, kinds and SQLSTATEs only: never SQL text, values or column names.
    [LoggerMessage(1601, LogLevel.Debug, "Running {Count} statements ({Mode}) on connection {ConnectionId}; read-only wrapper {Wrapped}")]
    public static partial void BatchStarted(ILogger logger, int count, QueryMode mode, Guid connectionId, bool wrapped);

    [LoggerMessage(1602, LogLevel.Debug, "Batch on connection {ConnectionId} finished in {ElapsedMs} ms: {Completed} of {Count} statements completed, outcome {Outcome}")]
    public static partial void BatchFinished(ILogger logger, Guid connectionId, long elapsedMs, int completed, int count, string outcome);

    [LoggerMessage(1603, LogLevel.Information, "Statement {StatementIndex} failed on connection {ConnectionId}: {Kind} {SqlState}")]
    public static partial void StatementFailed(ILogger logger, int statementIndex, Guid connectionId, QueryErrorKind kind, string sqlState);

    [LoggerMessage(1604, LogLevel.Debug, "Batch on connection {ConnectionId} cancelled after {ElapsedMs} ms")]
    public static partial void BatchCancelled(ILogger logger, Guid connectionId, long elapsedMs);

    [LoggerMessage(1605, LogLevel.Debug, "Result truncated at {MaxRows} rows on connection {ConnectionId}; rest of the statement {Outcome}")]
    public static partial void ResultTruncated(ILogger logger, int maxRows, Guid connectionId, string outcome);

    [LoggerMessage(1606, LogLevel.Warning, "Column {Ordinal} ({DataType}) could not be read on connection {ConnectionId} ({ExceptionType}); showing a placeholder")]
    public static partial void ValueUnreadable(ILogger logger, int ordinal, string dataType, Guid connectionId, string exceptionType);

    [LoggerMessage(1607, LogLevel.Information, "Statement {StatementIndex} refused on read-only connection {ConnectionId}")]
    public static partial void StatementRefused(ILogger logger, int statementIndex, Guid connectionId);

    [LoggerMessage(1608, LogLevel.Debug, "Rollback on connection {ConnectionId} failed ({ExceptionType}); the pool will roll back")]
    public static partial void RollbackFailed(ILogger logger, Guid connectionId, string exceptionType);

    [LoggerMessage(1609, LogLevel.Debug, "Reopened a connection for {ConnectionId} after stopping a truncated result")]
    public static partial void ConnectionReopened(ILogger logger, Guid connectionId);
}
