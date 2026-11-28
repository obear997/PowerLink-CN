using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PowerLink.Core.Models;
using PowerLink.Core.Native;
using PowerLink.Core.Scanning;

namespace PowerLink.Core.Dedup;

public class DedupExecutor
{
    private readonly ILogger<DedupExecutor> _logger;
    private readonly Action<string, string> _createHardLink;

    public DedupExecutor(
        ILogger<DedupExecutor>? logger = null,
        Action<string, string>? createHardLink = null)
    {
        _logger = logger ?? NullLogger<DedupExecutor>.Instance;
        _createHardLink = createHardLink ?? Win32Hardlink.CreateHardLink;
    }

    public Task<DedupExecutionResult> ExecuteAsync(
        DedupPlan plan,
        CancellationToken cancellationToken = default,
        IProgress<ScanProgress>? progress = null,
        DedupExecutorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(plan);

        // File.Delete + CreateHardLink are blocking Win32 calls. Running the
        // loop inline on an async-over-sync method kept it pinned to the
        // caller's thread (the WinUI UI thread for DedupPage), freezing the
        // window for the duration of the plan. Task.Run moves the whole pass
        // to the thread pool so the UI thread stays responsive.
        return Task.Run(() => ExecutePlanAsync(
            plan, options ?? new DedupExecutorOptions(), cancellationToken, progress));
    }

    private async Task<DedupExecutionResult> ExecutePlanAsync(
        DedupPlan plan,
        DedupExecutorOptions options,
        CancellationToken cancellationToken,
        IProgress<ScanProgress>? progress)
    {
        var failures = new List<DedupFailure>();
        var successCount = 0;
        var alreadyLinkedCount = 0;
        long bytesRecovered = 0;
        var wasCancelled = false;

        try
        {
            for (var i = 0; i < plan.Actions.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var action = plan.Actions[i];

                try
                {
                    var outcome = await VerifyActionAsync(action, options, cancellationToken)
                        .ConfigureAwait(false);

                    if (outcome == VerifyOutcome.AlreadyLinked)
                    {
                        alreadyLinkedCount++;
                        _logger.LogDebug(
                            "Skipping action: {Duplicate} already hardlinked to {Canonical}",
                            action.DuplicatePath, action.CanonicalPath);
                    }
                    else
                    {
                        ReplaceWithHardLink(action);
                        successCount++;
                        bytesRecovered += action.SizeBytes;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Dedup action failed: {Duplicate} -> {Canonical}",
                        action.DuplicatePath, action.CanonicalPath);
                    failures.Add(new DedupFailure
                    {
                        DuplicatePath = action.DuplicatePath,
                        CanonicalPath = action.CanonicalPath,
                        Reason = ex.Message,
                    });
                }

                progress?.Report(new ScanProgress
                {
                    Phase = ScanPhase.Executing,
                    FilesProcessed = i + 1,
                    TotalFiles = plan.Actions.Count,
                    BytesProcessed = bytesRecovered,
                    TotalBytes = plan.TotalBytesToRecover,
                    CurrentFile = action.DuplicatePath,
                });
            }
        }
        catch (OperationCanceledException)
        {
            wasCancelled = true;
        }

        return new DedupExecutionResult
        {
            SuccessCount = successCount,
            FailureCount = failures.Count,
            AlreadyLinkedCount = alreadyLinkedCount,
            BytesRecovered = bytesRecovered,
            Failures = failures,
            WasCancelled = wasCancelled,
        };
    }

    // Atomic-ish replace: rename duplicate to a stage path (NTFS metadata-only,
    // near-instant), create the hardlink at the original path, then delete the
    // stage. If hardlink fails, rename the stage back so the user's file is
    // never lost. If even that restore fails, escalate loudly with the stage
    // path so the data is recoverable manually.
    private void ReplaceWithHardLink(DedupAction action)
    {
        var stagePath = action.DuplicatePath + ".pl-stage-" + Guid.NewGuid().ToString("N");
        File.Move(action.DuplicatePath, stagePath);

        try
        {
            _createHardLink(action.DuplicatePath, action.CanonicalPath);
        }
        catch (Exception linkEx)
        {
            try
            {
                File.Move(stagePath, action.DuplicatePath);
            }
            catch (Exception restoreEx)
            {
                _logger.LogCritical(restoreEx,
                    "CRITICAL: hardlink failed AND restore failed. " +
                    "Original duplicate data is preserved at stage path {StagePath}; " +
                    "{Duplicate} no longer exists. Recover manually.",
                    stagePath, action.DuplicatePath);
                throw new AggregateException(
                    $"创建硬链接失败，且从暂存路径恢复也失败。" +
                    $"重复文件数据已保留在：{stagePath}",
                    linkEx, restoreEx);
            }

            _logger.LogError(linkEx,
                "Hardlink creation failed; duplicate restored at {Duplicate}. " +
                "Canonical is intact at {Canonical}.",
                action.DuplicatePath, action.CanonicalPath);
            throw;
        }

        try
        {
            File.Delete(stagePath);
        }
        catch (Exception cleanupEx)
        {
            // Hardlink is in place — dedup itself succeeded. Stage cleanup
            // failed (AV lock, etc.); leaves litter but not data loss.
            _logger.LogWarning(cleanupEx,
                "Hardlink succeeded but stage file cleanup failed at {StagePath}. " +
                "Safe to delete manually.",
                stagePath);
        }
    }

    private enum VerifyOutcome { Proceed, AlreadyLinked }

    // Tiered verification before deleting a duplicate:
    //   1. Hard identity checks on both files (existence, size, volume serial,
    //      NTFS file index). Catches "file replaced under our path".
    //   2. Soft mtime check — if either file's mtime drifted from the scan
    //      snapshot, re-hash that file and compare against the recorded hash.
    //   3. AlwaysVerifyContent forces the re-hash regardless of mtime — opt-in
    //      paranoid mode for environments where mtime can't be trusted.
    // If the duplicate already shares its physical file with the canonical
    // (e.g. someone hardlinked them between scan and apply), the action is a
    // no-op rather than a delete-and-relink.
    private static async Task<VerifyOutcome> VerifyActionAsync(
        DedupAction action,
        DedupExecutorOptions options,
        CancellationToken cancellationToken)
    {
        var canonSnap = action.CanonicalSnapshot;
        var dupSnap = action.DuplicateSnapshot;

        if (!File.Exists(action.CanonicalPath))
            throw new FileNotFoundException(
                $"保留文件不存在：{action.CanonicalPath}", action.CanonicalPath);

        var canonInfo = Win32Hardlink.GetFileInformation(action.CanonicalPath);
        if (canonInfo.SizeBytes != action.SizeBytes)
            throw new InvalidOperationException(
                $"保留文件大小不匹配（{action.CanonicalPath}）：" +
                $"预期 {action.SizeBytes}，实际 {canonInfo.SizeBytes}");

        if (canonInfo.VolumeSerialNumber != canonSnap.VolumeSerialNumber)
            throw new InvalidOperationException(
                $"保留文件所在卷已变化（{action.CanonicalPath}）：" +
                $"预期序列号 {canonSnap.VolumeSerialNumber}，实际 {canonInfo.VolumeSerialNumber}");
        if (canonInfo.FileIndex != canonSnap.FileIndex)
            throw new InvalidOperationException(
                $"保留文件已被替换（{action.CanonicalPath}）：NTFS 文件索引已变化");

        if (!File.Exists(action.DuplicatePath))
            throw new FileNotFoundException(
                $"重复文件不存在：{action.DuplicatePath}", action.DuplicatePath);

        var dupInfo = Win32Hardlink.GetFileInformation(action.DuplicatePath);

        // Same physical file — desired end state already reached.
        if (dupInfo.VolumeSerialNumber == canonInfo.VolumeSerialNumber &&
            dupInfo.FileIndex == canonInfo.FileIndex)
            return VerifyOutcome.AlreadyLinked;

        if (dupInfo.SizeBytes != dupSnap.SizeBytes)
            throw new InvalidOperationException(
                $"重复文件大小已变化（{action.DuplicatePath}）：" +
                $"预期 {dupSnap.SizeBytes}，实际 {dupInfo.SizeBytes}");
        if (dupInfo.VolumeSerialNumber != dupSnap.VolumeSerialNumber)
            throw new InvalidOperationException(
                $"重复文件所在卷已变化（{action.DuplicatePath}）：" +
                $"预期序列号 {dupSnap.VolumeSerialNumber}，实际 {dupInfo.VolumeSerialNumber}");
        if (dupInfo.FileIndex != dupSnap.FileIndex)
            throw new InvalidOperationException(
                $"重复文件已被替换（{action.DuplicatePath}）：NTFS 文件索引已变化");

        var canonMtimeChanged = canonInfo.LastWriteTimeUtc != canonSnap.LastWriteTimeUtc;
        var dupMtimeChanged = dupInfo.LastWriteTimeUtc != dupSnap.LastWriteTimeUtc;

        if (options.AlwaysVerifyContent || canonMtimeChanged)
        {
            var actualHash = await HashCalculator.ComputeHashAsync(
                action.CanonicalPath, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actualHash, action.Hash, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"保留文件内容已变化（{action.CanonicalPath}）：" +
                    "哈希与扫描时的值不再一致");
        }

        if (options.AlwaysVerifyContent || dupMtimeChanged)
        {
            var actualHash = await HashCalculator.ComputeHashAsync(
                action.DuplicatePath, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actualHash, action.Hash, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"重复文件内容已变化（{action.DuplicatePath}）：" +
                    "哈希与扫描时的值不再一致");
        }

        return VerifyOutcome.Proceed;
    }
}
