// Version 0.3.23-preview. Generated, updated and covered 2026-11-27 (Asia/Shanghai).
// RAW: user approved local session identifiers, state and times across WorkBuddy workspaces.
// LOCAL-WORK: Codex Desktop / Lumi / Codex. Original source: local WorkBuddy sessions schema.
using System.Runtime.InteropServices;

namespace LumiCompanion.Integration;

public sealed record NativeWorkBuddySession(string SessionId, AgentTaskState State,
    DateTimeOffset UpdatedAt, DateTimeOffset? LastActivityAt);

/// <summary>Reads explicit desktop session states, including committed WAL changes. No turn ledger.</summary>
public sealed class NativeWorkBuddySessionSource
{
    private const int OpenReadOnly = 1, Row = 100, Done = 101;
    private static readonly TimeSpan RunningFreshness = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan TerminalHistory = TimeSpan.FromDays(1);
    private const string Query = """
        SELECT id, status, updated_at, last_activity_at
        FROM sessions
        WHERE deleted_at IS NULL AND typeof(id) = 'text' AND length(id) BETWEEN 1 AND 128
          AND typeof(updated_at) = 'integer' AND updated_at BETWEEN 1 AND ?1
          AND (last_activity_at IS NULL OR
               (typeof(last_activity_at) = 'integer' AND last_activity_at BETWEEN 0 AND ?1))
          AND ((status = 'working' COLLATE NOCASE AND max(updated_at, ifnull(last_activity_at, 0)) >= ?2)
               OR (status COLLATE NOCASE IN ('completed','error') AND updated_at >= ?3))
        ORDER BY (status = 'working' COLLATE NOCASE) DESC, updated_at DESC, id
        LIMIT 256
        """;

    private readonly string _database;
    private readonly TimeProvider _time;

    public NativeWorkBuddySessionSource(string? databasePath = null, TimeProvider? timeProvider = null)
    {
        _database = databasePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".workbuddy", "workbuddy.db");
        _time = timeProvider ?? TimeProvider.System;
    }

    public Task<IReadOnlyList<NativeWorkBuddySession>?> ReadAsync(CancellationToken cancellationToken) =>
        Task.Run(() => Read(cancellationToken), cancellationToken);

    private IReadOnlyList<NativeWorkBuddySession>? Read(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || !File.Exists(_database)) return null;
        IntPtr database = IntPtr.Zero, statement = IntPtr.Zero;
        try
        {
            if (WinSqlite.sqlite3_open_v2(_database, out database, OpenReadOnly, IntPtr.Zero) != 0) return null;
            WinSqlite.sqlite3_busy_timeout(database, 100);
            if (WinSqlite.sqlite3_prepare_v2(database, Query, -1, out statement, IntPtr.Zero) != 0) return null;
            DateTimeOffset now = _time.GetUtcNow();
            if (WinSqlite.sqlite3_bind_int64(statement, 1, now.ToUnixTimeMilliseconds()) != 0 ||
                WinSqlite.sqlite3_bind_int64(statement, 2, (now - RunningFreshness).ToUnixTimeMilliseconds()) != 0 ||
                WinSqlite.sqlite3_bind_int64(statement, 3, (now - TerminalHistory).ToUnixTimeMilliseconds()) != 0) return null;

            // Dispose the cancellation registration before closing its connection.
            using var registration = token.Register(() => WinSqlite.sqlite3_interrupt(database));
            var sessions = new List<NativeWorkBuddySession>();
            int step;
            while ((step = WinSqlite.sqlite3_step(statement)) == Row)
            {
                token.ThrowIfCancellationRequested();
                string? id = Marshal.PtrToStringUTF8(WinSqlite.sqlite3_column_text(statement, 0));
                string? label = Marshal.PtrToStringUTF8(WinSqlite.sqlite3_column_text(statement, 1));
                if (string.IsNullOrWhiteSpace(id) || id.Any(char.IsControl)) continue;
                AgentTaskState state = label?.ToLowerInvariant() switch
                {
                    "working" => AgentTaskState.Running,
                    "completed" => AgentTaskState.Completed,
                    "error" => AgentTaskState.Failed,
                    _ => AgentTaskState.Unknown
                };
                if (state == AgentTaskState.Unknown) continue;
                long activity = WinSqlite.sqlite3_column_int64(statement, 3);
                sessions.Add(new(id, state, DateTimeOffset.FromUnixTimeMilliseconds(WinSqlite.sqlite3_column_int64(statement, 2)),
                    activity > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(activity) : null));
            }
            token.ThrowIfCancellationRequested();
            return step == Done ? sessions : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
        finally
        {
            if (statement != IntPtr.Zero) WinSqlite.sqlite3_finalize(statement);
            if (database != IntPtr.Zero) WinSqlite.sqlite3_close(database);
        }
    }
}
