using FiGet.Application.Accounts;
using FiGet.Application.Ports;
using FiGet.Domain.Entities;
using FiGet.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace FiGet.Protocol.Management;

/// <summary>
/// Who has access to a feed or asset directory, under <c>/api/management/feeds/{name}/access</c>. The rules are
/// <see cref="FeedGrantService"/>'s, the same the access page uses. An account or group is named by its user name or
/// group name, which is what a script knows; a grant is addressed by its id to take it away.
/// </summary>
public static class GrantManagementEndpoints
{
    public static IEndpointRouteBuilder MapGrantManagement(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/management/feeds/{name}/access");
        group.MapGet("", ListAsync);
        group.MapPut("", SetAsync).DisableAntiforgery();
        group.MapDelete("/{id:int}", RemoveAsync);
        return app;
    }

    /// <summary>A level for exactly one of an account (<c>user</c>) or a group (<c>group</c>).</summary>
    public sealed record GrantRequest(string? User, string? Group, string? Level);

    private sealed record GrantJson(int Id, string Kind, string Name, string Level);

    private static async Task<IResult> ListAsync(HttpContext http, string name, IFeedStore feeds, IFeedPermissionStore permissions, CancellationToken cancellationToken)
    {
        if (await AdminAsync(http, cancellationToken) is { } error)
        {
            return error;
        }

        if (await feeds.FindAsync(name, cancellationToken) is not { } feed)
        {
            return NotFound(name);
        }

        var list = await permissions.ListAsync(feed.Key, cancellationToken);
        return Results.Json(list.Select(Describe).ToList(), ManagementAccess.Json);
    }

    /// <summary>Grants the level, replacing what that account or group had on the feed. 200 with the grant.</summary>
    private static async Task<IResult> SetAsync(
        HttpContext http,
        string name,
        IFeedStore feeds,
        IUserStore users,
        IGroupStore groups,
        FeedGrantService grants,
        AuditLog audit,
        CancellationToken cancellationToken)
    {
        if (await AdminAsync(http, cancellationToken) is { } error)
        {
            return error;
        }

        if (await feeds.FindAsync(name, cancellationToken) is not { } feed)
        {
            return NotFound(name);
        }

        var request = await ManagementAccess.ReadAsync<GrantRequest>(http, cancellationToken);
        var user = request?.User?.Trim();
        var groupName = request?.Group?.Trim();
        if (request is null || string.IsNullOrEmpty(user) == string.IsNullOrEmpty(groupName))
        {
            return Refuse(StatusCodes.Status400BadRequest, "Send a JSON object: exactly one of user or group, and level (read, publish or manage).");
        }

        if (!TryLevel(request.Level, out var level))
        {
            return Refuse(StatusCodes.Status400BadRequest, "level is read, publish or manage. To take a grant away, DELETE it by its id.");
        }

        int subjectKey;
        GrantSubjectKind kind;
        if (!string.IsNullOrEmpty(user))
        {
            if (await users.FindByUserNameAsync(user, cancellationToken) is not { } account)
            {
                return Refuse(StatusCodes.Status404NotFound, $"There is no account named '{user}'.");
            }

            (kind, subjectKey) = (GrantSubjectKind.User, account.Key);
        }
        else
        {
            var found = (await groups.ListAsync(cancellationToken)).FirstOrDefault(g => string.Equals(g.Name, groupName, StringComparison.OrdinalIgnoreCase));
            if (found is null)
            {
                return Refuse(StatusCodes.Status404NotFound, $"There is no group named '{groupName}'.");
            }

            (kind, subjectKey) = (GrantSubjectKind.Group, found.Key);
        }

        var outcome = await grants.SetAsync(feed, kind, subjectKey, level, cancellationToken);
        if (!outcome.Succeeded || outcome.Grant is null)
        {
            // The account or group went between the lookup and the grant.
            return Refuse(StatusCodes.Status404NotFound, $"'{user ?? groupName}' no longer exists.");
        }

        audit.Record(http, "access.set", outcome.Subject!, outcome.AuditDetail);
        return Results.Json(Describe(outcome.Grant), ManagementAccess.Json);
    }

    private static async Task<IResult> RemoveAsync(HttpContext http, string name, int id, IFeedStore feeds, FeedGrantService grants, AuditLog audit, CancellationToken cancellationToken)
    {
        if (await AdminAsync(http, cancellationToken) is { } error)
        {
            return error;
        }

        if (await feeds.FindAsync(name, cancellationToken) is not { } feed)
        {
            return NotFound(name);
        }

        var outcome = await grants.RemoveAsync(feed, id, cancellationToken);
        if (!outcome.Succeeded)
        {
            return Refuse(StatusCodes.Status404NotFound, $"'{feed.Name}' has no grant with id {id}.");
        }

        audit.Record(http, "access.remove", outcome.Subject!, outcome.AuditDetail);
        return Results.NoContent();
    }

    private static Task<IResult?> AdminAsync(HttpContext http, CancellationToken cancellationToken) =>
        ManagementAccess.AdminAsync(http, "feed management", "Managing feeds takes a service token with the admin scope.", cancellationToken);

    private static IResult Refuse(int status, string message) => ManagementAccess.Refuse(status, message);

    private static IResult NotFound(string name) =>
        Refuse(StatusCodes.Status404NotFound, $"There is no feed or asset directory named '{name}'.");

    private static bool TryLevel(string? text, out FeedAccessLevel level)
    {
        level = text?.Trim().ToLowerInvariant() switch
        {
            "read" => FeedAccessLevel.Read,
            "publish" => FeedAccessLevel.Publish,
            "manage" => FeedAccessLevel.Manage,
            _ => FeedAccessLevel.None,
        };

        return level != FeedAccessLevel.None;
    }

    private static GrantJson Describe(FeedGrant grant) => new(
        grant.Key,
        grant.UserKey is null ? "group" : "user",
        grant.Name,
        grant.Level.ToString().ToLowerInvariant());
}
