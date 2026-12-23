using SharpClaw.Code.Infrastructure.Abstractions;

namespace SharpClaw.Code.IntegrationTests.Fixtures;

/// <summary>Keeps profile-scoped integration data under a test-owned directory.</summary>
internal sealed class TemporaryUserProfile(string root) : IUserProfilePaths
{
    public string GetUserHomeDirectory() => root;
    public string GetUserSharpClawRoot() => Path.Combine(root, ".sharpclaw");
    public string GetUserCustomCommandsDirectory() => Path.Combine(GetUserSharpClawRoot(), "commands");
}
