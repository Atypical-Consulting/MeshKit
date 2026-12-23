using System.IO.Compression;
using System.Net;
using System.Text.RegularExpressions;
using MeshKit.Web.Data;
using MeshKit.Web.Payments;

namespace MeshKit.Web.Tests;

public sealed partial class DownloadTests : IDisposable
{
    private readonly MeshKitWebFactory _factory = new();

    private void Grant(string userId, string pack) => _factory.WithDb(db =>
    {
        var order = new Order { UserId = userId, PackSlug = pack, StripeSessionId = $"cs_{userId}_{pack}", Status = OrderStatus.Paid, CreatedAt = DateTimeOffset.UnixEpoch };
        db.Orders.Add(order);
        db.SaveChanges();
        db.Entitlements.Add(new Entitlement { UserId = userId, PackSlug = pack, OrderId = order.Id, GrantedAt = DateTimeOffset.UnixEpoch });
        return db.SaveChanges();
    });

    [Fact]
    public async Task Anonymous_download_is_unauthorized()
    {
        TestPacks.Write(_factory.CatalogPath, "props");

        var response = await _factory.CreateClientAs(null).GetAsync("/library/props/download");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Download_without_entitlement_is_forbidden()
    {
        TestPacks.Write(_factory.CatalogPath, "props");

        var response = await _factory.CreateClientAs("user-1").GetAsync("/library/props/download");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Download_of_unknown_pack_is_not_found()
    {
        var response = await _factory.CreateClientAs("user-1").GetAsync("/library/nope/download");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Entitled_user_gets_a_zip_of_the_private_files()
    {
        TestPacks.Write(_factory.CatalogPath, "props");
        Grant("user-1", "props");

        var response = await _factory.CreateClientAs("user-1").GetAsync("/library/props/download");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/zip", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("props.zip", response.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
        using var zip = new ZipArchive(await response.Content.ReadAsStreamAsync());
        Assert.Equal(["props/chest/chest.fbx", "props/chest/chest.glb"], zip.Entries.Select(e => e.FullName).Order());
    }

    [Fact]
    public async Task Pack_page_offers_download_to_owners_buy_to_members_and_sign_in_to_visitors()
    {
        TestPacks.Write(_factory.CatalogPath, "props");
        Grant("owner", "props");

        var ownerHtml = await _factory.CreateClientAs("owner").GetStringAsync("/packs/props");
        var memberHtml = await _factory.CreateClientAs("member").GetStringAsync("/packs/props");
        var visitorHtml = await _factory.CreateClientAs(null).GetStringAsync("/packs/props");

        Assert.Contains("library/props/download", ownerHtml);
        Assert.DoesNotContain("checkout/props", ownerHtml);
        Assert.Contains("checkout/props", memberHtml);
        Assert.DoesNotContain("checkout/props", visitorHtml);   // POST-only: never offered to someone who must log in first
        Assert.Contains("Sign in to buy", visitorHtml);
    }

    /// <summary>
    /// The anonymous Buy button used to post to a POST-only endpoint: the login challenge sent the buyer back to
    /// <c>ReturnUrl</c> as a GET, and <c>GET /checkout/{slug}</c> answered 405. They ended up with an account and no pack.
    /// </summary>
    [Fact]
    public async Task Anonymous_buy_survives_the_login_round_trip_instead_of_dead_ending_at_405()
    {
        TestPacks.Write(_factory.CatalogPath, "props");
        var visitor = _factory.CreateClientAs(null);

        var visitorHtml = await visitor.GetStringAsync("/packs/props");

        var href = LoginLinkPattern().Match(visitorHtml).Groups[1].Value;
        Assert.Equal($"account/login?returnUrl={Uri.EscapeDataString("/packs/props")}", href);

        // The two GETs Identity actually performs: the login page, then ReturnUrl once they are signed in.
        var login = await visitor.GetAsync($"/{href}");
        var landing = await _factory.CreateClientAs("visitor").GetAsync("/packs/props");

        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Equal(HttpStatusCode.OK, landing.StatusCode);
        Assert.Contains("action=\"checkout/props\"", await landing.Content.ReadAsStringAsync());

        // Checkout stays POST-only by design: a GET-able checkout would start a Stripe session on a link prefetch.
        // The refusal's status code is routing's business (production answers 405, this host 404); what is
        // load-bearing is that no GET anywhere in the flow reached Stripe.
        var direct = await _factory.CreateClientAs("visitor").GetAsync("/checkout/props");
        Assert.False(direct.IsSuccessStatusCode);
        Assert.Empty(_factory.Checkout.Created);
    }

    /// <summary>A direct POST by an owner is not reachable by clicking, but it would charge them again for nothing.</summary>
    [Fact]
    public async Task Checkout_sends_an_owner_to_their_library_and_a_new_buyer_to_stripe()
    {
        TestPacks.Write(_factory.CatalogPath, "props");
        TestPacks.Write(_factory.CatalogPath, "other");
        Grant("owner", "props");
        var client = _factory.CreateClientAs("owner");
        // The owner's own pack page has no Buy form, so take the token from a pack they do not own.
        var token = TokenPattern().Match(await client.GetStringAsync("/packs/other")).Groups[1].Value;
        FormUrlEncodedContent Form() => new(new Dictionary<string, string> { ["__RequestVerificationToken"] = token });

        var owned = await client.PostAsync("/checkout/props", Form());
        var fresh = await client.PostAsync("/checkout/other", Form());

        Assert.Equal(HttpStatusCode.Found, owned.StatusCode);
        Assert.Equal("/library", owned.Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.Found, fresh.StatusCode);
        Assert.StartsWith("https://checkout.stripe.com/", fresh.Headers.Location!.ToString());

        // One session only, for the pack they did not already own, and no second order against "props".
        var started = Assert.Single(_factory.Checkout.Created);
        Assert.Equal("other", started.Metadata[PackCheckoutService.PackSlugMetadataKey]);
        Assert.Equal(["cs_owner_props", "cs_test_1"], _factory.WithDb(db => db.Orders.Select(o => o.StripeSessionId).Order().ToList()));
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex TokenPattern();

    [GeneratedRegex("href=\"(account/login\\?returnUrl=[^\"]+)\"")]
    private static partial Regex LoginLinkPattern();

    [Fact]
    public async Task Library_lists_owned_packs_only()
    {
        TestPacks.Write(_factory.CatalogPath, "owned-pack");
        TestPacks.Write(_factory.CatalogPath, "other-pack");
        Grant("user-1", "owned-pack");

        var html = await _factory.CreateClientAs("user-1").GetStringAsync("/library");

        Assert.Contains("Pack owned-pack", html);
        Assert.DoesNotContain("Pack other-pack", html);
    }

    [Fact]
    public async Task Checkout_refuses_unknown_pack_and_requires_login()
    {
        TestPacks.Write(_factory.CatalogPath, "props");

        var anonymous = await _factory.CreateClientAs(null).PostAsync("/checkout/props", new FormUrlEncodedContent([]));
        var unknown = await _factory.CreateClientAs("user-1").PostAsync("/checkout/nope", new FormUrlEncodedContent([]));

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode); // antiforgery runs before the catalog lookup
    }

    public void Dispose() => _factory.Dispose();
}
