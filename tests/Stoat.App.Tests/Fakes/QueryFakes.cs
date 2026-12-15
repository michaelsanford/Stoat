using Stoat.App.Services;
using Stoat.Core.Auth;
using Stoat.Core.Connections;
using Stoat.Core.Execution;

namespace Stoat.App.Tests.Fakes;

/// <summary>
/// Executors that answer from a script. <see cref="Respond"/> decides each request's outcome (default: one empty
/// SELECT per statement); set <see cref="Gate"/> to hold runs until the test releases them.
/// </summary>
internal sealed class FakeQueryExecutorFactory : IQueryExecutorFactory
{
    public List<FakeQueryExecutor> Created { get; } = [];

    public List<QueryRequest> Requests { get; } = [];

    public Func<QueryRequest, QueryBatchResult>? Respond { get; set; }

    /// <summary>When set, each run waits for it (or for cancellation) before answering.</summary>
    public TaskCompletionSource? Gate { get; set; }

    /// <summary>Thrown instead of answering, e.g. an <see cref="AuthException"/>.</summary>
    public Exception? Failure { get; set; }

    public FakeQueryExecutor? Last => Created.Count == 0 ? null : Created[^1];

    public IQueryExecutor Create(ITokenSession session)
    {
        var executor = new FakeQueryExecutor(this, session.Connection);
        lock (Created)
        {
            Created.Add(executor);
        }

        return executor;
    }

    public static QueryBatchResult Rows(IReadOnlyList<ResultColumn> columns, params object?[][] rows) =>
        new([new StatementResult(0, columns, rows, $"SELECT {rows.Length}", null, false, TimeSpan.FromMilliseconds(42), [])], null);

    public static QueryBatchResult Fails(QueryError error, params StatementResult[] completed) => new(completed, error);

    internal async Task<QueryBatchResult> RunAsync(QueryRequest request, CancellationToken cancellationToken)
    {
        lock (Requests)
        {
            Requests.Add(request);
        }

        if (Gate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (Failure is { } failure)
        {
            throw failure;
        }

        return Respond?.Invoke(request) ?? new QueryBatchResult(
            [.. request.Statements.Select((_, i) => new StatementResult(i, [new ResultColumn("?column?", "integer", ResultValueKind.Number)], [], "SELECT 0", null, false, TimeSpan.FromMilliseconds(5), []))],
            null);
    }
}

internal sealed class FakeQueryExecutor(FakeQueryExecutorFactory owner, ConnectionProfile connection) : IQueryExecutor
{
    public ConnectionProfile Connection { get; } = connection;

    public bool Disposed { get; private set; }

    public Task<QueryBatchResult> ExecuteAsync(QueryRequest request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        return owner.RunAsync(request, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

/// <summary>Captures exports in memory; <see cref="NextPath"/> null stands for a cancelled file picker.</summary>
internal sealed class FakeExportSaver : IExportSaver
{
    public List<(string Name, string Extension, string Text)> Exported { get; } = [];

    public string? NextPath { get; set; } = "C:/acme/results.csv";

    /// <summary>When set, an export waits for it before writing.</summary>
    public TaskCompletionSource? Gate { get; set; }

    public async Task<string?> ExportAsync(string suggestedName, string extension, Func<TextWriter, Task> write)
    {
        if (NextPath is null)
        {
            return null;
        }

        if (Gate is { } gate)
        {
            await gate.Task;
        }

        using var writer = new StringWriter();
        await write(writer);
        Exported.Add((suggestedName, extension, writer.ToString()));
        return NextPath;
    }
}
