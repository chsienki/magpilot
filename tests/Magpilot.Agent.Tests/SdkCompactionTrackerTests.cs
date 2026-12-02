#pragma warning disable GHCP001

using GitHub.Copilot;
using Magpilot.Agent.Runtime.Sdk;
using Xunit;

namespace Magpilot.Agent.Tests;

public sealed class SdkCompactionTrackerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 2, 19, 4, 48, TimeSpan.Zero);
    private static readonly TimeSpan Threshold = TimeSpan.FromSeconds(90);

    [Fact]
    public void Model_switch_compaction_survives_the_reproduced_watchdog_abort_window()
    {
        var tracker = new SdkCompactionTracker();

        tracker.Apply(new SessionCompactionStartEvent
        {
            Data = new SessionCompactionStartData { Trigger = CompactionTrigger.ModelSwitch },
        }, T0);

        Assert.Equal(T0, tracker.StartedAt);
        Assert.False(IsStalled(tracker, T0, T0.AddSeconds(120)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Compaction_completion_restores_the_normal_stall_window(bool success)
    {
        var tracker = StartCompaction();
        var completedAt = T0.AddMinutes(3);

        tracker.Apply(new SessionCompactionCompleteEvent
        {
            Data = new SessionCompactionCompleteData { Success = success },
        }, completedAt);

        Assert.Null(tracker.StartedAt);
        Assert.False(IsStalled(tracker, completedAt, completedAt.AddSeconds(89)));
        Assert.True(IsStalled(tracker, completedAt, completedAt.AddSeconds(90)));
    }

    [Fact]
    public void Duplicate_start_does_not_extend_compaction_grace_indefinitely()
    {
        var tracker = StartCompaction();

        tracker.Apply(new SessionCompactionStartEvent
        {
            Data = new SessionCompactionStartData(),
        }, T0.AddMinutes(14));

        Assert.Equal(T0, tracker.StartedAt);
        Assert.True(IsStalled(tracker, T0.AddMinutes(14), T0.AddMinutes(16)));
    }

    [Fact]
    public void Abort_clears_compaction_state_for_the_next_turn()
    {
        var tracker = StartCompaction();
        var abortedAt = T0.AddMinutes(2);

        tracker.Apply(new AbortEvent
        {
            Data = new AbortData { Reason = AbortReason.UserInitiated },
        }, abortedAt);

        Assert.Null(tracker.StartedAt);
        Assert.True(IsStalled(tracker, abortedAt, abortedAt.AddSeconds(90)));
    }

    [Fact]
    public void Session_error_clears_compaction_state_for_the_next_turn()
    {
        var tracker = StartCompaction();
        var failedAt = T0.AddMinutes(2);

        tracker.Apply(new SessionErrorEvent
        {
            Data = new SessionErrorData
            {
                ErrorType = "provider",
                Message = "Compaction request failed",
            },
        }, failedAt);

        Assert.Null(tracker.StartedAt);
        Assert.True(IsStalled(tracker, failedAt, failedAt.AddSeconds(90)));
    }

    [Fact]
    public void Later_compaction_receives_its_own_grace_period()
    {
        var tracker = StartCompaction();
        tracker.Apply(new SessionCompactionCompleteEvent
        {
            Data = new SessionCompactionCompleteData { Success = true },
        }, T0.AddMinutes(3));
        var nextStartedAt = T0.AddHours(1);

        tracker.Apply(new SessionCompactionStartEvent
        {
            Data = new SessionCompactionStartData(),
        }, nextStartedAt);

        Assert.Equal(nextStartedAt, tracker.StartedAt);
        Assert.False(IsStalled(tracker, nextStartedAt, nextStartedAt.AddSeconds(120)));
    }

    [Fact]
    public void Background_compaction_can_continue_across_a_turn_boundary()
    {
        var tracker = StartCompaction();

        tracker.Apply(new SessionIdleEvent { Data = new SessionIdleData() }, T0.AddSeconds(30));

        Assert.Equal(T0, tracker.StartedAt);
        Assert.False(IsStalled(tracker, T0.AddSeconds(30), T0.AddSeconds(150)));
    }

    [Fact]
    public void Completing_one_attempt_does_not_clear_another_active_compaction()
    {
        var tracker = StartCompaction("first");
        var secondStartedAt = T0.AddMinutes(1);
        tracker.Apply(new SessionCompactionStartEvent
        {
            Data = new SessionCompactionStartData { CompactionAttemptId = "second" },
        }, secondStartedAt);

        tracker.Apply(new SessionCompactionCompleteEvent
        {
            Data = new SessionCompactionCompleteData
            {
                CompactionAttemptId = "first",
                Success = false,
            },
        }, T0.AddMinutes(2));

        Assert.Equal(secondStartedAt, tracker.StartedAt);
        Assert.False(IsStalled(tracker, T0.AddMinutes(2), T0.AddMinutes(4)));
    }

    [Fact]
    public void Unmatched_completion_does_not_clear_active_compaction()
    {
        var tracker = StartCompaction("active");

        tracker.Apply(new SessionCompactionCompleteEvent
        {
            Data = new SessionCompactionCompleteData
            {
                CompactionAttemptId = "stale",
                Success = false,
            },
        }, T0.AddMinutes(1));

        Assert.Equal(T0, tracker.StartedAt);
        Assert.False(IsStalled(tracker, T0.AddMinutes(1), T0.AddMinutes(3)));
    }

    private static SdkCompactionTracker StartCompaction(string? attemptId = null)
    {
        var tracker = new SdkCompactionTracker();
        tracker.Apply(new SessionCompactionStartEvent
        {
            Data = new SessionCompactionStartData { CompactionAttemptId = attemptId },
        }, T0);
        return tracker;
    }

    private static bool IsStalled(
        SdkCompactionTracker tracker,
        DateTimeOffset lastEventAt,
        DateTimeOffset now) =>
        SdkSessionRuntime.IsTurnStalled(
            lastEventAt,
            now,
            Threshold,
            compactionStartedAt: tracker.StartedAt);
}

#pragma warning restore GHCP001
