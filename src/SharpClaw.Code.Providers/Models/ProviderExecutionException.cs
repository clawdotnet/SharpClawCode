using SharpClaw.Code.Protocol.Models;

namespace SharpClaw.Code.Providers.Models;

/// <summary>
/// Represents a classified provider failure that should fail the active turn rather than degrade to placeholder output.
/// </summary>
public sealed class ProviderExecutionException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ProviderExecutionException"/> class.
    /// </summary>
    /// <param name="providerName">The provider name involved in the failure.</param>
    /// <param name="model">The requested model id.</param>
    /// <param name="kind">The classified failure kind.</param>
    /// <param name="message">The failure message.</param>
    /// <param name="innerException">The underlying exception, if any.</param>
    /// <param name="invocations">The provider requests sent during the failed run, each with the events it streamed before the failure.</param>
    public ProviderExecutionException(
        string providerName,
        string model,
        ProviderFailureKind kind,
        string message,
        Exception? innerException = null,
        IReadOnlyList<ProviderInvocationRecord>? invocations = null)
        : base(message, innerException)
    {
        ProviderName = providerName;
        Model = model;
        Kind = kind;
        Invocations = invocations;
    }

    /// <summary>
    /// Gets the provider name involved in the failure.
    /// </summary>
    public string ProviderName { get; }

    /// <summary>
    /// Gets the requested model id.
    /// </summary>
    public string Model { get; }

    /// <summary>
    /// Gets the classified provider failure kind.
    /// </summary>
    public ProviderFailureKind Kind { get; }

    /// <summary>
    /// Gets the provider requests sent during the failed run, each with the events it streamed before the failure.
    /// Null when the failure happened before any request was sent.
    /// </summary>
    public IReadOnlyList<ProviderInvocationRecord>? Invocations { get; }

    /// <summary>
    /// Returns a copy of this failure that carries <paramref name="invocations"/>.
    /// </summary>
    /// <param name="invocations">The provider requests and the events each streamed before the failure.</param>
    /// <returns>A failure with the same provider, model, kind, message and inner exception.</returns>
    public ProviderExecutionException WithInvocations(IReadOnlyList<ProviderInvocationRecord> invocations)
        => new(ProviderName, Model, Kind, Message, InnerException, invocations);
}
