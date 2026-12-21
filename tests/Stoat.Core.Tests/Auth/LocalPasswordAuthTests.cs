using Stoat.Core.Auth;
using Stoat.Core.Connections;

namespace Stoat.Core.Tests.Auth;

public sealed class LocalPasswordAuthTests
{
    private static readonly ConnectionProfile Local =
        ConnectionProfile.CreateLocalPostgres(EnvironmentKind.Dev, "localhost", 5433, "appdb", "appuser", "Local PG");

    [Fact]
    public void PgPassword_env_var_takes_precedence_over_pgpass()
    {
        var resolver = new PgPassResolver(
            getEnv: key => key == "PGPASSWORD" ? "env-pw" : "/fake/.pgpass",
            fileExists: _ => true,
            readFile: _ => "localhost:5433:appdb:appuser:file-pw",
            hasSafePermissions: _ => true);

        Assert.Equal("env-pw", resolver.Resolve(Local));
    }

    [Fact]
    public void PgPass_matches_wildcards_comments_escapes_and_case_insensitive_host()
    {
        const string content = """
            # comment line
            
            LOCALHOST:5433:other:appuser:wrong
            localhost:*:appdb:appuser:my\:pass\\word
            *:*:*:*:fallback
            """;
        var resolver = new PgPassResolver(
            getEnv: key => key == "PGPASSFILE" ? "/fake/pgpass" : null,
            fileExists: p => p == "/fake/pgpass",
            readFile: _ => content,
            hasSafePermissions: _ => true);

        Assert.Equal(@"my:pass\word", resolver.Resolve(Local));
        Assert.Equal("fallback", resolver.Resolve("127.0.0.1", 5432, "postgres", "postgres"));
    }

    [Fact]
    public void PgPass_ignores_file_with_unsafe_permissions()
    {
        var resolver = new PgPassResolver(
            getEnv: key => key == "PGPASSFILE" ? "/fake/pgpass" : null,
            fileExists: _ => true,
            readFile: _ => "*:*:*:*:secret",
            hasSafePermissions: _ => false);

        Assert.Null(resolver.Resolve(Local));
    }

    [Fact]
    public async Task Local_session_prefers_in_memory_password_and_tracks_state_transitions()
    {
        var store = new InMemoryLocalPasswordStore();
        var pgPass = new PgPassResolver(
            getEnv: key => key == "PGPASSWORD" ? "env-pw" : null,
            fileExists: _ => false);
        await using var session = new LocalPasswordSession(Local, store, pgPass);

        Assert.Equal(TokenState.None, session.Status.State);
        Assert.Equal("env-pw", session.ResolvePassword());

        var states = new List<TokenState>();
        session.StatusChanged += (_, s) => states.Add(s.State);

        session.ReportConnected();
        session.ReportPasswordRequired(new AuthException(AuthFailureKind.PasswordRequired, "28P01", "auth failed"));
        session.ProvidePassword("typed-pw");

        Assert.Equal("typed-pw", session.ResolvePassword());
        var token = await session.GetTokenAsync(TestContext.Current.CancellationToken);
        Assert.Equal("typed-pw", token.Value);

        store.Remove(Local.Id);
        Assert.Equal("env-pw", session.ResolvePassword());
        Assert.Equal(TokenState.None, session.Status.State);
    }

    [Fact]
    public async Task Local_session_throws_password_required_when_no_password_is_available()
    {
        var store = new InMemoryLocalPasswordStore();
        var pgPass = new PgPassResolver(getEnv: _ => null, fileExists: _ => false);
        await using var session = new LocalPasswordSession(Local, store, pgPass);

        var ex = await Assert.ThrowsAsync<AuthException>(() => session.GetTokenAsync(TestContext.Current.CancellationToken));
        Assert.Equal(AuthFailureKind.PasswordRequired, ex.Kind);
    }
}
