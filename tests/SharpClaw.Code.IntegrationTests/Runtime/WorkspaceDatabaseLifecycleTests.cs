using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SharpClaw.Code.Memory.Abstractions;
using SharpClaw.Code.Runtime;
using SharpClaw.Code.Telemetry.Abstractions;

namespace SharpClaw.Code.IntegrationTests.Runtime;

/// <summary>Verifies database handles follow the host lifecycle, including Windows file sharing rules.</summary>
public sealed class WorkspaceDatabaseLifecycleTests
{
    /// <summary>The index counts physical sources once and ranks the closest semantic match first.</summary>
    [Fact]
    public async Task Index_skips_link_aliases_and_semantic_search_respects_the_limit()
    {
        var workspace = Directory.CreateTempSubdirectory("sharpclaw-index-").FullName;
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(workspace, "source")).FullName;
            var path = Path.Combine(source, "one.txt");
            await File.WriteAllTextAsync(path, "invoice");
            await File.WriteAllTextAsync(Path.Combine(source, "two.txt"), "invoice shipping");
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(workspace, "source-alias"), source);
                File.CreateSymbolicLink(Path.Combine(workspace, "alias.txt"), path);
            }
            catch (Exception e) when (OperatingSystem.IsWindows() && e is IOException or UnauthorizedAccessException)
            {
                // Windows installations without symlink privileges still exercise ranking.
            }
            using var provider = new ServiceCollection().AddSharpClawRuntime().BuildServiceProvider();
            var index = await provider.GetRequiredService<IWorkspaceIndexService>().RefreshAsync(workspace, default);
            index.IndexedFileCount.Should().Be(2);
            var store = provider.GetRequiredService<IWorkspaceKnowledgeStore>();
            var hits = await store.SearchChunksSemanticAsync(workspace, "invoice", 1, default);
            hits.Should().ContainSingle().Which.Path.Should().Be("source/one.txt");
            hits[0].Score.Should().BeApproximately(1, 0.00001);
        }
        finally { Directory.Delete(workspace, true); }
    }

    /// <summary>A disposed host releases its knowledge and metering databases for exclusive access and workspace removal.</summary>
    [Fact]
    public async Task Host_disposal_releases_knowledge_and_usage_database_handles()
    {
        var root = Path.Combine(Path.GetTempPath(), "sharpclaw-db-lifecycle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "Source.cs"), "public class Source { }");
            using (var provider = new ServiceCollection().AddSharpClawRuntime().BuildServiceProvider())
            {
                await provider.GetRequiredService<IWorkspaceIndexService>().RefreshAsync(root, CancellationToken.None);
                await provider.GetRequiredService<IUsageMeteringStore>().GetSummaryAsync(root, new(), CancellationToken.None);
            }
            var databases = Directory.GetFiles(root, "*.db", SearchOption.AllDirectories);
            databases.Should().HaveCount(2);
            foreach (var database in databases)
            {
                using var exclusive = new FileStream(database, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                exclusive.Length.Should().BeGreaterThan(0);
            }
            Directory.Delete(root, recursive: true);
            Directory.Exists(root).Should().BeFalse();
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }
}
