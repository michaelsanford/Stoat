using Stoat.Core.Clusters;

namespace Stoat.Core.Tests.Clusters;

public sealed class ClusterArnTests
{
    [Theory]
    [InlineData("arn:aws:dsql:ca-central-1:111122223333:cluster/kfabtwlpgqi2nnpfzrd7xmr4ma", "aws", "ca-central-1")]
    [InlineData("  \"arn:aws:dsql:us-east-1:111122223333:cluster/KFABTWLPGQI2NNPFZRD7XMR4MA\"\n", "aws", "us-east-1")]
    [InlineData("arn:aws-us-gov:dsql:us-gov-west-1:111122223333:cluster/kfabtwlpgqi2nnpfzrd7xmr4ma", "aws-us-gov", "us-gov-west-1")]
    [InlineData("'arn:aws-cn:dsql:cn-north-1:111122223333:cluster/kfabtwlpgqi2nnpfzrd7xmr4ma'", "aws-cn", "cn-north-1")]
    public void Parses_cluster_arns(string text, string partition, string region)
    {
        Assert.True(ClusterArn.TryParse(text, out var arn));
        Assert.Equal(partition, arn.Partition);
        Assert.Equal(region, arn.Region);
        Assert.Equal("111122223333", arn.AccountId);
        Assert.Equal("kfabtwlpgqi2nnpfzrd7xmr4ma", arn.ClusterId);
    }

    [Fact]
    public void Round_trips_to_text()
    {
        const string Text = "arn:aws:dsql:ca-central-1:111122223333:cluster/kfabtwlpgqi2nnpfzrd7xmr4ma";
        Assert.True(ClusterArn.TryParse(Text, out var arn));
        Assert.Equal(Text, arn.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("kfabtwlpgqi2nnpfzrd7xmr4ma")]
    [InlineData("arn:aws:dsql:ca-central-1:111122223333:cluster/")]
    [InlineData("arn:aws:dsql:ca-central-1:1111:cluster/kfabtwlpgqi2nnpfzrd7xmr4ma")]
    [InlineData("arn:aws:rds:ca-central-1:111122223333:cluster/kfabtwlpgqi2nnpfzrd7xmr4ma")]
    [InlineData("arn:aws:dsql:ca-central-1:111122223333:table/kfabtwlpgqi2nnpfzrd7xmr4ma")]
    [InlineData("arn:aws:dsql:central:111122223333:cluster/kfabtwlpgqi2nnpfzrd7xmr4ma")]
    [InlineData("arn:aws:dsql:ca-central-1:111122223333:cluster/kfab-twl")]
    public void Rejects_anything_else(string? text) => Assert.False(ClusterArn.TryParse(text, out _));

    [Theory]
    [InlineData("arn:aws:dsql:ca-central", true)]
    [InlineData("  ARN:aws", true)]
    [InlineData("acme-prod", false)]
    [InlineData(null, false)]
    public void Recognises_a_partial_arn(string? text, bool expected) => Assert.Equal(expected, ClusterArn.LooksLikeArn(text));
}
