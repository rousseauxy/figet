using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FiGet.Application.Ports;
using FiGet.Domain.Entities;
using FiGet.Integration.Tests.Infrastructure;
using FiGet.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace FiGet.Integration.Tests;

public sealed class SqliteRetentionManagementTests(SqliteServerFixture fixture) : RetentionManagementTests(fixture), IClassFixture<SqliteServerFixture>;

public sealed class SqlServerRetentionManagementTests(SqlServerServerFixture fixture) : RetentionManagementTests(fixture), IClassFixture<SqlServerServerFixture>;

/// <summary>
/// A feed's retention set, previewed and run by a script holding an admin token:
/// <c>/api/management/feeds/{name}/retention</c>. Which versions a rule removes is <c>RetentionPolicyTests</c>'; these
/// check that the API asks the same code and changes what it says it does.
/// </summary>
public abstract class RetentionManagementTests
{
    private readonly FiGetServerFixture server;

    protected RetentionManagementTests(FiGetServerFixture server)
    {
        this.server = server;
        server.SkipIfUnavailable();
    }

    [Fact]
    public async Task A_new_feed_has_no_rules_and_a_put_replaces_all_of_them()
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        var feed = await NewFeedAsync(admin);

        var none = await RulesAsync(admin, feed);
        Assert.Null(none["keepStable"]);
        Assert.Null(none["pruneCachedAfterDays"]);
        Assert.False(none["perMajorVersion"]!.GetValue<bool>());
        Assert.Equal("unlist", none["deletionBehavior"]!.GetValue<string>());

        using var set = await admin.PutAsJsonAsync(Retention(feed), new { keepStable = 5, keepPrerelease = 0, perMajorVersion = true, keepIfUsedWithinDays = 30 });
        var saved = JsonNode.Parse(await HttpAssert.SuccessBodyAsync(set))!;
        Assert.Equal(5, saved["keepStable"]!.GetValue<int>());
        Assert.Equal(0, saved["keepPrerelease"]!.GetValue<int>());
        Assert.True(saved["perMajorVersion"]!.GetValue<bool>());
        Assert.Equal(30, saved["keepIfUsedWithinDays"]!.GetValue<int>());
        Assert.Contains("keepStable=5 keepPrerelease=0 perMajor=True keepIfUsedDays=30", (await WaitForAuditAsync("feed.retention", feed)).Detail, StringComparison.Ordinal);

        // A second PUT is the whole policy: what it leaves out is no rule any more.
        using var replaced = await admin.PutAsJsonAsync(Retention(feed), new { keepStable = 2 });
        HttpAssert.Status(HttpStatusCode.OK, replaced);
        var after = await RulesAsync(admin, feed);
        Assert.Equal(2, after["keepStable"]!.GetValue<int>());
        Assert.Null(after["keepPrerelease"]);
        Assert.Null(after["keepIfUsedWithinDays"]);
        Assert.False(after["perMajorVersion"]!.GetValue<bool>());
    }

    [Fact]
    public async Task The_preview_lists_what_a_run_then_removes()
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        var feed = await NewFeedAsync(admin);
        var id = "Ret." + Guid.NewGuid().ToString("N")[..8];
        foreach (var version in (string[])["1.0.0", "2.0.0", "3.0.0"])
        {
            using var package = TestPackages.Create(id, version);
            HttpAssert.Status(HttpStatusCode.Created, await admin.PutAsync($"api/packages/{feed}/upload", new ByteArrayContent(package.ToArray())));
        }

        var empty = JsonNode.Parse(await HttpAssert.SuccessBodyAsync(await admin.GetAsync($"{Retention(feed)}/preview")))!;
        Assert.Equal(0, empty["count"]!.GetValue<int>());

        HttpAssert.Status(HttpStatusCode.OK, await admin.PutAsJsonAsync(Retention(feed), new { keepStable = 1 }));
        var preview = JsonNode.Parse(await HttpAssert.SuccessBodyAsync(await admin.GetAsync($"{Retention(feed)}/preview")))!;
        Assert.Equal(2, preview["count"]!.GetValue<int>());
        Assert.Equal(0, preview["freedBytes"]!.GetValue<long>());
        var planned = preview["versions"]!.AsArray();
        Assert.Equal(["1.0.0", "2.0.0"], planned.Select(v => v!["version"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        Assert.All(planned, v =>
        {
            Assert.Equal("olderStable", v!["reason"]!.GetValue<string>());
            Assert.Equal("unlist", v["action"]!.GetValue<string>());
            Assert.Equal("pushed", v["origin"]!.GetValue<string>());
        });

        using var ran = await admin.PostAsync($"{Retention(feed)}/run", null);
        var report = JsonNode.Parse(await HttpAssert.SuccessBodyAsync(ran))!;
        Assert.Equal(2, report["unlisted"]!.GetValue<int>());
        Assert.Equal(0, report["deleted"]!.GetValue<int>());
        Assert.False(report["more"]!.GetValue<bool>());
        Assert.Contains("unlisted=2 deleted=0", (await WaitForAuditAsync("retention.run", feed)).Detail, StringComparison.Ordinal);

        var versions = JsonNode.Parse(await HttpAssert.SuccessBodyAsync(await admin.GetAsync($"api/packages/{feed}/versions?name={id}")))!.AsArray();
        Assert.Equal(["3.0.0"], versions.Where(v => v!["listed"]!.GetValue<bool>()).Select(v => v!["version"]!.GetValue<string>()));
        Assert.Equal(0, JsonNode.Parse(await HttpAssert.SuccessBodyAsync(await admin.GetAsync($"{Retention(feed)}/preview")))!["count"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("{\"keepStable\":0}")]
    [InlineData("{\"keepPrerelease\":-1}")]
    [InlineData("{\"keepIfUsedWithinDays\":0}")]
    [InlineData("{\"pruneCachedAfterDays\":0}")]
    [InlineData("{\"keepStable\":\"five\"}")]
    [InlineData("[]")]
    public async Task A_rule_out_of_range_is_refused_and_nothing_changes(string body)
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        var feed = await NewFeedAsync(admin);
        HttpAssert.Status(HttpStatusCode.OK, await admin.PutAsJsonAsync(Retention(feed), new { keepStable = 3 }));

        using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        HttpAssert.Status(HttpStatusCode.BadRequest, await admin.PutAsync(Retention(feed), content));
        Assert.Equal(3, (await RulesAsync(admin, feed))["keepStable"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_directory_has_no_retention_and_an_unknown_feed_is_not_found()
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        var directory = await NewFeedAsync(admin, "directory");
        HttpAssert.Status(HttpStatusCode.Conflict, await admin.GetAsync(Retention(directory)));
        HttpAssert.Status(HttpStatusCode.Conflict, await admin.PutAsJsonAsync(Retention(directory), new { keepStable = 1 }));
        HttpAssert.Status(HttpStatusCode.Conflict, await admin.PostAsync($"{Retention(directory)}/run", null));
        HttpAssert.Status(HttpStatusCode.NotFound, await admin.GetAsync(Retention(Unique())));
        HttpAssert.Status(HttpStatusCode.NotFound, await admin.GetAsync($"{Retention(Unique())}/preview"));
    }

    [Fact]
    public async Task Only_a_service_token_with_the_admin_scope_manages_retention()
    {
        using var admin = server.CreateClient(FiGetServerFixture.AdminToken);
        var feed = await NewFeedAsync(admin);
        using var made = await admin.PostAsJsonAsync("api/management/tokens", new { name = Unique(), scopes = new[] { "read", "push", "delete" } });
        var everyFeed = JsonNode.Parse(await made.Content.ReadAsStringAsync())!["token"]!.GetValue<string>();

        using var holder = server.CreateClient(everyFeed);
        HttpAssert.Status(HttpStatusCode.Forbidden, await holder.GetAsync(Retention(feed)));
        HttpAssert.Status(HttpStatusCode.Forbidden, await holder.PutAsJsonAsync(Retention(feed), new { keepStable = 1 }));
        HttpAssert.Status(HttpStatusCode.Forbidden, await holder.PostAsync($"{Retention(feed)}/run", null));
        using var stranger = server.CreateClient();
        HttpAssert.Status(HttpStatusCode.Unauthorized, await stranger.GetAsync($"{Retention(feed)}/preview"));
        Assert.Null((await RulesAsync(admin, feed))["keepStable"]);
    }

    private static string Retention(string feed) => $"api/management/feeds/{feed}/retention";

    private static async Task<JsonNode> RulesAsync(HttpClient admin, string feed) =>
        JsonNode.Parse(await HttpAssert.SuccessBodyAsync(await admin.GetAsync(Retention(feed))))!;

    private static async Task<string> NewFeedAsync(HttpClient admin, string kind = "package")
    {
        var name = Unique();
        HttpAssert.Status(HttpStatusCode.Created, await admin.PostAsJsonAsync("api/management/feeds", new { name, kind }));
        return name;
    }

    /// <summary>Waits for the background writer: a request never waits on the audit table, so a test has to.</summary>
    private async Task<AuditEntry> WaitForAuditAsync(string action, string feed)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            await using (var scope = server.Services.CreateAsyncScope())
            {
                var found = (await scope.ServiceProvider.GetRequiredService<IAuditStore>().QueryAsync(new AuditQuery(Action: action, Take: 200), CancellationToken.None))
                    .FirstOrDefault(e => e.Subject == feed);
                if (found is not null)
                {
                    return found;
                }
            }

            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        throw new Xunit.Sdk.XunitException($"No {action} entry for {feed} arrived within five seconds.");
    }

    private static string Unique() => "rt-" + Guid.NewGuid().ToString("N")[..10];
}
