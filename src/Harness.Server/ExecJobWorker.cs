using System.Diagnostics;
using System.Runtime.InteropServices;
using Npgsql;
using NpgsqlTypes;

internal sealed class ExecJobWorker(
    IConfiguration configuration,
    WorkspaceSettings workspaceSettings,
    ExecJobWakeSignal wakeSignal,
    ExecJobCancellationCoordinator cancellationCoordinator,
    DatabaseInitializationReadiness readiness,
    AssistantDeltaBroadcaster deltaBroadcaster,
    ILogger<ExecJobWorker> logger) : BackgroundService
{
    internal const int MaxConcurrency = 2;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required PostgreSQL connection string is missing.");
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var active = new HashSet<Task>();
        try
        {
            await readiness.WaitAsync(stoppingToken);
            await InterruptRunningAsync(stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                active.RemoveWhere(task => task.IsCompleted);
                while (active.Count < MaxConcurrency)
                {
                    var claim = await ClaimAsync(stoppingToken);
                    if (claim is null) break;
                    active.Add(RunObservedAsync(claim, stoppingToken));
                }
                if (active.Count == 0) await wakeSignal.WaitAsync(PollInterval, stoppingToken);
                else await Task.WhenAny(active.Append(Task.Delay(PollInterval, stoppingToken)));
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            await Task.WhenAll(active);
        }
    }

    internal async Task InterruptRunningAsync(CancellationToken token = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            UPDATE exec_jobs SET status = 'interrupted',
                completed_at = GREATEST(clock_timestamp(), started_at),
                error = 'Server restarted while this background command was executing.'
            WHERE status = 'running';
            """, connection);
        await command.ExecuteNonQueryAsync(token);
    }

    internal async Task<JobClaim?> ClaimAsync(CancellationToken token = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var command = new NpgsqlCommand("""
            WITH candidate AS (
                SELECT id FROM exec_jobs WHERE status = 'queued'
                ORDER BY created_at, id FOR UPDATE SKIP LOCKED LIMIT 1
            )
            UPDATE exec_jobs job SET status = 'running', started_at = clock_timestamp()
            FROM candidate WHERE job.id = candidate.id
            RETURNING job.id, job.owner_user_id, job.agent_id, job.conversation_id, job.command,
                      job.timeout_policy, job.timeout_seconds;
            """, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(token);
        JobClaim? claim = await reader.ReadAsync(token)
            ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3),
                reader.GetString(4), reader.GetString(5), reader.GetInt32(6))
            : null;
        await reader.DisposeAsync();
        await transaction.CommitAsync(token);
        if (claim is not null) deltaBroadcaster.NotifyDurableStateChanged(claim.OwnerId, claim.ConversationId);
        return claim;
    }

    internal async Task RunAsync(
        JobClaim claim,
        CancellationToken hostToken = default,
        TimeSpan? timeoutOverride = null)
    {
        using var jobCancellation = cancellationCoordinator.Register(claim.Id, hostToken);
        var jobToken = jobCancellation.Token;
        var stdoutRelative = ExecJobStore.JobOutputPath(claim.ConversationId, claim.Id, "stdout.log");
        var stderrRelative = ExecJobStore.JobOutputPath(claim.ConversationId, claim.Id, "stderr.log");
        string? stdoutPath = null;
        string? stderrPath = null;
        string status;
        int? exitCode = null;
        string? error = null;
        TimeSpan appliedTimeout = default;
        var timeoutWasApplied = false;
        try
        {
            int? timeoutSeconds = timeoutOverride is null ? claim.TimeoutSeconds : null;
            var unlimited = timeoutOverride is null && timeoutSeconds == -1;
            appliedTimeout = timeoutOverride ?? (unlimited ? default : TimeSpan.FromSeconds(timeoutSeconds!.Value));
            timeoutWasApplied = !unlimited;
            using var timeout = timeoutWasApplied ? new CancellationTokenSource(appliedTimeout) : null;
            using var linked = timeout is null
                ? CancellationTokenSource.CreateLinkedTokenSource(jobToken)
                : CancellationTokenSource.CreateLinkedTokenSource(jobToken, timeout.Token);
            var workspace = workspaceSettings.EnsureAgentWorkspace(claim.AgentId);
            _ = ExecJobStore.EnsureJobDirectory(workspace, claim.ConversationId, claim.Id);
            stdoutPath = Path.Combine(workspace, stdoutRelative);
            stderrPath = Path.Combine(workspace, stderrRelative);
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "/usr/bin/setsid",
                    WorkingDirectory = workspace,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                }
            };
            process.StartInfo.ArgumentList.Add("/bin/bash");
            process.StartInfo.ArgumentList.Add("--noprofile"); process.StartInfo.ArgumentList.Add("--norc");
            process.StartInfo.ArgumentList.Add("-c"); process.StartInfo.ArgumentList.Add("umask 022\n" + claim.Command);
            ExecTool.ApplyEnvironment(process.StartInfo, workspace);
            linked.Token.ThrowIfCancellationRequested();
            process.Start(); process.StandardInput.Close();
            await using var stdout = new FileStream(stdoutPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 8192, true);
            await using var stderr = new FileStream(stderrPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 8192, true);
            var copies = Task.WhenAll(
                process.StandardOutput.BaseStream.CopyToAsync(stdout),
                process.StandardError.BaseStream.CopyToAsync(stderr));
            try
            {
                await process.WaitForExitAsync(linked.Token);
                await copies.WaitAsync(linked.Token);
                exitCode = process.ExitCode; status = exitCode == 0 ? "succeeded" : "failed";
            }
            catch (OperationCanceledException)
            {
                KillGroup(process.Id);
                await DrainAfterTerminationAsync(process, copies);
                if (hostToken.IsCancellationRequested) { status = "interrupted"; error = "Server stopped while this background command was executing."; }
                else if (jobToken.IsCancellationRequested) { status = "cancelled"; error = "Background command was cancelled."; }
                else
                {
                    status = "timed_out";
                    error = $"Background command exceeded the configured {ExecTool.FormatTimeout(appliedTimeout)} timeout.";
                }
            }
        }
        catch (OperationCanceledException) when (hostToken.IsCancellationRequested)
        {
            status = "interrupted"; error = "Server stopped while this background command was executing.";
        }
        catch (OperationCanceledException) when (jobToken.IsCancellationRequested)
        {
            status = "cancelled"; error = "Background command was cancelled.";
        }
        catch (OperationCanceledException) when (timeoutWasApplied)
        {
            status = "timed_out";
            error = $"Background command exceeded the configured {ExecTool.FormatTimeout(appliedTimeout)} timeout.";
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Background exec job {JobId} failed", claim.Id);
            status = "execution_failed"; error = Bound(exception.Message, 1000);
        }

        try
        {
            await CompleteAsync(claim, status, exitCode, error, stdoutRelative, stderrRelative,
                stdoutPath is not null && File.Exists(stdoutPath) ? new FileInfo(stdoutPath).Length : 0,
                stderrPath is not null && File.Exists(stderrPath) ? new FileInfo(stderrPath).Length : 0,
                CancellationToken.None);
        }
        finally
        {
            cancellationCoordinator.Complete(claim.Id);
        }
    }

    private async Task RunObservedAsync(JobClaim claim, CancellationToken token)
    {
        try { await RunAsync(claim, token); }
        catch (Exception exception)
        {
            logger.LogError(exception, "Background exec worker task for job {JobId} failed unexpectedly", claim.Id);
        }
    }

    private async Task CompleteAsync(JobClaim claim, string status, int? exitCode, string? error,
        string stdoutPath, string stderrPath, long stdoutBytes, long stderrBytes, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(_connectionString); await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            UPDATE exec_jobs SET status=CASE WHEN status='cancelled' THEN status ELSE @status END,
                completed_at=GREATEST(completed_at, clock_timestamp(), started_at),
                exit_code=CASE WHEN status='cancelled' THEN NULL ELSE @exit END,
                error=CASE WHEN status='cancelled' THEN error ELSE @error END,
                stdout_path=@stdout_path, stderr_path=@stderr_path,
                stdout_bytes=@stdout_bytes, stderr_bytes=@stderr_bytes
            WHERE id=@id AND status IN ('running', 'cancelled') AND started_at IS NOT NULL;
            """, connection);
        command.Parameters.AddWithValue("id", claim.Id); command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("exit", NpgsqlDbType.Integer, (object?)exitCode ?? DBNull.Value);
        command.Parameters.AddWithValue("error", NpgsqlDbType.Text, (object?)error ?? DBNull.Value);
        command.Parameters.AddWithValue("stdout_path", stdoutPath); command.Parameters.AddWithValue("stderr_path", stderrPath);
        command.Parameters.AddWithValue("stdout_bytes", stdoutBytes); command.Parameters.AddWithValue("stderr_bytes", stderrBytes);
        await command.ExecuteNonQueryAsync(token);
        deltaBroadcaster.NotifyDurableStateChanged(claim.OwnerId, claim.ConversationId);
    }

    private static string Bound(string value, int length) => value.Length <= length ? value : value[..length];
    private static async Task DrainAfterTerminationAsync(Process process, Task copies)
    {
        using var drainTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await process.WaitForExitAsync(drainTimeout.Token);
            await copies.WaitAsync(drainTimeout.Token);
        }
        catch (OperationCanceledException) when (drainTimeout.IsCancellationRequested) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }
    private static void KillGroup(int id) { if (id > 0) { _ = kill(-id, 15); Thread.Sleep(100); _ = kill(-id, 9); } }
    [DllImport("libc", SetLastError = true)] private static extern int kill(int pid, int sig);
    internal sealed record JobClaim(
        Guid Id, Guid OwnerId, Guid AgentId, Guid ConversationId, string Command,
        string TimeoutPolicy, int TimeoutSeconds);
}
