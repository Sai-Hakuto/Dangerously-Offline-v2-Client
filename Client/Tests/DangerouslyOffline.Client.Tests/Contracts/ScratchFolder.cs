using DangerouslyOffline.Client;

namespace DangerouslyOffline.Client.Tests.Contracts;

/// <summary>
/// A throwaway folder for one test, created below the test output directory and removed with everything in it when
/// the test ends. It can be filled like a journal folder of the game and read back as a commander snapshot.
/// </summary>
internal sealed class ScratchFolder : IDisposable
{
    private static readonly string Parent = Path.Combine(Path.GetFullPath(AppContext.BaseDirectory), "scratch");

    public ScratchFolder()
    {
        Root = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    /// <summary>Absolute path of the folder, without a trailing separator.</summary>
    public string Root { get; }

    /// <summary>Writes <c>Journal.&lt;part&gt;.log</c> with the given lines.</summary>
    public void WriteJournal(string part, string text) => File.WriteAllText(Path.Combine(Root, "Journal." + part + ".log"), text);

    /// <summary>Writes <c>&lt;name&gt;.json</c>, one of the companion files the game keeps next to its journals.</summary>
    public void WriteSidecar(string name, string text) => File.WriteAllText(Path.Combine(Root, name + ".json"), text);

    public Task<CommanderSnapshot> ReadSnapshot() => new JournalSnapshotReader().ReadAsync(Root);

    public void Dispose()
    {
        if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
    }
}
