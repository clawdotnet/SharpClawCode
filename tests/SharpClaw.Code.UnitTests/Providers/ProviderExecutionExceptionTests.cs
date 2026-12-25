using System.Runtime.CompilerServices;
using FluentAssertions;
using SharpClaw.Code.Protocol.Models;
using SharpClaw.Code.Providers.Models;

namespace SharpClaw.Code.UnitTests.Providers;

/// <summary>
/// Covers how a provider failure carries the provider requests sent before it.
/// </summary>
public sealed class ProviderExecutionExceptionTests
{
    /// <summary>
    /// Ensures the copy that carries invocation records keeps the original failure's throw site.
    /// </summary>
    [Fact]
    public void WithInvocations_should_keep_the_original_stack_trace()
    {
        ProviderExecutionException original;
        try
        {
            ThrowFromOriginalSite();
            return;
        }
        catch (ProviderExecutionException exception)
        {
            original = exception;
        }

        ProviderExecutionException rethrown;
        try
        {
            throw original.WithInvocations([]);
        }
        catch (ProviderExecutionException exception)
        {
            rethrown = exception;
        }

        rethrown.StackTrace.Should().Contain(nameof(ThrowFromOriginalSite));
        rethrown.Invocations.Should().NotBeNull().And.BeEmpty();
        rethrown.Kind.Should().Be(ProviderFailureKind.StreamFailed);
        rethrown.Message.Should().Be("empty response");
    }

    /// <summary>
    /// Ensures the original five-parameter constructor is still part of the public surface for compiled consumers.
    /// </summary>
    [Fact]
    public void Five_parameter_constructor_should_remain_available()
    {
        var constructor = typeof(ProviderExecutionException).GetConstructor(
            [typeof(string), typeof(string), typeof(ProviderFailureKind), typeof(string), typeof(Exception)]);

        constructor.Should().NotBeNull();
        ((ProviderExecutionException)constructor!.Invoke(["p", "m", ProviderFailureKind.StreamFailed, "x", null])).Invocations.Should().BeNull();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowFromOriginalSite()
        => throw new ProviderExecutionException("p", "m", ProviderFailureKind.StreamFailed, "empty response");
}
