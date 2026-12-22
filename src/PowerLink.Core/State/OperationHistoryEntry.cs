namespace PowerLink.Core.State;

public enum OperationKind
{
    Clone,
    Junction,
    Dedup,
    HardlinkFile,
    FileLink,
}

public enum OperationEntryPoint
{
    App,
    Cli,
    ShellExt,
    Imported,
}

public enum OperationStatus
{
    Unknown,
    Healthy,
    Dangling,
    PartialBroken,
    Removed,
    AuditOnly,
}

public sealed record OperationStats
{
    public int DirectoriesCreated { get; init; }
    public int FilesLinked { get; init; }
    public int FilesFailed { get; init; }
    public long BytesRecovered { get; init; }
}

public sealed record OperationHistoryEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
    public OperationKind Kind { get; init; }
    public OperationEntryPoint EntryPoint { get; init; }
    public string? Source { get; init; }
    public IReadOnlyList<string>? Sources { get; init; }
    public string? Target { get; init; }
    public OperationStats? Stats { get; init; }
}
