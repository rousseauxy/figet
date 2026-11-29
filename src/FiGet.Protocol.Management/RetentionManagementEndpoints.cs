using FiGet.Application.Packages;
using FiGet.Application.Ports;
using FiGet.Domain.Entities;
using FiGet.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace FiGet.Protocol.Management;

/// <summary>
/// A feed's retention and cache pruning, under <c>/api/management/feeds/{name}/retention</c>: the rules, what they would
/// remove now, and a run. The checks are <see cref="RetentionSettingsService"/>'s and what is removed is
/// <see cref="RetentionService"/>'s, the same code the retention page and the hourly job use.
/// </summary>
public static class RetentionManagementEndpoints
{
    public static IEndpointRouteBuilder MapRetentionManagement(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/management/feeds/{name}/retention");
        group.MapGet("", GetAsync);
        group.MapPut("", SetAsync).DisableAntiforgery();
        group.MapGet("/preview", PreviewAsync);
        group.MapPost("/run", RunAsync).DisableAntiforgery();
        return app;
    }

    /// <summary>Every rule of a feed. A null or missing field is no rule.</summary>
    public sealed record RetentionRequest(
        int? KeepStable,
        int? KeepPrerelease,
        bool? PerMajorVersion,
        int? KeepIfUsedWithinDays,
        int? PruneCachedAfterDays);

    private sealed record RulesJson(int? KeepStable, int? KeepPrerelease, bool PerMajorVersion, int? KeepIfUsedWithinDays, int? PruneCachedAfterDays, string DeletionBehavior);

    private sealed record RemovalJson(string Id, string Version, string Reason, string Action, bool Prerelease, bool Listed, string Origin, DateTime LastUsedUtc, long Size);

    private sealed record PreviewJson(int Count, long FreedBytes, int MaxPerRun, IReadOnlyList<RemovalJson> Versions);

    private sealed record RunJson(int Unlisted, int Deleted, int Pruned, long FreedBytes, bool More);

    private static async Task<IResult> GetAsync(HttpContext http, string name, IFeedStore feeds, CancellationToken cancellationToken)
    {
        if (await AdminAsync(http, cancellationToken) is { } error)
        {
            return error;
        }

        return await PackageFeedAsync(name, feeds, cancellationToken) switch
        {
            (null, var refusal) => refusal!,
            (var feed, _) => Results.Json(Describe(feed!), ManagementAccess.Json),
        };
    }

    /// <summary>Replaces every rule: what is left out is no rule, so the body is the whole policy. 200 with the rules saved.</summary>
    private static async Task<IResult> SetAsync(HttpContext http, string name, IFeedStore feeds, RetentionSettingsService settings, AuditLog audit, CancellationToken cancellationToken)
    {
        if (await AdminAsync(http, cancellationToken) is { } error)
        {
            return error;
        }

        var (feed, refusal) = await PackageFeedAsync(name, feeds, cancellationToken);
        if (feed is null)
        {
            return refusal!;
        }

        if (await ManagementAccess.ReadAsync<RetentionRequest>(http, cancellationToken) is not { } request)
        {
            return Refuse(StatusCodes.Status400BadRequest, "Send a JSON object: keepStable, keepPrerelease, perMajorVersion, keepIfUsedWithinDays, pruneCachedAfterDays. A field left out or null is no rule.");
        }

        var rules = new RetentionRules(request.KeepStable, request.KeepPrerelease, request.PerMajorVersion ?? false, request.KeepIfUsedWithinDays, request.PruneCachedAfterDays);
        var change = await settings.SaveAsync(feed, rules, cancellationToken);
        switch (change.Status)
        {
            case RetentionChangeStatus.Invalid:
                return Refuse(StatusCodes.Status400BadRequest, change.Problem!);
            case RetentionChangeStatus.NotAPackageFeed:
                return NotAPackageFeed();
            case RetentionChangeStatus.NotFound:
                return NotFound(name);
        }

        audit.Record(http, "feed.retention", feed.Name, change.AuditDetail);
        var after = await feeds.FindAsync(feed.Name, cancellationToken) ?? feed;
        return Results.Json(Describe(after), ManagementAccess.Json);
    }

    /// <summary>What a run would remove now, in the order it removes them. Nothing changes.</summary>
    private static async Task<IResult> PreviewAsync(HttpContext http, string name, IFeedStore feeds, RetentionService retention, CancellationToken cancellationToken)
    {
        if (await AdminAsync(http, cancellationToken) is { } error)
        {
            return error;
        }

        var (feed, refusal) = await PackageFeedAsync(name, feeds, cancellationToken);
        if (feed is null)
        {
            return refusal!;
        }

        var plan = await retention.PreviewAsync(feed, cancellationToken);
        var versions = plan.Select(r => Describe(r, feed.DeletionBehavior)).ToList();
        var freed = plan.Where(r => Deletes(r, feed.DeletionBehavior)).Sum(r => r.Version.Size);
        return Results.Json(new PreviewJson(versions.Count, freed, RetentionService.MaxRemovalsPerRun, versions), ManagementAccess.Json);
    }

    /// <summary>Runs the feed's rules now, as the hourly job would: at most <see cref="RetentionService.MaxRemovalsPerRun"/> versions.</summary>
    private static async Task<IResult> RunAsync(HttpContext http, string name, IFeedStore feeds, RetentionService retention, AuditLog audit, CancellationToken cancellationToken)
    {
        if (await AdminAsync(http, cancellationToken) is { } error)
        {
            return error;
        }

        var (feed, refusal) = await PackageFeedAsync(name, feeds, cancellationToken);
        if (feed is null)
        {
            return refusal!;
        }

        var report = await retention.RunAsync(feed, cancellationToken);
        audit.Record(http, "retention.run", feed.Name, RetentionService.Describe(feed.Name, report));
        return Results.Json(new RunJson(report.Unlisted, report.Deleted, report.Pruned, report.FreedBytes, report.StoppedAtLimit), ManagementAccess.Json);
    }

    private static async Task<(Feed? Feed, IResult? Refusal)> PackageFeedAsync(string name, IFeedStore feeds, CancellationToken cancellationToken)
    {
        if (await feeds.FindAsync(name, cancellationToken) is not { } feed)
        {
            return (null, NotFound(name));
        }

        return feed.Kind == FeedKind.Assets ? (null, NotAPackageFeed()) : (feed, null);
    }

    private static bool Deletes(RetentionRemoval removal, PackageDeletionBehavior behavior) =>
        removal.Reason == RetentionReason.UnusedCache || behavior == PackageDeletionBehavior.HardDelete;

    private static RulesJson Describe(Feed feed) => new(
        feed.RetainStableVersions,
        feed.RetainPrereleaseVersions,
        feed.RetainPerMajorVersion,
        feed.RetainIfUsedWithinDays,
        feed.PruneCachedAfterDays,
        feed.DeletionBehavior == PackageDeletionBehavior.HardDelete ? "delete" : "unlist");

    private static RemovalJson Describe(RetentionRemoval removal, PackageDeletionBehavior behavior) => new(
        removal.Version.Id,
        removal.Version.NormalizedVersion,
        removal.Reason switch
        {
            RetentionReason.OlderStable => "olderStable",
            RetentionReason.OlderPrerelease => "olderPrerelease",
            _ => "unusedCache",
        },
        Deletes(removal, behavior) ? "delete" : "unlist",
        removal.Version.IsPrerelease,
        removal.Version.Listed,
        removal.Version.Origin == PackageOrigin.Cached ? "cached" : "pushed",
        removal.Version.LastUsedUtc,
        removal.Version.Size);

    private static Task<IResult?> AdminAsync(HttpContext http, CancellationToken cancellationToken) =>
        ManagementAccess.AdminAsync(http, "feed management", "Managing feeds takes a service token with the admin scope.", cancellationToken);

    private static IResult Refuse(int status, string message) => ManagementAccess.Refuse(status, message);

    private static IResult NotFound(string name) =>
        Refuse(StatusCodes.Status404NotFound, $"There is no feed or asset directory named '{name}'.");

    private static IResult NotAPackageFeed() =>
        Refuse(StatusCodes.Status409Conflict, "An asset directory has no retention: it holds files, not package versions.");
}
