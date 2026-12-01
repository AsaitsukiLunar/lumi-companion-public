// Version 0.3.23-preview. Generated, updated and covered 2026-11-27 (Asia/Shanghai).
// LOCAL-WORK: Codex Desktop / Lumi / Codex. Original source: synthetic native session status fixture.
using System.Runtime.InteropServices;
using LumiCompanion.Integration;

namespace LumiCompanion.Diagnostics;

internal static class NativeWorkBuddySessionSourceSelfTest
{
    public static void Run()
    {
        var directory = Directory.CreateTempSubdirectory("Lumi-native-workbuddy-test-");
        string path = Path.Combine(directory.FullName, "fixture.db");
        IntPtr writer = IntPtr.Zero;
        var now = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);
        var source = new NativeWorkBuddySessionSource(path, new FixedClock(now));
        IReadOnlyList<NativeWorkBuddySession>? Read() => source.ReadAsync(CancellationToken.None).GetAwaiter().GetResult();
        void Execute(string sql) => Check(sqlite3_exec(writer, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) == 0,
            "prepare synthetic session data");
        try
        {
            Check(Read() is null && !File.Exists(path), "missing database stays missing");
            Check(sqlite3_open_v2(path, out writer, 6, IntPtr.Zero) == 0, "create synthetic database");
            Execute("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
            Execute("CREATE TABLE sessions(id TEXT PRIMARY KEY, status TEXT, updated_at INTEGER, last_activity_at INTEGER, deleted_at INTEGER);");
            Check(Read() is { Count: 0 }, "readable empty database");
            long ts = now.ToUnixTimeMilliseconds();
            Execute($"""
                INSERT INTO sessions VALUES
                ('new-run','working',{ts},{ts},NULL), ('recent-activity','working',{ts-3600000},{ts},NULL),
                ('expired','working',{ts-3600000},NULL,NULL), ('deleted','working',{ts},NULL,123),
                ('future','working',{ts+1},NULL,NULL), ('archived','archived',{ts},NULL,NULL),
                ('finished','Completed',{ts},NULL,NULL), ('failed','error',{ts},NULL,NULL),
                ('ancient','completed',{ts-90000000},NULL,NULL);
                """);
            Check(File.Exists(path + "-wal"), "WAL writer is live");
            var rows = Read();
            Check(rows is { Count: 4 } && rows.Count(r => r.State == AgentTaskState.Running) == 2 &&
                rows.Any(r => r.SessionId == "finished" && r.State == AgentTaskState.Completed && r.LastActivityAt is null) &&
                rows.Any(r => r.SessionId == "failed" && r.State == AgentTaskState.Failed && r.UpdatedAt == now),
                "map explicit states, apply freshness and deletion filter");
            Execute("BEGIN IMMEDIATE; UPDATE sessions SET status='completed' WHERE id='new-run';");
            Check(Read()?.Single(r => r.SessionId == "new-run").State == AgentTaskState.Running,
                "uncommitted writer changes stay private");
            Execute("COMMIT;");
            Check(Read()?.Single(r => r.SessionId == "new-run").State == AgentTaskState.Completed,
                "committed WAL changes visible to the next read");
            Execute("ALTER TABLE sessions RENAME TO old_sessions;");
            Check(Read() is null, "schema drift means unavailable");
            using var stop = new CancellationTokenSource();
            stop.Cancel();
            bool cancelled = false;
            try { source.ReadAsync(stop.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled, "honor cancellation");
        }
        finally
        {
            if (writer != IntPtr.Zero) sqlite3_close(writer);
            foreach (string suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix);
            directory.Delete();
        }
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("Native WorkBuddy source: " + description);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string filename,
        out IntPtr db, int flags, IntPtr vfs);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
        IntPtr callback, IntPtr arg, IntPtr error);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close(IntPtr db);
}
