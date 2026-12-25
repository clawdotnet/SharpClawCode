using SharpClaw.Code.Protocol.Models;

namespace SharpClaw.Code.Telemetry.Abstractions;

/// <summary>
/// Exposes an in-process stream of runtime event envelopes for embedded hosts and admin APIs.
/// </summary>
public interface IRuntimeEventStream
{
    /// <summary>
    /// Returns recent event envelopes retained in memory.
    /// </summary>
    IReadOnlyList<RuntimeEventEnvelope> GetRecentEnvelopesSnapshot();

    /// <summary>
    /// Replays retained envelopes in order and then streams new arrivals.
    /// </summary>
    /// <exception cref="RuntimeEventStreamGapException">The subscriber fell behind the retention window.</exception>
    IAsyncEnumerable<RuntimeEventEnvelope> StreamAsync(CancellationToken cancellationToken);
}
