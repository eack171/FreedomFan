namespace FanPilot;

/// <summary>Keeps the last few problems so "Copy diagnostics" can show what went wrong.</summary>
public static class ErrorLog
{
    static readonly Queue<string> Items = new();

    public static void Add(string where, Exception ex) => Add($"{where}: {ex.GetType().Name}: {ex.Message}");

    public static void Add(string message)
    {
        lock (Items)
        {
            Items.Enqueue($"{DateTime.Now:HH:mm:ss} {message}");
            while (Items.Count > 25) Items.Dequeue();
        }
    }

    public static string Recent()
    {
        lock (Items) return Items.Count == 0 ? "Recent errors: none" : "Recent errors:\n  " + string.Join("\n  ", Items);
    }
}
