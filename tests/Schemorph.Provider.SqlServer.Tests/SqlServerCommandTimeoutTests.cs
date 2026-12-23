using Microsoft.Data.SqlClient;

namespace Schemorph.Provider.SqlServer.Tests;

/// <summary>
/// The statements that carry out a plan, and a DacFx extract, have no client-side limit unless the connection string names
/// one — and then it is the same one for both. No database.
/// </summary>
public sealed class SqlServerCommandTimeoutTests
{
    [Theory]
    [InlineData("Server=s;Database=d", 0)]
    [InlineData("Server=s;Database=d;Command Timeout=45", 45)]
    [InlineData("Server=s;Database=d;command timeout=30", 30)]   // written out, even at the driver's default
    public void Work_has_no_limit_unless_the_connection_string_names_one(string url, int seconds)
    {
        Assert.Equal(seconds, new SqlConnectionStringBuilder(SqlServerCommandTimeout.ForWork(url)).CommandTimeout);
        Assert.Equal(seconds, SqlServerCommandTimeout.Seconds(url));
    }

    [Fact]
    public void Nothing_else_in_the_connection_string_changes()
    {
        var worked = new SqlConnectionStringBuilder(
            SqlServerCommandTimeout.ForWork("Server=s,1444;Database=d;User ID=u;Password='p;w';Encrypt=False;TrustServerCertificate=True"));

        Assert.Equal(("s,1444", "d", "u", "p;w", SqlConnectionEncryptOption.Optional, true),
            (worked.DataSource, worked.InitialCatalog, worked.UserID, worked.Password, worked.Encrypt, worked.TrustServerCertificate));
    }
}
