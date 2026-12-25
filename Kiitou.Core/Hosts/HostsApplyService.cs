namespace Kiitou.Hosts;

/// <summary>What applying a set of mappings would do, computed without changing anything.</summary>
public sealed record HostsApplyPreview(
    HostsSnapshot Snapshot,
    HostsAnalysis Analysis,
    IReadOnlyList<HostsMapping> Desired,
    string NewText,
    IReadOnlyList<HostsConflict> Conflicts,
    bool ExternalEditDetected)
{
    public bool ChangeNeeded => NewText != Snapshot.Text;
}

public sealed record HostsOperationResult(
    HostsWriteOutcome Outcome,
    string? BackupPath,
    string? NewSha256,
    string? RecordError = null)
{
    /// <summary>Written and confirmed by reading the file back.</summary>
    public bool Succeeded => Outcome is HostsWriteOutcome.Success or HostsWriteOutcome.SuccessFlushFailed;

    /// <summary>The file may have been changed: written, written but unchecked, or not known.</summary>
    public bool MayHaveChanged => Succeeded || Outcome is HostsWriteOutcome.WrittenUnverified or
        HostsWriteOutcome.OutcomeUnknown or HostsWriteOutcome.HelperFailed or HostsWriteOutcome.VerifyFailed;

    /// <summary>The hash of the text Kiitou meant to write.</summary>
    public string? ExpectedSha256 { get; init; }
}

/// <summary>
/// Plans, backs up, performs and verifies changes to the hosts file. Everything except the
/// single write runs without elevation.
/// </summary>
public sealed class HostsApplyService
{
    private readonly HostsFileService _hosts;
    private readonly HostsBackupStore _backups;
    private readonly IHostsWriter _writer;
    private readonly Func<DateTime> _utcNow;

    public HostsApplyService(
        HostsFileService hosts, HostsBackupStore backups, IHostsWriter writer, Func<DateTime>? utcNow = null)
    {
        _hosts = hosts;
        _backups = backups;
        _writer = writer;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public HostsBackupStore Backups => _backups;

    /// <summary>The hosts file this service reads and changes.</summary>
    public string HostsPath => _hosts.HostsPath;

    /// <summary>Reads the hosts file only. Safe to call from any thread.</summary>
    public HostsSnapshot Read() => _hosts.Read();

    /// <summary>Reads the hosts file and reports its managed and unmanaged content.</summary>
    public (HostsSnapshot Snapshot, HostsAnalysis Analysis) Inspect()
    {
        HostsSnapshot snapshot = _hosts.Read();
        return (snapshot, ManagedHostsBlock.Analyze(snapshot.Text));
    }

    /// <param name="desired">The complete set of mappings Kiitou should manage.</param>
    /// <param name="lastWrittenSha256">Hash recorded after Kiitou's previous write, if any.</param>
    public HostsApplyPreview Preview(IReadOnlyList<HostsMapping> desired, string? lastWrittenSha256) =>
        PreviewFrom(_hosts.Read(), desired, lastWrittenSha256);

    /// <summary>The same preview, from a reading already made. Reads nothing.</summary>
    public static HostsApplyPreview PreviewFrom(HostsSnapshot snapshot, IReadOnlyList<HostsMapping> desired, string? lastWrittenSha256)
    {
        HostsAnalysis analysis = ManagedHostsBlock.Analyze(snapshot.Text);
        string newText = ManagedHostsBlock.Apply(snapshot.Text, desired);
        bool externalEdit = !string.IsNullOrEmpty(lastWrittenSha256) &&
            !string.Equals(lastWrittenSha256, snapshot.Sha256, StringComparison.OrdinalIgnoreCase);
        return new HostsApplyPreview(
            snapshot, analysis, desired, newText,
            ManagedHostsBlock.FindConflicts(analysis, desired), externalEdit);
    }

    /// <summary>The hash the file will have once <paramref name="text"/> is written.</summary>
    public static string ShaOf(string text) => HostsFileService.ComputeSha256(HostsFileService.Encode(text));

    /// <summary>Backs up the hosts file, then writes the previewed change.</summary>
    /// <param name="beforeWrite">Called with the hash the file will have, before anything is
    /// written. If it throws an I/O error the hosts file is not touched.</param>
    public HostsOperationResult Apply(HostsApplyPreview preview, Action<string>? beforeWrite = null)
    {
        if (!preview.ChangeNeeded)
            return new HostsOperationResult(HostsWriteOutcome.Success, null, preview.Snapshot.Sha256) { ExpectedSha256 = preview.Snapshot.Sha256 };

        if (BeforeWrite(beforeWrite, ShaOf(preview.NewText)) is { } notStarted) return notStarted;
        HostsBackup backup = _backups.Create(preview.Snapshot, _utcNow());
        HostsWriteOutcome outcome = _writer.Execute(new HostsHelperRequest
        {
            Operation = HostsHelperRequest.ApplyOperation,
            ExpectedSha256 = preview.Snapshot.Sha256,
            Mappings = preview.Desired.ToList()
        });
        return Finish(outcome, backup.Path, preview.NewText);
    }

    /// <summary>Puts a previously saved copy of the hosts file back, after backing up the current one.</summary>
    /// <param name="reviewedSha256">The hash of the hosts file the user saw when agreeing; if the
    /// file has changed since, nothing is written.</param>
    public HostsOperationResult Restore(string backupPath, string? reviewedSha256 = null, Action<string>? beforeWrite = null)
    {
        byte[] bytes = _backups.ReadBytes(backupPath);
        HostsSnapshot current = _hosts.Read();
        if (reviewedSha256 is not null && !string.Equals(current.Sha256, reviewedSha256, StringComparison.OrdinalIgnoreCase))
            return new HostsOperationResult(HostsWriteOutcome.HostsChanged, null, null);
        string restoredText = HostsFileService.Decode(bytes);
        if (restoredText == current.Text)
            return new HostsOperationResult(HostsWriteOutcome.Success, null, current.Sha256) { ExpectedSha256 = current.Sha256 };

        if (BeforeWrite(beforeWrite, ShaOf(restoredText)) is { } notStarted) return notStarted;
        HostsBackup backup = _backups.Create(current, _utcNow());
        HostsWriteOutcome outcome = _writer.Execute(new HostsHelperRequest
        {
            Operation = HostsHelperRequest.RestoreOperation,
            ExpectedSha256 = current.Sha256,
            RestoreContentBase64 = Convert.ToBase64String(bytes)
        });
        return Finish(outcome, backup.Path, restoredText);
    }

    private static HostsOperationResult? BeforeWrite(Action<string>? beforeWrite, string expectedSha256)
    {
        if (beforeWrite is null) return null;
        try
        {
            beforeWrite(expectedSha256);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new HostsOperationResult(HostsWriteOutcome.RecordNotSaved, null, null, ex.Message);
        }
    }

    private HostsOperationResult Finish(HostsWriteOutcome outcome, string backupPath, string expectedText)
    {
        var result = new HostsOperationResult(outcome, backupPath, null) { ExpectedSha256 = ShaOf(expectedText) };
        if (!result.Succeeded) return result;

        // Confirm from the unelevated side that the file really holds what was requested. The write
        // has already happened, so a failed read must not be reported as "nothing changed".
        HostsSnapshot written;
        try
        {
            written = _hosts.Read();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result with { Outcome = HostsWriteOutcome.WrittenUnverified };
        }
        return written.Text == expectedText
            ? result with { NewSha256 = written.Sha256 }
            : result with { Outcome = HostsWriteOutcome.VerifyFailed };
    }

    /// <summary>Chooses in-process writing when already elevated, otherwise the elevated helper.</summary>
    public static IHostsWriter CreateSystemWriter(HostsFileService hosts, string requestDirectory) =>
        Environment.IsPrivilegedProcess ? new DirectHostsWriter(hosts) : new ElevatedHostsWriter(requestDirectory);
}
