using Microsoft.Data.Sqlite;

namespace RelaxDesk.Rendezvous;

// The local administration CLI writes through a separate SQLite connection.
// Only check the bounded set of grants that currently own a Relay group.
internal sealed class ViewerRevocationMonitor(ViewerAccessStore access, RelayBroker broker,
    ILogger<ViewerRevocationMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            string[] grants = broker.ViewerGrants();
            if (grants.Length == 0) continue;
            try
            {
                foreach (var id in access.Inactive(grants)) broker.RevokeViewer(id);
            }
            catch (SqliteException e)
            {
                logger.LogWarning("Closing restricted sessions after SQLite Viewer grant check failed ({Code})", e.SqliteErrorCode);
                foreach (var id in grants) broker.RevokeViewer(id);
            }
        }
    }
}
