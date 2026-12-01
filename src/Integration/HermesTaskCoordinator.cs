// Version 0.3.24-preview. Generated, updated and covered 2026-11-29 (Asia/Shanghai).
// LOCAL-WORK | Codex Desktop / Lumi. Original sources: Hermes local profile turn metadata
// and the user's shared agent notification and acknowledgement rules.
using LumiCompanion.Behavior;

namespace LumiCompanion.Integration;

internal sealed class HermesTaskCoordinator(BehaviorController behavior, TimeProvider? timeProvider = null)
{
    private const string Source = LocalHermesTaskSource.SourceId;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Dictionary<string, ProfileState> _profiles = new(StringComparer.Ordinal);

    // The source returns a bounded recent history plus at most one live turn per session.
    public void Apply(IReadOnlyList<HermesProfileRead> profiles)
    {
        var now = _time.GetUtcNow();
        var readable = profiles.Select(profile => profile.Scope).ToHashSet(StringComparer.Ordinal);
        foreach (var scope in _profiles.Keys.Where(scope => !readable.Contains(scope)).ToArray())
        {
            foreach (var task in _profiles[scope].PublishedSessions)
                behavior.ForgetTask(Source, task);
            _profiles.Remove(scope);
        }

        foreach (var profile in profiles)
        {
            if (!_profiles.TryGetValue(profile.Scope, out var state))
                _profiles.Add(profile.Scope, state = new(now));

            var live = new Dictionary<string, string>(StringComparer.Ordinal);
            var completed = new HashSet<(string Task, string Turn)>();
            foreach (var turn in profile.Turns)
            {
                if (turn.At > now) continue;
                string task = profile.Scope + "\u001F" + turn.SessionId;
                if (turn.State == AgentTaskState.Running)
                {
                    live[task] = turn.TurnId;
                    behavior.ObserveTaskState(new(Source, task, turn.State, now, now.AddSeconds(15)), turnId: turn.TurnId);
                    state.PublishedSessions.Add(task);
                }
                else if (turn.State == AgentTaskState.Completed)
                {
                    // A terminal persisted between polls is valid even when we missed its start.
                    bool sawStart = state.Live.TryGetValue(task, out var runningTurn) && runningTurn == turn.TurnId;
                    if (!sawStart && turn.At <= state.ConnectedAt) continue;
                    var key = (task, turn.TurnId);
                    if (!completed.Add(key) || state.Completed.Contains(key)) continue;
                    if (behavior.LastAcknowledgementAt is { } ack && turn.At <= ack) continue;
                    behavior.ObserveTaskCompletion(new(Source, task, turn.TurnId, "turn:" + turn.TurnId, turn.At));
                    state.PublishedSessions.Add(task);
                }
            }
            foreach (string removed in state.Live.Keys.Where(task => !live.ContainsKey(task)))
                behavior.ForgetLiveTask(Source, removed);
            state.Live = live;
            state.Completed = completed;
        }
    }

    public void Disconnect()
    {
        _profiles.Clear();
        behavior.DisconnectTaskSource(Source);
    }

    private sealed class ProfileState(DateTimeOffset connectedAt)
    {
        public DateTimeOffset ConnectedAt { get; } = connectedAt;
        public Dictionary<string, string> Live { get; set; } = new(StringComparer.Ordinal);
        public HashSet<(string Task, string Turn)> Completed { get; set; } = [];
        public HashSet<string> PublishedSessions { get; } = new(StringComparer.Ordinal);
    }
}
