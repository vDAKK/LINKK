using System.Data;
using Dapper;

namespace LINKK.Broker.Data;

// Dapper on SQLite returns TEXT columns as string; this handler converts TEXT→Guid.
file sealed class GuidTypeHandler : SqlMapper.TypeHandler<Guid>
{
    public override void SetValue(IDbDataParameter parameter, Guid value)
        => parameter.Value = value.ToString("D");

    public override Guid Parse(object value)
        => Guid.Parse((string)value);
}

public static class Schema
{
    static Schema() => SqlMapper.AddTypeHandler(new GuidTypeHandler());

    // Portable DDL: TEXT for GUIDs/strings, INTEGER for unix timestamps.
    // Works on SQLite and SQL Server alike.
    public static void EnsureCreated(IDbConnection conn)
    {
        conn.Execute(@"
CREATE TABLE IF NOT EXISTS Licensee (
    Id TEXT PRIMARY KEY,
    Name TEXT NOT NULL,
    Status TEXT NOT NULL,
    CreatedAtUnix INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS ApiKey (
    Hash TEXT PRIMARY KEY,
    LicenseeId TEXT NOT NULL,
    CreatedAtUnix INTEGER NOT NULL,
    RevokedAtUnix INTEGER NULL
);
CREATE TABLE IF NOT EXISTS TenantAuthz (
    LicenseeId TEXT NOT NULL,
    TenantId TEXT NOT NULL,
    Role TEXT NOT NULL,
    ConsentedAtUnix INTEGER NOT NULL,
    RevokedAtUnix INTEGER NULL,
    PRIMARY KEY (LicenseeId, TenantId)
);
CREATE TABLE IF NOT EXISTS MintAudit (
    Id TEXT PRIMARY KEY,
    LicenseeId TEXT NOT NULL,
    TenantId TEXT NOT NULL,
    Resource TEXT NOT NULL,
    AtUnix INTEGER NOT NULL
);");
    }
}
