using System.Reflection;
using System.Xml.Linq;
using TeraDeck.Core.Models;
using Xunit;

namespace TeraDeck.Core.Tests;

/// <summary>守住设计约束：Core 不得引用 AwAUI（G4）。</summary>
public sealed class ArchitectureTests
{
    [Fact]
    public void Core_does_not_reference_awaui_assemblies()
    {
        Assembly core = typeof(ConnectionProfile).Assembly;
        string[] referenced = core.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .Where(name => name.StartsWith("AwAUI", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Empty(referenced);
    }

    [Fact]
    public void Core_project_does_not_reference_awaui_packages()
    {
        string repoRoot = FindRepoRoot();
        string csproj = Path.Combine(repoRoot, "src", "TeraDeck.Core", "TeraDeck.Core.csproj");

        XDocument doc = XDocument.Load(csproj);
        string[] awauiRefs = doc.Descendants("PackageReference")
            .Select(e => (string?)e.Attribute("Include") ?? string.Empty)
            .Where(id => id.StartsWith("AwAUI", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Empty(awauiRefs);
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "global.json")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("未找到仓库根目录（global.json）。");
    }
}
