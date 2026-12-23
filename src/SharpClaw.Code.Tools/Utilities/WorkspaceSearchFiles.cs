namespace SharpClaw.Code.Tools.Utilities;

/// <summary>Enumerates source files without following links or descending into generated dependency trees.</summary>
internal static class WorkspaceSearchFiles
{
    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
        { ".git", ".sharpclaw", "node_modules", "bin", "obj", ".vs", ".idea", "dist", "coverage", ".venv" };

    // Links are skipped by attribute; unreadable directories are skipped so one of them cannot fail the whole search.
    private static readonly EnumerationOptions Options = new()
        { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };

    internal static IEnumerable<string> Enumerate(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            foreach (var child in Directory.EnumerateDirectories(directory, "*", Options))
                if (!IgnoredDirectories.Contains(Path.GetFileName(child))) pending.Push(child);
            foreach (var file in Directory.EnumerateFiles(directory, "*", Options)) yield return file;
        }
    }
}
