using Amazon.Runtime;

namespace Stoat.Data;

internal static class ExceptionChain
{
    public static List<Exception> Flatten(Exception exception, int maxCount = 32)
    {
        var list = new List<Exception>();
        var stack = new Stack<Exception>();
        stack.Push(exception);
        while (stack.Count > 0 && list.Count < maxCount)
        {
            var current = stack.Pop();
            list.Add(current);
            if (current is AggregateException aggregate)
            {
                for (var i = aggregate.InnerExceptions.Count - 1; i >= 0; i--)
                {
                    stack.Push(aggregate.InnerExceptions[i]);
                }
            }
            else if (current.InnerException is { } inner)
            {
                stack.Push(inner);
            }
        }

        return list;
    }

    public static Task<T> ObserveFaults<T>(this Task<T> task)
    {
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task;
    }
}

internal static class AwsCredentialsHelper
{
    private const int MaxChainDepth = 8;

    public static SSOAWSCredentials? FindSsoCredentials(AWSCredentials? credentials)
    {
        var current = credentials;
        for (var depth = 0; depth < MaxChainDepth && current is not null; depth++)
        {
            if (current is SSOAWSCredentials sso)
            {
                return sso;
            }

            if (current is AssumeRoleAWSCredentials assumeRole)
            {
                current = assumeRole.SourceCredentials;
                continue;
            }

            break;
        }

        return null;
    }
}
