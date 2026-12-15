using Schemorph.Core.Errors;

namespace Schemorph.Core.Tests.Errors;

public sealed class SchemorphErrorTests
{
    // The kind is the STABLE contract (agents branch on it); codes are specific. The
    // documented table is the contract, so it is read rather than copied here: a list
    // kept by hand beside the catalog once left a documented code out without anyone noticing.
    [Fact]
    public void The_documented_codes_are_the_catalog_with_the_same_kinds()
    {
        var documented = DocumentedCodes();

        Assert.Equal(
            SchemorphError.Codes.OrderBy(c => c.Key, StringComparer.Ordinal),
            documented.OrderBy(c => c.Key, StringComparer.Ordinal));
    }

    [Fact]
    public void The_catalog_cannot_be_changed_from_outside()
    {
        var asMutable = SchemorphError.Codes as IDictionary<string, string>;

        if (asMutable is not null)
            Assert.Throws<NotSupportedException>(() => asMutable["something_new"] = "usage");
        Assert.Equal("internal", SchemorphError.KindOf("something_new"));
    }

    [Fact]
    public void Every_kind_a_code_has_is_a_documented_kind()
    {
        var kinds = DocumentedKinds();

        Assert.All(SchemorphError.Codes.Values.Distinct(), kind => Assert.Contains(kind, kinds));
        Assert.Contains("internal", kinds);   // the fallback for a code not in the catalog
    }

    [Fact]
    public void Unknown_codes_fall_back_to_internal()
    {
        Assert.Equal("internal", SchemorphError.KindOf("something_new"));
    }

    [Fact]
    public void Create_fills_kind_from_the_code()
    {
        var error = SchemorphError.Create("apply_failed", "boom", "check the connection");

        Assert.Equal(new SchemorphError("execution", "apply_failed", "boom", "check the connection"), error);
    }

    [Fact]
    public void Exit_codes_follow_the_terraform_convention()
    {
        Assert.Equal(0, (int)ExitCode.Success);
        Assert.Equal(1, (int)ExitCode.Error);
        Assert.Equal(2, (int)ExitCode.ChangesPending);
    }

    static string ErrorsDoc()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Schemorph.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, "docs", "errors.md"));
    }

    // The rows of the table under a "## <heading>" whose first cell is a code span.
    static IEnumerable<string[]> TableRows(string heading)
    {
        var lines = ErrorsDoc().ReplaceLineEndings("\n").Split('\n');
        var at = Array.IndexOf(lines, $"## {heading}");
        Assert.True(at >= 0, $"docs/errors.md has no \"## {heading}\" section");
        foreach (var line in lines.Skip(at + 1).TakeWhile(l => !l.StartsWith("## ", StringComparison.Ordinal)))
        {
            if (!line.StartsWith("| `", StringComparison.Ordinal)) continue;
            yield return line.Split('|').Select(c => c.Trim().Trim('`')).Where(c => c.Length > 0).ToArray();
        }
    }

    static Dictionary<string, string> DocumentedCodes()
        => TableRows("Codes").ToDictionary(r => r[0], r => r[1]);

    static HashSet<string> DocumentedKinds()
        => TableRows("Kinds").Select(r => r[0]).ToHashSet();
}
