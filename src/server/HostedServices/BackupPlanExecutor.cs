using System.Security.Cryptography.X509Certificates;
using server.Data;
using server.Models;
using server.Services;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace server.HostedServices;

public class BackupPlanExecutor
{
    private readonly ILogger<BackupPlanExecutor> _logger;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly IWebHostEnvironment _environment;
    private readonly ISecretProtectionService _secretProtection;

    public BackupPlanExecutor(
        ILogger<BackupPlanExecutor> logger,
        IServiceScopeFactory serviceScopeFactory,
        IWebHostEnvironment environment,
        ISecretProtectionService secretProtection)
    {
        _logger = logger;
        _serviceScopeFactory = serviceScopeFactory;
        _environment = environment;
        _secretProtection = secretProtection;
    }

    public async Task<ExecutionResult> ExecuteBackupPlanAsync(BackupPlan backupPlan, bool isAutomatic = true, bool isSimulation = false, Guid? preassignedExecutionId = null)
    {
        Agent? agent = backupPlan.agent;

        if (agent == null)
        {
            _logger.LogError("Backup plan {BackupPlanId} does not have an agent configured", backupPlan.id);
            throw new InvalidOperationException("Backup plan does not have an agent configured");
        }

        if (string.IsNullOrWhiteSpace(agent.rsyncSshKey))
        {
            _logger.LogError("Agent {AgentId} does not have an SSH key configured", agent.id);
            throw new InvalidOperationException("Agent does not have an SSH key configured");
        }
        var sshKeyPath = Path.Combine(Path.GetTempPath(), $"ssh_key_{Guid.NewGuid()}");
        var result = new ExecutionResult();
        Guid executionId = preassignedExecutionId ?? Guid.NewGuid(); // Declare outside try block so it's accessible in catch block

        using (var scope = _serviceScopeFactory.CreateScope())
        {
            var notificationService = scope.ServiceProvider.GetRequiredService<INotificationService>();
            await notificationService.SendBackupStartNotificationAsync(backupPlan, isAutomatic, isSimulation);
        }

        try
        {
            // Normalize SSH key content: convert CRLF to LF, trim whitespace, ensure it ends with newline
            var rawKey = _secretProtection.Unprotect(agent.rsyncSshKey) ?? agent.rsyncSshKey;
            var normalizedKey = NormalizeSshKeyContent(rawKey);
            
            // Write SSH key to temporary file with UTF-8 encoding without BOM
            await File.WriteAllTextAsync(sshKeyPath, normalizedKey, new System.Text.UTF8Encoding(false));
            
            // Set correct permissions (600) for SSH private key
            // SSH requires private keys to have permissions 600 (read/write for owner only)
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                File.SetUnixFileMode(sshKeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            
            // Also use chmod command as a fallback to ensure permissions are correct
            try
            {
                var chmodProcessInfo = new ProcessStartInfo
                {
                    FileName = "/bin/chmod",
                    Arguments = $"600 {sshKeyPath}",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                
                using (var chmodProcess = Process.Start(chmodProcessInfo))
                {
                    if (chmodProcess != null)
                    {
                        await chmodProcess.WaitForExitAsync();
                        if (chmodProcess.ExitCode != 0)
                        {
                            var chmodError = await chmodProcess.StandardError.ReadToEndAsync();
                            _logger.LogWarning("chmod command exited with code {ExitCode}: {Error}", chmodProcess.ExitCode, chmodError);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to execute chmod on SSH key file, but continuing with SetUnixFileMode permissions");
            }

            var startTime = DateTime.UtcNow;
            int? totalFilesToProcess = null;

            // If not a simulation, run dry-run first to get the list of files that will be affected
            if (!isSimulation)
            {
                _logger.LogInformation("Running dry-run to analyze files for backup plan {BackupPlanId}", backupPlan.id);
                
                // Create backup execution for dry-run phase (or reuse preassigned record)
                using (var logScope = _serviceScopeFactory.CreateScope())
                {
                    var logContext = logScope.ServiceProvider.GetRequiredService<LogDbContext>();
                    
                    var existingExecution = await logContext.BackupExecutions.FindAsync(executionId);
                    if (existingExecution == null)
                    {
                        var backupExecution = new BackupExecution
                        {
                            id = executionId,
                            backupPlanId = backupPlan.id,
                            name = $"{backupPlan.name} - Execution",
                            startDateTime = startTime,
                            isAutomatic = isAutomatic,
                            isSimulation = false
                        };
                        logContext.BackupExecutions.Add(backupExecution);
                    }
                    else
                    {
                        existingExecution.startDateTime = startTime;
                    }
                    
                    // Log dry-run start
                    var dryRunStartLog = new LogEntry
                    {
                        id = Guid.NewGuid(),
                        backupPlanId = backupPlan.id,
                        executionId = executionId,
                        datetime = startTime,
                        fileName = "rsync-analyze",
                        filePath = "",
                        action = LogEntry.Action.System.ToString(),
                        reason = "Starting dry-run to analyze directory structure"
                    };
                    logContext.LogEntries.Add(dryRunStartLog);
                    await logContext.SaveChangesAsync();
                }

                // Run dry-run to count files
                totalFilesToProcess = await RunDryRunAndCountFiles(backupPlan, agent, sshKeyPath, executionId);
                
                // Update BackupExecution with total files
                if (totalFilesToProcess.HasValue)
                {
                    using (var logScope = _serviceScopeFactory.CreateScope())
                    {
                        var logContext = logScope.ServiceProvider.GetRequiredService<LogDbContext>();
                        var backupExecution = await logContext.BackupExecutions.FindAsync(executionId);
                        if (backupExecution != null)
                        {
                            backupExecution.totalFilesToProcess = totalFilesToProcess.Value;
                            await logContext.SaveChangesAsync();
                        }
                    }
                    _logger.LogInformation("Dry-run completed. Found {FileCount} files to process", totalFilesToProcess.Value);
                }
            }

            // Build rsync command
            var knownHostsPath = GetKnownHostsPath();
            var processStartInfo = new ProcessStartInfo
            {
                FileName = "rsync",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            
            if (isSimulation)
            {
                processStartInfo.ArgumentList.Add("--dry-run");
            }
            
            processStartInfo.ArgumentList.Add("-avz");
            processStartInfo.ArgumentList.Add("--progress");
            processStartInfo.ArgumentList.Add("--delete");
            processStartInfo.ArgumentList.Add("--itemize-changes");
            processStartInfo.ArgumentList.Add("--stats");
            
            // Build SSH command for -e option
            var sshCommand = $"ssh -i \"{sshKeyPath}\" -p {agent.rsyncPort} -o BatchMode=yes -o StrictHostKeyChecking=accept-new -o UserKnownHostsFile=\"{knownHostsPath}\"";
            processStartInfo.ArgumentList.Add("-e");
            processStartInfo.ArgumentList.Add(sshCommand);
            
            // Ensure destination directory exists on server
            if (!Directory.Exists(backupPlan.destination))
            {
                try
                {
                    Directory.CreateDirectory(backupPlan.destination);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not ensure destination directory exists: {Destination}", backupPlan.destination);
                }
            }

            var sourcePath = await FormatRsyncSourcePathAsync(agent, sshKeyPath, knownHostsPath, backupPlan.source);
            processStartInfo.ArgumentList.Add("--");
            processStartInfo.ArgumentList.Add(sourcePath);
            processStartInfo.ArgumentList.Add(backupPlan.destination);

            var fullCommand = $"rsync {string.Join(" ", processStartInfo.ArgumentList)}";

            _logger.LogInformation("Rsync command: {Command}", fullCommand);
            _logger.LogInformation("Starting rsync execution for backup plan {BackupPlanId} (Simulation: {IsSimulation})", backupPlan.id, isSimulation);

            // Create backup execution and log entries (if not already created)
            if (isSimulation)
            {
                using (var logScope = _serviceScopeFactory.CreateScope())
                {
                    var logContext = logScope.ServiceProvider.GetRequiredService<LogDbContext>();
                    
                    // Create BackupExecution
                    var backupExecution = new BackupExecution
                    {
                        id = executionId,
                        backupPlanId = backupPlan.id,
                        name = $"{backupPlan.name} - Simulation",
                        startDateTime = startTime,
                        isAutomatic = isAutomatic,
                        isSimulation = true
                    };
                    logContext.BackupExecutions.Add(backupExecution);

                    // Log rsync start
                    var startLogEntry = new LogEntry
                    {
                        id = Guid.NewGuid(),
                        backupPlanId = backupPlan.id,
                        executionId = executionId,
                        datetime = startTime,
                        fileName = "rsync-execution",
                        filePath = "",
                        action = LogEntry.Action.System.ToString(),
                        reason = "Starting rsync execution (SIMULARTION)"
                    };
                    logContext.LogEntries.Add(startLogEntry);

                    // Log rsync command
                    var commandLogEntry = new LogEntry
                    {
                        id = Guid.NewGuid(),
                        backupPlanId = backupPlan.id,
                        executionId = executionId,
                        datetime = startTime,
                        fileName = "rsync-command",
                        filePath = fullCommand,
                        action = LogEntry.Action.System.ToString(),
                        reason = "Rsync command executed"
                    };
                    logContext.LogEntries.Add(commandLogEntry);

                    await logContext.SaveChangesAsync();
                }
            }
            else
            {
                // Log actual execution start (dry-run already logged)
                using (var logScope = _serviceScopeFactory.CreateScope())
                {
                    var logContext = logScope.ServiceProvider.GetRequiredService<LogDbContext>();
                    
                    // Log rsync command for actual execution
                    var commandLogEntry = new LogEntry
                    {
                        id = Guid.NewGuid(),
                        backupPlanId = backupPlan.id,
                        executionId = executionId,
                        datetime = DateTime.UtcNow,
                        fileName = "rsync-command",
                        filePath = fullCommand,
                        action = LogEntry.Action.System.ToString(),
                        reason = "Rsync command executed"
                    };
                    logContext.LogEntries.Add(commandLogEntry);
                    
                    // Log actual execution start
                    var startLogEntry = new LogEntry
                    {
                        id = Guid.NewGuid(),
                        backupPlanId = backupPlan.id,
                        executionId = executionId,
                        datetime = DateTime.UtcNow,
                        fileName = "rsync-execution",
                        filePath = "",
                        action = LogEntry.Action.System.ToString(),
                        reason = "Starting actual rsync execution"
                    };
                    logContext.LogEntries.Add(startLogEntry);
                    
                    await logContext.SaveChangesAsync();
                }
            }

            // Execute rsync using processStartInfo constructed above
            using var process = new Process { StartInfo = processStartInfo };
            var outputBuilder = new StringBuilder();
            var errorBuilder = new StringBuilder();
            var logEntriesBatch = new List<LogEntry>();
            var lastSaveTime = DateTime.UtcNow;
            var batchLock = new object();
            var errorLogTasks = new List<Task>();
            var errorTasksLock = new object();
            var hasTransferErrors = false;
            const int BatchSaveIntervalSeconds = 2; // Save logs every 2 seconds
            const int MaxBatchSize = 50; // Save when batch reaches 50 entries
            LogEntry? lastFileEntry = null; // Track last file entry to update with size from progress lines

            process.OutputDataReceived += (sender, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    var line = e.Data;
                    outputBuilder.AppendLine(line);
                    _logger.LogDebug("Rsync output: {Output}", line);

                    // Check if this is a progress line with file size (e.g., "23,286 100% 22.21MB/s 0:00:00")
                    var progressSize = ParseProgressLine(line);
                    if (progressSize.HasValue && lastFileEntry != null)
                    {
                        // Update the last file entry with the size
                        lastFileEntry.size = progressSize.Value;
                        // Don't clear lastFileEntry here - it will be replaced when we see the next file entry
                        return;
                    }

                    // Parse and log file operations in real-time
                    var logEntry = ParseRsyncLine(line, backupPlan.id, executionId, DateTime.UtcNow);
                    if (logEntry != null)
                    {
                        // Track file entries (not directories) for size updates from progress lines
                        if (!logEntry.reason.Contains("directory", StringComparison.OrdinalIgnoreCase) && 
                            !string.IsNullOrEmpty(logEntry.filePath))
                        {
                            lastFileEntry = logEntry;
                        }
                        
                        List<LogEntry>? batchToSave = null;
                        
                        lock (batchLock)
                        {
                            logEntriesBatch.Add(logEntry);
                            
                            var now = DateTime.UtcNow;
                            if (logEntriesBatch.Count >= MaxBatchSize || 
                                (now - lastSaveTime).TotalSeconds >= BatchSaveIntervalSeconds)
                            {
                                batchToSave = new List<LogEntry>(logEntriesBatch);
                                logEntriesBatch.Clear();
                                lastSaveTime = now;
                            }
                        }
                        
                        // Update BackupExecution with current file being processed and progress
                        // Only increment counter for regular files, not directories
                        if (!string.IsNullOrEmpty(logEntry.filePath) && 
                            !logEntry.reason.Contains("directory", StringComparison.OrdinalIgnoreCase))
                        {
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    using var logScope = _serviceScopeFactory.CreateScope();
                                    var logContext = logScope.ServiceProvider.GetRequiredService<LogDbContext>();
                                    
                                    var backupExecution = await logContext.BackupExecutions.FindAsync(executionId);
                                    if (backupExecution != null)
                                    {
                                        backupExecution.currentFileName = logEntry.fileName;
                                        backupExecution.currentFilePath = logEntry.filePath;
                                        backupExecution.currentFileIndex++;
                                        await logContext.SaveChangesAsync();
                                    }
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogWarning(ex, "Failed to update BackupExecution current file");
                                }
                            });
                        }
                        else if (!string.IsNullOrEmpty(logEntry.filePath))
                        {
                            // Update current file info for directories too, but don't increment counter
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    using var logScope = _serviceScopeFactory.CreateScope();
                                    var logContext = logScope.ServiceProvider.GetRequiredService<LogDbContext>();
                                    
                                    var backupExecution = await logContext.BackupExecutions.FindAsync(executionId);
                                    if (backupExecution != null)
                                    {
                                        backupExecution.currentFileName = logEntry.fileName;
                                        backupExecution.currentFilePath = logEntry.filePath;
                                        // Don't increment counter for directories
                                        await logContext.SaveChangesAsync();
                                    }
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogWarning(ex, "Failed to update BackupExecution current file");
                                }
                            });
                        }

                        // Save batch if it's time or batch is full
                        if (batchToSave != null && batchToSave.Count > 0)
                        {
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    using var logScope = _serviceScopeFactory.CreateScope();
                                    var logContext = logScope.ServiceProvider.GetRequiredService<LogDbContext>();
                                    logContext.LogEntries.AddRange(batchToSave);
                                    await logContext.SaveChangesAsync();
                                    _logger.LogDebug("Saved {Count} log entries to database", batchToSave.Count);
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogWarning(ex, "Failed to save log entries batch: {Error}", ex.Message);
                                }
                            });
                        }
                    }
                }
            };

            process.ErrorDataReceived += (sender, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    errorBuilder.AppendLine(e.Data);
                    _logger.LogDebug("Rsync error: {Error}", e.Data);
                    
                    // Log permission denied and other access errors to database in real-time
                    var errorLine = e.Data.Trim();
                    if (errorLine.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) ||
                        errorLine.Contains("failed to open", StringComparison.OrdinalIgnoreCase) ||
                        (errorLine.Contains("opendir") && errorLine.Contains("failed")) ||
                        errorLine.StartsWith("rsync: [sender]") ||
                        errorLine.StartsWith("rsync: [receiver]"))
                    {
                        var saveErrorTask = Task.Run(async () =>
                        {
                            try
                            {
                                using var logScope = _serviceScopeFactory.CreateScope();
                                var logContext = logScope.ServiceProvider.GetRequiredService<LogDbContext>();
                                
                                // Extract file path from quoted path in rsync error (e.g., opendir "..." or send_files failed to open "...")
                                var filePath = "";
                                var fileName = "rsync-error";
                                var match = Regex.Match(errorLine, @"""([^""]+)""");
                                if (match.Success)
                                {
                                    filePath = match.Groups[1].Value;
                                    var extractedName = Path.GetFileName(filePath.TrimEnd('/'));
                                    fileName = string.IsNullOrEmpty(extractedName) ? filePath : extractedName;
                                }
                                
                                var errorLogEntry = new LogEntry
                                {
                                    id = Guid.NewGuid(),
                                    backupPlanId = backupPlan.id,
                                    executionId = executionId,
                                    datetime = DateTime.UtcNow,
                                    fileName = fileName,
                                    filePath = filePath,
                                    action = LogEntry.Action.CopyError.ToString(),
                                    reason = errorLine
                                };
                                logContext.LogEntries.Add(errorLogEntry);
                                await logContext.SaveChangesAsync();
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "Failed to save rsync error log entry");
                            }
                        });

                        lock (errorTasksLock)
                        {
                            hasTransferErrors = true;
                            errorLogTasks.Add(saveErrorTask);
                        }
                    }
                }
            };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            await process.WaitForExitAsync();

            // Wait for any pending stderr error log writes to finish before recording execution completion
            List<Task> pendingErrorTasks;
            lock (errorTasksLock)
            {
                pendingErrorTasks = new List<Task>(errorLogTasks);
            }
            if (pendingErrorTasks.Count > 0)
            {
                await Task.WhenAll(pendingErrorTasks);
            }

            var endTime = DateTime.UtcNow;
            var duration = endTime - startTime;
            var output = outputBuilder.ToString();
            var error = errorBuilder.ToString();

            // Save any remaining log entries in the batch
            List<LogEntry> finalBatch;
            lock (batchLock)
            {
                finalBatch = new List<LogEntry>(logEntriesBatch);
                logEntriesBatch.Clear();
            }
            
            if (finalBatch.Count > 0)
            {
                using var logScope = _serviceScopeFactory.CreateScope();
                var logContext = logScope.ServiceProvider.GetRequiredService<LogDbContext>();
                logContext.LogEntries.AddRange(finalBatch);
                await logContext.SaveChangesAsync();
                _logger.LogDebug("Saved final batch of {Count} log entries to database", finalBatch.Count);
            }

            // Log rsync finish to database
            using (var logScope = _serviceScopeFactory.CreateScope())
            {
                var logContext = logScope.ServiceProvider.GetRequiredService<LogDbContext>();
                
                // Update BackupExecution
                var backupExecution = await logContext.BackupExecutions.FindAsync(executionId);
                if (backupExecution != null)
                {
                    backupExecution.endDateTime = endTime;
                }

                // Log rsync finish
                // Exit code 23 means "Partial transfer due to error" - treat as warning, not failure
                var isPartialTransfer = process.ExitCode == 23;
                var isSuccess = process.ExitCode == 0;
                
                var finishDescription = isSuccess
                    ? $"Rsync finished successfully. Exit code: {process.ExitCode}, Duration: {duration.TotalMilliseconds}ms"
                    : isPartialTransfer
                        ? $"Rsync finished with partial transfer (some files skipped). Exit code: {process.ExitCode}, Duration: {duration.TotalMilliseconds}ms, Error: {error}"
                        : $"Rsync finished with failure. Exit code: {process.ExitCode}, Duration: {duration.TotalMilliseconds}ms, Error: {error}";

                var finishLogEntry = new LogEntry
                {
                    id = Guid.NewGuid(),
                    backupPlanId = backupPlan.id,
                    executionId = executionId,
                    datetime = endTime,
                    fileName = "rsync-finish",
                    filePath = "",
                    action = isSuccess ? LogEntry.Action.System.ToString() : (isPartialTransfer ? LogEntry.Action.System.ToString() : LogEntry.Action.CopyError.ToString()),
                    reason = finishDescription
                };
                logContext.LogEntries.Add(finishLogEntry);

                await logContext.SaveChangesAsync();
            }

            // Exit code 23 means "Partial transfer due to error" - some files couldn't be transferred
            // but the operation completed. Log as warning but don't throw exception.
            if (process.ExitCode == 23)
            {
                _logger.LogWarning("Rsync finished with partial transfer (exit code 23). Some files were skipped due to permission errors. Duration: {Duration}ms, Error: {Error}", 
                    duration.TotalMilliseconds, error);
                // Continue execution - don't throw exception
            }
            else if (process.ExitCode != 0)
            {
                _logger.LogError("Rsync finished with failure. Exit code: {ExitCode}, Duration: {Duration}ms, Error: {Error}", 
                    process.ExitCode, duration.TotalMilliseconds, error);
                throw new Exception($"Rsync failed: {error}");
            }
            else
            {
                _logger.LogInformation("Rsync finished successfully. Exit code: {ExitCode}, Duration: {Duration}ms", 
                    process.ExitCode, duration.TotalMilliseconds);
            }

            // Parse statistics from rsync output
            ParseRsyncStatistics(output, result, duration.TotalSeconds);
            result.ExitCode = process.ExitCode;
            bool recordedTransferErrors;
            lock (errorTasksLock)
            {
                recordedTransferErrors = hasTransferErrors;
            }
            result.HasErrors = process.ExitCode == 23 || recordedTransferErrors;
            if (result.HasErrors)
            {
                result.WarningMessage = !string.IsNullOrWhiteSpace(error)
                    ? error.Trim()
                    : "Some files failed to transfer or were skipped during rsync execution.";
            }

            // Save all rsync statistics to database at the end
            // Include statistics even for partial transfers (exit code 23)
            if (!isSimulation && (process.ExitCode == 0 || process.ExitCode == 23))
            {
                using (var logScope = _serviceScopeFactory.CreateScope())
                {
                    var logContext = logScope.ServiceProvider.GetRequiredService<LogDbContext>();
                    
                    // Save transfer speed
                    if (result.TransferSpeedBytesPerSecond > 0)
                    {
                        var transferSpeedLogEntry = new LogEntry
                        {
                            id = Guid.NewGuid(),
                            backupPlanId = backupPlan.id,
                            executionId = executionId,
                            datetime = endTime,
                            fileName = "rsync-transfer-speed",
                            filePath = "",
                            action = LogEntry.Action.System.ToString(),
                            reason = $"TransferSpeed:{result.TransferSpeedBytesPerSecond}"
                        };
                        logContext.LogEntries.Add(transferSpeedLogEntry);
                    }

                    // Save all rsync statistics as a single log entry
                    var statsLogEntry = new LogEntry
                    {
                        id = Guid.NewGuid(),
                        backupPlanId = backupPlan.id,
                        executionId = executionId,
                        datetime = endTime,
                        fileName = "rsync-stats",
                        filePath = "",
                        action = LogEntry.Action.System.ToString(),
                        reason = $"TotalFiles:{result.TotalFiles}|RegularFiles:{result.RegularFiles}|Directories:{result.Directories}|CreatedFiles:{result.CreatedFiles}|DeletedFiles:{result.DeletedFiles}|TransferredFiles:{result.TransferredFiles}|TotalFileSize:{result.TotalFileSize}|TotalTransferredSize:{result.TotalTransferredSize}|LiteralData:{result.LiteralData}|MatchedData:{result.MatchedData}|FileListSize:{result.FileListSize}|FileListGenerationTime:{result.FileListGenerationTime}|FileListTransferTime:{result.FileListTransferTime}|TotalBytesSent:{result.TotalBytesSent}|TotalBytesReceived:{result.TotalBytesReceived}|TransferSpeed:{result.TransferSpeedBytesPerSecond}|Speedup:{result.Speedup}"
                    };
                    logContext.LogEntries.Add(statsLogEntry);
                    await logContext.SaveChangesAsync();
                }
            }

            // Parse output for simulation mode
            if (isSimulation)
            {
                ParseRsyncOutput(output, result);
            }
            else if (result.HasErrors)
            {
                _logger.LogWarning("Backup completed with errors/partial transfer for backup plan {BackupPlanId} (Exit code: {ExitCode})",
                    backupPlan.id, process.ExitCode);
            }
            else
            {
                _logger.LogInformation("Backup completed successfully for backup plan {BackupPlanId}", backupPlan.id);

                try
                {
                    using var dbScope = _serviceScopeFactory.CreateScope();
                    var dbContext = dbScope.ServiceProvider.GetRequiredService<DBContext>();
                    var planEntity = await dbContext.BackupPlans.FindAsync(backupPlan.id);
                    if (planEntity != null)
                    {
                        planEntity.lastSuccessfulBackupAt = endTime;
                        await dbContext.SaveChangesAsync();
                    }
                }
                catch (Exception dbEx)
                {
                    _logger.LogWarning(dbEx, "Failed to update lastSuccessfulBackupAt for backup plan {BackupPlanId}", backupPlan.id);
                }
            }

            using (var scope = _serviceScopeFactory.CreateScope())
            {
                var notificationService = scope.ServiceProvider.GetRequiredService<INotificationService>();
                await notificationService.SendBackupCompletedNotificationAsync(backupPlan, result, isAutomatic, isSimulation);
            }

            return result;
        }
        catch (Exception ex)
        {
            // Set endDateTime even on failure so status can be determined
            var failureTime = DateTime.UtcNow;
            try
            {
                using (var logScope = _serviceScopeFactory.CreateScope())
                {
                    var logContext = logScope.ServiceProvider.GetRequiredService<LogDbContext>();
                    var backupExecution = await logContext.BackupExecutions.FindAsync(executionId);
                    if (backupExecution != null)
                    {
                        backupExecution.endDateTime = failureTime;
                        await logContext.SaveChangesAsync();
                    }
                }
            }
            catch (Exception logEx)
            {
                _logger.LogWarning(logEx, "Failed to update BackupExecution endDateTime on failure");
            }

            using (var scope = _serviceScopeFactory.CreateScope())
            {
                var notificationService = scope.ServiceProvider.GetRequiredService<INotificationService>();
                await notificationService.SendBackupFailedNotificationAsync(backupPlan, ex.Message, isAutomatic, isSimulation);
            }
            throw;
        }
        finally
        {
            // Clean up temporary SSH key file
            try
            {
                if (File.Exists(sshKeyPath))
                {
                    File.Delete(sshKeyPath);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete temporary SSH key file: {SshKeyPath}", sshKeyPath);
            }
        }
    }

    private string NormalizeSshKeyContent(string sshKeyContent)
    {
        if (string.IsNullOrWhiteSpace(sshKeyContent))
        {
            return sshKeyContent;
        }
        
        // Trim leading and trailing whitespace
        var normalized = sshKeyContent.Trim();
        
        // Replace Windows line endings (CRLF) with Unix line endings (LF)
        normalized = normalized.Replace("\r\n", "\n");
        
        // Replace any remaining carriage returns with newlines
        normalized = normalized.Replace("\r", "\n");
        
        // Ensure the key ends with a newline (SSH keys typically should)
        if (!normalized.EndsWith("\n"))
        {
            normalized += "\n";
        }
        
        return normalized;
    }

    private async Task<int> RunDryRunAndCountFiles(BackupPlan backupPlan, Agent agent, string sshKeyPath, Guid executionId)
    {
        try
        {
            // Build rsync command with --dry-run
            var knownHostsPath = GetKnownHostsPath();
            var processStartInfo = new ProcessStartInfo
            {
                FileName = "rsync",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            processStartInfo.ArgumentList.Add("--dry-run");
            processStartInfo.ArgumentList.Add("-avz");
            processStartInfo.ArgumentList.Add("--delete");
            processStartInfo.ArgumentList.Add("--itemize-changes");
            processStartInfo.ArgumentList.Add("--stats");

            var sshCommand = $"ssh -i \"{sshKeyPath}\" -p {agent.rsyncPort} -o BatchMode=yes -o StrictHostKeyChecking=accept-new -o UserKnownHostsFile=\"{knownHostsPath}\"";
            processStartInfo.ArgumentList.Add("-e");
            processStartInfo.ArgumentList.Add(sshCommand);

            var sourcePath = await FormatRsyncSourcePathAsync(agent, sshKeyPath, knownHostsPath, backupPlan.source);
            processStartInfo.ArgumentList.Add("--");
            processStartInfo.ArgumentList.Add(sourcePath);
            processStartInfo.ArgumentList.Add(backupPlan.destination);

            using var process = new Process { StartInfo = processStartInfo };
            var outputBuilder = new StringBuilder();
            var errorBuilder = new StringBuilder();

            process.OutputDataReceived += (sender, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    outputBuilder.AppendLine(e.Data);
                }
            };

            process.ErrorDataReceived += (sender, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    errorBuilder.AppendLine(e.Data);
                }
            };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            await process.WaitForExitAsync();

            var output = outputBuilder.ToString();
            
            // Parse the output to count files
            // Look for "Number of files:" line in stats and extract regular files count
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                var trimmedLine = line.Trim();
                // Number of files: 201 (reg: 163, dir: 38)
                if (trimmedLine.StartsWith("Number of files:"))
                {
                    // Try to extract regular files count from the detailed format
                    var match = Regex.Match(trimmedLine, @"Number of files:\s+[\d.,]+\s+\(reg:\s+([\d.,]+)");
                    if (match.Success)
                    {
                        var count = ParseNumber(match.Groups[1].Value);
                        _logger.LogInformation("Dry-run found {FileCount} regular files to process", count);
                        return count;
                    }
                    // Fallback to total count if detailed format not available
                    match = Regex.Match(trimmedLine, @"Number of files:\s+([\d.,]+)");
                    if (match.Success)
                    {
                        var count = ParseNumber(match.Groups[1].Value);
                        _logger.LogInformation("Dry-run found {FileCount} files to process (using total count)", count);
                        return count;
                    }
                }
            }
            
            // If stats not found, count from itemize-changes output (only regular files, not directories)
            int fileCount = 0;
            foreach (var line in lines)
            {
                var trimmedLine = line.Trim();
                // Count only regular files (itemType 'f'), not directories ('d')
                // Pattern: >f+++++++++ filepath or <f+++++++++ filepath
                if ((trimmedLine.StartsWith(">f") || trimmedLine.StartsWith("<f") || trimmedLine.StartsWith("*deleting")) &&
                    !trimmedLine.StartsWith("receiving incremental file list") &&
                    !trimmedLine.Contains("Number of") &&
                    !trimmedLine.Contains("Total file size") &&
                    !trimmedLine.Contains("Total transferred file size"))
                {
                    fileCount++;
                }
            }
            
            _logger.LogInformation("Dry-run counted {FileCount} regular files from output", fileCount);
            return fileCount;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error running dry-run: {Error}", ex.Message);
            return 0;
        }
    }

    private static string GetKnownHostsPath()
    {
        var dataDirectory = Path.Combine(Directory.GetCurrentDirectory(), "data");
        if (!Directory.Exists(dataDirectory))
        {
            Directory.CreateDirectory(dataDirectory);
        }
        var knownHostsPath = Path.Combine(dataDirectory, "known_hosts");
        if (!File.Exists(knownHostsPath))
        {
            File.WriteAllText(knownHostsPath, string.Empty);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                try { File.SetUnixFileMode(knownHostsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }
        }
        return knownHostsPath;
    }

    private LogEntry? ParseRsyncLine(string line, Guid backupPlanId, Guid executionId, DateTime timestamp)
    {
        var trimmedLine = line.Trim();
        
        // Skip empty lines, progress lines, and stats lines
        if (string.IsNullOrWhiteSpace(trimmedLine) ||
            trimmedLine.StartsWith("receiving incremental file list") ||
            trimmedLine.StartsWith("Number of files:") ||
            trimmedLine.StartsWith("Number of created files:") ||
            trimmedLine.StartsWith("Number of deleted files:") ||
            trimmedLine.StartsWith("Number of regular files transferred:") ||
            trimmedLine.StartsWith("Total file size:") ||
            trimmedLine.StartsWith("Total transferred file size:") ||
            trimmedLine.StartsWith("Literal data:") ||
            trimmedLine.StartsWith("Matched data:") ||
            trimmedLine.StartsWith("File list size:") ||
            trimmedLine.StartsWith("File list generation time:") ||
            trimmedLine.StartsWith("File list transfer time:") ||
            trimmedLine.StartsWith("Total bytes sent:") ||
            trimmedLine.StartsWith("Total bytes received:") ||
            (trimmedLine.StartsWith("sent") && trimmedLine.Contains("bytes/sec")) ||
            trimmedLine.StartsWith("total size is") ||
            trimmedLine.Contains("%") && trimmedLine.Contains("kB/s") ||
            trimmedLine.StartsWith("Warning:") ||
            trimmedLine.StartsWith("Building file list"))
        {
            return null;
        }
        
        // Parse deletion lines (e.g., "*deleting   license.rtf")
        if (trimmedLine.StartsWith("*deleting"))
        {
            var match = Regex.Match(trimmedLine, @"^\*deleting\s+(.+)$");
            if (match.Success)
            {
                var filePath = match.Groups[1].Value.Trim();
                var fileName = Path.GetFileName(filePath);
                
                return new LogEntry
                {
                    id = Guid.NewGuid(),
                    backupPlanId = backupPlanId,
                    executionId = executionId,
                    datetime = timestamp,
                    fileName = fileName,
                    filePath = filePath,
                    action = LogEntry.Action.Delete.ToString(),
                    reason = "File deleted by rsync"
                };
            }
        }
        
        // Parse itemize-changes lines (e.g., ">f+++++++++ wefwef" or ".d..t...... ./")
        if (trimmedLine.StartsWith(">") || trimmedLine.StartsWith("<") || trimmedLine.StartsWith("."))
        {
            // Skip lines that are just directory timestamp updates (e.g., ".d..t...... ./")
            if (trimmedLine.StartsWith(".") && (trimmedLine.Contains("./") || trimmedLine.TrimEnd() == "."))
            {
                return null;
            }

            // Match pattern: >f+++++++++ filepath or <f+++++++++ filepath or .d..t...... filepath
            var match = Regex.Match(trimmedLine, @"^([<>.])([fdLDS])([.+\-<>chstT]+)\s+(.+)$");
            if (match.Success)
            {
                var direction = match.Groups[1].Value; // '>' receiving, '<' sending, '.' update
                var itemType = match.Groups[2].Value; // 'f' file, 'd' directory, 'L' symlink, etc.
                var flags = match.Groups[3].Value;
                var filePath = match.Groups[4].Value.Trim();
                
                // Skip if path is just "./" or "." or empty
                if (string.IsNullOrWhiteSpace(filePath) || filePath == "./" || filePath == ".")
                {
                    return null;
                }
                
                var fileName = Path.GetFileName(filePath);
                if (string.IsNullOrWhiteSpace(fileName))
                {
                    fileName = filePath;
                }

                // Determine action based on flags
                LogEntry.Action action;
                string reason;

                if (flags.Contains("+++++++++") || flags.Contains("+++++"))
                {
                    // New file/directory
                    action = LogEntry.Action.Copy;
                    reason = itemType == "d" ? "New directory created" : "New file copied";
                }
                else if (flags.Contains(">"))
                {
                    // Size changed
                    action = LogEntry.Action.Copy;
                    reason = "File size changed";
                }
                else if (flags.Contains("c"))
                {
                    // Checksum changed
                    action = LogEntry.Action.Copy;
                    reason = "File checksum changed";
                }
                else if (flags.Contains("t") || flags.Contains("T"))
                {
                    // Timestamp changed
                    action = LogEntry.Action.Copy;
                    reason = "File timestamp updated";
                }
                else if (flags.Contains("h"))
                {
                    // Hard link
                    action = LogEntry.Action.Copy;
                    reason = "Hard link created";
                }
                else if (flags.Contains("s"))
                {
                    // Size changed
                    action = LogEntry.Action.Copy;
                    reason = "File size changed";
                }
                else
                {
                    // Other changes
                    action = LogEntry.Action.Copy;
                    reason = "File updated";
                }

                return new LogEntry
                {
                    id = Guid.NewGuid(),
                    backupPlanId = backupPlanId,
                    executionId = executionId,
                    datetime = timestamp,
                    fileName = fileName,
                    filePath = filePath,
                    action = action.ToString(),
                    reason = reason
                };
            }
        }

        return null;
    }

    private void ParseRsyncOutput(string output, ExecutionResult result)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var items = new List<ExecutionItems>();

        foreach (var line in lines)
        {
            // Parse rsync output lines (e.g., ">f+++++++++ file.txt")
            if (line.StartsWith(">") || line.StartsWith("<"))
            {
                var match = Regex.Match(line, @"^[<>]([fd])([.+\-]+)\s+(.+)$");
                if (match.Success)
                {
                    var itemType = match.Groups[1].Value; // 'f' for file, 'd' for directory
                    var flags = match.Groups[2].Value;
                    var path = match.Groups[3].Value.Trim();

                    var item = new ExecutionItems
                    {
                        FilePath = path,
                        FileName = Path.GetFileName(path),
                        Action = "Copy",
                        Reason = itemType == "d" ? "Directory" : "File"
                    };

                    items.Add(item);
                }
            }
            // Parse deletion lines
            else if (line.Trim().StartsWith("*deleting"))
            {
                var match = Regex.Match(line.Trim(), @"^\*deleting\s+(.+)$");
                if (match.Success)
                {
                    var path = match.Groups[1].Value.Trim();
                    var item = new ExecutionItems
                    {
                        FilePath = path,
                        FileName = Path.GetFileName(path),
                        Action = "Delete",
                        Reason = "File deleted"
                    };
                    items.Add(item);
                }
            }
        }

        result.Items = items;
        result.TotalItems = items.Count;
        result.ItemsToCopy = items.Count(i => i.Action == "Copy");
        result.ItemsToDelete = items.Count(i => i.Action == "Delete");
    }

    private void ParseRsyncStatistics(string output, ExecutionResult result, double durationSeconds)
    {
        result.DurationSeconds = durationSeconds;

        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        foreach (var line in lines)
        {
            var trimmedLine = line.Trim();

            // Number of files: 201 (reg: 163, dir: 38)
            if (trimmedLine.StartsWith("Number of files:"))
            {
                var match = Regex.Match(trimmedLine, @"Number of files:\s+([\d.]+)\s+\(reg:\s+([\d.]+),\s+dir:\s+([\d.]+)\)");
                if (match.Success)
                {
                    result.TotalFiles = ParseNumber(match.Groups[1].Value);
                    result.RegularFiles = ParseNumber(match.Groups[2].Value);
                    result.Directories = ParseNumber(match.Groups[3].Value);
                }
            }
            // Number of created files: 40 (reg: 29, dir: 11) or Number of created files: 1 (reg: 1)
            else if (trimmedLine.StartsWith("Number of created files:"))
            {
                // Try pattern with dir first: "40 (reg: 29, dir: 11)"
                var match = Regex.Match(trimmedLine, @"Number of created files:\s+([\d,]+)\s+\(reg:\s+([\d,]+)(?:,\s+dir:\s+([\d,]+))?\)");
                if (match.Success)
                {
                    result.CreatedFiles = ParseNumber(match.Groups[1].Value);
                }
            }
            // Number of deleted files: 1 (reg: 1)
            else if (trimmedLine.StartsWith("Number of deleted files:"))
            {
                var match = Regex.Match(trimmedLine, @"Number of deleted files:\s+([\d.]+)\s+\(reg:\s+([\d.]+)\)");
                if (match.Success)
                {
                    result.DeletedFiles = ParseNumber(match.Groups[1].Value);
                }
            }
            // Number of regular files transferred: 1
            else if (trimmedLine.StartsWith("Number of regular files transferred:"))
            {
                var match = Regex.Match(trimmedLine, @"Number of regular files transferred:\s+([\d.]+)");
                if (match.Success)
                {
                    result.TransferredFiles = ParseNumber(match.Groups[1].Value);
                }
            }
            // Total file size: 9,682,371 bytes or 42.076.393 bytes (supports both comma and dot as thousands separator)
            else if (trimmedLine.StartsWith("Total file size:"))
            {
                var match = Regex.Match(trimmedLine, @"Total file size:\s+([\d,.]+)\s+bytes");
                if (match.Success)
                {
                    result.TotalFileSize = ParseBytes(match.Groups[1].Value);
                }
            }
            // Total transferred file size: 9,682,371 bytes or 0 bytes
            else if (trimmedLine.StartsWith("Total transferred file size:"))
            {
                var match = Regex.Match(trimmedLine, @"Total transferred file size:\s+([\d,.]+)\s+bytes");
                if (match.Success)
                {
                    result.TotalTransferredSize = ParseBytes(match.Groups[1].Value);
                }
            }
            // Literal data: 9,682,371 bytes or 0 bytes
            else if (trimmedLine.StartsWith("Literal data:"))
            {
                var match = Regex.Match(trimmedLine, @"Literal data:\s+([\d,.]+)\s+bytes");
                if (match.Success)
                {
                    result.LiteralData = ParseBytes(match.Groups[1].Value);
                }
            }
            // Matched data: 0 bytes
            else if (trimmedLine.StartsWith("Matched data:"))
            {
                var match = Regex.Match(trimmedLine, @"Matched data:\s+([\d,.]+)\s+bytes");
                if (match.Success)
                {
                    result.MatchedData = ParseBytes(match.Groups[1].Value);
                }
            }
            // File list size: 1,509 or 4.529
            else if (trimmedLine.StartsWith("File list size:"))
            {
                var match = Regex.Match(trimmedLine, @"File list size:\s+([\d,.]+)");
                if (match.Success)
                {
                    result.FileListSize = ParseBytes(match.Groups[1].Value);
                }
            }
            // File list generation time: 0,001 seconds
            else if (trimmedLine.StartsWith("File list generation time:"))
            {
                var match = Regex.Match(trimmedLine, @"File list generation time:\s+([\d,]+)\s+seconds");
                if (match.Success)
                {
                    result.FileListGenerationTime = ParseDecimal(match.Groups[1].Value);
                }
            }
            // File list transfer time: 0,000 seconds
            else if (trimmedLine.StartsWith("File list transfer time:"))
            {
                var match = Regex.Match(trimmedLine, @"File list transfer time:\s+([\d,]+)\s+seconds");
                if (match.Success)
                {
                    result.FileListTransferTime = ParseDecimal(match.Groups[1].Value);
                }
            }
            // Total bytes sent: 657
            else if (trimmedLine.StartsWith("Total bytes sent:"))
            {
                var match = Regex.Match(trimmedLine, @"Total bytes sent:\s+([\d,.]+)");
                if (match.Success)
                {
                    result.TotalBytesSent = ParseBytes(match.Groups[1].Value);
                }
            }
            // Total bytes received: 6,979,245 or 4.620
            else if (trimmedLine.StartsWith("Total bytes received:"))
            {
                var match = Regex.Match(trimmedLine, @"Total bytes received:\s+([\d,.]+)");
                if (match.Success)
                {
                    result.TotalBytesReceived = ParseBytes(match.Groups[1].Value);
                }
            }
            // sent 90 bytes  received 4.620 bytes  9.420,00 bytes/sec
            else if (trimmedLine.StartsWith("sent") && trimmedLine.Contains("bytes/sec"))
            {
                var match = Regex.Match(trimmedLine, @"sent\s+[\d.]+\s+bytes\s+received\s+[\d.]+\s+bytes\s+([\d.,]+)\s+bytes/sec");
                if (match.Success)
                {
                    result.TransferSpeedBytesPerSecond = ParseDecimal(match.Groups[1].Value);
                }
            }
            // total size is 42.076.393  speedup is 8.933,42
            else if (trimmedLine.StartsWith("total size is") && trimmedLine.Contains("speedup is"))
            {
                var match = Regex.Match(trimmedLine, @"total size is\s+[\d.]+\s+speedup is\s+([\d.,]+)");
                if (match.Success)
                {
                    result.Speedup = ParseDecimal(match.Groups[1].Value);
                }
            }
        }

        // Calculate average speed if not already parsed from output and duration is available
        if (result.TransferSpeedBytesPerSecond == 0 && durationSeconds > 0 && result.TotalTransferredSize > 0)
        {
            result.TransferSpeedBytesPerSecond = result.TotalTransferredSize / durationSeconds;
        }
    }

    private int ParseNumber(string value)
    {
        // Remove thousand separators (both periods and commas) and parse
        var cleaned = value.Replace(".", "").Replace(",", "");
        if (int.TryParse(cleaned, out var result))
        {
            return result;
        }
        return 0;
    }

    private long ParseBytes(string value)
    {
        // Remove thousand separators (both periods and commas) and parse
        // Note: This assumes commas/periods are thousand separators, not decimal points
        var cleaned = value.Replace(".", "").Replace(",", "");
        if (long.TryParse(cleaned, out var result))
        {
            return result;
        }
        return 0;
    }

    private double ParseDecimal(string value)
    {
        // Replace comma with dot for decimal separator and remove thousand separators
        var cleaned = value.Replace(".", "").Replace(",", ".");
        if (double.TryParse(cleaned, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var result))
        {
            return result;
        }
        return 0;
    }

    private long? ParseProgressLine(string line)
    {
        // Parse rsync progress lines like: "23,286 100% 22.21MB/s 0:00:00"
        // or "770,560 100% 81.65MB/s 0:00:00"
        // Format: size percentage speed time
        var trimmedLine = line.Trim();
        
        // Check if this looks like a progress line (contains percentage and speed indicator)
        if (trimmedLine.Contains("%") && (trimmedLine.Contains("MB/s") || trimmedLine.Contains("kB/s") || trimmedLine.Contains("bytes/sec")))
        {
            // Extract the first number (file size)
            var match = Regex.Match(trimmedLine, @"^([\d,.]+)\s+\d+%");
            if (match.Success)
            {
                var sizeStr = match.Groups[1].Value;
                var size = ParseBytes(sizeStr);
                return size > 0 ? size : null;
            }
        }
        
        return null;
    }

    public async Task<ExecutionResult> SimulateBackupPlanAsync(BackupPlan backupPlan)
    {
        return await ExecuteBackupPlanAsync(backupPlan, false, true);
    }

    private async Task<string> FormatRsyncSourcePathAsync(Agent agent, string sshKeyPath, string knownHostsPath, string rawSource)
    {
        var trimmed = rawSource?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
        {
            return $"{agent.rsyncUser}@{agent.hostname}:";
        }

        // If it already ends with a slash, it's explicitly copying directory contents
        if (trimmed.EndsWith('/'))
        {
            return $"{agent.rsyncUser}@{agent.hostname}:{trimmed}";
        }

        // Check if the remote path on the agent is a directory
        bool isDirectory = await CheckIfRemotePathIsDirectoryAsync(agent, sshKeyPath, knownHostsPath, trimmed);
        if (isDirectory)
        {
            trimmed += "/";
            _logger.LogInformation("Normalized remote directory source with trailing slash: {Source}", trimmed);
        }

        return $"{agent.rsyncUser}@{agent.hostname}:{trimmed}";
    }

    private async Task<bool> CheckIfRemotePathIsDirectoryAsync(Agent agent, string sshKeyPath, string knownHostsPath, string remotePath)
    {
        try
        {
            var processStartInfo = new ProcessStartInfo
            {
                FileName = "ssh",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            processStartInfo.ArgumentList.Add("-i");
            processStartInfo.ArgumentList.Add(sshKeyPath);
            processStartInfo.ArgumentList.Add("-p");
            processStartInfo.ArgumentList.Add(agent.rsyncPort.ToString());
            processStartInfo.ArgumentList.Add("-o");
            processStartInfo.ArgumentList.Add("BatchMode=yes");
            processStartInfo.ArgumentList.Add("-o");
            processStartInfo.ArgumentList.Add("StrictHostKeyChecking=accept-new");
            processStartInfo.ArgumentList.Add("-o");
            processStartInfo.ArgumentList.Add($"UserKnownHostsFile={knownHostsPath}");
            processStartInfo.ArgumentList.Add("-o");
            processStartInfo.ArgumentList.Add("ConnectTimeout=5");
            processStartInfo.ArgumentList.Add($"{agent.rsyncUser}@{agent.hostname}");
            processStartInfo.ArgumentList.Add("--");
            processStartInfo.ArgumentList.Add($"test -d \"{remotePath.Replace("\"", "\\\"")}\"");

            using var process = new Process { StartInfo = processStartInfo };
            process.Start();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(cts.Token);

            return process.ExitCode == 0;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to check if remote path {Path} is a directory on agent {Agent}. Falling back to heuristic.", remotePath, agent.hostname);
            return !Path.HasExtension(remotePath);
        }
    }
}
