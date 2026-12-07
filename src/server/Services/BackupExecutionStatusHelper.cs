using Microsoft.EntityFrameworkCore;
using server.Data;

namespace server.Services;

/// <summary>
/// Shared helper for resolving finished backup execution statuses from logs.db
/// and backfilling lastSuccessfulBackupAt on BackupPlan records.
/// </summary>
public static class BackupExecutionStatusHelper
{
    public static async Task<Dictionary<Guid, (string Status, int ErrorCount)>> GetFinishedExecutionStatusesAsync(
        LogDbContext logContext,
        IEnumerable<Guid> finishedExecutionIds)
    {
        var ids = finishedExecutionIds.Distinct().ToList();
        var result = new Dictionary<Guid, (string Status, int ErrorCount)>();
        if (ids.Count == 0)
        {
            return result;
        }

        var relevantLogs = await logContext.LogEntries
            .Where(l => ids.Contains(l.executionId) &&
                        (l.fileName == "rsync-finish" || l.action == "CopyError" || l.action == "DeleteError"))
            .Select(l => new { l.executionId, l.fileName, l.action, l.reason, l.datetime })
            .ToListAsync();

        var grouped = relevantLogs.GroupBy(l => l.executionId).ToDictionary(g => g.Key, g => g.ToList());

        foreach (var id in ids)
        {
            if (!grouped.TryGetValue(id, out var logsForExecution))
            {
                result[id] = ("Interrupted", 0);
                continue;
            }

            var finishLog = logsForExecution
                .Where(l => l.fileName == "rsync-finish")
                .OrderByDescending(l => l.datetime)
                .FirstOrDefault();

            var errorCount = logsForExecution
                .Count(l => l.fileName != "rsync-finish" && (l.action == "CopyError" || l.action == "DeleteError"));

            var status = ResolveFinishedStatus(finishLog?.action, finishLog?.reason, errorCount);
            result[id] = (status, errorCount);
        }

        return result;
    }

    public static string ResolveFinishedStatus(string? finishAction, string? finishReason, int errorCount)
    {
        if (string.IsNullOrEmpty(finishAction) || finishAction == "CopyError")
        {
            return "Interrupted";
        }

        var reason = finishReason ?? string.Empty;
        if (reason.Contains("partial transfer", StringComparison.OrdinalIgnoreCase))
        {
            return "CompletedWithErrors";
        }

        if (reason.Contains("finished successfully", StringComparison.OrdinalIgnoreCase))
        {
            return errorCount > 0 ? "CompletedWithErrors" : "Completed";
        }

        return "Interrupted";
    }

    /// <summary>
    /// Backfills lastSuccessfulBackupAt from historical execution logs for plans that don't have it set yet.
    /// </summary>
    public static async Task BackfillLastSuccessfulBackupsAsync(
        DBContext dbContext,
        LogDbContext logContext,
        ILogger? logger = null)
    {
        var plansToBackfill = await dbContext.BackupPlans
            .Where(bp => bp.lastSuccessfulBackupAt == null)
            .ToListAsync();

        if (plansToBackfill.Count == 0)
        {
            return;
        }

        var planIds = plansToBackfill.Select(bp => bp.id).ToList();

        var candidateExecutions = await logContext.BackupExecutions
            .Where(e => planIds.Contains(e.backupPlanId) && !e.isSimulation && e.endDateTime != null)
            .OrderByDescending(e => e.endDateTime)
            .Select(e => new { e.id, e.backupPlanId, e.endDateTime })
            .ToListAsync();

        if (candidateExecutions.Count == 0)
        {
            return;
        }

        var finishedStatuses = await GetFinishedExecutionStatusesAsync(
            logContext,
            candidateExecutions.Select(e => e.id));

        var latestByPlan = new Dictionary<Guid, DateTime>();
        foreach (var exec in candidateExecutions)
        {
            if (latestByPlan.ContainsKey(exec.backupPlanId) || !exec.endDateTime.HasValue)
            {
                continue;
            }

            if (finishedStatuses.TryGetValue(exec.id, out var statusInfo) && statusInfo.Status == "Completed")
            {
                latestByPlan[exec.backupPlanId] = DateTime.SpecifyKind(exec.endDateTime.Value, DateTimeKind.Utc);
            }
        }

        if (latestByPlan.Count == 0)
        {
            return;
        }

        var updatedCount = 0;
        foreach (var plan in plansToBackfill)
        {
            if (latestByPlan.TryGetValue(plan.id, out var lastSuccess))
            {
                plan.lastSuccessfulBackupAt = lastSuccess;
                updatedCount++;
            }
        }

        if (updatedCount > 0)
        {
            await dbContext.SaveChangesAsync();
            logger?.LogInformation("Backfilled lastSuccessfulBackupAt for {Count} backup plan(s) from logs.", updatedCount);
        }
    }
}
