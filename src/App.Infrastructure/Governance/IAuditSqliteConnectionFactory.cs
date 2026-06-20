using Microsoft.Data.Sqlite;

namespace LINKK.Infrastructure.Governance;

public interface IAuditSqliteConnectionFactory
{
    Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken);

    string DatabasePath { get; }
}
