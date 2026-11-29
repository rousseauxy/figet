using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FiGet.Application.Accounts;
using FiGet.Application.Ports;
using FiGet.Domain.Entities;
using FiGet.Integration.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace FiGet.Integration.Tests;

public sealed class SqliteGroupManagementTests(SqliteServerFixture fixture) : GroupManagementTests(fixture), IClassFixture<SqliteServerFixture>;

public sealed class SqlServerGroupManagementTests(SqlServerServerFixture fixture) : GroupManagementTests(fixture), IClassFixture<SqlServerServerFixture>;

/// <summary>Groups made, renamed, filled and deleted by a script holding an admin token: <c>/api/management/groups</c>.</summary>
public abstract class GroupManagementTests
{
    private readonly FiGetServerFixture server;

    protected GroupManagementTests(FiGetServerFixture server)
    {
        this.server = server;
        server.SkipIfUnavailable();
    }

    [Fact]
    public async Task A_group_is_made_filled_granted_renamed_and_deleted()
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        var name = Unique();
        var user = await NewUserAsync();

        using var created = await admin.PostAsJsonAsync(Groups, new { name, description = "  Builds  " });
        HttpAssert.Status(HttpStatusCode.Created, created);
        var made = JsonNode.Parse(await created.Content.ReadAsStringAsync())!;
        Assert.Equal(name, made["name"]!.GetValue<string>());
        Assert.Equal("Builds", made["description"]!.GetValue<string>());
        Assert.Empty(made["members"]!.AsArray());
        Assert.Equal(name, (await WaitForAuditAsync("group.create", name)).Subject);
        Assert.Contains(JsonNode.Parse(await HttpAssert.SuccessBodyAsync(await admin.GetAsync(Groups)))!.AsArray(), g => g!["name"]!.GetValue<string>() == name);

        // Twice is not an error, and the second adds nothing.
        using var joined = await admin.PutAsync($"{Groups}/{name}/members/{user}", null);
        var member = Assert.Single(JsonNode.Parse(await HttpAssert.SuccessBodyAsync(joined))!["members"]!.AsArray())!;
        Assert.Equal(user, member["userName"]!.GetValue<string>());
        Assert.False(member["fromProvider"]!.GetValue<bool>());
        HttpAssert.Status(HttpStatusCode.OK, await admin.PutAsync($"{Groups}/{name.ToUpperInvariant()}/members/{user}", null));
        Assert.Contains($"group={name}", (await WaitForAuditAsync("group.member.add", user)).Detail, StringComparison.Ordinal);

        // A grant to the group follows it through a rename.
        var feed = Unique();
        HttpAssert.Status(HttpStatusCode.Created, await admin.PostAsJsonAsync("api/management/feeds", new { name = feed, kind = "package" }));
        HttpAssert.Status(HttpStatusCode.OK, await admin.PutAsJsonAsync($"api/management/feeds/{feed}/access", new { group = name, level = "publish" }));
        var renamed = name + "-new";
        using var patched = await admin.PatchAsJsonAsync($"{Groups}/{name}", new { name = renamed });
        var after = JsonNode.Parse(await HttpAssert.SuccessBodyAsync(patched))!;
        Assert.Equal(renamed, after["name"]!.GetValue<string>());
        Assert.Equal("Builds", after["description"]!.GetValue<string>());
        var grant = Assert.Single(after["grants"]!.AsArray())!;
        Assert.Equal(feed, grant["feed"]!.GetValue<string>());
        Assert.Equal("publish", grant["level"]!.GetValue<string>());
        Assert.Contains($"was={name}", (await WaitForAuditAsync("group.update", renamed)).Detail, StringComparison.Ordinal);
        HttpAssert.Status(HttpStatusCode.NotFound, await admin.GetAsync($"{Groups}/{name}"));

        using var left = await admin.DeleteAsync($"{Groups}/{renamed}/members/{user}");
        Assert.Empty(JsonNode.Parse(await HttpAssert.SuccessBodyAsync(left))!["members"]!.AsArray());
        HttpAssert.Status(HttpStatusCode.OK, await admin.DeleteAsync($"{Groups}/{renamed}/members/{user}"));

        HttpAssert.Status(HttpStatusCode.BadRequest, await admin.DeleteAsync($"{Groups}/{renamed}"));
        HttpAssert.Status(HttpStatusCode.BadRequest, await admin.DeleteAsync($"{Groups}/{renamed}?confirm={name}"));
        HttpAssert.Status(HttpStatusCode.NoContent, await admin.DeleteAsync($"{Groups}/{renamed}?confirm={renamed}"));
        HttpAssert.Status(HttpStatusCode.NotFound, await admin.GetAsync($"{Groups}/{renamed}"));
        Assert.Empty(JsonNode.Parse(await HttpAssert.SuccessBodyAsync(await admin.GetAsync($"api/management/feeds/{feed}/access")))!.AsArray());
    }

    [Theory]
    [InlineData("{\"name\":\"\"}")]
    [InlineData("{\"name\":\"-starts-with-a-dash\"}")]
    [InlineData("{\"name\":\"has space\"}")]
    [InlineData("{\"description\":\"no name\"}")]
    [InlineData("[]")]
    public async Task A_group_without_a_valid_name_is_refused(string body)
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        HttpAssert.Status(HttpStatusCode.BadRequest, await admin.PostAsync(Groups, content));
    }

    [Fact]
    public async Task Two_groups_cannot_share_a_name()
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        var first = Unique();
        var second = Unique();
        HttpAssert.Status(HttpStatusCode.Created, await admin.PostAsJsonAsync(Groups, new { name = first }));
        HttpAssert.Status(HttpStatusCode.Conflict, await admin.PostAsJsonAsync(Groups, new { name = first.ToUpperInvariant() }));
        HttpAssert.Status(HttpStatusCode.Created, await admin.PostAsJsonAsync(Groups, new { name = second }));
        HttpAssert.Status(HttpStatusCode.Conflict, await admin.PatchAsJsonAsync($"{Groups}/{second}", new { name = first }));
        HttpAssert.Status(HttpStatusCode.BadRequest, await admin.PatchAsJsonAsync($"{Groups}/{second}", new { name = "bad name" }));
    }

    [Fact]
    public async Task An_unknown_group_or_account_is_not_found()
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        var name = Unique();
        HttpAssert.Status(HttpStatusCode.Created, await admin.PostAsJsonAsync(Groups, new { name }));

        HttpAssert.Status(HttpStatusCode.NotFound, await admin.PutAsync($"{Groups}/{name}/members/{Unique()}", null));
        HttpAssert.Status(HttpStatusCode.NotFound, await admin.PutAsync($"{Groups}/{Unique()}/members/{await NewUserAsync()}", null));
        HttpAssert.Status(HttpStatusCode.NotFound, await admin.PatchAsJsonAsync($"{Groups}/{Unique()}", new { description = "x" }));
        HttpAssert.Status(HttpStatusCode.NotFound, await admin.DeleteAsync($"{Groups}/{Unique()}?confirm=x"));
    }

    [Fact]
    public async Task Only_a_service_token_with_the_admin_scope_manages_groups()
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        var name = Unique();
        using var made = await admin.PostAsJsonAsync("api/management/tokens", new { name = Unique(), scopes = new[] { "read", "push", "delete" } });
        var everyFeed = JsonNode.Parse(await made.Content.ReadAsStringAsync())!["token"]!.GetValue<string>();

        using var holder = server.CreateClient(everyFeed);
        HttpAssert.Status(HttpStatusCode.Forbidden, await holder.GetAsync(Groups));
        HttpAssert.Status(HttpStatusCode.Forbidden, await holder.PostAsJsonAsync(Groups, new { name }));
        using var stranger = server.CreateClient();
        HttpAssert.Status(HttpStatusCode.Unauthorized, await stranger.GetAsync(Groups));
        HttpAssert.Status(HttpStatusCode.NotFound, await admin.GetAsync($"{Groups}/{name}"));
    }

    private const string Groups = "api/management/groups";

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
    private async Task<AuditEntry> WaitForAuditAsync(string action, string subject)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            await using (var scope = server.Services.CreateAsyncScope())
            {
                var found = (await scope.ServiceProvider.GetRequiredService<IAuditStore>().QueryAsync(new AuditQuery(Action: action, Take: 200), CancellationToken.None))
                    .FirstOrDefault(e => e.Subject == subject);
                if (found is not null)
                {
                    return found;
                }
            }

            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        throw new Xunit.Sdk.XunitException($"No {action} entry for {subject} arrived within five seconds.");
    }

    private static string Unique() => "gp-" + Guid.NewGuid().ToString("N")[..10];
}
