using System.Security.Cryptography;
using System.Text;
using MeshKit.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MeshKit.Web.Admin;

public static class AdminStatsEndpoints
{
    /// <summary>
    /// The numbers behind <c>/admin</c> as JSON, for reporting from outside a browser session:
    /// <c>GET /api/admin/stats</c> with <c>Authorization: Bearer &lt;MeshKit:Admin:StatsToken&gt;</c>.
    /// <para>
    /// Deliberately aggregate-only. The dashboard shows buyer emails because the owner is signed in and
    /// looking at one customer at a time; a token-authenticated feed gets copied into reports, so it
    /// carries counts, sums and pack slugs and never an email address or user id.
    /// </para>
    /// </summary>
    public static IEndpointRouteBuilder MapAdminStatsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/admin/stats", async (
            HttpContext http,
            IOptions<AdminOptions> admin,
            IOptions<MeshKitOptions> meshkit,
            AdminStatsReader reader,
            ApplicationDbContext db,
            TimeProvider clock,
            CancellationToken cancellationToken) =>
        {
            var expected = admin.Value.StatsToken;
            if (string.IsNullOrWhiteSpace(expected))
            {
                return Results.Problem("Admin stats are disabled: MeshKit:Admin:StatsToken is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            if (!TokenMatches(http.Request.Headers.Authorization.ToString(), expected))
            {
                return Results.Unauthorized();
            }

            var stats = await reader.ReadAsync(cancellationToken);
            var followUp = meshkit.Value.SampleFollowUp;

            // The figures above are all-time totals; these bounds say which period that actually covers.
            // Accounts have no window: ASP.NET Identity keeps no creation timestamp on the user row.
            // Min/Max run in memory because SQLite stores DateTimeOffset as text and cannot aggregate it.
            var orderDates = await db.Orders.Select(o => o.CreatedAt).ToListAsync(cancellationToken);
            var sampleDates = await db.SampleDownloads.Select(s => s.DownloadedAt).ToListAsync(cancellationToken);
            DateTimeOffset? firstOrderAt = orderDates.Count == 0 ? null : orderDates.Min();
            DateTimeOffset? lastOrderAt = orderDates.Count == 0 ? null : orderDates.Max();
            DateTimeOffset? firstSampleAt = sampleDates.Count == 0 ? null : sampleDates.Min();
            DateTimeOffset? lastSampleAt = sampleDates.Count == 0 ? null : sampleDates.Max();

            return Results.Ok(new
            {
                generatedAt = clock.GetUtcNow(),
                accounts = stats.Accounts,
                releaseSubscribers = stats.ReleaseSubscribers,
                samples = new
                {
                    downloads = stats.SampleDownloads,
                    people = stats.SampleUsers,
                    optIns = stats.SampleOptIns,
                    followUpsSent = stats.FollowUpsSent,
                },
                orders = new
                {
                    paid = stats.PaidOrders,
                    pending = stats.PendingOrders,
                },
                revenueByCurrency = stats.RevenueByCurrency,
                // Rate left to the reader on purpose: a percentage hides how few people it was computed from.
                sampleToPurchase = new
                {
                    people = stats.SampleUsers,
                    buyers = stats.SampleUsersWhoBought,
                },
                packs = stats.Packs.Select(p => new
                {
                    slug = p.Slug,
                    name = p.Name,
                    paid = p.Paid,
                    revenue = p.Revenue,
                    currency = p.Currency,
                    samples = p.Samples,
                    samplePeople = p.SampleUsers,
                    samplePeopleWhoBought = p.SampleUsersWhoBought,
                }),
                announcements = stats.Announcements.Select(a => new { packSlug = a.PackSlug, sentAt = a.SentAt, recipients = a.Recipients }),
                recentOrders = stats.RecentOrders.Select(o => new
                {
                    createdAt = o.CreatedAt,
                    packSlug = o.PackSlug,
                    amount = o.Amount,
                    currency = o.Currency,
                    status = o.Status.ToString(),
                }),
                window = new
                {
                    firstOrderAt,
                    lastOrderAt,
                    firstSampleAt,
                    lastSampleAt,
                    accountsNote = "All-time: the user row has no creation timestamp.",
                },
                // Whether the follow-up email can fire at all, without disclosing the promotion code itself.
                sampleFollowUp = new
                {
                    enabled = followUp.Enabled,
                    discountLabel = followUp.DiscountLabel,
                    delayHours = followUp.DelayHours,
                },
            });
        });

        return app;
    }

    private static bool TokenMatches(string authorization, string expected)
    {
        const string prefix = "Bearer ";
        if (!authorization.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var presented = Encoding.UTF8.GetBytes(authorization[prefix.Length..].Trim());
        var wanted = Encoding.UTF8.GetBytes(expected);
        return CryptographicOperations.FixedTimeEquals(presented, wanted);
    }
}
