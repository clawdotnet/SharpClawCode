using FluentAssertions;
using SharpClaw.Code.Infrastructure.Abstractions;
using SharpClaw.Code.Infrastructure.Services;
using SharpClaw.Code.Protocol.Models;

namespace SharpClaw.Code.UnitTests.Infrastructure;

/// <summary>
/// Verifies tenant isolation and session-id validation in storage path resolution.
/// </summary>
public sealed class RuntimeStoragePathResolverTests
{
    private readonly PathService pathService = new();
    private readonly RuntimeHostContextAccessor accessor = new();
    private readonly string userRoot = Path.Combine(Path.GetTempPath(), $"sharpclaw-paths-{Guid.NewGuid():N}");

    [Fact]
    public void Distinct_tenant_ids_must_never_share_a_storage_root()
    {
        var resolver = CreateResolver();
        var hashedName = "acme-corp~" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("acme.corp"))).ToLowerInvariant()[..12];
        var legacyGeneratedName = "acme-corp-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("acme.corp"))).ToLowerInvariant()[..12];
        var roots = new[] { "acme-corp", "acme.corp", "acme/corp", "acme!corp", legacyGeneratedName, hashedName }
            .Select(tenant =>
            {
                using var scope = accessor.BeginScope(new RuntimeHostContext("test-host", TenantId: tenant));
                return resolver.GetSharpClawRoot("/workspace");
            })
            .ToArray();

        roots.Should().OnlyHaveUniqueItems();
        Path.GetFileName(roots[0]).Should().StartWith("acme-corp-", "the directory name stays recognizable");
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("/etc")]
    [InlineData(".. ")]
    [InlineData("...")]
    [InlineData("session.")]
    [InlineData("session ")]
    public void Session_ids_must_be_a_single_path_segment(string sessionId)
    {
        var resolver = CreateResolver();

        var act = () => resolver.GetSessionRoot("/workspace", sessionId);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Hosted_workspace_keys_ignore_path_casing_when_paths_are_case_insensitive()
    {
        var storageRoot = Path.Combine(userRoot, "hosted");
        var resolver = new RuntimeStoragePathResolver(pathService, new FixedUserProfilePaths(userRoot), accessor, caseInsensitivePaths: true);
        using var scope = accessor.BeginScope(new RuntimeHostContext("test-host", StorageRoot: storageRoot));

        var upper = resolver.GetSharpClawRoot(Path.Combine(userRoot, "Work", "Repo"));
        var lower = resolver.GetSharpClawRoot(Path.Combine(userRoot, "work", "repo"));

        upper.ToUpperInvariant().Should().Be(lower.ToUpperInvariant(), "C:\\Repo and c:\\repo are the same workspace on Windows");
    }

    [Fact]
    public void Hosted_workspace_keys_keep_using_an_existing_legacy_exact_case_root()
    {
        var storageRoot = Path.Combine(userRoot, "hosted-legacy");
        var workspacePath = Path.Combine(userRoot, "Work", "Repo");
        using var scope = accessor.BeginScope(new RuntimeHostContext("test-host", StorageRoot: storageRoot));
        var legacyRoot = new RuntimeStoragePathResolver(pathService, new FixedUserProfilePaths(userRoot), accessor, caseInsensitivePaths: false)
            .GetSharpClawRoot(workspacePath);
        var legacyWorkspaceDirectory = Path.GetDirectoryName(legacyRoot)!;
        Directory.CreateDirectory(legacyWorkspaceDirectory);

        try
        {
            var resolved = new RuntimeStoragePathResolver(pathService, new FixedUserProfilePaths(userRoot), accessor, caseInsensitivePaths: true)
                .GetSharpClawRoot(workspacePath);

            resolved.Should().Be(legacyRoot, "existing hosted sessions must not disappear after the key change");
        }
        finally
        {
            Directory.Delete(userRoot, recursive: true);
        }
    }

    [Fact]
    public void Legacy_root_should_be_adopted_when_first_upgraded_access_uses_another_casing()
    {
        var storageRoot = Path.Combine(userRoot, "hosted-legacy-casing");
        var original = Path.Combine(userRoot, "Work", "Repo");
        var otherCasing = Path.Combine(userRoot, "work", "repo");
        using var scope = accessor.BeginScope(new RuntimeHostContext("test-host", StorageRoot: storageRoot));
        try
        {
            var legacyRoot = CreateLegacyRootWithSession(original);

            // First access after the upgrade uses a different spelling from the one that created the root.
            var first = CreateFoldingResolver().GetSharpClawRoot(otherCasing);
            first.Should().Be(legacyRoot, "the session history must not split by spelling");
            Directory.CreateDirectory(first);

            // A fresh process, both spellings.
            var resolver = CreateFoldingResolver();
            resolver.GetSharpClawRoot(original).Should().Be(legacyRoot);
            resolver.GetSharpClawRoot(otherCasing).Should().Be(legacyRoot);

            var workspacesRoot = Path.Combine(storageRoot, "workspaces");
            Directory.GetDirectories(workspacesRoot).Should().ContainSingle("no empty case-folded root may be created beside the legacy one");
        }
        finally
        {
            Directory.Delete(userRoot, recursive: true);
        }
    }

    [Fact]
    public void Legacy_root_with_sqlite_sessions_should_be_adopted_for_another_casing()
    {
        var original = Path.Combine(userRoot, "Work", "Repo");
        using var scope = accessor.BeginScope(new RuntimeHostContext("test-host", StorageRoot: Path.Combine(userRoot, "hosted-legacy-sqlite")));
        try
        {
            var legacy = new RuntimeStoragePathResolver(pathService, new FixedUserProfilePaths(userRoot), accessor, caseInsensitivePaths: false);
            var databasePath = legacy.GetSessionStoreDatabasePath(original);
            Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={databasePath};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE sessions (payload_json TEXT NOT NULL); INSERT INTO sessions VALUES ('not json'), ($payload);";
                command.Parameters.AddWithValue("$payload", $$"""{"workingDirectory":{{System.Text.Json.JsonSerializer.Serialize(original)}}}""");
                command.ExecuteNonQuery();
            }

            CreateFoldingResolver().GetSharpClawRoot(Path.Combine(userRoot, "work", "repo"))
                .Should().Be(legacy.GetSharpClawRoot(original));
        }
        finally
        {
            Directory.Delete(userRoot, recursive: true);
        }
    }

    [Fact]
    public void Several_legacy_roots_for_one_workspace_should_be_refused()
    {
        var storageRoot = Path.Combine(userRoot, "hosted-legacy-ambiguous");
        using var scope = accessor.BeginScope(new RuntimeHostContext("test-host", StorageRoot: storageRoot));
        try
        {
            CreateLegacyRootWithSession(Path.Combine(userRoot, "Work", "Repo"));
            CreateLegacyRootWithSession(Path.Combine(userRoot, "WORK", "repo"));

            var act = () => CreateFoldingResolver().GetSharpClawRoot(Path.Combine(userRoot, "work", "REPO"));

            act.Should().Throw<InvalidOperationException>().WithMessage("*several hosted storage directories*");
        }
        finally
        {
            Directory.Delete(userRoot, recursive: true);
        }
    }

    [Fact]
    public void Legacy_root_of_another_workspace_with_the_same_folder_name_should_not_be_adopted()
    {
        var storageRoot = Path.Combine(userRoot, "hosted-legacy-unrelated");
        using var scope = accessor.BeginScope(new RuntimeHostContext("test-host", StorageRoot: storageRoot));
        try
        {
            var unrelated = CreateLegacyRootWithSession(Path.Combine(userRoot, "Other", "Repo"));

            var resolved = CreateFoldingResolver().GetSharpClawRoot(Path.Combine(userRoot, "work", "repo"));

            resolved.Should().NotBe(unrelated);
        }
        finally
        {
            Directory.Delete(userRoot, recursive: true);
        }
    }

    private RuntimeStoragePathResolver CreateFoldingResolver()
        => new(pathService, new FixedUserProfilePaths(userRoot), accessor, caseInsensitivePaths: true);

    /// <summary>Creates a hosted root the way the pre-folding resolver did, with one session recording its path.</summary>
    private string CreateLegacyRootWithSession(string workspacePath)
    {
        var legacy = new RuntimeStoragePathResolver(pathService, new FixedUserProfilePaths(userRoot), accessor, caseInsensitivePaths: false);
        var snapshotPath = legacy.GetSessionSnapshotPath(workspacePath, "session-1");
        Directory.CreateDirectory(Path.GetDirectoryName(snapshotPath)!);
        File.WriteAllText(
            snapshotPath,
            $$"""{"id":"session-1","workingDirectory":{{System.Text.Json.JsonSerializer.Serialize(workspacePath)}}}""");
        return legacy.GetSharpClawRoot(workspacePath);
    }

    private RuntimeStoragePathResolver CreateResolver()
        => new(pathService, new FixedUserProfilePaths(userRoot), accessor);

    private sealed class FixedUserProfilePaths(string root) : IUserProfilePaths
    {
        public string GetUserCustomCommandsDirectory() => Path.Combine(root, "commands");

        public string GetUserHomeDirectory() => root;

        public string GetUserSharpClawRoot() => root;
    }
}
