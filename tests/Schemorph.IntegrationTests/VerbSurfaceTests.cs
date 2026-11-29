using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Schemorph.IntegrationTests;

/// <summary>
/// The verbs the command line has, over the real binary. docs/limitations.md says there is no down-migration verb —
/// rolling back is putting the files back and applying them (ADR-0005) — so the manifest's verb list is pinned whole: a
/// verb added without the documents being revisited fails here. Nothing here needs a database.
/// </summary>
public sealed class VerbSurfaceTests
{
    private static string CliDll => Path.Combine(AppContext.BaseDirectory, "schemorph.dll");

    private static (int ExitCode, string Stdout, string Stderr) RunCli(string arguments)
    {
        var psi = new ProcessStartInfo("dotnet", $"exec \"{CliDll}\" {arguments}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.Environment.Remove("SCHEMORPH_URL");
        using var process = Process.Start(psi)!;
        var stderrTask = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = stderrTask.GetAwaiter().GetResult();
        process.WaitForExit();
        return (process.ExitCode, stdout, stderr);
    }

    [Fact]
    public void The_manifest_lists_the_verbs_and_none_of_them_undoes_a_change()
    {
        var (exit, stdout, _) = RunCli("schema");
        Assert.Equal(0, exit);

        var verbs = JsonDocument.Parse(stdout).RootElement.GetProperty("verbs").EnumerateArray()
            .Select(v => v.GetProperty("name").GetString()!)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["apply", "diff", "inspect", "mcp", "schema", "status", "version"], verbs);
    }

    [Theory]
    [InlineData("down")]
    [InlineData("rollback")]
    public void A_down_migration_verb_is_an_unknown_verb(string verb)
    {
        var (exit, _, stderr) = RunCli(verb);

        Assert.NotEqual(0, exit);
        Assert.Contains("usage: schemorph <verb>", stderr);
    }
}
