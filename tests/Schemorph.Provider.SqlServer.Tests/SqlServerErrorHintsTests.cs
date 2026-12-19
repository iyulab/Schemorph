namespace Schemorph.Provider.SqlServer.Tests;

/// <summary>
/// The lookup table in isolation, and the DacFx relay that feeds it — no live server needed. The
/// live path (a real <c>SqlException</c>, a real publish) is covered by the integration suite.
/// </summary>
public class SqlServerErrorHintsTests
{
    [Theory]
    [InlineData(50000)] // a RAISERROR/THROW from user code — deliberately not curated
    [InlineData(102)]   // syntax error — the message itself is the answer
    [InlineData(0)]
    public void An_unrecognized_number_gets_no_guessed_hint(int number)
    {
        Assert.Null(SqlServerErrorHints.TryGet(number));
    }

    // The documented table is the contract, so it is read rather than copied here: a code curated without a row, or a
    // row whose hint was taken away, fails.
    [Fact]
    public void The_documented_translations_are_the_curated_ones()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Schemorph.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var rows = File.ReadAllLines(Path.Combine(dir!.FullName, "docs", "errors.md"))
            .SkipWhile(l => l != "| What went wrong | SQL Server | PostgreSQL |")
            .Skip(2)
            .TakeWhile(l => l.StartsWith('|'))
            .ToList();

        var documented = rows.SelectMany(r => r.Split('|')[2].Split('`').Where((_, i) => i % 2 == 1));

        Assert.Equal(SqlServerErrorHints.Numbers.Select(n => $"Msg {n}").Order(StringComparer.Ordinal), documented.Order(StringComparer.Ordinal));
    }

    private const string Relay =
        "Core Microsoft SqlClient Data Provider: Msg 1505, Level 16, State 1, Line 1 The CREATE UNIQUE INDEX " +
        "statement terminated because a duplicate key was found for the object name 'dbo.Orders'.";

    [Fact]
    public void A_relayed_server_error_is_coded_and_translated_by_the_servers_number()
    {
        var engine = SqlServerProvider.RelayedServerError("SQL72014", Relay);

        Assert.NotNull(engine);
        Assert.Equal("Msg 1505", engine.Code);
        Assert.True(engine.Translated);
    }

    /// <summary>
    /// The server's own text, without the publish's framing around it — the frame names the data provider and
    /// the severity/state/line of a script the reader never sees.
    /// </summary>
    [Fact]
    public void A_relayed_server_error_keeps_the_servers_text_without_the_relay_frame()
    {
        var engine = SqlServerProvider.RelayedServerError("SQL72014", Relay);

        Assert.Equal(
            "The CREATE UNIQUE INDEX statement terminated because a duplicate key was found for the object name 'dbo.Orders'.",
            engine!.Message);
    }

    [Fact]
    public void A_relay_whose_frame_is_not_recognized_keeps_the_whole_message()
    {
        var engine = SqlServerProvider.RelayedServerError("SQL72014", "Msg 1505, something unexpected");

        Assert.Equal("Msg 1505, something unexpected", engine!.Message);
    }

    [Fact]
    public void A_dacfx_message_that_relays_no_server_error_is_not_an_engine_error()
    {
        Assert.Null(SqlServerProvider.RelayedServerError("SQL72045", "Script execution error."));
    }
}
