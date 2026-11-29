using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FiGet.Application.Accounts;
using FiGet.Application.Ports;
using FiGet.Domain.Entities;
using FiGet.Integration.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace FiGet.Integration.Tests;

public sealed class SqliteAccountManagementTests(SqliteServerFixture fixture) : AccountManagementTests(fixture), IClassFixture<SqliteServerFixture>;

public sealed class SqlServerAccountManagementTests(SqlServerServerFixture fixture) : AccountManagementTests(fixture), IClassFixture<SqlServerServerFixture>;

/// <summary>
/// Accounts read and plain users made, switched off and deleted by a script holding an admin token:
/// <c>/api/management/accounts</c>. A token never changes an admin, never makes one, and never sets a password of an
/// account that exists.
/// </summary>
public abstract class AccountManagementTests
{
    private readonly FiGetServerFixture server;

    protected AccountManagementTests(FiGetServerFixture server)
    {
        this.server = server;
        server.SkipIfUnavailable();
    }

    [Fact]
    public async Task A_plain_user_is_made_switched_off_and_on_and_deleted()
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        var name = Unique();

        using var created = await admin.PostAsJsonAsync(Accounts, new { userName = name, displayName = "Build agent", email = "agent@example.test", password = "first-password-1" });
        HttpAssert.Status(HttpStatusCode.Created, created);
        var made = JsonNode.Parse(await created.Content.ReadAsStringAsync())!;
        Assert.Equal("user", made["role"]!.GetValue<string>());
        Assert.True(made["mustChangePassword"]!.GetValue<bool>());
        Assert.False(made["disabled"]!.GetValue<bool>());
        Assert.Empty(made["groups"]!.AsArray());
        Assert.Contains("role=User", (await WaitForAuditAsync("user.create", name)).Detail, StringComparison.Ordinal);
        Assert.Contains(JsonNode.Parse(await HttpAssert.SuccessBodyAsync(await admin.GetAsync(Accounts)))!.AsArray(), a => a!["userName"]!.GetValue<string>() == name);

        using var off = await admin.PatchAsJsonAsync($"{Accounts}/{name}", new { disabled = true });
        Assert.True(JsonNode.Parse(await HttpAssert.SuccessBodyAsync(off))!["disabled"]!.GetValue<bool>());
        Assert.Equal(name, (await WaitForAuditAsync("user.disable", name)).Subject);
        using var on = await admin.PatchAsJsonAsync($"{Accounts}/{name.ToUpperInvariant()}", new { disabled = false });
        Assert.False(JsonNode.Parse(await HttpAssert.SuccessBodyAsync(on))!["disabled"]!.GetValue<bool>());

        HttpAssert.Status(HttpStatusCode.BadRequest, await admin.DeleteAsync($"{Accounts}/{name}"));
        HttpAssert.Status(HttpStatusCode.NoContent, await admin.DeleteAsync($"{Accounts}/{name}?confirm={name}"));
        HttpAssert.Status(HttpStatusCode.NotFound, await admin.GetAsync($"{Accounts}/{name}"));
        Assert.Equal(name, (await WaitForAuditAsync("user.delete", name)).Subject);
    }

    [Fact]
    public async Task One_account_shows_the_groups_it_is_in()
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        var name = await NewAccountAsync(UserRole.User);
        var group = Unique();
        HttpAssert.Status(HttpStatusCode.Created, await admin.PostAsJsonAsync("api/management/groups", new { name = group }));
        HttpAssert.Status(HttpStatusCode.OK, await admin.PutAsync($"api/management/groups/{group}/members/{name}", null));

        var account = JsonNode.Parse(await HttpAssert.SuccessBodyAsync(await admin.GetAsync($"{Accounts}/{name}")))!;
        Assert.Equal(group, Assert.Single(account["groups"]!.AsArray())!.GetValue<string>());
    }

    [Theory]
    [InlineData(UserRole.Admin)]
    [InlineData(UserRole.SuperAdmin)]
    public async Task An_admin_is_read_but_never_changed(UserRole role)
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        var name = await NewAccountAsync(role);

        var account = JsonNode.Parse(await HttpAssert.SuccessBodyAsync(await admin.GetAsync($"{Accounts}/{name}")))!;
        Assert.Equal(role == UserRole.Admin ? "admin" : "superadmin", account["role"]!.GetValue<string>());

        HttpAssert.Status(HttpStatusCode.Forbidden, await admin.PatchAsJsonAsync($"{Accounts}/{name}", new { disabled = true }));
        HttpAssert.Status(HttpStatusCode.Forbidden, await admin.PatchAsJsonAsync($"{Accounts}/{name}", new { disabled = false }));
        HttpAssert.Status(HttpStatusCode.Forbidden, await admin.DeleteAsync($"{Accounts}/{name}?confirm={name}"));

        await using var scope = server.Services.CreateAsyncScope();
        var stored = (await scope.ServiceProvider.GetRequiredService<IUserStore>().FindByUserNameAsync(name, CancellationToken.None))!;
        Assert.False(stored.IsDisabled);
        Assert.Equal(role, stored.Role);
    }

    [Theory]
    [InlineData("{\"userName\":\"NAME\",\"password\":\"first-password-1\",\"role\":\"admin\"}", HttpStatusCode.Forbidden)]
    [InlineData("{\"userName\":\"NAME\",\"password\":\"first-password-1\",\"role\":\"superadmin\"}", HttpStatusCode.Forbidden)]
    [InlineData("{\"userName\":\"NAME\",\"password\":\"short\"}", HttpStatusCode.BadRequest)]
    [InlineData("{\"userName\":\"NAME\"}", HttpStatusCode.BadRequest)]
    [InlineData("{\"userName\":\"bad name\",\"password\":\"first-password-1\"}", HttpStatusCode.BadRequest)]
    [InlineData("{\"password\":\"first-password-1\"}", HttpStatusCode.BadRequest)]
    public async Task An_account_a_token_may_not_make_is_refused_and_nothing_is_made(string body, HttpStatusCode expected)
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        var name = Unique();
        using var content = new StringContent(body.Replace("NAME", name, StringComparison.Ordinal), System.Text.Encoding.UTF8, "application/json");
        HttpAssert.Status(expected, await admin.PostAsync(Accounts, content));
        HttpAssert.Status(HttpStatusCode.NotFound, await admin.GetAsync($"{Accounts}/{name}"));
    }

    [Fact]
    public async Task A_change_other_than_disabled_is_refused_and_a_taken_name_conflicts()
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        var name = await NewAccountAsync(UserRole.User);

        HttpAssert.Status(HttpStatusCode.BadRequest, await admin.PatchAsJsonAsync($"{Accounts}/{name}", new { password = "another-password-1" }));
        HttpAssert.Status(HttpStatusCode.BadRequest, await admin.PatchAsJsonAsync($"{Accounts}/{name}", new { role = "admin" }));
        HttpAssert.Status(HttpStatusCode.Conflict, await admin.PostAsJsonAsync(Accounts, new { userName = name, password = "first-password-1" }));
        HttpAssert.Status(HttpStatusCode.NotFound, await admin.PatchAsJsonAsync($"{Accounts}/{Unique()}", new { disabled = true }));
    }

    [Fact]
    public async Task Only_a_service_token_with_the_admin_scope_manages_accounts()
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        using var made = await admin.PostAsJsonAsync("api/management/tokens", new { name = Unique(), scopes = new[] { "read", "push", "delete" } });
        var everyFeed = JsonNode.Parse(await made.Content.ReadAsStringAsync())!["token"]!.GetValue<string>();
        var name = Unique();

        using var holder = server.CreateClient(everyFeed);
        HttpAssert.Status(HttpStatusCode.Forbidden, await holder.GetAsync(Accounts));
        HttpAssert.Status(HttpStatusCode.Forbidden, await holder.PostAsJsonAsync(Accounts, new { userName = name, password = "first-password-1" }));
        using var stranger = server.CreateClient();
        HttpAssert.Status(HttpStatusCode.Unauthorized, await stranger.GetAsync(Accounts));
        HttpAssert.Status(HttpStatusCode.NotFound, await admin.GetAsync($"{Accounts}/{name}"));
    }

    private const string Accounts = "api/management/accounts";

    private async Task<string> NewAccountAsync(UserRole role)
    {
        var name = Unique();
        await using var scope = server.Services.CreateAsyncScope();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher>();
        Assert.True(await scope.ServiceProvider.GetRequiredService<IUserStore>().AddAsync(
            new User { UserName = name, UserNameLower = name, Role = role, PasswordHash = hasher.Hash("Correct-Horse-9"), SecurityStamp = AccountService.NewStamp(), CreatedUtc = DateTime.UtcNow },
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

    private static string Unique() => "ac-" + Guid.NewGuid().ToString("N")[..10];
}
