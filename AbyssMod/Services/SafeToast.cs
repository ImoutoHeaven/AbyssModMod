#nullable enable

using System.Collections.Concurrent;

namespace AbyssMod.Services;

internal readonly record struct PendingToastMessage(string Title, string Message);

internal static class SafeToast
{
    private static readonly ConcurrentQueue<PendingToastMessage> Queue = new();

    public static void Warn(string title, string message)
    {
        if (string.IsNullOrEmpty(message))
            return;

        Queue.Enqueue(new PendingToastMessage(title ?? string.Empty, message));
    }

    public static bool TryDequeue(out PendingToastMessage toast) => Queue.TryDequeue(out toast);
}
