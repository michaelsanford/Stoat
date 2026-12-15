using Stoat.Core.Auth;

namespace Stoat.Core.Tests.Auth;

public sealed class SsoVerificationUriTests
{
    [Theory]
    [InlineData("https://device.sso.ca-central-1.amazonaws.com/?user_code=ABCD-EFGH")]
    [InlineData("https://device.sso.us-gov-west-1.amazonaws.com/")]
    [InlineData("https://device.sso.cn-north-1.amazonaws.com.cn/")]
    [InlineData("https://acme.awsapps.com/start/#/device")]
    [InlineData("https://signin.aws/")]
    public void Aws_https_hosts_are_safe(string raw)
    {
        Assert.True(SsoVerificationUri.IsSafe(raw, out var uri));
        Assert.Equal(raw, uri.OriginalString);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://device.sso.ca-central-1.amazonaws.com/")]
    [InlineData("https://evil.example.com/")]
    [InlineData("https://amazonaws.com.evil.example/")]
    [InlineData("https://user:pass@device.sso.ca-central-1.amazonaws.com/")]
    [InlineData("https://device.sso.ca-central-1.amazonaws.com:8443/")]
    [InlineData("https://52.94.1.1/")]
    [InlineData("file:///etc/passwd")]
    [InlineData("javascript:alert(1)")]
    public void Anything_else_is_refused(string? raw) => Assert.False(SsoVerificationUri.IsSafe(raw, out _));
}
