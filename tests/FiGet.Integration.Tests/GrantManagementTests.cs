using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FiGet.Application.Accounts;
using FiGet.Application.Ports;
using FiGet.Domain.Entities;
using FiGet.Integration.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace FiGet.Integration.Tests;

public sealed class SqliteGrantManagementTests(SqliteServerFixture fixture) : GrantManagementTests(fixture), IClassFixture<SqliteServerFixture>;

public sealed class SqlServerGrantManagementTests(SqlServerServerFixture fixture) : GrantManagementTests(fixture), IClassFixture<SqlServerServerFixture>;

/// <summary>
/// Who has access to a feed, granted and taken away by a script holding an admin token:
/// <c>/api/management/feeds/{name}/access</c>. The access page goes through the same service; its audit lines are checked
/// in <c>AuditTrailTests</c>.
/// </summary>
public abstract class GrantManagementTests
{
    private readonly FiGetServerFixture server;

    protected GrantManagementTests(FiGetServerFixture server)
    {
        this.server = server;
        server.SkipIfUnavailable();
    }

    [Fact]
    public async Task A_group_is_granted_a_level_that_a_second_grant_replaces_and_a_delete_takes_away()
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        var feed = await NewFeedAsync(admin);
        var group = await NewGroupAsync();

        using var granted = await admin.PutAsJsonAsync(Access(feed), new { group, level = "publish" });
        var grant = JsonNode.Parse(await HttpAssert.SuccessBodyAsync(granted))!;
        Assert.Equal("group", grant["kind"]!.GetValue<string>());
        Assert.Equal(group, grant["name"]!.GetValue<string>());
        Assert.Equal("publish", grant["level"]!.GetValue<string>());
        Assert.Contains("group level=Publish", (await WaitForAuditAsync("access.set", group, feed)).Detail, StringComparison.Ordinal);

        // Named in other case: the same group, and its one grant changes level.
        using var raised = await admin.PutAsJsonAsync(Access(feed), new { group = group.ToUpperInvariant(), level = "MANAGE" });
        Assert.Equal("manage", JsonNode.Parse(await HttpAssert.SuccessBodyAsync(raised))!["level"]!.GetValue<string>());
        var list = JsonNode.Parse(await HttpAssert.SuccessBodyAsync(await admin.GetAsync(Access(feed))))!.AsArray();
        Assert.Equal("manage", Assert.Single(list)!["level"]!.GetValue<string>());

        var id = grant["id"]!.GetValue<int>();
        HttpAssert.Status(HttpStatusCode.NoContent, await admin.DeleteAsync($"{Access(feed)}/{id}"));
        Assert.Contains("group level=Manage", (await WaitForAuditAsync("access.remove", group, feed)).Detail, StringComparison.Ordinal);
        Assert.Empty(JsonNode.Parse(await HttpAssert.SuccessBodyAsync(await admin.GetAsync(Access(feed))))!.AsArray());
        HttpAssert.Status(HttpStatusCode.NotFound, await admin.DeleteAsync($"{Access(feed)}/{id}"));
    }

    [Fact]
    public async Task An_account_granted_read_can_read_a_private_feed()
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        var feed = await NewFeedAsync(admin);
        var user = await NewUserAsync();

        using var granted = await admin.PutAsJsonAsync(Access(feed), new { user, level = "read" });
        Assert.Equal("user", JsonNode.Parse(await HttpAssert.SuccessBodyAsync(granted))!["kind"]!.GetValue<string>());

        await using var scope = server.Services.CreateAsyncScope();
        var feedKey = (await scope.ServiceProvider.GetRequiredService<IFeedStore>().FindAsync(feed, CancellationToken.None))!.Key;
        var userKey = (await scope.ServiceProvider.GetRequiredService<IUserStore>().FindByUserNameAsync(user, CancellationToken.None))!.Key;
        Assert.Equal(FeedAccessLevel.Read, await scope.ServiceProvider.GetRequiredService<IFeedPermissionStore>().GrantedAsync(feedKey, userKey, CancellationToken.None));
    }

    [Theory]
    [InlineData("{\"level\":\"read\"}")]
    [InlineData("{\"user\":\"someone\",\"group\":\"some-group\",\"level\":\"read\"}")]
    [InlineData("{\"group\":\"GROUP\",\"level\":\"none\"}")]
    [InlineData("{\"group\":\"GROUP\",\"level\":\"admin\"}")]
    [InlineData("{\"group\":\"GROUP\"}")]
    [InlineData("[]")]
    public async Task A_grant_that_does_not_say_whom_or_what_is_refused_and_nothing_is_granted(string body)
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        var feed = await NewFeedAsync(admin);
        var group = await NewGroupAsync();

        using var content = new StringContent(body.Replace("GROUP", group, StringComparison.Ordinal), System.Text.Encoding.UTF8, "application/json");
        HttpAssert.Status(HttpStatusCode.BadRequest, await admin.PutAsync(Access(feed), content));
        Assert.Empty(JsonNode.Parse(await HttpAssert.SuccessBodyAsync(await admin.GetAsync(Access(feed))))!.AsArray());
    }

    [Fact]
    public async Task An_unknown_account_group_or_feed_is_not_found()
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        var feed = await NewFeedAsync(admin);

        HttpAssert.Status(HttpStatusCode.NotFound, await admin.PutAsJsonAsync(Access(feed), new { user = Unique(), level = "read" }));
        HttpAssert.Status(HttpStatusCode.NotFound, await admin.PutAsJsonAsync(Access(feed), new { group = Unique(), level = "read" }));
        HttpAssert.Status(HttpStatusCode.NotFound, await admin.GetAsync(Access(Unique())));
        HttpAssert.Status(HttpStatusCode.NotFound, await admin.DeleteAsync($"{Access(feed)}/999999"));
    }

    /// <summary>A grant id of another feed is not this feed's to remove.</summary>
    [Fact]
    public async Task A_grant_of_another_feed_is_not_removed()
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        var feed = await NewFeedAsync(admin);
        var other = await NewFeedAsync(admin);
        var group = await NewGroupAsync();

        using var granted = await admin.PutAsJsonAsync(Access(other), new { group, level = "read" });
        var id = JsonNode.Parse(await HttpAssert.SuccessBodyAsync(granted))!["id"]!.GetValue<int>();

        HttpAssert.Status(HttpStatusCode.NotFound, await admin.DeleteAsync($"{Access(feed)}/{id}"));
        Assert.Single(JsonNode.Parse(await HttpAssert.SuccessBodyAsync(await admin.GetAsync(Access(other))))!.AsArray());
    }

    [Fact]
    public async Task Only_a_service_token_with_the_admin_scope_manages_access()
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        var feed = await NewFeedAsync(admin);
        var group = await NewGroupAsync();
        using var made = await admin.PostAsJsonAsync("api/management/tokens", new { name = Unique(), scopes = new[] { "read", "push", "delete" } });
        var everyFeed = JsonNode.Parse(await made.Content.ReadAsStringAsync())!["token"]!.GetValue<string>();

        using var holder = server.CreateClient(everyFeed);
        HttpAssert.Status(HttpStatusCode.Forbidden, await holder.GetAsync(Access(feed)));
        HttpAssert.Status(HttpStatusCode.Forbidden, await holder.PutAsJsonAsync(Access(feed), new { group, level = "manage" }));
        using var stranger = server.CreateClient();
        HttpAssert.Status(HttpStatusCode.Unauthorized, await stranger.GetAsync(Access(feed)));
        Assert.Empty(JsonNode.Parse(await HttpAssert.SuccessBodyAsync(await admin.GetAsync(Access(feed))))!.AsArray());
    }

    private static string Access(string feed) => $"api/management/feeds/{feed}/access";

    private static async Task<string> NewFeedAsync(HttpClient admin)
    {
        var name = Unique();
        HttpAssert.Status(HttpStatusCode.Created, await admin.PostAsJsonAsync("api/management/feeds", new { name, kind = "package", anonymousRead = false }));
        return name;
    }

    private async Task<string> NewGroupAsync()
    {
        var name = Unique();
        await using var scope = server.Services.CreateAsyncScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<IGroupStore>().AddAsync(
            new Group { Name = name, NameLower = name, CreatedUtc = DateTime.UtcNow },
            CancellationToken.None));
        return name;
    }

    private async Task<string> NewUserAsync()
    {
        var name = Unique();
        await using var scope = server.Services.CreateAsyncScope();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher>();
        Assert.True(await scope.ServiceProvider.GetRequiredService<IUserStore>().AddAsync(
            new User { UserName = name, UserNameLower = name, PasswordHash = hasher.Hash("Correct-Horse-9"), SecurityStamp = AccountService.NewStamp(), CreatedUtc = DateTime.UtcNow },
            CancellationToken.None));
        return name;
    }

    /// <summary>Waits for the background writer: a request never waits on the audit table, so a test has to.</summary>
    private async Task<AuditEntry> WaitForAuditAsync(string action, string subject, string feed)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            await using (var scope = server.Services.CreateAsyncScope())
            {
                var found = (await scope.ServiceProvider.GetRequiredService<IAuditStore>().QueryAsync(new AuditQuery(Action: action, Take: 200), CancellationToken.None))
                    .FirstOrDefault(e => e.Subject == subject && e.Detail.Contains($"feed={feed}", StringComparison.Ordinal));
                if (found is not null)
                {
                    return found;
                }
            }

            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        throw new Xunit.Sdk.XunitException($"No {action} entry for {subject} on {feed} arrived within five seconds.");
    }

    private static string Unique() => "gr-" + Guid.NewGuid().ToString("N")[..10];
}
