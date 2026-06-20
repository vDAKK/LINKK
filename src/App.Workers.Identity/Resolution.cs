namespace LINKK.Workers.Identity;

public enum ResolutionMethod { Mapping, Graph, EnsureUser, None }

public sealed record PrincipalResolution(string? TargetLogin, ResolutionMethod Method, bool IsGroup)
{
    public static readonly PrincipalResolution Unresolved = new(null, ResolutionMethod.None, false);
}

public static class PrincipalKeys
{
    /// <summary>
    /// Strip a SharePoint claim ("i:0#.f|membership|alice@x.com") down to the bare
    /// UPN/email for cross-tenant lookup. Non-claim values pass through unchanged.
    /// </summary>
    public static string Strip(string sourceKey)
    {
        var pipe = sourceKey.LastIndexOf('|');
        return pipe >= 0 && pipe < sourceKey.Length - 1 ? sourceKey[(pipe + 1)..] : sourceKey;
    }
}
