using FiGet.Domain.Feeds;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;

namespace FiGet.Http;

/// <summary>
/// The proxies whose word on the client's address is taken: <c>FiGet:TrustedProxies</c>, addresses and CIDR ranges in
/// the form a feed's allowed networks take.
///
/// The framework's own switch (<c>ASPNETCORE_FORWARDEDHEADERS_ENABLED</c>) trusts one hop: the last <c>X-Forwarded-For</c>
/// entry, whoever wrote it. Behind two proxies - a load balancer, then a cluster's router - that entry is the load
/// balancer, and every request in the audit log came from it. With a list, the middleware walks the header from the right
/// for as long as the address it reached is a listed proxy, and stops at the first that is not: the client. An entry the
/// client wrote itself sits left of that and is never reached.
/// </summary>
public static class TrustedProxies
{
    /// <summary>
    /// Sets the forwarded-headers options from the list; nothing when it is empty, which leaves the framework's switch
    /// as it was. Throws on an entry that is not an address or a range, so a typo stops the start rather than trusting
    /// less than was meant.
    /// </summary>
    public static void Apply(ForwardedHeadersOptions options, string? list)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(list))
        {
            return;
        }

        if (!FeedNetworks.TryParse(list, out var networks, out var invalid))
        {
            throw new InvalidOperationException($"FiGet:TrustedProxies: '{invalid}' is not an address or a CIDR range (10.0.0.0/8, not 10.0.0.1/8).");
        }

        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.ForwardLimit = null;
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var network in networks)
        {
            options.KnownIPNetworks.Add(network);
        }
    }
}
