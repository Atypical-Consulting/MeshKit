using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using MeshKit.Web.Data;

namespace MeshKit.Web.Tests;

/// <summary>
/// <c>GET /api/admin/stats</c>: the dashboard's figures without a browser session. The assertions that
/// matter are the gate (disabled / wrong token) and the no-email guarantee — this response gets pasted
/// into reports, so a leaked address there is a leak everywhere.
/// </summary>
public sealed class AdminStatsEndpointTests : IDisposable
{
    private const string Token = "stats-token-for-tests";

    private readonly MeshKitWebFactory _factory = new();

    public AdminStatsEndpointTests()
    {
        _factory.Settings["MeshKit:Admin:StatsToken"] = Token;
    }

    private HttpClient Authorized()
    {
        var client = _factory.CreateClientAs(null);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return client;
    }

    [Fact]
    public async Task Endpoint_is_disabled_until_a_token_is_configured()
    {
        using var bare = new MeshKitWebFactory();

        var response = await bare.CreateClientAs(null).GetAsync("/api/admin/stats");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Wrong_or_missing_token_is_rejected()
    {
        var anonymous = _factory.CreateClientAs(null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/admin/stats")).StatusCode);

        anonymous.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-the-token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/admin/stats")).StatusCode);
    }

    [Fact]
    public async Task Reports_the_same_funnel_the_dashboard_shows_and_no_email_addresses()
    {
        TestPacks.Write(_factory.CatalogPath, "props", amount: 1900);
        _factory.Settings["MeshKit:SampleFollowUp:PromotionCode"] = "SAMPLE15";
        _factory.WithDb(db =>
        {
            // Ids chosen not to collide with any word in the response schema, so the leak assertions below mean something.
            db.Users.Add(new ApplicationUser { Id = "uid-7f3a", UserName = "someone@example.com", Email = "someone@example.com", NewReleaseOptIn = true });
            db.Users.Add(new ApplicationUser { Id = "uid-9b1c", UserName = "someone-else@example.com", Email = "someone-else@example.com" });
            var paid = new Order { UserId = "uid-7f3a", PackSlug = "props", StripeSessionId = "cs_1", AmountTotal = 1900, Currency = "eur", Status = OrderStatus.Paid, CreatedAt = DateTimeOffset.UnixEpoch };
            var abandoned = new Order { UserId = "uid-9b1c", PackSlug = "props", StripeSessionId = "cs_2", AmountTotal = 1900, Currency = "eur", Status = OrderStatus.Pending, CreatedAt = DateTimeOffset.UnixEpoch };
            db.Orders.AddRange(paid, abandoned);
            db.SaveChanges();
            db.Entitlements.Add(new Entitlement { UserId = "uid-7f3a", PackSlug = "props", OrderId = paid.Id, GrantedAt = DateTimeOffset.UnixEpoch });
            db.SampleDownloads.Add(new SampleDownload { UserId = "uid-7f3a", PackSlug = "props", ModelSlug = "chest", DownloadedAt = DateTimeOffset.UnixEpoch });
            db.SampleDownloads.Add(new SampleDownload { UserId = "uid-9b1c", PackSlug = "props", ModelSlug = "chest", DownloadedAt = DateTimeOffset.UnixEpoch, FollowUpOptIn = true });
            return db.SaveChanges();
        });

        var body = await Authorized().GetStringAsync("/api/admin/stats");
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;

        Assert.Equal(2, root.GetProperty("accounts").GetInt32());
        Assert.Equal(1, root.GetProperty("releaseSubscribers").GetInt32());
        Assert.Equal(1, root.GetProperty("orders").GetProperty("paid").GetInt32());
        Assert.Equal(1, root.GetProperty("orders").GetProperty("pending").GetInt32());
        Assert.Equal(1900, root.GetProperty("revenueByCurrency").GetProperty("eur").GetInt64());
        Assert.Equal(2, root.GetProperty("samples").GetProperty("downloads").GetInt32());
        Assert.Equal(2, root.GetProperty("samples").GetProperty("people").GetInt32());
        Assert.Equal(1, root.GetProperty("samples").GetProperty("optIns").GetInt32());
        Assert.Equal(0, root.GetProperty("samples").GetProperty("followUpsSent").GetInt32());

        // The conversion denominator travels with the numerator; the endpoint never ships a bare rate.
        Assert.Equal(2, root.GetProperty("sampleToPurchase").GetProperty("people").GetInt32());
        Assert.Equal(1, root.GetProperty("sampleToPurchase").GetProperty("buyers").GetInt32());

        var pack = Assert.Single(root.GetProperty("packs").EnumerateArray());
        Assert.Equal("props", pack.GetProperty("slug").GetString());
        Assert.Equal(1, pack.GetProperty("paid").GetInt32());
        Assert.Equal(1900, pack.GetProperty("revenue").GetInt64());

        Assert.Equal(DateTimeOffset.UnixEpoch, root.GetProperty("window").GetProperty("firstOrderAt").GetDateTimeOffset());
        Assert.True(root.GetProperty("sampleFollowUp").GetProperty("enabled").GetBoolean());

        // Never: a customer address, a user id, or the promotion code itself.
        Assert.DoesNotContain("@example.com", body);
        Assert.DoesNotContain("uid-7f3a", body);
        Assert.DoesNotContain("uid-9b1c", body);
        Assert.DoesNotContain("SAMPLE15", body);
    }

    [Fact]
    public async Task Sample_follow_up_reports_disabled_when_no_promotion_code_is_configured()
    {
        var body = await Authorized().GetStringAsync("/api/admin/stats");

        using var json = JsonDocument.Parse(body);
        Assert.False(json.RootElement.GetProperty("sampleFollowUp").GetProperty("enabled").GetBoolean());
    }

    public void Dispose() => _factory.Dispose();
}
