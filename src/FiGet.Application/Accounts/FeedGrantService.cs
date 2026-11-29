using FiGet.Application.Ports;
using FiGet.Domain.Entities;

namespace FiGet.Application.Accounts;

/// <summary>Whom a grant is for: an account or a group, by key.</summary>
public enum GrantSubjectKind
{
    User,
    Group,
}

public enum GrantChangeStatus
{
    Saved,

    /// <summary>The account or group, or the grant on this feed, does not exist.</summary>
    NotFound,

    /// <summary>A level that is not one of the defined ones.</summary>
    Invalid,
}

/// <summary>
/// The outcome of a change to a feed's access list: the grant as it now is (null after a removal, or when the level set
/// was None), whom it is for by name, and the line the audit log records.
/// </summary>
public sealed record GrantResult(GrantChangeStatus Status, FeedGrant? Grant = null, string? Subject = null, string? AuditDetail = null)
{
    public bool Succeeded => Status == GrantChangeStatus.Saved;
}

/// <summary>
/// Who has access to one feed or asset directory: granting a level to an account or a group, and taking a grant away.
/// These rules lived in the access page's endpoints; the page and the management API now both come here, so the audit
/// lines (<c>access.set</c>, <c>access.remove</c>) read the same whichever made the change.
/// </summary>
public sealed class FeedGrantService(IFeedPermissionStore permissions, IUserStore users, IGroupStore groups)
{
    /// <summary>
    /// Grants <paramref name="level"/> to the account or group, replacing what it had. None removes its grant. The level
    /// goes to that account or group only; what its members get through other groups is not touched.
    /// </summary>
    public async Task<GrantResult> SetAsync(Feed feed, GrantSubjectKind kind, int subjectKey, FeedAccessLevel level, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(level) || !Enum.IsDefined(kind))
        {
            return new GrantResult(GrantChangeStatus.Invalid);
        }

        ArgumentNullException.ThrowIfNull(feed);
        var name = kind == GrantSubjectKind.User
            ? (await users.FindAsync(subjectKey, cancellationToken))?.UserName
            : (await groups.FindAsync(subjectKey, cancellationToken))?.Name;
        if (name is null)
        {
            return new GrantResult(GrantChangeStatus.NotFound);
        }

        await permissions.SetAsync(
            feed.Key,
            kind == GrantSubjectKind.User ? subjectKey : null,
            kind == GrantSubjectKind.Group ? subjectKey : null,
            level,
            cancellationToken);

        var grant = (await permissions.ListAsync(feed.Key, cancellationToken))
            .FirstOrDefault(g => kind == GrantSubjectKind.User ? g.UserKey == subjectKey : g.GroupKey == subjectKey);
        return new GrantResult(GrantChangeStatus.Saved, grant, name, $"feed={feed.Name} {Word(kind)} level={level}");
    }

    /// <summary>Takes one grant of this feed away. The audit line names whom it was for and the level it was, not its key.</summary>
    public async Task<GrantResult> RemoveAsync(Feed feed, int grantKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(feed);

        // Who lost what, looked up before the grant is gone.
        var grant = (await permissions.ListAsync(feed.Key, cancellationToken)).FirstOrDefault(g => g.Key == grantKey);
        if (!await permissions.RemoveAsync(feed.Key, grantKey, cancellationToken))
        {
            return new GrantResult(GrantChangeStatus.NotFound);
        }

        return grant is null
            ? new GrantResult(GrantChangeStatus.Saved, null, $"grant #{grantKey}", $"feed={feed.Name}")
            : new GrantResult(
                GrantChangeStatus.Saved,
                null,
                grant.Name,
                $"feed={feed.Name} {Word(grant.UserKey is null ? GrantSubjectKind.Group : GrantSubjectKind.User)} level={grant.Level}");
    }

    private static string Word(GrantSubjectKind kind) => kind == GrantSubjectKind.User ? "user" : "group";
}
