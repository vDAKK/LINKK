using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace LINKK.Domain;

/// <summary>
/// Pure, deterministic canonicalization + hash-chain primitives for the audit
/// trail. Kept free of I/O so the integrity logic is unit-testable in isolation.
/// </summary>
public static class AuditCanonical
{
    public const string GenesisHash = "0000000000000000000000000000000000000000000000000000000000000000";

    /// <summary>
    /// Deterministic representation of an event's SEMANTIC fields. Excludes
    /// Seq/PrevHash/Hash (chain bookkeeping). Field order is fixed; any change
    /// here is a breaking change to existing chains.
    /// </summary>
    public static string Canonical(AuditEvent e)
    {
        var sb = new StringBuilder();
        Append(sb, e.Timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        Append(sb, e.JobId?.ToString("D"));
        Append(sb, e.ArtifactId?.ToString("D"));
        Append(sb, e.Type.ToString());
        Append(sb, e.Outcome.ToString());
        Append(sb, e.Kind?.ToString());
        Append(sb, e.SourcePath);
        Append(sb, e.TargetPath);
        Append(sb, e.Message);
        Append(sb, e.Exception);
        Append(sb, e.CountsJson);
        Append(sb, e.Actor);
        return sb.ToString();

        static void Append(StringBuilder sb, string? value) => sb.Append(value ?? " ").Append('');
    }

    public static string ComputeHash(string prevHash, AuditEvent e)
    {
        var payload = prevHash + "\n" + Canonical(e);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexStringLower(bytes);
    }
}
