using System.Text.Json;

namespace Schemorph.IntegrationTests;

/// <summary>
/// <c>schemorph</c> is a global tool, so it runs on whatever runtime the machine has — including one that carries only a
/// newer major runtime than the tool targets (an SDK 11 image). Default roll-forward stays within the major version, so the
/// tool's runtime config must say <c>rollForward: Major</c>. Needs no database.
/// </summary>
public sealed class ToolRuntimeTests
{
    [Fact]
    public void Tool_runtime_config_rolls_forward_to_a_newer_major_runtime()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "schemorph.runtimeconfig.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));

        var rollForward = doc.RootElement.GetProperty("runtimeOptions").GetProperty("rollForward").GetString();

        Assert.Equal("Major", rollForward);
    }
}
