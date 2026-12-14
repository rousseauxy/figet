using System.Net;
using FiGet.Application.Ports;
using FiGet.Domain.Entities;
using FiGet.Integration.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace FiGet.Integration.Tests;

/// <summary>
/// The address an audit entry records. Found by the 2026-09-14 review: it was the raw <c>X-Forwarded-For</c> header, so
/// every "from" in the audit log was whatever the client wrote there, even behind the documented proxy set-up. Each case
/// has a server of its own, because refused keys are recorded once per address a window and a shared server would
/// swallow the second entry.
/// </summary>
public sealed class AuditCallerTests(AuditCallerServerFixture server) : IClassFixture<AuditCallerServerFixture>
{
    [Fact]
    public async Task Without_a_trusted_proxy_the_caller_is_the_connection_address_whatever_the_header_says()
    {
        using var client = server.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/nuget/public/v3/index.json");
        request.Headers.Add("X-NuGet-ApiKey", "figet_not_a_key_" + Guid.NewGuid().ToString("N")[..8]);
        request.Headers.Add("X-Forwarded-For", "203.0.113.7");
        HttpAssert.Status(HttpStatusCode.OK, await client.SendAsync(request));

        var entry = await AuditWait.ForAsync(server, "token.refused");
        Assert.True(IPAddress.IsLoopback(IPAddress.Parse(entry.Caller)), $"The caller was '{entry.Caller}'.");
    }
}

public sealed class AuditCallerServerFixture() : FiGetServerFixture(TestDatabase.Sqlite);

/// <summary>A server with the forwarded-headers switch on, as docs/configuration.md tells operators to run it behind a proxy.</summary>
public sealed class ForwardedHeadersServerFixture() : FiGetServerFixture(TestDatabase.Sqlite)
{
    protected override void Configure(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseSetting("ForwardedHeaders_Enabled", "true");
    }
}

public sealed class AuditCallerBehindProxyTests(ForwardedHeadersServerFixture server) : IClassFixture<ForwardedHeadersServerFixture>
{
    /// <summary>A proxy that appends leaves the client's own text first and the address it saw last; the last one is recorded.</summary>
    [Fact]
    public async Task Behind_a_proxy_that_appends_the_caller_is_the_address_the_proxy_saw()
    {
        using var client = server.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/nuget/public/v3/index.json");
        request.Headers.Add("X-NuGet-ApiKey", "figet_not_a_key_" + Guid.NewGuid().ToString("N")[..8]);
        request.Headers.Add("X-Forwarded-For", "198.51.100.9, 10.0.0.5");
        HttpAssert.Status(HttpStatusCode.OK, await client.SendAsync(request));

        var entry = await AuditWait.ForAsync(server, "token.refused");
        Assert.Equal("10.0.0.5", entry.Caller);
    }
}

/// <summary>A load balancer, then a cluster's router, listed as trusted; the test client is the router.</summary>
public sealed class TrustedProxiesServerFixture() : FiGetServerFixture(TestDatabase.Sqlite)
{
    protected override void Configure(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseSetting("FiGet:TrustedProxies", "127.0.0.1, ::1, 10.34.15.0/24");
    }
}

/// <summary>The same list with the framework's switch on as well, as a deployment that had the switch adds the list.</summary>
public sealed class TrustedProxiesWithSwitchServerFixture() : FiGetServerFixture(TestDatabase.Sqlite)
{
    protected override void Configure(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseSetting("ForwardedHeaders_Enabled", "true");
        builder.UseSetting("FiGet:TrustedProxies", "127.0.0.1, ::1, 10.34.15.0/24");
    }
}

/// <summary>
/// Behind two proxies the one-hop switch recorded the load balancer for every request. With both listed, the caller is
/// the first address from the right that is not a listed proxy, and what the client wrote left of it is never reached.
/// </summary>
public abstract class AuditCallerBehindTwoProxiesTests(FiGetServerFixture server)
{
    [Fact]
    public async Task The_caller_is_the_client_the_load_balancer_saw()
    {
        using var client = server.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/nuget/public/v3/index.json");
        request.Headers.Add("X-NuGet-ApiKey", "figet_not_a_key_" + Guid.NewGuid().ToString("N")[..8]);
        request.Headers.Add("X-Forwarded-For", "198.51.100.9, 172.30.0.57, 10.34.15.4");
        HttpAssert.Status(HttpStatusCode.OK, await client.SendAsync(request));

        var entry = await AuditWait.ForAsync(server, "token.refused", caller: "172.30.0.57");
        Assert.Equal("172.30.0.57", entry.Caller);
    }

    /// <summary>
    /// Hops written in the IPv4-mapped IPv6 form, as a dual-stack hop does: a listed IPv4 range still matches the mapped
    /// proxy, and the caller is recorded as plain IPv4 (FG-72: it read ::ffff:10.x.x.x on 1.10.2).
    /// </summary>
    [Fact]
    public async Task A_mapped_client_and_proxy_give_a_plain_IPv4_caller()
    {
        using var client = server.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/nuget/public/v3/index.json");
        request.Headers.Add("X-NuGet-ApiKey", "figet_not_a_key_" + Guid.NewGuid().ToString("N")[..8]);
        request.Headers.Add("X-Forwarded-For", "198.51.100.9, ::ffff:172.30.0.58, ::ffff:10.34.15.4");
        HttpAssert.Status(HttpStatusCode.OK, await client.SendAsync(request));

        // Waits for this caller's entry: the sibling test's refusal is written in the background and can be the newest.
        var entry = await AuditWait.ForAsync(server, "token.refused", caller: "172.30.0.58");
        Assert.Equal("172.30.0.58", entry.Caller);
    }
}

public sealed class AuditCallerTrustedProxiesTests(TrustedProxiesServerFixture server)
    : AuditCallerBehindTwoProxiesTests(server), IClassFixture<TrustedProxiesServerFixture>;

public sealed class AuditCallerTrustedProxiesWithSwitchTests(TrustedProxiesWithSwitchServerFixture server)
    : AuditCallerBehindTwoProxiesTests(server), IClassFixture<TrustedProxiesWithSwitchServerFixture>;

internal static class AuditWait
{
    /// <summary>
    /// Waits for an audit entry, and for <em>the caller's own</em> entry when it names a subject. Without that, a test
    /// takes whichever entry is newest - and the classes sharing a server run in parallel, so on a busy run that is a
    /// sibling's. It fails about one run in four otherwise, which is the worst frequency a test can have.
    /// </summary>
    public static async Task<AuditEntry> ForAsync(FiGetServerFixture server, string action, string? subject = null, string? caller = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            await using (var scope = server.Services.CreateAsyncScope())
            {
                var entries = await scope.ServiceProvider.GetRequiredService<IAuditStore>()
                    .QueryAsync(new AuditQuery(action, null, null, null, null, null, 50), CancellationToken.None);
                var found = entries.FirstOrDefault(e =>
                    (subject is null || string.Equals(e.Subject, subject, StringComparison.Ordinal))
                    && (caller is null || string.Equals(e.Caller, caller, StringComparison.Ordinal)));
                if (found is not null)
                {
                    return found;
                }
            }

            Assert.True(DateTime.UtcNow < deadline, $"No audit entry '{action}'{(subject is null ? "" : $" for '{subject}'")}{(caller is null ? "" : $" from '{caller}'")} within ten seconds.");
            await Task.Delay(200);
        }
    }
}
