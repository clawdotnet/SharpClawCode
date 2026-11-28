using Microsoft.Extensions.Options;
using SharpClaw.Code.Protocol.Models;
using SharpClaw.Code.Telemetry.Abstractions;

namespace SharpClaw.Code.Telemetry.Services;

/// <summary>Fans out events from one bounded ring. Each consumer owns only its next sequence number.</summary>
public sealed class InProcessRuntimeEventStream(IOptions<TelemetryOptions> telemetryOptionsAccessor) : IRuntimeEventSink, IRuntimeEventStream
{
    private readonly Lock gate = new();
    private readonly RuntimeEventEnvelope[] ring = new RuntimeEventEnvelope[Math.Max(64, telemetryOptionsAccessor.Value.RuntimeEventRingBufferCapacity)];
    private long next;
    private TaskCompletionSource? changed;

    /// <inheritdoc />
    public Task PublishAsync(RuntimeEventEnvelope envelope, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            ring[next % ring.Length] = envelope;
            next++;
            changed?.TrySetResult();
            changed = null;
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public IReadOnlyList<RuntimeEventEnvelope> GetRecentEnvelopesSnapshot()
    {
        lock (gate)
        {
            var oldest = Math.Max(0, next - ring.Length);
            var snapshot = new RuntimeEventEnvelope[next - oldest];
            for (var i = 0; i < snapshot.Length; i++)
                snapshot[i] = ring[(oldest + i) % ring.Length];
            return snapshot;
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<RuntimeEventEnvelope> StreamAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        long cursor;
        lock (gate) cursor = Math.Max(0, next - ring.Length);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RuntimeEventEnvelope? item = null;
            Task? wait = null;
            lock (gate)
            {
                if (cursor < next - ring.Length) throw new RuntimeEventStreamGapException();
                if (cursor < next) item = ring[cursor++ % ring.Length];
                else wait = (changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }

            if (item is not null) yield return item;
            else await wait!.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
