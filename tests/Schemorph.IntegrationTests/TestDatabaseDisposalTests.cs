using System.Text.RegularExpressions;

namespace Schemorph.IntegrationTests;

/// <summary>
/// A test class that holds a <see cref="TestDatabase"/> in a field drops it in its own Dispose. xunit builds the class
/// once per test method, so a class that forgets leaves one database on the server for every method, every run — and
/// the catalog queries the suite makes slow down as they pile up. Implementing IDisposable is not enough (both classes
/// that leaked did), so this reads the sources. No database.
/// </summary>
public sealed class TestDatabaseDisposalTests
{
    private static readonly Regex Field = new(@"TestDatabase\s+(\w+)\s*=\s*new\(\)", RegexOptions.Compiled);

    [Fact]
    public void Every_test_database_field_is_disposed_by_its_class()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Schemorph.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var sources = Directory.GetFiles(Path.Combine(dir!.FullName, "tests", "Schemorph.IntegrationTests"), "*.cs");

        var fields = sources
            .SelectMany(path => Field.Matches(File.ReadAllText(path)).Select(m => (path, name: m.Groups[1].Value)))
            .ToList();

        Assert.NotEmpty(fields);
        var leaking = fields
            .Where(f => !File.ReadAllText(f.path).Contains($"{f.name}.Dispose()", StringComparison.Ordinal))
            .Select(f => $"{Path.GetFileName(f.path)}: {f.name}");
        Assert.Empty(leaking);
    }
}
