using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SkiJobControl.Core.Repositories;

/// <summary>
/// A list kept in a JSON file that several processes use at once. Access is serialized with an exclusively opened lock
/// file next to it. A named mutex is not enough: containers sharing the file through a volume each have their own mutex namespace.
/// </summary>
internal sealed class JsonFileStore<T>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    private readonly string _filePath;
    private readonly string _lockPath;

    /// <param name="initial">Content for a file that does not exist yet.</param>
    public JsonFileStore(string filePath, Func<List<T>> initial)
    {
        _filePath = filePath;
        _lockPath = filePath + ".lock";

        // Lets several processes share a file in a folder that does not exist yet (e.g. start_system.bat's shared\).
        if (Path.GetDirectoryName(_filePath) is { Length: > 0 } dir) Directory.CreateDirectory(dir);

        using (AcquireLock())
        {
            if (!File.Exists(_filePath)) Save(initial());
        }
    }

    /// <summary>Runs <paramref name="body"/> on the current content, which nobody else can change meanwhile, and saves it when it says so.</summary>
    public Task<TResult> RunAsync<TResult>(Func<List<T>, (TResult Result, bool Dirty)> body)
    {
        using (AcquireLock())
        {
            var items = JsonSerializer.Deserialize<List<T>>(File.ReadAllText(_filePath), JsonOptions) ?? [];
            var (result, dirty) = body(items);
            if (dirty) Save(items);
            return Task.FromResult(result);
        }
    }

    /// <summary>
    /// Opens the lock file exclusively; closing it, or the death of the process, releases the lock.
    /// The file is never deleted: on Linux another process could then lock the deleted file while a third locks a new one.
    /// </summary>
    private FileStream AcquireLock()
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex)
            {
                // Normally a sharing violation; the inner exception tells when it was something else.
                if (waited.Elapsed > LockTimeout) throw new TimeoutException($"Timed out waiting for lock on {_filePath}", ex);
            }
            Thread.Sleep(Random.Shared.Next(1, 15));
        }
    }

    // Must be called while holding the lock. Write to temp file then replace to avoid torn files.
    private void Save(List<T> items)
    {
        var tmp = _filePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(items, JsonOptions));
        File.Move(tmp, _filePath, overwrite: true);
    }
}
