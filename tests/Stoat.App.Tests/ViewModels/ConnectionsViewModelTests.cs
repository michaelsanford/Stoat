using Stoat.App.Tests.Fakes;
using Stoat.App.ViewModels;
using Stoat.Core.Connections;

namespace Stoat.App.Tests.ViewModels;

/// <summary>Saving saved connections: never overwrite a list that could not be read, never write an older list last.</summary>
public sealed class ConnectionsViewModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public Task A_failed_load_never_lets_a_save_overwrite_the_saved_list() => OneThread.Run(async () =>
    {
        var store = new FakeConnectionStore { LoadFailure = new IOException("locked") };
        var kept = Sample.Connection("orders-prod", EnvironmentKind.Prod);
        store.Saved.Add(kept);
        var vm = new ConnectionsViewModel(store);
        await vm.LoadAsync(Ct);
        Assert.Empty(vm.Items);
        Assert.NotNull(vm.Error);

        // Still unreadable: the new connection stays in this session and nothing is written.
        await vm.SaveAsync(Sample.Connection("orders-dev", EnvironmentKind.Dev, cluster: "devcluster"));
        Assert.Equal(0, store.SaveCount);
        Assert.Contains("nothing was overwritten", vm.Error, StringComparison.Ordinal);
        Assert.Single(vm.Items);

        // Readable again: the saved connection comes back and both are written.
        store.LoadFailure = null;
        await vm.SaveAsync(Sample.Connection("orders-stage", EnvironmentKind.Dev, cluster: "stagecluster"));
        Assert.Null(vm.Error);
        Assert.Equal(["orders-dev", "orders-stage", "orders-prod"], vm.Items.Select(i => i.Name));
        Assert.Equal(3, store.Saved.Count);
        Assert.Contains(store.Saved, c => c.Id == kept.Id);
    });

    [Fact]
    public Task A_connection_deleted_after_a_failed_load_does_not_come_back() => OneThread.Run(async () =>
    {
        var store = new FakeConnectionStore { LoadFailure = new IOException("locked") };
        var vm = new ConnectionsViewModel(store);
        await vm.LoadAsync(Ct);
        var added = await vm.SaveAsync(Sample.Connection("orders-dev", EnvironmentKind.Dev));
        store.Saved.Add(added.Connection);

        store.LoadFailure = null;
        added.RequestDeleteCommand.Execute(null);
        await added.ConfirmDeleteCommand.ExecuteAsync(null);

        Assert.Empty(vm.Items);
        Assert.Empty(store.Saved);
    });

    [Fact]
    public Task Saves_are_written_in_order_and_the_newest_list_is_written_last() => OneThread.Run(async () =>
    {
        var store = new FakeConnectionStore();
        var vm = new ConnectionsViewModel(store);
        await vm.LoadAsync(Ct);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.SaveGate = gate;

        var first = vm.SaveAsync(Sample.Connection("a", EnvironmentKind.Dev, cluster: "a"));
        var second = vm.SaveAsync(Sample.Connection("b", EnvironmentKind.Dev, cluster: "b"));
        var third = vm.SaveAsync(Sample.Connection("c", EnvironmentKind.Dev, cluster: "c"));
        gate.SetResult();
        await Task.WhenAll(first, second, third);

        Assert.Equal(["a", "b", "c"], store.Writes[^1].Select(c => c.Name));
        Assert.True(store.Writes.Count <= 2, "Saves requested while one is running are coalesced into one.");
        Assert.Equal(["a", "b", "c"], store.Saved.Select(c => c.Name));
    });
}
