using Microsoft.Extensions.Logging.Abstractions;
using Stoat.Core.Connections;
using Stoat.Data.Connections;

namespace Stoat.Data.Tests;

public sealed class DockerCliDiscoveryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeRunner(params DockerCommandOutput[] outputs) : IDockerCommandRunner
    {
        private int _index;

        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<DockerCommandOutput> RunAsync(IReadOnlyList<string> args, CancellationToken cancellationToken)
        {
            Calls.Add(args);
            var output = _index < outputs.Length ? outputs[_index++] : new DockerCommandOutput(true, 0, string.Empty, string.Empty);
            return Task.FromResult(output);
        }
    }

    [Fact]
    public async Task DiscoversPostgresContainersPopulatesPasswordInMemoryAndNeverLogsOrPrintsIt()
    {
        const string psOut = """
            aaa111	pg-app	postgres:16-alpine	0.0.0.0:5433->5432/tcp
            bbb222	redis-cache	redis:7	0.0.0.0:6379->6379/tcp
            ccc333	pg-trust	pgvector/pgvector:pg16	127.0.0.1:5434->5432/tcp
            ddd444	pg-unpub	postgres:16	5432/tcp
            eee555	custom-db	myorg/customdb:1	0.0.0.0:5435->5432/tcp
            """;

        const string inspectOut = """
            aaa111full	/pg-app	postgres:16-alpine	{"5432/tcp":[{"HostIp":"0.0.0.0","HostPort":"5433"}]}	["POSTGRES_USER=appuser","POSTGRES_DB=appdb","POSTGRES_PASSWORD=super-secret-value"]
            ccc333full	/pg-trust	pgvector/pgvector:pg16	{"5432/tcp":[{"HostIp":"127.0.0.1","HostPort":"5434"}]}	["POSTGRES_HOST_AUTH_METHOD=trust","POSTGRES_PASSWORD=ignored-secret"]
            ddd444full	/pg-unpub	postgres:16	{"5432/tcp":null}	["POSTGRES_USER=postgres"]
            eee555full	/custom-db	myorg/customdb:1	{"5432/tcp":[{"HostIp":"::","HostPort":"5435"}]}	["POSTGRESQL_USERNAME=bitnami_user","POSTGRESQL_DATABASE=bitnami_db","POSTGRESQL_PASSWORD=bitnami-secret"]
            """;

        var logger = new ListLogger<DockerCliDiscovery>();
        var runner = new FakeRunner(
            new DockerCommandOutput(true, 0, psOut, string.Empty),
            new DockerCommandOutput(true, 0, inspectOut, string.Empty));
        var discovery = new DockerCliDiscovery(runner, logger);

        var result = await discovery.DiscoverAsync(Ct);

        Assert.Equal(DockerDiscoveryStatus.Available, result.Status);
        Assert.Equal(3, result.Containers.Count);

        Assert.Equal("custom-db", result.Containers[0].ContainerName);
        Assert.Equal("localhost", result.Containers[0].Host);
        Assert.Equal(5435, result.Containers[0].Port);
        Assert.Equal("bitnami_user", result.Containers[0].Username);
        Assert.Equal("bitnami_db", result.Containers[0].Database);
        Assert.Equal("bitnami-secret", result.Containers[0].Password);
        Assert.DoesNotContain("bitnami-secret", result.Containers[0].ToString(), StringComparison.Ordinal);

        Assert.Equal("pg-app", result.Containers[1].ContainerName);
        Assert.Equal("localhost", result.Containers[1].Host);
        Assert.Equal(5433, result.Containers[1].Port);
        Assert.Equal("appuser", result.Containers[1].Username);
        Assert.Equal("appdb", result.Containers[1].Database);
        Assert.False(result.Containers[1].TrustAuth);
        Assert.Equal("super-secret-value", result.Containers[1].Password);
        Assert.DoesNotContain("super-secret-value", result.Containers[1].ToString(), StringComparison.Ordinal);

        Assert.Equal("pg-trust", result.Containers[2].ContainerName);
        Assert.Equal("127.0.0.1", result.Containers[2].Host);
        Assert.Equal(5434, result.Containers[2].Port);
        Assert.Equal("postgres", result.Containers[2].Username);
        Assert.Equal("postgres", result.Containers[2].Database);
        Assert.True(result.Containers[2].TrustAuth);
        Assert.Equal("ignored-secret", result.Containers[2].Password);

        Assert.DoesNotContain("super-secret-value", logger.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("ignored-secret", logger.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("bitnami-secret", logger.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsNotInstalledWhenExecutableMissing()
    {
        var runner = new FakeRunner(new DockerCommandOutput(false, -1, string.Empty, string.Empty));
        var discovery = new DockerCliDiscovery(runner, NullLogger<DockerCliDiscovery>.Instance);

        var result = await discovery.DiscoverAsync(Ct);

        Assert.Equal(DockerDiscoveryStatus.NotInstalled, result.Status);
        Assert.Empty(result.Containers);
    }

    [Fact]
    public async Task ReportsDaemonUnavailableWhenDaemonStopped()
    {
        var runner = new FakeRunner(new DockerCommandOutput(true, 1, string.Empty, "Cannot connect to the Docker daemon at unix:///var/run/docker.sock."));
        var discovery = new DockerCliDiscovery(runner, NullLogger<DockerCliDiscovery>.Instance);

        var result = await discovery.DiscoverAsync(Ct);

        Assert.Equal(DockerDiscoveryStatus.DaemonUnavailable, result.Status);
        Assert.Empty(result.Containers);
    }

    [Fact]
    public async Task ReportsFailedOnUnexpectedExitCode()
    {
        var runner = new FakeRunner(new DockerCommandOutput(true, 2, string.Empty, "unknown flag"));
        var discovery = new DockerCliDiscovery(runner, NullLogger<DockerCliDiscovery>.Instance);

        var result = await discovery.DiscoverAsync(Ct);

        Assert.Equal(DockerDiscoveryStatus.Failed, result.Status);
        Assert.Empty(result.Containers);
    }

    [Fact]
    public async Task ReturnsEmptyWithoutInspectWhenNoPostgresContainersRunning()
    {
        var runner = new FakeRunner(new DockerCommandOutput(true, 0, "bbb222\tredis\tredis:7\t0.0.0.0:6379->6379/tcp\n", string.Empty));
        var discovery = new DockerCliDiscovery(runner, NullLogger<DockerCliDiscovery>.Instance);

        var result = await discovery.DiscoverAsync(Ct);

        Assert.Equal(DockerDiscoveryStatus.Available, result.Status);
        Assert.Empty(result.Containers);
        Assert.Single(runner.Calls);
    }
}
