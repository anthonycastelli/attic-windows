namespace Attic.Core;

/// <summary>A small log file for problems nobody sees. Names of files may be in it, so it stays
/// on this PC.</summary>
public static class Log
{
    private const long MaxSize = 2_000_000;
    private static readonly Lock Gate = new();
    private static string? path;

    public static void Open(string directory)
    {
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, "attic.log");
    }

    public static void Error(string what, Exception? error = null) => Write($"ERROR {what}{(error is null ? "" : $": {error}")}");
    public static void Info(string what) => Write($"INFO {what}");

    private static void Write(string line)
    {
        if (path is null) return;
        lock (Gate)
        {
            try
            {
                if (new FileInfo(path) is { Exists: true, Length: > MaxSize }) File.Move(path, path + ".old", overwrite: true);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {line}{Environment.NewLine}");
            }
            catch (IOException) { }
        }
    }
}
