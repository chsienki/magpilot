#pragma warning disable GHCP001

using GitHub.Copilot;

namespace Magpilot.Agent.Runtime.Sdk;

internal sealed class SdkCompactionTracker
{
    private readonly object _sync = new();
    private readonly Dictionary<string, DateTimeOffset> _startedAttempts =
        new(StringComparer.Ordinal);

    public DateTimeOffset? StartedAt
    {
        get
        {
            lock (_sync)
                return _startedAttempts.Count > 0
                    ? _startedAttempts.Values.Min()
                    : null;
        }
    }

    public void Apply(SessionEvent evt, DateTimeOffset observedAt)
    {
        lock (_sync)
        {
            switch (evt)
            {
                case SessionCompactionStartEvent started:
                    _startedAttempts.TryAdd(
                        started.Data.CompactionAttemptId ?? "",
                        observedAt);
                    break;
                case SessionCompactionCompleteEvent completed:
                    _startedAttempts.Remove(completed.Data.CompactionAttemptId ?? "");
                    break;
                case AbortEvent:
                case SessionErrorEvent:
                    _startedAttempts.Clear();
                    break;
            }
        }
    }
}

#pragma warning restore GHCP001
