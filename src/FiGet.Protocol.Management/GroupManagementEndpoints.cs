using FiGet.Application.Accounts;
using FiGet.Application.Ports;
using FiGet.Domain.Entities;
using FiGet.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace FiGet.Protocol.Management;

/// <summary>
/// Groups and who is in them, under <c>/api/management/groups</c>. The rules are <see cref="GroupAdminService"/>'s, the
/// same the groups pages use. A group is addressed by its name, which is unique ignoring case; a member by user name.
/// Links to a sign-in provider's groups stay on the group's page.
/// </summary>
public static class GroupManagementEndpoints
{
    public static IEndpointRouteBuilder MapGroupManagement(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/management/groups");
        group.MapGet("", ListAsync);
        group.MapPost("", CreateAsync).DisableAntiforgery();
        group.MapGet("/{group}", GetAsync);
        group.MapMethods("/{group}", [HttpMethods.Patch], UpdateAsync).DisableAntiforgery();
        group.MapDelete("/{group}", DeleteAsync);
        group.MapPut("/{group}/members/{user}", AddMemberAsync).DisableAntiforgery();
        group.MapDelete("/{group}/members/{user}", RemoveMemberAsync);
        return app;
    }

    public sealed record GroupRequest(string? Name, string? Description);

    private sealed record SummaryJson(string Name, string Description, int Members);

    private sealed record MemberJson(string UserName, string? DisplayName, bool FromProvider);

    private sealed record GrantJson(string Feed, string Kind, string Level);

    private sealed record GroupJson(string Name, string Description, DateTime Created, IReadOnlyList<MemberJson> Members, IReadOnlyList<GrantJson> Grants);

    private static async Task<IResult> ListAsync(HttpContext http, IGroupStore groups, CancellationToken cancellationToken)
    {
        if (await AdminAsync(http, cancellationToken) is { } error)
        {
            return error;
        }

        var list = await groups.ListAsync(cancellationToken);
        return Results.Json(list.Select(g => new SummaryJson(g.Name, g.Description, g.Members)).ToList(), ManagementAccess.Json);
    }

    /// <summary>One group with its members and the feeds it has a grant on.</summary>
    private static async Task<IResult> GetAsync(HttpContext http, string group, GroupAdminService admin, IGroupStore groups, IFeedPermissionStore permissions, CancellationToken cancellationToken)
    {
        if (await AdminAsync(http, cancellationToken) is { } error)
        {
            return error;
        }

        return await admin.FindAsync(group, cancellationToken) is { } found
            ? Results.Json(await DescribeAsync(found, groups, permissions, cancellationToken), ManagementAccess.Json)
            : NotFound(group);
    }

    private static async Task<IResult> CreateAsync(HttpContext http, GroupAdminService admin, IGroupStore groups, IFeedPermissionStore permissions, AuditLog audit, CancellationToken cancellationToken)
    {
        if (await AdminAsync(http, cancellationToken) is { } error)
        {
            return error;
        }

        if (await ManagementAccess.ReadAsync<GroupRequest>(http, cancellationToken) is not { Name: { } name } request)
        {
            return Refuse(StatusCodes.Status400BadRequest, "Send a JSON object: name, and optionally description.");
        }

        var change = await admin.CreateAsync(name, request.Description, cancellationToken);
        if (!change.Succeeded)
        {
            return Refused(change.Status, name);
        }

        audit.Record(http, "group.create", change.Subject!);
        return Results.Json(await DescribeAsync(change.Group!, groups, permissions, cancellationToken), ManagementAccess.Json, statusCode: StatusCodes.Status201Created);
    }

    /// <summary>Renames or re-describes; what is left out keeps its value. Grants and members follow the group.</summary>
    private static async Task<IResult> UpdateAsync(HttpContext http, string group, GroupAdminService admin, IGroupStore groups, IFeedPermissionStore permissions, AuditLog audit, CancellationToken cancellationToken)
    {
        if (await AdminAsync(http, cancellationToken) is { } error)
        {
            return error;
        }

        if (await admin.FindAsync(group, cancellationToken) is not { } found)
        {
            return NotFound(group);
        }

        if (await ManagementAccess.ReadAsync<GroupRequest>(http, cancellationToken) is not { } request)
        {
            return Refuse(StatusCodes.Status400BadRequest, "Send a JSON object with name, description or both.");
        }

        var change = await admin.UpdateAsync(found.Key, request.Name ?? found.Name, request.Description ?? found.Description, cancellationToken);
        if (!change.Succeeded)
        {
            return Refused(change.Status, request.Name ?? found.Name);
        }

        audit.Record(http, "group.update", change.Subject!, change.AuditDetail);
        return Results.Json(await DescribeAsync(change.Group!, groups, permissions, cancellationToken), ManagementAccess.Json);
    }

    /// <summary>
    /// Deletes the group, its memberships and every grant to it. The name has to be repeated in <c>?confirm=</c>, as for a
    /// feed: a script whose variable came out empty deletes nothing.
    /// </summary>
    private static async Task<IResult> DeleteAsync(HttpContext http, string group, string? confirm, GroupAdminService admin, AuditLog audit, CancellationToken cancellationToken)
    {
        if (await AdminAsync(http, cancellationToken) is { } error)
        {
            return error;
        }

        if (await admin.FindAsync(group, cancellationToken) is not { } found)
        {
            return NotFound(group);
        }

        if (!string.Equals(confirm?.Trim(), found.Name, StringComparison.OrdinalIgnoreCase))
        {
            return Refuse(StatusCodes.Status400BadRequest, $"Repeat the name to delete it: ?confirm={found.Name}. Its memberships and grants go with it.");
        }

        var change = await admin.DeleteAsync(found.Key, cancellationToken);
        if (!change.Succeeded)
        {
            return NotFound(group);
        }

        audit.Record(http, "group.delete", change.Subject!);
        return Results.NoContent();
    }

    /// <summary>Adds the account as a member an admin added. Already a member is not an error. 200 with the group.</summary>
    private static async Task<IResult> AddMemberAsync(HttpContext http, string group, string user, GroupAdminService admin, IGroupStore groups, IUserStore users, IFeedPermissionStore permissions, AuditLog audit, CancellationToken cancellationToken) =>
        await ChangeMemberAsync(http, group, user, add: true, admin, groups, users, permissions, audit, cancellationToken);

    /// <summary>Takes the account out. Not a member is not an error. 200 with the group.</summary>
    private static async Task<IResult> RemoveMemberAsync(HttpContext http, string group, string user, GroupAdminService admin, IGroupStore groups, IUserStore users, IFeedPermissionStore permissions, AuditLog audit, CancellationToken cancellationToken) =>
        await ChangeMemberAsync(http, group, user, add: false, admin, groups, users, permissions, audit, cancellationToken);

    private static async Task<IResult> ChangeMemberAsync(
        HttpContext http,
        string group,
        string user,
        bool add,
        GroupAdminService admin,
        IGroupStore groups,
        IUserStore users,
        IFeedPermissionStore permissions,
        AuditLog audit,
        CancellationToken cancellationToken)
    {
        if (await AdminAsync(http, cancellationToken) is { } error)
        {
            return error;
        }

        if (await admin.FindAsync(group, cancellationToken) is not { } found)
        {
            return NotFound(group);
        }

        if (await users.FindByUserNameAsync(user.Trim(), cancellationToken) is not { } account)
        {
            return Refuse(StatusCodes.Status404NotFound, $"There is no account named '{user}'.");
        }

        var change = add
            ? await admin.AddMemberAsync(found.Key, account.Key, cancellationToken)
            : await admin.RemoveMemberAsync(found.Key, account.Key, cancellationToken);
        if (change.Status == GroupChangeStatus.NotFound)
        {
            return NotFound(group);
        }

        if (change.Succeeded)
        {
            audit.Record(http, add ? "group.member.add" : "group.member.remove", change.Subject!, change.AuditDetail);
        }

        return Results.Json(await DescribeAsync(found, groups, permissions, cancellationToken), ManagementAccess.Json);
    }

    private static async Task<GroupJson> DescribeAsync(Group group, IGroupStore groups, IFeedPermissionStore permissions, CancellationToken cancellationToken)
    {
        var members = await groups.MembersAsync(group.Key, cancellationToken);
        var fromProvider = await groups.ProviderMembersAsync(group.Key, cancellationToken);
        var grants = await permissions.ListForGroupAsync(group.Key, cancellationToken);
        return new GroupJson(
            group.Name,
            group.Description,
            group.CreatedUtc,
            members.Select(m => new MemberJson(m.UserName, string.IsNullOrEmpty(m.DisplayName) ? null : m.DisplayName, fromProvider.Contains(m.Key))).ToList(),
            grants.Select(g => new GrantJson(g.FeedName, g.Kind == FeedKind.Assets ? "directory" : "package", g.Level.ToString().ToLowerInvariant())).ToList());
    }

    private static Task<IResult?> AdminAsync(HttpContext http, CancellationToken cancellationToken) =>
        ManagementAccess.AdminAsync(http, "group management", "Managing groups takes a service token with the admin scope.", cancellationToken);

    private static IResult Refuse(int status, string message) => ManagementAccess.Refuse(status, message);

    private static IResult NotFound(string group) =>
        Refuse(StatusCodes.Status404NotFound, $"There is no group named '{group}'.");

    private static IResult Refused(GroupChangeStatus status, string name) => status switch
    {
        GroupChangeStatus.InvalidName => Refuse(StatusCodes.Status400BadRequest, GroupAdminService.NameRule),
        GroupChangeStatus.NameTaken => Refuse(StatusCodes.Status409Conflict, $"Another group is named '{name.Trim()}'."),
        _ => NotFound(name),
    };
}
