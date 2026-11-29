using FiGet.Application.Accounts;
using FiGet.Application.Ports;
using FiGet.Domain.Entities;
using FiGet.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace FiGet.Protocol.Management;

/// <summary>
/// Accounts, under <c>/api/management/accounts</c>. Reading covers every account; changing is limited to plain users:
/// a token may make one, switch one off or on, and delete one, through <see cref="AccountService"/> as
/// <see cref="AccountActor.ServiceToken"/>. Roles, passwords of existing accounts and anything about an admin stay on the
/// pages, so a leaked token cannot make itself a way in or lock the administrators out.
/// </summary>
public static class AccountManagementEndpoints
{
    public static IEndpointRouteBuilder MapAccountManagement(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/management/accounts");
        group.MapGet("", ListAsync);
        group.MapPost("", CreateAsync).DisableAntiforgery();
        group.MapGet("/{user}", GetAsync);
        group.MapMethods("/{user}", [HttpMethods.Patch], UpdateAsync).DisableAntiforgery();
        group.MapDelete("/{user}", DeleteAsync);
        return app;
    }

    /// <summary>A new plain user. The password is a first one: it has to be changed at the first sign-in.</summary>
    public sealed record CreateRequest(string? UserName, string? DisplayName, string? Email, string? Password, string? Role);

    /// <summary>The one change a token may make to an existing account.</summary>
    public sealed record UpdateRequest(bool? Disabled);

    private sealed record AccountJson(
        string UserName,
        string DisplayName,
        string Email,
        string Role,
        bool Disabled,
        bool MustChangePassword,
        DateTime Created,
        DateTime? LastSignIn,
        IReadOnlyList<string>? Groups);

    private static async Task<IResult> ListAsync(HttpContext http, IUserStore users, CancellationToken cancellationToken)
    {
        if (await AdminAsync(http, cancellationToken) is { } error)
        {
            return error;
        }

        var list = await users.ListAsync(cancellationToken);
        return Results.Json(list.Select(u => Describe(u, null)).ToList(), ManagementAccess.Json);
    }

    /// <summary>One account with the groups it is in.</summary>
    private static async Task<IResult> GetAsync(HttpContext http, string user, IUserStore users, IGroupStore groups, CancellationToken cancellationToken)
    {
        if (await AdminAsync(http, cancellationToken) is { } error)
        {
            return error;
        }

        return await users.FindByUserNameAsync(user.Trim(), cancellationToken) is { } account
            ? Results.Json(await DescribeAsync(account, groups, cancellationToken), ManagementAccess.Json)
            : NotFound(user);
    }

    private static async Task<IResult> CreateAsync(HttpContext http, AccountService accounts, IGroupStore groups, AuditLog audit, CancellationToken cancellationToken)
    {
        if (await AdminAsync(http, cancellationToken) is { } error)
        {
            return error;
        }

        if (await ManagementAccess.ReadAsync<CreateRequest>(http, cancellationToken) is not { UserName: { } userName } request)
        {
            return Refuse(StatusCodes.Status400BadRequest, "Send a JSON object: userName and password, and optionally displayName and email.");
        }

        if (request.Role is { } role && !string.Equals(role.Trim(), "user", StringComparison.OrdinalIgnoreCase))
        {
            return Refuse(StatusCodes.Status403Forbidden, "A token makes plain users only. An admin is made on the users page, by a super admin or an admin.");
        }

        var (outcome, made) = await accounts.CreateAsync(
            AccountActor.ServiceToken,
            userName,
            request.DisplayName ?? "",
            request.Email ?? "",
            UserRole.User,
            request.Password ?? "",
            cancellationToken);
        switch (outcome)
        {
            case AccountOutcome.InvalidName:
                return Refuse(StatusCodes.Status400BadRequest, GroupAdminService.NameRule);
            case AccountOutcome.PasswordTooShort:
                return Refuse(StatusCodes.Status400BadRequest, $"A password has at least {AccountService.MinimumPasswordLength} characters.");
            case AccountOutcome.NameTaken:
                return Refuse(StatusCodes.Status409Conflict, $"An account is already named '{userName.Trim()}'.");
            case not AccountOutcome.Done:
                return Refuse(StatusCodes.Status403Forbidden, "A token makes plain users only.");
        }

        audit.Record(http, "user.create", made!.UserName, $"role={made.Role}");
        return Results.Json(await DescribeAsync(made, groups, cancellationToken), ManagementAccess.Json, statusCode: StatusCodes.Status201Created);
    }

    /// <summary>Switches a plain user off or on. Off also ends every session it has, as on the page.</summary>
    private static async Task<IResult> UpdateAsync(HttpContext http, string user, IUserStore users, IGroupStore groups, AccountService accounts, AuditLog audit, CancellationToken cancellationToken)
    {
        if (await AdminAsync(http, cancellationToken) is { } error)
        {
            return error;
        }

        if (await users.FindByUserNameAsync(user.Trim(), cancellationToken) is not { } account)
        {
            return NotFound(user);
        }

        if (await ManagementAccess.ReadAsync<UpdateRequest>(http, cancellationToken) is not { Disabled: { } disabled })
        {
            return Refuse(StatusCodes.Status400BadRequest, "Send a JSON object: disabled, true or false. Nothing else about an account is changed here.");
        }

        if (account.IsDisabled != disabled)
        {
            var outcome = await accounts.SetDisabledAsync(AccountActor.ServiceToken, account.Key, disabled, cancellationToken);
            if (outcome != AccountOutcome.Done)
            {
                return Refused(outcome, account);
            }

            audit.Record(http, disabled ? "user.disable" : "user.enable", account.UserName);
        }
        else if (!AccountService.CanManage(AccountActor.ServiceToken, account.Role))
        {
            return Refused(AccountOutcome.Forbidden, account);
        }

        var after = await users.FindAsync(account.Key, cancellationToken) ?? account;
        return Results.Json(await DescribeAsync(after, groups, cancellationToken), ManagementAccess.Json);
    }

    /// <summary>Deletes a plain user. The name has to be repeated in <c>?confirm=</c>.</summary>
    private static async Task<IResult> DeleteAsync(HttpContext http, string user, string? confirm, IUserStore users, AccountService accounts, AuditLog audit, CancellationToken cancellationToken)
    {
        if (await AdminAsync(http, cancellationToken) is { } error)
        {
            return error;
        }

        if (await users.FindByUserNameAsync(user.Trim(), cancellationToken) is not { } account)
        {
            return NotFound(user);
        }

        if (!AccountService.CanManage(AccountActor.ServiceToken, account.Role))
        {
            return Refused(AccountOutcome.Forbidden, account);
        }

        if (!string.Equals(confirm?.Trim(), account.UserName, StringComparison.OrdinalIgnoreCase))
        {
            return Refuse(StatusCodes.Status400BadRequest, $"Repeat the name to delete it: ?confirm={account.UserName}.");
        }

        var outcome = await accounts.DeleteAsync(AccountActor.ServiceToken, account.Key, cancellationToken);
        if (outcome != AccountOutcome.Done)
        {
            return Refused(outcome, account);
        }

        audit.Record(http, "user.delete", account.UserName);
        return Results.NoContent();
    }

    private static async Task<AccountJson> DescribeAsync(User user, IGroupStore groups, CancellationToken cancellationToken) =>
        Describe(user, (await groups.GroupsOfAsync(user.Key, cancellationToken)).Select(g => g.Name).ToList());

    private static AccountJson Describe(User user, IReadOnlyList<string>? groups) => new(
        user.UserName,
        user.DisplayName,
        user.Email,
        user.Role switch
        {
            UserRole.SuperAdmin => "superadmin",
            UserRole.Admin => "admin",
            _ => "user",
        },
        user.IsDisabled,
        user.MustChangePassword,
        user.CreatedUtc,
        user.LastSignInUtc,
        groups);

    private static Task<IResult?> AdminAsync(HttpContext http, CancellationToken cancellationToken) =>
        ManagementAccess.AdminAsync(http, "account management", "Managing accounts takes a service token with the admin scope.", cancellationToken);

    private static IResult Refuse(int status, string message) => ManagementAccess.Refuse(status, message);

    private static IResult NotFound(string user) =>
        Refuse(StatusCodes.Status404NotFound, $"There is no account named '{user}'.");

    private static IResult Refused(AccountOutcome outcome, User account) => outcome switch
    {
        AccountOutcome.NotFound => NotFound(account.UserName),
        _ => Refuse(StatusCodes.Status403Forbidden, $"'{account.UserName}' is an {(account.Role == UserRole.SuperAdmin ? "super admin" : "admin")}: a token changes plain users only. Use the users page."),
    };
}
