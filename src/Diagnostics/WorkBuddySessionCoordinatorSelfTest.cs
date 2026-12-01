// Version 0.3.23-preview. Generated, updated and covered 2026-11-27 (Asia/Shanghai).
// LOCAL-WORK | Windows / Codex Desktop / Lumi. Sources: user-authorized WorkBuddy
// session statuses, workspace turn bridge protocol and shared bubble acknowledgement rules.
using LumiCompanion.Behavior;
using LumiCompanion.Integration;
using LumiCompanion.Models;
using LumiCompanion.UI;

namespace LumiCompanion.Diagnostics;

internal static class WorkBuddySessionCoordinatorSelfTest
{
    private static readonly WorkBuddyTaskReadResult MissingBridge = new(null, null, null, []);

    public static void Run()
    {
        var clock = new TestClock();
        var behavior = new BehaviorController(new LumiSettings(), clock);
        var coordinator = new WorkBuddySessionCoordinator(behavior, clock);
        NativeWorkBuddySession Session(string id, AgentTaskState state)
            => new(id, state, clock.GetUtcNow(), clock.GetUtcNow());
        WorkBuddyTaskReadResult Bridge(string session, string turn, AgentTaskState state)
        {
            var now = clock.GetUtcNow();
            return new(new(LocalWorkBuddyTaskSource.SourceId, session + "/" + turn, state, now, now.AddSeconds(15)),
                "fixture-scope", state.ToString().ToLowerInvariant(), []) { TurnSeq = 1, UpdatedAt = now };
        }
        string? Bubble() => TaskStatusBubbleWindow.Describe(behavior.GetTaskState());

        var oldNative = Session("old", AgentTaskState.Completed);
        var oldBridge = Bridge("older", "finished", AgentTaskState.Completed);
        clock.Next();
        var first = Session("one", AgentTaskState.Running);
        coordinator.Apply(oldBridge, [oldNative, first]);
        Check(Bubble() == "WorkBuddy · 正在处理 1 条对话", "startup shows only live work");

        clock.Next();
        var second = Session("two", AgentTaskState.Running);
        var sameTurn = Bridge("one", "turn-a", AgentTaskState.Running);
        coordinator.Apply(sameTurn, [first, second, oldNative]);
        Check(behavior.GetTaskState().WorkBuddyProgress is { ProcessingCount: 2, TotalCount: 2 },
            "two native sessions with matching bridge activity count as two chats");

        var now = clock.GetUtcNow();
        behavior.ObserveTaskState(new(LocalCodexTaskSource.SourceId, "other", AgentTaskState.Running,
            now, now.AddMinutes(2)));
        string? combined = Bubble();
        Check(combined?.Contains("Codex · 正在处理 1 条对话", StringComparison.Ordinal) == true &&
              combined.Contains("WorkBuddy · 正在处理 2 条对话", StringComparison.Ordinal),
            "both agents display separate processing counts in the same bubble");

        clock.Next();
        var done = Session("one", AgentTaskState.Completed);
        coordinator.Apply(MissingBridge, [done, second]);
        Check(behavior.GetTaskState().WorkBuddyProgress is { ProcessingCount: 1, CompletedCount: 1 },
            "native completion remains visible when the bridge is unavailable");
        clock.Next();
        var delayedDone = Bridge("one", "turn-a", AgentTaskState.Completed);
        coordinator.Apply(delayedDone, [done, second]);
        Check(behavior.GetTaskState().WorkBuddyProgress is { ProcessingCount: 1, CompletedCount: 1 },
            "a later bridge confirmation of the same turn does not add another result");

        clock.Next();
        var secondDone = Session("two", AgentTaskState.Completed);
        coordinator.Apply(delayedDone, [done, secondDone]);
        Check(behavior.GetTaskState().WorkBuddyProgress is { ProcessingCount: 0, CompletedCount: 2 },
            "each observed session contributes its own terminal result");
        behavior.HandleDirectInteraction();
        clock.Next();
        coordinator.Apply(delayedDone, [done, secondDone]);
        Check(Bubble() == "Codex · 正在处理 1 条对话", "a click clears WorkBuddy results and leaves Codex running");

        clock.Next();
        coordinator.Apply(Bridge("three", "turn-x", AgentTaskState.Running), null);
        Check(behavior.GetTaskState().WorkBuddyProgress is { ProcessingCount: 1, CompletedCount: 0 },
            "the workspace bridge supplies live work while the database is unavailable");
        clock.Next();
        coordinator.Apply(Bridge("three", "turn-x", AgentTaskState.Failed), null);
        Check(behavior.GetTaskState().WorkBuddyProgress is { FailedCount: 1, CompletedCount: 0 },
            "a bridge-only failure is visible as a failure");
        coordinator.Disconnect();
        Check(Bubble() == "Codex · 正在处理 1 条对话", "disconnect only removes the WorkBuddy source");
        clock.Next();
        coordinator.Apply(delayedDone, [done, secondDone]);
        Check(Bubble() == "Codex · 正在处理 1 条对话", "reconnection does not replay terminal history");
        clock.Next();
        var fastTurn = Bridge("quick", "between-polls", AgentTaskState.Completed);
        clock.Next();
        var laterDatabase = Session("quick", AgentTaskState.Completed);
        coordinator.Apply(fastTurn, [laterDatabase]);
        Check(behavior.GetTaskState().WorkBuddyProgress?.CompletedCount == 1,
            "a quick explicit turn survives a later session metadata update");
    }

    private static void Check(bool passed, string description)
    {
        if (!passed) throw new InvalidOperationException("WorkBuddy session coordination: " + description);
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 27, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Next() => _now = _now.AddSeconds(1);
    }
}
