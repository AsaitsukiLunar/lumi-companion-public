// Version 0.3.24-preview. Generated, updated and covered 2026-11-29 (Asia/Shanghai).
// LOCAL-WORK | Codex Desktop / Lumi. Synthetic profile reads cover actual shared bubble semantics.
using LumiCompanion.Behavior;
using LumiCompanion.Integration;
using LumiCompanion.Models;
using LumiCompanion.UI;

namespace LumiCompanion.Diagnostics;

internal static class HermesCoordinatorSelfTest
{
    public static void Run()
    {
        var clock = new TestClock();
        var behavior = new BehaviorController(new LumiSettings(), clock);
        var coordinator = new HermesTaskCoordinator(behavior, clock);
        HermesTurn Read(string turn, AgentTaskState state) => new("same-session", turn, state, clock.GetUtcNow());
        string? Bubble() => TaskStatusBubbleWindow.Describe(behavior.GetTaskState());
        const string waitingForClick = "点击角色确认";

        var historical = Read("history", AgentTaskState.Completed);
        var first = Read("first", AgentTaskState.Running);
        clock.Next();
        coordinator.Apply([new("alpha", [historical, first]), new("beta", [historical, first])]);
        Check(Bubble() == "Hermes · 正在处理 2 条对话\n已完成 0 轮", "identical IDs in two profiles use separate live tasks");
        clock.Next();
        var completed = Read("first", AgentTaskState.Completed);
        var follow = Read("second", AgentTaskState.Running);
        coordinator.Apply([new("beta", [first]), new("alpha", [historical, completed, follow])]);
        Check(Bubble() == "Hermes · 正在处理 2 条对话\n已完成 1 轮", "a completed turn coexists with its next live turn");
        clock.Next();
        var quick = Read("short", AgentTaskState.Completed);
        // A closed or expired run disappears silently. A distinct, explicitly completed short turn survives.
        coordinator.Apply([new("beta", [quick]), new("alpha", [completed])]);
        Check(Bubble() == "Hermes · 本批 2 轮已完成\n" + waitingForClick, "short terminal counted; vanished live task removed");
        clock.Next();
        coordinator.Apply([new("beta", [quick])]);
        Check(Bubble() == "Hermes · 本批 1 轮已完成\n" + waitingForClick, "only the unavailable profile was removed");
        clock.Next();
        coordinator.Apply([new("alpha", [completed]), new("beta", [quick])]);
        Check(Bubble() == "Hermes · 本批 1 轮已完成\n" + waitingForClick, "profile reconnect is a new silent baseline");
        clock.Next();
        var delayed = Read("later-delivery", AgentTaskState.Completed);
        clock.Next();
        behavior.HandleDirectInteraction();
        coordinator.Apply([new("alpha", [completed]), new("beta", [quick, delayed])]);
        Check(Bubble() is null, "click clears terminal results and suppresses already-finished late delivery");

        var now = clock.GetUtcNow();
        behavior.ObserveTaskState(new(LocalCodexTaskSource.SourceId, "same-session", AgentTaskState.Running, now, now.AddMinutes(2)));
        behavior.ObserveTaskState(new(LocalWorkBuddyTaskSource.SourceId, "same-session", AgentTaskState.Running, now, now.AddMinutes(2)));
        clock.Next();
        var live = Read("new", AgentTaskState.Running);
        coordinator.Apply([new("alpha", [live])]);
        const string others = "Codex · 正在处理 1 条对话\nWorkBuddy · 正在处理 1 条对话";
        Check(Bubble() == others + "\nHermes · 正在处理 1 条对话", "production bubble groups all three independent sources");
        coordinator.Disconnect();
        Check(Bubble() == others, "pausing Hermes preserves other agents");
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("Hermes coordinator: " + description);
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Next() => _now = _now.AddSeconds(1);
    }
}
