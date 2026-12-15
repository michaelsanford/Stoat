using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Time.Testing;
using Stoat.Core.Connections;

namespace Stoat.Core.Tests.Connections;

public sealed partial class JsonConnectionStoreTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 4, 13, 5, 9, 123, TimeSpan.Zero));
    private readonly JsonConnectionStore _store;

    public JsonConnectionStoreTests()
    {
        _store = new JsonConnectionStore(_dir.Path, _time);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Every settable property differs from its default, so the round trip covers all of them.</summary>
    private static ConnectionProfile FullySet => new()
    {
        Id = Guid.Parse("8d3c1a4e-2f6b-4c55-9a77-0b1e2d3f4a5b"),
        Name = "Orders PROD",
        Environment = EnvironmentKind.Prod,
        AwsProfile = "prod-sso",
        Region = "eu-west-2",
        ClusterId = "abcdefghijklmnopqrstuvwxyz",
        Endpoint = "abcdefghijklmnopqrstuvwxyz.dsql.eu-west-2.on.aws",
        RoleKind = DbRoleKind.Custom,
        CustomRole = "app_reader",
        TokenLifetime = TimeSpan.FromMinutes(42),
        ReadOnly = true,
        ConfirmWrites = true,
        AutoSsoSignIn = true,
    };

    public void Dispose()
    {
        _store.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public async Task Load_without_file_returns_empty_and_creates_nothing()
    {
        Assert.Empty(await _store.LoadAsync(Ct));
        Assert.False(Directory.Exists(_dir.Path));
    }

    [Fact]
    public void Sample_sets_every_property_to_a_non_default_value()
    {
        var sample = FullySet;
        foreach (var property in WritableProperties())
        {
            var value = property.GetValue(sample);
            var defaultValue = property.PropertyType.IsValueType ? Activator.CreateInstance(property.PropertyType) : null;
            Assert.False(Equals(value, defaultValue), $"{property.Name} is not set in the sample; add it and to the stored form.");
        }
    }

    [Fact]
    public async Task Save_then_load_round_trips_every_property()
    {
        var second = ConnectionProfile.CreateDefault(EnvironmentKind.Dev, "dev", "us-east-1", "zyxwvutsrqponmlkjihgfedcba", "Dev");

        await _store.SaveAsync([FullySet, second], Ct);
        var loaded = await new JsonConnectionStore(_dir.Path).LoadAsync(Ct);

        Assert.Equal([FullySet, second], loaded);
    }

    [Fact]
    public async Task File_has_schema_version_camel_case_and_string_enums()
    {
        await _store.SaveAsync([FullySet], Ct);

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(_store.FilePath, Ct));
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        var connection = Assert.Single(root.GetProperty("connections").EnumerateArray());
        Assert.Equal("Prod", connection.GetProperty("environment").GetString());
        Assert.Equal("Custom", connection.GetProperty("roleKind").GetString());
        Assert.False(connection.TryGetProperty("host", out _));
        Assert.False(connection.TryGetProperty("dbUser", out _));
        Assert.Equal([_store.FilePath], Directory.GetFiles(_dir.Path));
    }

    [Fact]
    public async Task Serialised_form_has_no_secret_like_field()
    {
        await _store.SaveAsync([FullySet], Ct);

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(_store.FilePath, Ct));
        var names = new List<string>();
        CollectNames(doc.RootElement, names);

        Assert.NotEmpty(names);
        Assert.All(names, name => Assert.False(SecretName().IsMatch(name), $"Field '{name}' looks like a secret."));
    }

    [Fact]
    public async Task Save_replaces_existing_file()
    {
        await _store.SaveAsync([FullySet], Ct);
        await _store.SaveAsync([], Ct);

        Assert.Empty(await _store.LoadAsync(Ct));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{"schemaVersion":1,"connections":null}""")]
    [InlineData("null")]
    public async Task Corrupt_file_reads_empty_and_is_preserved(string content)
    {
        Directory.CreateDirectory(_dir.Path);
        await File.WriteAllTextAsync(_store.FilePath, content, Ct);

        var loaded = await _store.LoadAsync(Ct);

        Assert.Empty(loaded);
        var preserved = Path.Join(_dir.Path, "connections.json.corrupt-20261204T130509123Z");
        Assert.Equal([preserved], Directory.GetFiles(_dir.Path));
        Assert.Equal(content, await File.ReadAllTextAsync(preserved, Ct));
    }

    [Theory]
    [InlineData("""{"name":"missing id"}""")]
    [InlineData("""{"id":"8d3c1a4e-2f6b-4c55-9a77-0b1e2d3f4a5b","name":"x","awsProfile":"p","region":"us-east-1","clusterId":"c","environment":"Moon"}""")]
    [InlineData("null")]
    public async Task A_record_this_version_cannot_read_is_skipped_and_the_file_kept(string bad)
    {
        Directory.CreateDirectory(_dir.Path);
        var content = $$"""
            {"schemaVersion":1,"connections":[
              {{bad}},
              {"id":"1d3c1a4e-2f6b-4c55-9a77-0b1e2d3f4a5b","name":"kept","environment":"Dev","awsProfile":"p","region":"us-east-1","clusterId":"c"}
            ]}
            """;
        await File.WriteAllTextAsync(_store.FilePath, content, Ct);

        var loaded = Assert.Single(await _store.LoadAsync(Ct));

        Assert.Equal("kept", loaded.Name);
        var preserved = Assert.Single(Directory.GetFiles(_dir.Path, "connections.json.corrupt-*"));
        Assert.Equal(content, await File.ReadAllTextAsync(preserved, Ct));
    }

    [Fact]
    public async Task A_file_from_a_newer_version_loads_but_is_never_overwritten()
    {
        Directory.CreateDirectory(_dir.Path);
        const string content = """
            {"schemaVersion":2,"connections":[
              {"id":"1d3c1a4e-2f6b-4c55-9a77-0b1e2d3f4a5b","name":"kept","environment":"Dev","awsProfile":"p","region":"us-east-1","clusterId":"c","future":1}
            ]}
            """;
        await File.WriteAllTextAsync(_store.FilePath, content, Ct);

        var loaded = Assert.Single(await _store.LoadAsync(Ct));
        var refused = await Assert.ThrowsAsync<NewerConnectionsFileException>(() => _store.SaveAsync([loaded], Ct));

        Assert.Equal(2, refused.SchemaVersion);
        Assert.Equal(content, await File.ReadAllTextAsync(_store.FilePath, Ct));
    }

    [Fact]
    public async Task Second_corruption_in_the_same_instant_does_not_overwrite_the_first()
    {
        Directory.CreateDirectory(_dir.Path);
        await File.WriteAllTextAsync(_store.FilePath, "first", Ct);
        await _store.LoadAsync(Ct);
        await File.WriteAllTextAsync(_store.FilePath, "second", Ct);
        await _store.LoadAsync(Ct);

        Assert.Equal(2, Directory.GetFiles(_dir.Path, "connections.json.corrupt-*").Length);
    }

    [Fact]
    public async Task Unknown_fields_and_comments_are_tolerated()
    {
        Directory.CreateDirectory(_dir.Path);
        await File.WriteAllTextAsync(
            _store.FilePath,
            """
            {
              // written by a newer Stoat
              "schemaVersion": 2,
              "futureField": true,
              "connections": [
                { "id": "8d3c1a4e-2f6b-4c55-9a77-0b1e2d3f4a5b", "name": "x", "environment": "Staging", "awsProfile": "p",
                  "region": "us-east-1", "clusterId": "c", "colour": "teal", },
              ],
            }
            """,
            Ct);

        var loaded = Assert.Single(await _store.LoadAsync(Ct));

        Assert.Equal(EnvironmentKind.Staging, loaded.Environment);
        Assert.Equal(ConnectionProfile.DefaultTokenLifetime, loaded.TokenLifetime);
        Assert.True(loaded.AutoSsoSignIn);
    }

    [Fact]
    public async Task Auto_sso_sign_in_false_round_trips()
    {
        var disabled = ConnectionProfile.CreateDefault(EnvironmentKind.Dev, "dev", "us-east-1", "zyxwvutsrqponmlkjihgfedcba", "Dev") with
        {
            AutoSsoSignIn = false,
        };

        await _store.SaveAsync([disabled], Ct);
        var loaded = Assert.Single(await new JsonConnectionStore(_dir.Path).LoadAsync(Ct));

        Assert.False(loaded.AutoSsoSignIn);
    }

    [Fact]
    public async Task Concurrent_saves_are_serialised_and_leave_a_valid_file()
    {
        var saves = Enumerable.Range(0, 20)
            .Select(i => _store.SaveAsync([FullySet with { Name = $"c{i}" }], Ct));

        await Task.WhenAll(saves);

        var loaded = Assert.Single(await _store.LoadAsync(Ct));
        Assert.StartsWith("c", loaded.Name, StringComparison.Ordinal);
        Assert.Equal([_store.FilePath], Directory.GetFiles(_dir.Path));
    }

    [Fact]
    public void For_current_user_uses_the_config_directory()
    {
        using var store = JsonConnectionStore.ForCurrentUser();

        Assert.Equal(Stoat.Core.Settings.AppPaths.ConfigDirectory, store.Directory);
        Assert.Equal(JsonConnectionStore.FileName, Path.GetFileName(store.FilePath));
    }

    [Fact]
    public async Task Unsafe_or_invalid_stored_connections_are_treated_as_corrupt()
    {
        Directory.CreateDirectory(_dir.Path);
        await File.WriteAllTextAsync(
            _store.FilePath,
            """
            {
              "schemaVersion": 1,
              "connections": [
                { "id": "8d3c1a4e-2f6b-4c55-9a77-0b1e2d3f4a5b", "name": "x", "environment": "Prod", "awsProfile": "p",
                  "region": "us-east-1", "clusterId": "c", "endpoint": "bad.host:5432" }
              ]
            }
            """,
            Ct);

        Assert.Empty(await _store.LoadAsync(Ct));
    }

    private static IEnumerable<PropertyInfo> WritableProperties() =>
        typeof(ConnectionProfile).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite);

    private static void CollectNames(JsonElement element, List<string> names)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    names.Add(property.Name);
                    CollectNames(property.Value, names);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectNames(item, names);
                }

                break;
        }
    }

    // tokenLifetime is the one allowed "token" name: it is a duration, not a token.
    [GeneratedRegex("secret|password|passwd|pwd|credential|key|token(?!lifetime$)|signature", RegexOptions.IgnoreCase)]
    private static partial Regex SecretName();
}
