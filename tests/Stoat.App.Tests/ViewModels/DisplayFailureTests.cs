using System.Net.Sockets;
using Stoat.App.ViewModels;
using Stoat.Core.Auth;

namespace Stoat.App.Tests.ViewModels;

public sealed class DisplayFailureTests
{
    [Fact]
    public void Auth_failures_keep_their_real_code()
    {
        var ex = new AuthException(AuthFailureKind.AccessDenied, "AccessDeniedException", "not allowed");
        Assert.Equal("AccessDeniedException: not allowed", Display.Failure(ex));
        Assert.Equal("AccessDeniedException", Display.FailureCode(ex));
        Assert.Equal("not allowed", Display.FailureMessage(ex));
    }

    [Fact]
    public void Socket_errors_carry_the_socket_error_code()
    {
        var text = Display.Failure(new SocketException((int)SocketError.ConnectionRefused));
        Assert.StartsWith("ConnectionRefused: ", text, StringComparison.Ordinal);
    }

    public static TheoryData<Exception> Plain() => new()
    {
        new IOException("locked"),
        new FileNotFoundException("x"),
        new UnauthorizedAccessException("x"),
        new TimeoutException("x"),
        new TaskCanceledException("x"),
        new OperationCanceledException("x"),
        new HttpRequestException("x"),
        new InvalidOperationException("x"),
        new InvalidOperationException(),
    };

    [Theory]
    [MemberData(nameof(Plain))]
    public void Never_shows_a_bare_type_name(Exception ex)
    {
        var text = Display.Failure(ex);
        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.DoesNotContain(ex.GetType().Name, text, StringComparison.Ordinal);
    }

    [Fact]
    public void Io_failures_keep_the_detail()
    {
        Assert.Contains("locked", Display.Failure(new IOException("locked")), StringComparison.Ordinal);
    }
}
