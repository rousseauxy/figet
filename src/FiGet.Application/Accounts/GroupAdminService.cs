using FiGet.Application.Ports;
using FiGet.Domain.Entities;

namespace FiGet.Application.Accounts;

public enum GroupChangeStatus
{
    Saved,

    /// <summary>The group, or the account named, does not exist.</summary>
    NotFound,

    /// <summary>A name outside what <see cref="AccountService.IsValidUserName"/> allows.</summary>
    InvalidName,

    /// <summary>Another group has the name.</summary>
    NameTaken,

    /// <summary>Nothing to do: the account is already a member, or was not one.</summary>
    Unchanged,
}

/// <summary>The outcome of a change to a group, with the group as it now is and what the audit log records.</summary>
public sealed record GroupChange(GroupChangeStatus Status, Group? Group = null, string? Subject = null, string? AuditDetail = null)
{
    public bool Succeeded => Status == GroupChangeStatus.Saved;
}

/// <summary>
/// Making, renaming and deleting groups, and who is in them. The rules lived in the groups pages and their endpoint; the
/// pages and the management API now both come here, so both refuse the same names and write the same audit lines
/// (<c>group.create</c>, <c>group.update</c>, <c>group.delete</c>, <c>group.member.add</c>, <c>group.member.remove</c>).
/// Links to a sign-in provider's groups stay on the group's page.
/// </summary>
public sealed class GroupAdminService(IGroupStore groups, IUserStore users, TimeProvider time)
{
    /// <summary>What a name may be: the same as a user name.</summary>
    public const string NameRule = "Use letters, digits, dot, dash or underscore, starting with a letter or digit (at most 64).";

    public async Task<GroupChange> CreateAsync(string name, string? description, CancellationToken cancellationToken)
    {
        name = (name ?? "").Trim();
        if (!AccountService.IsValidUserName(name))
        {
            return new GroupChange(GroupChangeStatus.InvalidName);
        }

        var group = new Group { Name = name, NameLower = name.ToLowerInvariant(), Description = (description ?? "").Trim(), CreatedUtc = time.GetUtcNow().UtcDateTime };
        return await groups.AddAsync(group, cancellationToken)
            ? new GroupChange(GroupChangeStatus.Saved, await FindAsync(name, cancellationToken) ?? group, name)
            : new GroupChange(GroupChangeStatus.NameTaken);
    }

    /// <summary>Renames and re-describes. Grants and memberships follow the group: they are by key, not by name.</summary>
    public async Task<GroupChange> UpdateAsync(int key, string name, string? description, CancellationToken cancellationToken)
    {
        if (await groups.FindAsync(key, cancellationToken) is not { } before)
        {
            return new GroupChange(GroupChangeStatus.NotFound);
        }

        name = (name ?? "").Trim();
        if (!AccountService.IsValidUserName(name))
        {
            return new GroupChange(GroupChangeStatus.InvalidName);
        }

        if (!await groups.UpdateAsync(key, name, (description ?? "").Trim(), cancellationToken))
        {
            // Either taken by another group, or gone since it was read.
            return await groups.FindAsync(key, cancellationToken) is null
                ? new GroupChange(GroupChangeStatus.NotFound)
                : new GroupChange(GroupChangeStatus.NameTaken);
        }

        return new GroupChange(GroupChangeStatus.Saved, await groups.FindAsync(key, cancellationToken), name, $"was={before.Name}");
    }

    /// <summary>Deletes the group with its memberships and every grant to it.</summary>
    public async Task<GroupChange> DeleteAsync(int key, CancellationToken cancellationToken)
    {
        if (await groups.FindAsync(key, cancellationToken) is not { } group)
        {
            return new GroupChange(GroupChangeStatus.NotFound);
        }

        return await groups.DeleteAsync(key, cancellationToken)
            ? new GroupChange(GroupChangeStatus.Saved, group, group.Name)
            : new GroupChange(GroupChangeStatus.NotFound);
    }

    /// <summary>Adds an account as a member an admin added: a provider's sign-in never takes it away again.</summary>
    public Task<GroupChange> AddMemberAsync(int groupKey, int userKey, CancellationToken cancellationToken) =>
        ChangeMemberAsync(groupKey, userKey, add: true, cancellationToken);

    public Task<GroupChange> RemoveMemberAsync(int groupKey, int userKey, CancellationToken cancellationToken) =>
        ChangeMemberAsync(groupKey, userKey, add: false, cancellationToken);

    /// <summary>A group by name, ignoring case, as a script names it.</summary>
    public async Task<Group?> FindAsync(string name, CancellationToken cancellationToken)
    {
        var summary = (await groups.ListAsync(cancellationToken)).FirstOrDefault(g => string.Equals(g.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));
        return summary is null ? null : await groups.FindAsync(summary.Key, cancellationToken);
    }

    private async Task<GroupChange> ChangeMemberAsync(int groupKey, int userKey, bool add, CancellationToken cancellationToken)
    {
        if (await groups.FindAsync(groupKey, cancellationToken) is not { } group || await users.FindAsync(userKey, cancellationToken) is not { } user)
        {
            return new GroupChange(GroupChangeStatus.NotFound);
        }

        var changed = add
            ? await groups.AddMemberAsync(groupKey, userKey, cancellationToken)
            : await groups.RemoveMemberAsync(groupKey, userKey, cancellationToken);
        return changed
            ? new GroupChange(GroupChangeStatus.Saved, group, user.UserName, $"group={group.Name}")
            : new GroupChange(GroupChangeStatus.Unchanged, group, user.UserName);
    }
}
