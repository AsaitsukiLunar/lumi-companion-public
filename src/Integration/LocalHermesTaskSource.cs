// Version 0.3.24-preview. Generated 2026-11-28, updated and covered 2026-11-29 (Asia/Shanghai).
// RAW: user requested desktop Hermes status. LOCAL-WORK: Codex Desktop / Lumi.
// Original sources: installed Hermes turn_context, turn_finalizer and state.db structure.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace LumiCompanion.Integration;

public sealed record HermesTurn(string SessionId, string TurnId, AgentTaskState State, DateTimeOffset At);
public sealed record HermesProfileRead(string Scope, IReadOnlyList<HermesTurn> Turns);

/// <summary>Observes committed turn metadata from native Windows Hermes profile databases.</summary>
public sealed class LocalHermesTaskSource
{
    public const string SourceId = "Hermes";
    private const int OpenReadOnly = 1, Row = 100, Done = 101;
    private static readonly TimeSpan RunningFreshness = TimeSpan.FromMinutes(15);

    // Bound the primary-key scan before filtering. The installed schema only indexes timestamps
    // within a session. Reading the last day by timestamp alone scans the entire message table.
    private const string Query = """
        SELECT m.session_id, m.id, m.role, CAST(m.timestamp * 1000 AS INTEGER),
               m.finish_reason, s.ended_at IS NOT NULL, s.parent_session_id IS NOT NULL
        FROM messages m JOIN sessions s ON s.id = m.session_id
        WHERE m.id > (SELECT ifnull(max(id),0) - 4096 FROM messages)
          AND m.active = 1 AND m.compacted = 0
          AND s.archived = 0 AND s.source IN ('tui','desktop') AND length(s.id) BETWEEN 1 AND 128
          AND CASE WHEN json_valid(s.model_config) THEN json_extract(s.model_config, '$._delegate_from') END IS NULL
          AND (s.parent_session_id IS NULL
               OR CASE WHEN json_valid(s.model_config) THEN json_extract(s.model_config, '$._branched_from') END = s.parent_session_id
               OR EXISTS (SELECT 1 FROM sessions parent WHERE parent.id = s.parent_session_id
                          AND parent.end_reason = 'branched' AND s.started_at >= parent.ended_at))
          AND m.role IN ('user','assistant','tool')
          AND typeof(m.timestamp) IN ('integer','real')
          AND m.timestamp BETWEEN ?1 / 1000.0 AND ?2 / 1000.0
        ORDER BY m.id
        """;

    private readonly string[] _homes;
    private readonly TimeProvider _time;

    public LocalHermesTaskSource(string? home = null, TimeProvider? timeProvider = null)
    {
        if (home is not null)
        {
            _homes = [Path.GetFullPath(home)];
        }
        else
        {
            string defaultHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "hermes");
            string? configured = Environment.GetEnvironmentVariable("HERMES_HOME")?.Trim();
            // Accept absolute drive paths only, so the desktop poll never opens a UNC/remote share.
            if (!string.IsNullOrEmpty(configured) && Path.IsPathFullyQualified(configured) &&
                configured.Length >= 3 && char.IsAsciiLetter(configured[0]) && configured[1] == ':' &&
                !Path.GetInvalidPathChars().Any(configured.Contains))
            {
                string resolved = Path.GetFullPath(configured);
                _homes = [defaultHome, resolved];
            }
            else _homes = [defaultHome];
        }
        _time = timeProvider ?? TimeProvider.System;
    }

    public Task<IReadOnlyList<HermesProfileRead>> ReadAsync(CancellationToken cancellationToken) =>
        Task.Run(() => Read(cancellationToken), cancellationToken);

    private IReadOnlyList<HermesProfileRead> Read(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var results = new List<HermesProfileRead>();
        if (!OperatingSystem.IsWindows()) return results;
        var profiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var home in _homes)
        {
            token.ThrowIfCancellationRequested();
            if (!profiles.Add(Path.TrimEndingDirectorySeparator(home))) continue;
            try
            {
                string parent = Path.Combine(home, "profiles");
                if (Directory.Exists(parent))
                    profiles.UnionWith(Directory.EnumerateDirectories(parent, "*",
                        new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint }));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
        }
        foreach (var profile in profiles)
        {
            token.ThrowIfCancellationRequested();
            string path = Path.Combine(profile, "state.db");
            if (!File.Exists(path)) continue;
            var turns = ReadDatabase(path, token);
            if (turns is null) continue;
            string scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())));
            results.Add(new(scope, turns));
        }
        return results;
    }

    private IReadOnlyList<HermesTurn>? ReadDatabase(string path, CancellationToken token)
    {
        IntPtr database = IntPtr.Zero, statement = IntPtr.Zero;
        try
        {
            if (WinSqlite.sqlite3_open_v2(path, out database, OpenReadOnly, IntPtr.Zero) != 0) return null;
            WinSqlite.sqlite3_busy_timeout(database, 100);
            if (WinSqlite.sqlite3_prepare_v2(database, Query, -1, out statement, IntPtr.Zero) != 0) return null;
            DateTimeOffset now = _time.GetUtcNow();
            if (WinSqlite.sqlite3_bind_int64(statement, 1, now.AddDays(-1).ToUnixTimeMilliseconds()) != 0 ||
                WinSqlite.sqlite3_bind_int64(statement, 2, now.ToUnixTimeMilliseconds()) != 0) return null;

            using var registration = token.Register(() => WinSqlite.sqlite3_interrupt(database));
            var open = new Dictionary<string, HermesTurn>(StringComparer.Ordinal);
            var confirmedBranches = new HashSet<string>(StringComparer.Ordinal);
            var completed = new List<HermesTurn>();
            int step;
            while ((step = WinSqlite.sqlite3_step(statement)) == Row)
            {
                token.ThrowIfCancellationRequested();
                string? session = Marshal.PtrToStringUTF8(WinSqlite.sqlite3_column_text(statement, 0));
                if (string.IsNullOrWhiteSpace(session) || session.Any(char.IsControl)) continue;
                string? role = Marshal.PtrToStringUTF8(WinSqlite.sqlite3_column_text(statement, 2));
                var at = DateTimeOffset.FromUnixTimeMilliseconds(WinSqlite.sqlite3_column_int64(statement, 3));
                bool sessionEnded = WinSqlite.sqlite3_column_int64(statement, 5) != 0;
                bool isBranch = WinSqlite.sqlite3_column_int64(statement, 6) != 0;
                string? finish = Marshal.PtrToStringUTF8(WinSqlite.sqlite3_column_text(statement, 4));
                // Desktop seeds a branch one row at a time, with fresh timestamps and no
                // finish reasons. Only a real assistant response can establish the boundary.
                if (isBranch && role == "assistant" && finish is "tool_calls" or "stop")
                    confirmedBranches.Add(session);
                bool canRun = !sessionEnded && (!isBranch || confirmedBranches.Contains(session));
                if (role == "user")
                {
                    string turnId = WinSqlite.sqlite3_column_int64(statement, 1).ToString(CultureInfo.InvariantCulture);
                    open[session] = new(session, turnId, canRun ? AgentTaskState.Running : AgentTaskState.Unknown, at);
                    continue;
                }
                if (!open.TryGetValue(session, out var current)) continue;
                if (role == "assistant" && finish == "stop")
                {
                    completed.Add(current with { State = AgentTaskState.Completed, At = at });
                    open.Remove(session);
                }
                else if (canRun && (role == "tool" || finish == "tool_calls"))
                {
                    open[session] = current with { State = AgentTaskState.Running, At = at };
                }
                else
                {
                    // Null assistant finish includes interrupted synthetic replies. It cannot
                    // confirm completion. Keep identity for any later explicit stop or tools.
                    open[session] = current with { State = AgentTaskState.Unknown, At = at };
                }
            }
            token.ThrowIfCancellationRequested();
            if (step != Done) return null;
            completed.AddRange(open.Values.Where(turn => turn.State == AgentTaskState.Running && now - turn.At <= RunningFreshness));
            return completed;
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
