using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Stoat.Core.Clusters;

/// <summary>
/// A DSQL cluster ARN, <c>arn:&lt;partition&gt;:dsql:&lt;region&gt;:&lt;account&gt;:cluster/&lt;id&gt;</c>, for example
/// <c>arn:aws:dsql:ca-central-1:111122223333:cluster/kfabtwlpgqi2nnpfzrd7xmr4ma</c>.
/// </summary>
/// <param name="Partition">The AWS partition: <c>aws</c>, <c>aws-cn</c> or <c>aws-us-gov</c>.</param>
/// <param name="Region">The cluster's region.</param>
/// <param name="AccountId">The 12-digit account that owns the cluster.</param>
/// <param name="ClusterId">The cluster identifier.</param>
public sealed partial record ClusterArn(string Partition, string Region, string AccountId, string ClusterId)
{
    /// <summary>The ARN text.</summary>
    public override string ToString() => $"arn:{Partition}:dsql:{Region}:{AccountId}:cluster/{ClusterId}";

    /// <summary>
    /// Reads a cluster ARN from pasted text. Surrounding whitespace and quotes are ignored; the identifier is
    /// lower-cased, as DSQL identifiers are.
    /// </summary>
    public static bool TryParse([NotNullWhen(true)] string? text, [NotNullWhen(true)] out ClusterArn? arn)
    {
        arn = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var match = Shape().Match(text.Trim().Trim('"', '\'', '`').Trim());
        if (!match.Success)
        {
            return false;
        }

        arn = new ClusterArn(
            match.Groups["partition"].Value,
            match.Groups["region"].Value,
            match.Groups["account"].Value,
            match.Groups["id"].Value.ToLowerInvariant());
        return true;
    }

    /// <summary>Whether <paramref name="text"/> starts like an ARN, so a half-pasted one can be reported as invalid.</summary>
    public static bool LooksLikeArn(string? text) =>
        text is not null && text.TrimStart().StartsWith("arn:", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(
        @"^arn:(?<partition>aws(-cn|-us-gov)?):dsql:(?<region>[a-z]{2}(-[a-z]+)+-\d{1,2}):(?<account>\d{12}):cluster/(?<id>[A-Za-z0-9]{1,64})$",
        RegexOptions.CultureInvariant)]
    private static partial Regex Shape();
}
