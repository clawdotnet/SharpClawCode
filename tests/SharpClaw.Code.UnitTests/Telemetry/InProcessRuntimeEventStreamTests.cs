using FluentAssertions;
using Microsoft.Extensions.Options;
using SharpClaw.Code.Protocol.Events;
using SharpClaw.Code.Protocol.Models;
using SharpClaw.Code.Telemetry;
using SharpClaw.Code.Telemetry.Services;
using SharpClaw.Code.Telemetry.Abstractions;

namespace SharpClaw.Code.UnitTests.Telemetry;

/// <summary>
/// Verifies the in-process runtime event stream keeps a bounded recent-event buffer.
/// </summary>
public sealed class InProcessRuntimeEventStreamTests
{
    [Fact]
    public async Task PublishAsync_should_trim_recent_envelopes_to_capacity()
    {
        var stream = new InProcessRuntimeEventStream(Options.Create(new TelemetryOptions
        {
            RuntimeEventRingBufferCapacity = 64,
        }));

        for (var i = 0; i < 80; i++)
        {
            await stream.PublishAsync(CreateEnvelope($"evt-{i}"), CancellationToken.None);
        }

        var snapshot = stream.GetRecentEnvelopesSnapshot();
        snapshot.Should().HaveCount(64);
        snapshot.Select(item => item.Event.EventId).Should().Equal(Enumerable.Range(16, 64).Select(index => $"evt-{index}"));
    }

    /// <summary>Lagging subscribers can detect missing history and reconnect.</summary>
    [Fact]
    public async Task Slow_subscriber_receives_gap_and_can_replay_retained_events_then_follow_live()
    {
        var stream = new InProcessRuntimeEventStream(Options.Create(new TelemetryOptions { RuntimeEventRingBufferCapacity = 64 }));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var slow = stream.StreamAsync(deadline.Token).GetAsyncEnumerator();
        await stream.PublishAsync(CreateEnvelope("0"), default);
        (await slow.MoveNextAsync()).Should().BeTrue();
        for (var i = 1; i <= 65; i++)
            await stream.PublishAsync(CreateEnvelope(i.ToString()), default);
        await Assert.ThrowsAsync<RuntimeEventStreamGapException>(() => slow.MoveNextAsync().AsTask());

        await using var following = stream.StreamAsync(deadline.Token).GetAsyncEnumerator();
        for (var i = 2; i <= 65; i++)
        {
            (await following.MoveNextAsync()).Should().BeTrue();
            following.Current.Event.EventId.Should().Be(i.ToString());
        }
        var waiting = following.MoveNextAsync().AsTask();
        await stream.PublishAsync(CreateEnvelope("66"), default);
        (await waiting).Should().BeTrue();
        following.Current.Event.EventId.Should().Be("66");
    }

    private static RuntimeEventEnvelope CreateEnvelope(string eventId)
        => new(
            EventType: nameof(UsageUpdatedEvent),
            OccurredAtUtc: DateTimeOffset.UtcNow,
            Event: new UsageUpdatedEvent(
                EventId: eventId,
                SessionId: "session-1",
                TurnId: "turn-1",
                OccurredAtUtc: DateTimeOffset.UtcNow,
                Usage: new UsageSnapshot(1, 1, 0, 2, null)));
}
