namespace MeshKit.Web.Admin;

public sealed class AdminOptions
{
    public const string Section = "MeshKit:Admin";

    /// <summary>
    /// Bearer token for <c>GET /api/admin/stats</c>, the read-only JSON mirror of the <c>/admin</c> dashboard.
    /// Empty = the endpoint is disabled (503), the same default as <see cref="Ingest.IngestOptions.Token"/>.
    /// </summary>
    public string StatsToken { get; set; } = string.Empty;
}
