using System.Net;

namespace SharpClaw.Code.Web.Services;

/// <summary>
/// Minimal transient retry for idempotent HTTP GETs (network brownouts, 429/503).
/// </summary>
internal static class ResilientHttpGet
{
    private const int MaxAttempts = 3;
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMilliseconds(150);

    public static async Task<HttpResponseMessage> GetAsync(
        HttpClient httpClient,
        string requestUri,
        CancellationToken cancellationToken)
    {
        var delay = InitialDelay;
        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage response;
            try
            {
                response = await httpClient.GetAsync(requestUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt < MaxAttempts)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                delay += delay;
                continue;
            }

            if (attempt < MaxAttempts && IsTransient(response.StatusCode))
            {
                response.Dispose();
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                delay += delay;
                continue;
            }

            return response;
        }
    }

    /// <summary>
    /// Runs a whole request, including reading its body, within <see cref="HttpClient.Timeout"/>. The client itself
    /// only applies that limit until the headers arrive, so a server that stalls mid-body would hang the caller.
    /// </summary>
    public static async Task<T> WithinTimeoutAsync<T>(
        HttpClient httpClient,
        Func<CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(httpClient.Timeout);
        try
        {
            return await action(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Not a cancellation: that would abort the whole turn instead of failing this one request.
            throw new TimeoutException($"The web request did not finish within {httpClient.Timeout.TotalSeconds:0.#} seconds.", exception);
        }
    }

    private static bool IsTransient(HttpStatusCode code)
        => code is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway;
}
