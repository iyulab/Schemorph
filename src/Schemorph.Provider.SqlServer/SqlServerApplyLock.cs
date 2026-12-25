using Microsoft.Data.SqlClient;
using Schemorph.Core.Providers;

namespace Schemorph.Provider.SqlServer;

/// <summary>
/// One apply at a time per database: an application lock owned by the session of a connection of its own. The
/// connection stays out of the pool, so closing it ends the session and the lock with it.
/// </summary>
internal sealed class SqlServerApplyLock(SqlConnection connection) : IAsyncDisposable
{
    public static async Task<IAsyncDisposable> AcquireAsync(
        string connectionString, TimeSpan? timeout, Action? onWaiting, CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var request = new SqlCommand("""
                DECLARE @result INT;
                EXEC @result = sys.sp_getapplock @Resource = N'schemorph apply', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0;
                SELECT @result;
                """, connection);
            await ApplyLock.WaitAsync(
                async ct => (int)(await request.ExecuteScalarAsync(ct))! switch
                {
                    >= 0 => true,
                    -1 => false,   // not granted within the timeout of 0: someone else has it
                    var code => throw new InvalidOperationException($"The lock for this apply could not be requested (sp_getapplock returned {code})."),
                },
                timeout, onWaiting, cancellationToken);
            return new SqlServerApplyLock(connection);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public ValueTask DisposeAsync() => connection.DisposeAsync();
}
