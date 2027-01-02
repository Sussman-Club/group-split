using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GroupSplit.API.Services.Banking;
using GroupSplit.API.Services.Plans;
using GroupSplit.API.Test.Banking;
using GroupSplit.API.Test.Base;
using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GroupSplit.API.Test.Endpoints;

/// <summary>
/// The Free and Connected plans over HTTP (#454): what an account sees, what a Free account
/// is refused, and the complimentary plan staff can give and take back.
/// </summary>
public class PlanEndpointTest : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly FakeBankConnector _bank = new();
    private ApiEndpointHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Production's setting: a new account starts on Free.
    public async ValueTask InitializeAsync() =>
        _host = await ApiEndpointHost.StartAsync(services =>
        {
            services.AddKeyedSingleton<IBankConnector>(FakeBankConnector.Name, _bank);
            services.Configure<BankingOptions>(options => options.Provider = FakeBankConnector.Name);
            services.PostConfigure<PlanOptions>(options => options.NewAccountsConnected = false);
        });

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private HttpClient Staff()
    {
        var client = _host.ClientForAnotherUser();
        client.DefaultRequestHeaders.Add("X-Test-Realm-Access", "{\"roles\":[\"groupsplit-staff\"]}");
        return client;
    }

    private async Task<UserInfo> Me() =>
        (await _host.Client.GetFromJsonAsync<UserInfo>("/users/me", Json, Ct))!;

    private Task<HttpResponseMessage> NewLinkToken() =>
        _host.Client.PostAsJsonAsync("/bank-connections/link-token", new LinkTokenRequest(), Json, Ct);

    private static async Task<string?> Code(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Json, Ct)).GetProperty("code").GetString();

    [Fact]
    public async Task A_new_account_is_on_free_and_is_refused_a_new_bank()
    {
        var me = await Me();

        Assert.Equal(new PlanInfo(PlanKind.Free), me.Plan);

        var response = await NewLinkToken();
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(ErrorCodes.ConnectedPlanRequired, await Code(response));
        Assert.Empty(_bank.LinkSessionsSeen);
    }

    [Fact]
    public async Task Staff_can_give_a_complimentary_plan_with_an_end_date_and_take_it_back()
    {
        var me = await Me();
        using var staff = Staff();
        (await staff.GetAsync("/staff/access", Ct)).EnsureSuccessStatusCode();
        // Written with an offset, as a person would: PostgreSQL takes only UTC.
        var until = DateTimeOffset.UtcNow.AddDays(30).ToOffset(TimeSpan.FromHours(2));

        var granted = await staff.PutAsJsonAsync($"/staff/users/{me.Id}/plan", new GrantPlanRequest(until, "Family"), Json, Ct);
        granted.EnsureSuccessStatusCode();
        Assert.Contains("\"kind\":\"Connected\"", await granted.Content.ReadAsStringAsync(Ct));
        using (var stored = _host.Services.CreateScope())
        {
            var ends = await stored.ServiceProvider.GetRequiredService<AppDbContext>().Set<Data.Entities.User>()
                .Where(u => u.Id == me.Id).Select(u => u.Plan.EndsAt).SingleAsync(Ct);
            Assert.Equal(TimeSpan.Zero, ends!.Value.Offset);
        }

        var plan = (await Me()).Plan!;
        Assert.Equal(PlanKind.Connected, plan.Kind);
        Assert.True(plan.Complimentary);
        Assert.Equal(until, plan.EndsAt!.Value, TimeSpan.FromMilliseconds(1));
        (await NewLinkToken()).EnsureSuccessStatusCode();

        // Support sees the same plan on the account.
        var account = (await staff.GetFromJsonAsync<SupportUserResponse>($"/staff/users/{me.Id}", Json, Ct))!;
        Assert.Equal(PlanKind.Connected, account.Plan!.Kind);
        Assert.Equal("Family", account.PlanReason);

        (await staff.DeleteAsync($"/staff/users/{me.Id}/plan", Ct)).EnsureSuccessStatusCode();

        Assert.Equal(new PlanInfo(PlanKind.Free), (await Me()).Plan);
        Assert.Equal(HttpStatusCode.Forbidden, (await NewLinkToken()).StatusCode);

        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var actions = await db.Set<StaffActivity>().Where(a => a.ResourceId == me.Id)
            .OrderBy(a => a.At).Select(a => a.Action).ToListAsync(Ct);
        Assert.Equal(["Plan granted", "Plan revoked"], actions);
    }

    [Fact]
    public async Task An_account_back_on_free_can_still_sign_in_again_to_a_bank_it_linked()
    {
        var me = await Me();
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var connection = new BankConnection
        {
            UserId = me.Id,
            Provider = FakeBankConnector.Name,
            ProviderItemId = $"item-{Guid.NewGuid():N}",
            InstitutionName = "Fake Bank",
            AccessTokenCiphertext = scope.ServiceProvider.GetRequiredService<IAccessTokenProtector>()
                .Protect(FakeBankConnector.AccessToken),
            LinkedAt = DateTimeOffset.UtcNow
        };
        db.Add(connection);
        await db.SaveChangesAsync(Ct);

        var repair = await _host.Client.PostAsJsonAsync(
            "/bank-connections/link-token", new LinkTokenRequest { ConnectionId = connection.Id }, Json, Ct);

        repair.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_grant_needs_a_reason_and_an_end_date_still_to_come()
    {
        var me = await Me();
        using var staff = Staff();
        (await staff.GetAsync("/staff/access", Ct)).EnsureSuccessStatusCode();

        var noReason = await staff.PutAsJsonAsync($"/staff/users/{me.Id}/plan", new GrantPlanRequest(null, " "), Json, Ct);
        var past = await staff.PutAsJsonAsync($"/staff/users/{me.Id}/plan",
            new GrantPlanRequest(DateTimeOffset.UtcNow.AddDays(-1), "Family"), Json, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, noReason.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, past.StatusCode);
        Assert.Equal(PlanKind.Free, (await Me()).Plan!.Kind);
    }

    [Fact]
    public async Task Only_staff_can_give_a_plan()
    {
        var me = await Me();
        using var other = _host.ClientForAnotherUser();

        var response = await other.PutAsJsonAsync($"/staff/users/{me.Id}/plan", new GrantPlanRequest(null, "Me"), Json, Ct);
        var self = await _host.Client.PutAsJsonAsync($"/staff/users/{me.Id}/plan", new GrantPlanRequest(null, "Me"), Json, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, self.StatusCode);
        Assert.Equal(PlanKind.Free, (await Me()).Plan!.Kind);
    }
}
