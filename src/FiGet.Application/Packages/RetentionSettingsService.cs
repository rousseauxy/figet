using System.Globalization;
using FiGet.Application.Ports;
using FiGet.Domain.Entities;

namespace FiGet.Application.Packages;

public enum RetentionChangeStatus
{
    Saved,

    /// <summary>The feed no longer exists.</summary>
    NotFound,

    /// <summary>A count or a number of days outside what <see cref="RetentionRules.Problem"/> allows.</summary>
    Invalid,

    /// <summary>The feed is an asset directory: retention is about package versions.</summary>
    NotAPackageFeed,
}

/// <summary>The outcome of saving a feed's retention rules, with why it was refused or the line the audit log records.</summary>
public sealed record RetentionChange(RetentionChangeStatus Status, string? Problem = null, string? AuditDetail = null)
{
    public bool Succeeded => Status == RetentionChangeStatus.Saved;
}

/// <summary>
/// Saving a feed's retention and cache pruning rules. The checks lived in the retention page; the page and the management
/// API now both come here, so both refuse the same values and write the same <c>feed.retention</c> audit line. What the
/// rules remove, and the run itself, are <see cref="RetentionService"/>'s.
/// </summary>
public sealed class RetentionSettingsService(IFeedStore feeds)
{
    /// <summary>Replaces every rule of the feed with <paramref name="rules"/>: a null is no rule, not "keep what it was".</summary>
    public async Task<RetentionChange> SaveAsync(Feed feed, RetentionRules rules, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(rules);
        if (feed.Kind == FeedKind.Assets)
        {
            return new RetentionChange(RetentionChangeStatus.NotAPackageFeed);
        }

        if (rules.Problem() is { } problem)
        {
            return new RetentionChange(RetentionChangeStatus.Invalid, problem);
        }

        return await feeds.UpdateRetentionAsync(feed.Key, rules, cancellationToken)
            ? new RetentionChange(RetentionChangeStatus.Saved, AuditDetail: Describe(rules))
            : new RetentionChange(RetentionChangeStatus.NotFound);
    }

    /// <summary>The rules as the audit log records them.</summary>
    public static string Describe(RetentionRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return $"keepStable={Number(rules.KeepStable, "all")} keepPrerelease={Number(rules.KeepPrerelease, "all")} perMajor={rules.PerMajorVersion} "
            + $"keepIfUsedDays={Number(rules.KeepIfUsedWithinDays, "-")} pruneCachedDays={Number(rules.PruneCachedAfterDays, "never")}";
    }

    private static string Number(int? value, string none) => value?.ToString(CultureInfo.InvariantCulture) ?? none;
}
