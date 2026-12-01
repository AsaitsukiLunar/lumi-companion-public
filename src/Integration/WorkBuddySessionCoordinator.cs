// Version 0.3.23-preview, 2026-11-27. Codex Desktop / Lumi.
// Sources: WorkBuddy workspace turn bridge and user-authorized local session status metadata.
using LumiCompanion.Behavior;

namespace LumiCompanion.Integration;

internal sealed class WorkBuddySessionCoordinator(BehaviorController behavior, TimeProvider? timeProvider = null)
{
    private const string Source = LocalWorkBuddyTaskSource.SourceId;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Dictionary<string, Observation> _previous = new(StringComparer.Ordinal);
    private DateTimeOffset? _connectedAt;

    private sealed record Observation(AgentTaskState State, DateTimeOffset At, string? BridgeTurn,
        string? NotificationId = null);

    public void Apply(WorkBuddyTaskReadResult bridge, IReadOnlyList<NativeWorkBuddySession>? sessions)
    {
        if (sessions is null && bridge.Snapshot is null)
        {
            Disconnect();
            return;
        }

        var now = _time.GetUtcNow();
        bool firstRead = !_connectedAt.HasValue;
        _connectedAt ??= now;
        var current = new Dictionary<string, Observation>(StringComparer.Ordinal);
        foreach (var session in sessions ?? [])
        {
            var at = session.UpdatedAt;
            if (session.State == AgentTaskState.Running && session.LastActivityAt is { } activity && activity > at)
                at = activity;
            current[session.SessionId] = new(session.State, at, null);
        }

        if (bridge.Snapshot is { Source: Source } snapshot && bridge.ScopeKey is not null &&
            bridge.UpdatedAt is { } bridgeTime && bridgeTime <= now)
        {
            int split = snapshot.TaskId.IndexOf('/');
            if (split > 0 && split + 1 < snapshot.TaskId.Length)
            {
                var sessionId = snapshot.TaskId[..split];
                var turn = snapshot.TaskId[(split + 1)..];
                _previous.TryGetValue(sessionId, out var last);
                // A turn can start and finish between polls. Preserve the explicit terminal
                // even if the database persisted the same session status a moment later.
                bool hasDatabase = current.TryGetValue(sessionId, out var database);
                bool confirmsSameTerminal = database?.State == snapshot.State &&
                    snapshot.State is AgentTaskState.Completed or AgentTaskState.Failed &&
                    bridgeTime >= _connectedAt && (last is null || bridgeTime >= last.At);
                if (!hasDatabase || confirmsSameTerminal ||
                    (snapshot.State != AgentTaskState.Unknown && bridgeTime >= database!.At))
                    current[sessionId] = new(snapshot.State, bridgeTime, turn);
            }
        }

        foreach (var (sessionId, reading) in current)
        {
            _previous.TryGetValue(sessionId, out var previous);
            // A stale bridge or cached row may reappear when the other channel goes offline.
            if (previous is not null && reading.At < previous.At)
            {
                if (previous.State is AgentTaskState.Running or AgentTaskState.Waiting)
                    behavior.ForgetLiveTask(Source, sessionId);
                continue;
            }
            bool terminal = reading.State is AgentTaskState.Completed or AgentTaskState.Failed;
            bool previouslyActive = previous?.State is AgentTaskState.Running or AgentTaskState.Waiting;
            bool distinctBridgeTurn = reading.BridgeTurn is not null && previous?.BridgeTurn is not null &&
                reading.BridgeTurn != previous.BridgeTurn;
            // The database has session-level terminal flags. A later metadata write in the same
            // state cannot prove another turn. Only the explicit bridge carries distinct turn IDs.
            if (terminal && previous is null && reading.BridgeTurn is null) continue;
            bool repeatTerminal = terminal && previous?.State == reading.State && !distinctBridgeTurn;
            string? resultId = terminal
                ? repeatTerminal ? previous!.NotificationId : reading.BridgeTurn ?? $"observed:{reading.At.ToUnixTimeMilliseconds()}"
                : null;
            bool announce = !firstRead && (previouslyActive || reading.BridgeTurn is not null && reading.At >= _connectedAt) &&
                !(behavior.LastAcknowledgementAt is { } acknowledged && reading.At <= acknowledged);

            // Keep a turn ID learned from the bridge across native metadata refreshes within the same turn.
            var saved = reading with { NotificationId = resultId, BridgeTurn = reading.BridgeTurn ??
                (previouslyActive || repeatTerminal ? previous?.BridgeTurn : null) };
            _previous[sessionId] = saved;
            if (repeatTerminal) continue;
            behavior.ObserveTaskState(new(Source, sessionId, reading.State, now, now.AddSeconds(15)),
                announceTerminal: announce, turnId: resultId);
        }
        foreach (var sessionId in _previous.Keys.Where(key => !current.ContainsKey(key)).ToArray())
        {
            behavior.ForgetLiveTask(Source, sessionId);
            _previous.Remove(sessionId);
        }
    }

    public void Disconnect()
    {
        behavior.DisconnectTaskSource(Source);
        _previous.Clear();
        _connectedAt = null;
    }
}
