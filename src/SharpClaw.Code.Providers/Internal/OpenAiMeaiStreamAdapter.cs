using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using SharpClaw.Code.Infrastructure.Abstractions;
using SharpClaw.Code.Providers.Models;
using SharpClaw.Code.Protocol.Models;

namespace SharpClaw.Code.Providers.Internal;

/// <summary>
/// Converts Microsoft.Extensions.AI streaming chat updates into SharpClaw <see cref="ProviderEvent"/> values.
/// </summary>
internal static class OpenAiMeaiStreamAdapter
{
    /// <summary>
    /// Adapts an MEAI streaming sequence to provider events (text deltas followed by a single completed event).
    /// </summary>
    public static async IAsyncEnumerable<ProviderEvent> AdaptAsync(
        IAsyncEnumerable<ChatResponseUpdate> updates,
        string requestId,
        ISystemClock clock,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // MEAI keeps FinishReason set on every update after the finish chunk, and delivers UsageContent and the
        // aggregated FunctionCallContent in later updates, so the whole stream must be consumed before completing.
        // Tool calls are held back until then: a truncated or filtered response must not execute partial calls.
        UsageSnapshot? usage = null;
        string? finishReason = null;
        var toolCalls = new List<ProviderEvent>();
        IAsyncEnumerator<ChatResponseUpdate>? enumerator = null;
        try
        {
            enumerator = updates.GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                bool moved;
                string? streamError = null;
                try
                {
                    moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    streamError = ProviderStreamFailureClassifier.Describe(ex);
                    moved = false;
                }

                if (streamError is not null)
                {
                    yield return ProviderStreamEventFactory.Failed(requestId, clock, streamError);
                    yield break;
                }

                if (!moved)
                {
                    break;
                }

                var update = enumerator.Current;
                var text = update.Text;
                if (!string.IsNullOrEmpty(text))
                {
                    yield return ProviderStreamEventFactory.Delta(requestId, clock, text);
                }

                if (update.Contents is not null)
                {
                    foreach (var content in update.Contents)
                    {
                        if (content is FunctionCallContent functionCall)
                        {
                            var argsJson = functionCall.Arguments is { Count: > 0 }
                                ? System.Text.Json.JsonSerializer.Serialize(functionCall.Arguments)
                                : "{}";
                            toolCalls.Add(ProviderStreamEventFactory.ToolUse(
                                requestId, clock,
                                functionCall.CallId ?? $"call-{Guid.NewGuid():N}",
                                functionCall.Name ?? "unknown",
                                argsJson));
                        }
                    }
                }

                usage = ProviderStreamEventFactory.TryUsageFromUpdate(update) ?? usage;
                finishReason = update.FinishReason?.Value ?? finishReason;
            }
        }
        finally
        {
            if (enumerator is not null)
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }
        }

        if (finishReason is "length" or "content_filter")
        {
            // Retrying cannot help and failing would lose the text already produced, so finish with a visible note.
            yield return ProviderStreamEventFactory.Delta(requestId, clock, ProviderStreamEventFactory.DescribeEarlyStop(
                finishReason == "length" ? "the output token limit was reached" : "the provider's content filter stopped it",
                toolCalls.Count));
        }
        else
        {
            foreach (var toolCall in toolCalls)
            {
                yield return toolCall;
            }
        }

        yield return ProviderStreamEventFactory.Completed(requestId, clock, usage);
    }
}
