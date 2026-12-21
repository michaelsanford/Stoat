using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Stoat.Core.Connections;

namespace Stoat.Data.Connections;

internal sealed record DockerCommandOutput(bool ExecutableFound, int ExitCode, string StdOut, string StdErr);

internal interface IDockerCommandRunner
{
    Task<DockerCommandOutput> RunAsync(IReadOnlyList<string> args, CancellationToken cancellationToken);
}

/// <summary>
/// Discovers running local Docker PostgreSQL containers using <c>docker ps</c> and <c>docker inspect</c>.
/// Reads container name, image, published port, and PostgreSQL env vars (<c>POSTGRES_USER</c>, <c>POSTGRES_DB</c>,
/// <c>POSTGRES_PASSWORD</c>, <c>POSTGRES_HOST_AUTH_METHOD</c>, plus Bitnami/libpq equivalents). Passwords stay in memory
/// only and are never written to disk or logged.
/// </summary>
public sealed class DockerCliDiscovery : IDockerPostgresDiscovery
{
    private static readonly string[] KnownImageTokens =
    [
        "postgres",
        "postgis",
        "pgvector",
        "timescaledb",
        "paradedb",
        "citus",
    ];

    private static readonly string[] DaemonErrorMarkers =
    [
        "cannot connect to the docker daemon",
        "is the docker daemon running",
        "error during connect",
        "permission denied while trying to connect",
        "failed to connect to the docker api",
    ];

    private readonly IDockerCommandRunner _runner;
    private readonly ILogger<DockerCliDiscovery> _logger;

    public DockerCliDiscovery(ILogger<DockerCliDiscovery> logger)
        : this(new ProcessDockerCommandRunner(), logger)
    {
    }

    internal DockerCliDiscovery(IDockerCommandRunner runner, ILogger<DockerCliDiscovery> logger)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(logger);
        _runner = runner;
        _logger = logger;
    }

    public async Task<DockerDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken)
    {
        var ps = await _runner.RunAsync(
            ["ps", "--filter", "status=running", "--format", "{{.ID}}\t{{.Names}}\t{{.Image}}\t{{.Ports}}"],
            cancellationToken).ConfigureAwait(false);

        if (!ps.ExecutableFound)
        {
            Log.DockerDiscoveryCompleted(_logger, DockerDiscoveryStatus.NotInstalled, 0);
            return new DockerDiscoveryResult(DockerDiscoveryStatus.NotInstalled, [], "Docker CLI was not found on PATH.");
        }

        if (ps.ExitCode != 0)
        {
            var status = IsDaemonUnavailable(ps.StdErr) ? DockerDiscoveryStatus.DaemonUnavailable : DockerDiscoveryStatus.Failed;
            var message = status == DockerDiscoveryStatus.DaemonUnavailable
                ? "Docker daemon is not running."
                : "Could not list running Docker containers.";
            Log.DockerDiscoveryCompleted(_logger, status, 0);
            return new DockerDiscoveryResult(status, [], message);
        }

        var candidateIds = ParsePsCandidates(ps.StdOut);
        if (candidateIds.Count == 0)
        {
            Log.DockerDiscoveryCompleted(_logger, DockerDiscoveryStatus.Available, 0);
            return new DockerDiscoveryResult(DockerDiscoveryStatus.Available, []);
        }

        var inspectArgs = new List<string>(candidateIds.Count + 3)
        {
            "inspect",
            "--format",
            "{{.Id}}\t{{.Name}}\t{{.Config.Image}}\t{{json .NetworkSettings.Ports}}\t{{json .Config.Env}}",
        };
        inspectArgs.AddRange(candidateIds);

        var inspect = await _runner.RunAsync(inspectArgs, cancellationToken).ConfigureAwait(false);
        if (!inspect.ExecutableFound)
        {
            Log.DockerDiscoveryCompleted(_logger, DockerDiscoveryStatus.NotInstalled, 0);
            return new DockerDiscoveryResult(DockerDiscoveryStatus.NotInstalled, [], "Docker CLI was not found on PATH.");
        }

        if (inspect.ExitCode != 0)
        {
            var status = IsDaemonUnavailable(inspect.StdErr) ? DockerDiscoveryStatus.DaemonUnavailable : DockerDiscoveryStatus.Failed;
            Log.DockerDiscoveryCompleted(_logger, status, 0);
            return new DockerDiscoveryResult(
                status,
                [],
                status == DockerDiscoveryStatus.DaemonUnavailable ? "Docker daemon is not running." : "Could not inspect running Docker containers.");
        }

        var containers = ParseInspectOutput(inspect.StdOut);
        Log.DockerDiscoveryCompleted(_logger, DockerDiscoveryStatus.Available, containers.Count);
        return new DockerDiscoveryResult(DockerDiscoveryStatus.Available, containers);
    }

    internal static List<string> ParsePsCandidates(string output)
    {
        var ids = new List<string>();
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var parts = line.Split('\t');
            if (parts.Length < 4 || string.IsNullOrWhiteSpace(parts[0]))
            {
                continue;
            }

            var id = parts[0].Trim();
            var image = parts[2];
            var ports = parts[3];
            if (IsPostgresImage(image) || ports.Contains("5432/tcp", StringComparison.OrdinalIgnoreCase))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    internal static List<DockerPostgresContainer> ParseInspectOutput(string output)
    {
        var containers = new List<DockerPostgresContainer>();
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var parts = line.Split('\t');
            if (parts.Length < 5)
            {
                continue;
            }

            var id = parts[0].Trim();
            var name = parts[1].Trim().TrimStart('/');
            var image = parts[2].Trim();
            var portsJson = parts[3];
            var envJson = parts[4];

            if (!TryExtractPublishedPort(portsJson, IsPostgresImage(image), out var host, out var port))
            {
                continue;
            }

            var (database, username, trustAuth, password) = ExtractContainerEnv(envJson);
            containers.Add(new DockerPostgresContainer(id, name, image, host, port, database, username, trustAuth, password));
        }

        containers.Sort((a, b) => string.Compare(a.ContainerName, b.ContainerName, StringComparison.OrdinalIgnoreCase));
        return containers;
    }

    private static bool IsPostgresImage(string image)
    {
        if (string.IsNullOrWhiteSpace(image))
        {
            return false;
        }

        var lower = image.ToLowerInvariant();
        foreach (var token in KnownImageTokens)
        {
            if (lower.Contains(token, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsDaemonUnavailable(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr))
        {
            return false;
        }

        var lower = stderr.ToLowerInvariant();
        foreach (var marker in DaemonErrorMarkers)
        {
            if (lower.Contains(marker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryExtractPublishedPort(string portsJson, bool isPostgresImage, out string host, out int port)
    {
        host = ConnectionProfile.DefaultLocalHost;
        port = 0;

        if (string.IsNullOrWhiteSpace(portsJson) || portsJson == "null")
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(portsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (doc.RootElement.TryGetProperty("5432/tcp", out var pgBindings)
                && TryReadFirstBinding(pgBindings, out host, out port))
            {
                return true;
            }

            if (isPostgresImage)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Name.EndsWith("/tcp", StringComparison.OrdinalIgnoreCase)
                        && TryReadFirstBinding(prop.Value, out host, out port))
                    {
                        return true;
                    }
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    private static bool TryReadFirstBinding(JsonElement bindings, out string host, out int port)
    {
        host = ConnectionProfile.DefaultLocalHost;
        port = 0;

        if (bindings.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var entry in bindings.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!entry.TryGetProperty("HostPort", out var portProp)
                || !int.TryParse(portProp.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPort)
                || parsedPort is < 1 or > ConnectionValidator.MaxPort)
            {
                continue;
            }

            var rawHost = entry.TryGetProperty("HostIp", out var ipProp) ? ipProp.GetString()?.Trim() : null;
            var candidateHost = string.IsNullOrEmpty(rawHost) || rawHost is "0.0.0.0" or "::"
                ? ConnectionProfile.DefaultLocalHost
                : rawHost;

            if (!ConnectionValidator.IsLocalOrPrivateHost(candidateHost))
            {
                continue;
            }

            host = candidateHost;
            port = parsedPort;
            return true;
        }

        return false;
    }

    // Reads PostgreSQL env vars into memory only. Never log returned passwords or raw inspect output.
    private static (string Database, string Username, bool TrustAuth, string? Password) ExtractContainerEnv(string envJson)
    {
        string? user = null;
        string? database = null;
        string? password = null;
        var trustAuth = false;

        if (!string.IsNullOrWhiteSpace(envJson) && envJson != "null")
        {
            try
            {
                using var doc = JsonDocument.Parse(envJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in doc.RootElement.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String)
                        {
                            continue;
                        }

                        var entry = item.GetString();
                        if (entry is null)
                        {
                            continue;
                        }

                        if (TryReadEnvValue(entry, "POSTGRES_USER=", out var pgUser)
                            || TryReadEnvValue(entry, "POSTGRESQL_USERNAME=", out pgUser)
                            || TryReadEnvValue(entry, "PGUSER=", out pgUser))
                        {
                            user ??= pgUser;
                        }
                        else if (TryReadEnvValue(entry, "POSTGRES_DB=", out var pgDb)
                            || TryReadEnvValue(entry, "POSTGRESQL_DATABASE=", out pgDb)
                            || TryReadEnvValue(entry, "PGDATABASE=", out pgDb))
                        {
                            database ??= pgDb;
                        }
                        else if (TryReadEnvValue(entry, "POSTGRES_PASSWORD=", out var pgPassword)
                            || TryReadEnvValue(entry, "POSTGRESQL_PASSWORD=", out pgPassword)
                            || TryReadEnvValue(entry, "PGPASSWORD=", out pgPassword))
                        {
                            password ??= pgPassword;
                        }
                        else if (TryReadEnvValue(entry, "POSTGRES_HOST_AUTH_METHOD=", out var authMethod))
                        {
                            trustAuth = string.Equals(authMethod, "trust", StringComparison.OrdinalIgnoreCase);
                        }
                        else if (TryReadEnvValue(entry, "ALLOW_EMPTY_PASSWORD=", out var allowEmpty))
                        {
                            trustAuth = trustAuth || string.Equals(allowEmpty, "yes", StringComparison.OrdinalIgnoreCase);
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore malformed env metadata and fall back to PostgreSQL defaults.
            }
        }

        var effectiveUser = user ?? ConnectionProfile.DefaultLocalUser;
        var effectiveDatabase = database ?? user ?? ConnectionProfile.DefaultDatabase;
        return (effectiveDatabase, effectiveUser, trustAuth, password);
    }

    private static bool TryReadEnvValue(string entry, string prefix, out string value)
    {
        if (entry.StartsWith(prefix, StringComparison.Ordinal))
        {
            var raw = entry[prefix.Length..].Trim();
            if (raw.Length > 0)
            {
                value = raw;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private sealed class ProcessDockerCommandRunner : IDockerCommandRunner
    {
        private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(3);

        public async Task<DockerCommandOutput> RunAsync(IReadOnlyList<string> args, CancellationToken cancellationToken)
        {
            var executable = ResolveDockerExecutable();
            if (executable is null)
            {
                return new DockerCommandOutput(false, -1, string.Empty, string.Empty);
            }

            var startInfo = new ProcessStartInfo(executable)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }

            Process? process;
            try
            {
                process = Process.Start(startInfo);
            }
            catch (Win32Exception)
            {
                return new DockerCommandOutput(false, -1, string.Empty, string.Empty);
            }

            if (process is null)
            {
                return new DockerCommandOutput(false, -1, string.Empty, string.Empty);
            }

            using (process)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(CommandTimeout);
                try
                {
                    var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
                    var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
                    await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                    var stdout = await stdoutTask.ConfigureAwait(false);
                    var stderr = await stderrTask.ConfigureAwait(false);
                    return new DockerCommandOutput(true, process.ExitCode, stdout, stderr);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    TryKill(process);
                    return new DockerCommandOutput(true, -1, string.Empty, "Docker command timed out.");
                }
                catch (OperationCanceledException)
                {
                    TryKill(process);
                    throw;
                }
            }
        }

        private static string? ResolveDockerExecutable()
        {
            if (OperatingSystem.IsWindows())
            {
                return "docker";
            }

            // GUI apps on macOS/Linux often miss /usr/local/bin or /opt/homebrew/bin on PATH.
            var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Join(dir, "docker");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            string[] fallbacks = ["/usr/local/bin/docker", "/opt/homebrew/bin/docker", "/usr/bin/docker"];
            foreach (var fallback in fallbacks)
            {
                if (File.Exists(fallback))
                {
                    return fallback;
                }
            }

            return null;
        }

        private static void TryKill(Process process)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // Process already exited.
            }
        }
    }
}
