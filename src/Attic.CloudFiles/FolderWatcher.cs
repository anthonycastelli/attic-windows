using Attic.Core.Sync;

namespace Attic.CloudFiles;

/// <summary>Tells the runner which paths changed in the Attic folder. Attic's own changes come
/// through here too; the engine finds nothing to do for them.</summary>
public sealed class FolderWatcher : IDisposable
{
    private readonly FileSystemWatcher watcher;

    public FolderWatcher(LocalTree tree, SyncRunner runner)
    {
        watcher = new FileSystemWatcher(tree.Root)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 64 * 1024,
            // Attributes carry "Always keep on this device" and "Free up space".
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
                | NotifyFilters.Size | NotifyFilters.Attributes,
        };

        void Report(string path)
        {
            if (tree.Relative(path) is { Length: > 0 } relative) runner.Changed(relative);
        }

        watcher.Created += (_, change) => Report(change.FullPath);
        watcher.Changed += (_, change) => Report(change.FullPath);
        watcher.Deleted += (_, change) => Report(change.FullPath);
        watcher.Renamed += (_, change) =>
        {
            // Together, so a rename is never seen as a deletion.
            runner.Changed(new[] { change.OldFullPath, change.FullPath }.Select(tree.Relative).OfType<string>().Where(path => path.Length > 0));
        };
        // Too much at once to keep up with, or the folder went away.
        watcher.Error += (_, _) => runner.LostTrack();
        watcher.EnableRaisingEvents = true;
    }

    public void Dispose() => watcher.Dispose();
}
