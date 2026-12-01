// Version 0.3.24-preview. Generated, updated and covered 2026-11-29 (Asia/Shanghai).
// LOCAL-WORK / Windows / Codex Desktop / Lumi. Source: synthetic Hermes SQLite turn metadata.
using System.Runtime.InteropServices;
using LumiCompanion.Integration;

namespace LumiCompanion.Diagnostics;

internal static class LocalHermesTaskSourceSelfTest
{
    private const long Now = 1_800_000_000;
    private static readonly DateTimeOffset ClockTime = DateTimeOffset.FromUnixTimeSeconds(Now);

    public static void Run()
    {
        var home = Directory.CreateTempSubdirectory("Lumi-Hermes-db-");
        var profiles = Directory.CreateDirectory(Path.Combine(home.FullName, "profiles"));
        var second = profiles.CreateSubdirectory("test-profile");
        var source = new LocalHermesTaskSource(home.FullName, new FixedClock());
        IReadOnlyList<HermesProfileRead> Read() =>
            source.ReadAsync(CancellationToken.None).GetAwaiter().GetResult();
        try
        {
            Check(Read().Count == 0 && !File.Exists(Path.Combine(home.FullName, "state.db")) &&
                !File.Exists(Path.Combine(second.FullName, "state.db")), "missing profile files are never created");
            using var firstDb = new Fixture(home.FullName);
            string scope = Read().Single(profile => profile.Turns.Count == 0).Scope;
            using var secondDb = new Fixture(second.FullName);
            IReadOnlyList<HermesTurn> DefaultTurns() => Read().Single(profile => profile.Scope == scope).Turns;

            firstDb.Execute($"""
                INSERT INTO sessions(id,source,parent_session_id,archived,ended_at) VALUES
                  ('same','tui',NULL,0,NULL), ('cli','cli',NULL,0,NULL),
                  ('child','tui','same',0,NULL), ('cron','cron',NULL,0,NULL),
                  ('archived','tui',NULL,1,NULL), ('closed','tui',NULL,0,{Now-1}),
                  ('stale','tui',NULL,0,NULL), ('interrupted','tui',NULL,0,NULL);
                INSERT INTO messages VALUES
                  (1,'same','user',{Now-30},NULL,1,0),
                  (2,'child','user',{Now-10},NULL,1,0),
                  (3,'cron','user',{Now-10},NULL,1,0),
                  (4,'archived','user',{Now-10},NULL,1,0),
                  (5,'closed','user',{Now-10},NULL,1,0),
                  (6,'stale','user',{Now-3600},NULL,1,0),
                  (7,'interrupted','user',{Now-10},NULL,1,0),
                  (8,'interrupted','assistant',{Now-5},NULL,1,0),
                  (9,'same','assistant',{Now-26},'stop',0,0),
                  (10,'same','assistant',{Now-25},'stop',1,1),
                  (11,'same','assistant',{Now-24},'tool_calls',1,0),
                  (12,'same','tool',{Now-22}.125,NULL,1,0);
                """);
            var duringTool = DefaultTurns().Single();
            Check(duringTool is { SessionId: "same", TurnId: "1", State: AgentTaskState.Running } &&
                duringTool.At == ClockTime.AddSeconds(-22).AddMilliseconds(125),
                "current root conversation stays active across tools; inactive, old and ambiguous rows stay silent");

            secondDb.Execute($"""
                INSERT INTO sessions(id,source,parent_session_id,archived,ended_at) VALUES ('same','tui',NULL,0,NULL);
                INSERT INTO messages VALUES (1,'same','user',{Now-4},NULL,1,0);
                """);
            Check(Read().Single(profile => profile.Scope != scope).Turns.Single() is
                { SessionId: "same", TurnId: "1", State: AgentTaskState.Running },
                "the same database IDs in two profiles have independent scopes");

            firstDb.Execute($"""
                BEGIN IMMEDIATE;
                INSERT INTO messages VALUES (13,'same','assistant',{Now-18},'stop',1,0);
                """);
            Check(File.Exists(Path.Combine(home.FullName, "state.db-wal")) &&
                DefaultTurns().Single().State == AgentTaskState.Running,
                "uncommitted WAL changes are invisible");
            firstDb.Execute("COMMIT;");
            Check(DefaultTurns().Single() is { TurnId: "1", State: AgentTaskState.Completed },
                "the next poll observes the committed explicit stop");
            firstDb.Execute($"""
                INSERT INTO messages VALUES
                  (14,'same','user',{Now-3},NULL,1,0),
                  (15,'same','assistant',{Now-2},'tool_calls',1,0);
                """);
            var turns = DefaultTurns();
            Check(turns.Count == 2 && turns.Single(t => t.TurnId == "1").State == AgentTaskState.Completed &&
                turns.Single(t => t.TurnId == "14").State == AgentTaskState.Running,
                "a new turn has its own ID while the previous turn remains complete");

            firstDb.Execute($$"""
                INSERT INTO sessions(id,source,parent_session_id,archived,model_config)
                VALUES ('branch','tui','same',0,'{"_branched_from":"same"}');
                INSERT INTO messages VALUES
                    (16,'cli','user',{{Now-3}},NULL,1,0),
                    (17,'branch','user',{{Now-3}},NULL,1,0);
                """);
            Check(DefaultTurns().Count == 2, "copied branch history and CLI runs stay silent");
            firstDb.Execute($"INSERT INTO messages VALUES (18,'branch','assistant',{Now-2},'tool_calls',1,0);");
            Check(DefaultTurns().Single(t => t.SessionId == "branch").State == AgentTaskState.Running,
                "a desktop branch becomes visible on its own tool call");

            // A database with an incompatible schema must not hide its healthy sibling.
            secondDb.Execute("ALTER TABLE messages RENAME TO old_messages;");
            Check(Read().Single().Scope == scope, "schema drift is isolated to one profile");
        }
        finally
        {
            second.Delete();
            profiles.Delete();
            home.Delete();
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ClockTime;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _path;
        private IntPtr _writer;

        public Fixture(string directory)
        {
            _path = Path.Combine(directory, "state.db");
            try
            {
                Check(sqlite3_open_v2(_path, out _writer, 6, IntPtr.Zero) == 0, "open synthetic writer");
                Execute("""
                    PRAGMA journal_mode=WAL;
                    PRAGMA wal_autocheckpoint=0;
                    CREATE TABLE sessions(id TEXT PRIMARY KEY, source TEXT, parent_session_id TEXT, archived INTEGER,
                        ended_at REAL, started_at REAL DEFAULT 1799990000, end_reason TEXT, model_config TEXT);
                    CREATE TABLE messages(id INTEGER PRIMARY KEY, session_id TEXT, role TEXT, timestamp REAL, finish_reason TEXT, active INTEGER, compacted INTEGER);
                    """);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Execute(string sql) =>
            Check(sqlite3_exec(_writer, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) == 0, "execute fixture SQL");

        public void Dispose()
        {
            if (_writer != IntPtr.Zero) sqlite3_close(_writer);
            _writer = IntPtr.Zero;
            foreach (string suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("Hermes session reader: " + description);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        out IntPtr database, int flags, IntPtr vfs);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_exec(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
        IntPtr callback, IntPtr arg, IntPtr error);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close(IntPtr database);
}
