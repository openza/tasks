namespace Openza.Tasks.Tests;

public sealed class WindowsTransitionDocumentationTests
{
    [Fact]
    public void Permanent_guidance_matches_the_current_store_host_and_keeps_transition_gates()
    {
        var root = FindRepositoryRoot();
        var agents = File.ReadAllText(Path.Combine(root, "AGENTS.md"));
        var transition = File.ReadAllText(Path.Combine(root, "docs", "windows-transition.md"));

        Assert.Contains("Microsoft Store currently serves the Avalonia host", agents, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Microsoft Store currently serves the Avalonia MSIX host", transition, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WinUI stays frozen", agents, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WinUI is frozen", transition, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Package acceptance requirements", transition, StringComparison.Ordinal);
        Assert.Contains("maintainer's explicit approval", transition, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Microsoft Store package versions or release status", transition, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("future Avalonia replacement", agents, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("future Avalonia replacement", transition, StringComparison.OrdinalIgnoreCase);
    }

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "AGENTS.md"))) return directory.FullName;
        throw new DirectoryNotFoundException("Repository root could not be located from the test output directory.");
    }
}
