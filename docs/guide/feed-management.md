# Feeds and directories from a script

An administrator makes feeds and asset directories on **Admin → Feeds** and **Admin → Assets**. This page is about
doing the same from a script: setting up a new server the same way every time, or giving a new team its own
directory, without anybody at a browser.

## What it takes

The same key as for [service tokens from a script](service-tokens.md): a service token **with the admin scope**, sent
as `X-ApiKey`, the password of Basic authentication, or a Bearer token. A super administrator makes that one on the
tokens page.

The API follows the same rules as the pages, because both call the same code. What the create form refuses, the API
refuses, and every change lands in the audit log under the same name.

## Make a feed

```powershell
$admin = @{ 'X-ApiKey' = $adminKey }
$feed = Invoke-RestMethod -Method Post "https://packages.example/api/management/feeds" -Headers $admin `
    -ContentType 'application/json' -Body (@{
        name    = 'modules'
        purpose = 'powershell'   # any, powershell, nuget or chocolatey
        gallery = $true          # proxy the PowerShell Gallery from the start
    } | ConvertTo-Json)

$feed.url   # https://packages.example/nuget/modules/v3/index.json
```

| Field | Meaning |
|---|---|
| `name` | Letters, digits, dot, dash or underscore, starting with a letter or digit, at most 64. Required. |
| `kind` | `package` (the default) or `directory`. |
| `purpose` | `any` (the default), `powershell`, `nuget` or `chocolatey`. A push of the wrong kind of package is refused. |
| `gallery` | With a purpose: the matching public gallery becomes the feed's upstream, so it is a proxy feed from the first request. |
| `anonymousRead` | Anyone can read without a key. Off by default. |
| `allowOverwrite` | Pushing an existing version replaces it, instead of `409`. |
| `onDelete` | `unlist` (the default) or `delete`: what a client's delete does. |

## Make an asset directory

```powershell
Invoke-RestMethod -Method Post "https://packages.example/api/management/feeds" -Headers $admin `
    -ContentType 'application/json' -Body (@{
        name          = 'installers'
        kind          = 'directory'
        anonymousRead = $true     # anyone downloads a file whose path they know
        anonymousList = $false    # but only key holders browse the folders
    } | ConvertTo-Json)
```

On a server with a shares mount (`FiGet:Assets:SharesRoot`), a directory can serve one of the shares as it is:

```powershell
-Body (@{ name = 'intune'; kind = 'directory'; folder = @{ share = 'intune'; inside = 'scripts'; writes = $false } } | ConvertTo-Json)
```

`share` is the name of a folder directly under the mount, `inside` a folder within it. Anything that is not on the
mount right now is refused; a path is never accepted, and the answers never show one. Move a directory later with
`PUT .../feeds/{name}/folder`, and back to FiGet's own storage with an empty `share`.

## Change, rename, delete

```powershell
# Only what is sent changes.
Invoke-RestMethod -Method Patch "https://packages.example/api/management/feeds/modules" -Headers $admin `
    -ContentType 'application/json' -Body (@{ anonymousRead = $true; allowedNetworks = @('10.0.0.0/8') } | ConvertTo-Json)

# The old name keeps working for clients that still use it.
Invoke-RestMethod -Method Post "https://packages.example/api/management/feeds/modules/rename" -Headers $admin `
    -ContentType 'application/json' -Body (@{ name = 'ps-modules'; keepOldName = $true } | ConvertTo-Json)

# The name is repeated on purpose: a script whose variable came out empty deletes nothing.
Invoke-RestMethod -Method Delete "https://packages.example/api/management/feeds/ps-modules?confirm=ps-modules" -Headers $admin
```

`allowedNetworks` is a list of addresses and CIDR ranges the feed may be reached from; `[]` opens it to any address
again. If one entry is not valid, nothing in the request is applied. A delete takes everything the feed or directory
holds, files included.

`GET .../feeds` lists them all and `GET .../feeds/{name}` shows one with its alternate names.

## Upstreams

A package feed asks its upstreams, in order, for what it does not hold. Adding the first one makes it a proxy feed.

```powershell
$upstreams = "https://packages.example/api/management/feeds/modules/upstreams"

# A public gallery by name: it supplies the address and the protocol.
Invoke-RestMethod -Method Post $upstreams -Headers $admin -ContentType 'application/json' `
    -Body (@{ name = 'gallery'; gallery = 'PowerShell Gallery' } | ConvertTo-Json)

# A server of your own, asked only for your own packages, with a password from the environment.
$internal = Invoke-RestMethod -Method Post $upstreams -Headers $admin -ContentType 'application/json' -Body (@{
        name          = 'internal'
        url           = 'https://nuget.internal.example/v3/index.json'
        allow         = '^Contoso\.'
        credentialRef = 'FIGET_UPSTREAM_INTERNAL'
    } | ConvertTo-Json)

# Ask it first, then switch it off for a while.
Invoke-RestMethod -Method Post "$upstreams/$($internal.id)/move" -Headers $admin -ContentType 'application/json' `
    -Body (@{ direction = 'up' } | ConvertTo-Json)
Invoke-RestMethod -Method Patch "$upstreams/$($internal.id)" -Headers $admin -ContentType 'application/json' `
    -Body (@{ enabled = $false } | ConvertTo-Json)
```

| Field | Meaning |
|---|---|
| `name` | Unique within the feed. Required. |
| `gallery` | `nuget.org`, `PowerShell Gallery` or `Chocolatey community`, instead of `url` and `protocol`. |
| `url`, `protocol` | Where the upstream is, and `v3` (the default) or `v2`. An http or https address; an address written as an IP on the link-local or reserved blocks is refused. A host name is yours to vouch for: it is not checked. |
| `allow`, `deny` | Regular expressions, one per line, matched anywhere in the package id and ignoring case: only ids that match, or never these. Anchor with `^` and `$` for a prefix or a whole id. |
| `credentialRef` | The name of an environment variable holding the password, starting with `FIGET_UPSTREAM_`. The password itself is never sent to FiGet's API. `""` removes it. |
| `enabled` | Off: the upstream stays configured but is not asked. |

An upstream is addressed by its `id`, from the list or from the answer that made it. `DELETE .../upstreams/{id}`
removes it with the listings cached from it; the packages already cached stay in the feed.

## Who has access

A feed's own grants: an account or a group, each with one level, `read`, `publish` or `manage`.

```powershell
$access = "https://packages.example/api/management/feeds/modules/access"

# A group may publish; sending it again with another level replaces the first.
Invoke-RestMethod -Method Put $access -Headers $admin -ContentType 'application/json' `
    -Body (@{ group = 'build-team'; level = 'publish' } | ConvertTo-Json)

# One account may read a feed that is not open to everyone.
Invoke-RestMethod -Method Put $access -Headers $admin -ContentType 'application/json' `
    -Body (@{ user = 'auditor'; level = 'read' } | ConvertTo-Json)

# Take a grant away by its id.
$grant = Invoke-RestMethod $access -Headers $admin | Where-Object name -eq 'auditor'
Invoke-RestMethod -Method Delete "$access/$($grant.id)" -Headers $admin
```

The account or group must exist: made under [Groups and accounts](#groups-and-accounts), on the pages, or by signing in with a provider.

## Retention

What a package feed keeps of each package, and how long a cached copy nobody downloads stays. The body is the whole
policy: a field left out is no rule.

```powershell
$retention = "https://packages.example/api/management/feeds/modules/retention"

# The newest five stable versions and two prereleases of each package; anything downloaded in the last 30 days stays.
Invoke-RestMethod -Method Put $retention -Headers $admin -ContentType 'application/json' -Body (@{
        keepStable           = 5
        keepPrerelease       = 2
        keepIfUsedWithinDays = 30
    } | ConvertTo-Json)

# What the next run would remove, then run it now instead of waiting for the hourly job.
(Invoke-RestMethod "$retention/preview" -Headers $admin).versions | Format-Table id, version, reason, action
Invoke-RestMethod -Method Post "$retention/run" -Headers $admin
```

| Field | Meaning |
|---|---|
| `keepStable`, `keepPrerelease` | Versions kept per package, newest first, counted apart. The newest version of a package is always kept. |
| `perMajorVersion` | Count per major version, so 1.x keeps its own newest beside 2.x. |
| `keepIfUsedWithinDays` | A version downloaded this recently is kept whatever the counts say. |
| `pruneCachedAfterDays` | On a proxy feed, a cached copy not downloaded for this long is deleted; the upstream still has it. |

An older pushed version is unlisted or deleted as the feed's `onDelete` says.

## Groups and accounts

Grants go to groups more easily than to accounts one by one. A group is named, filled, and granted access like an
account.

```powershell
$api = "https://packages.example/api/management"

Invoke-RestMethod -Method Post "$api/groups" -Headers $admin -ContentType 'application/json' `
    -Body (@{ name = 'build-team'; description = 'Pipelines that publish modules' } | ConvertTo-Json)
Invoke-RestMethod -Method Put "$api/groups/build-team/members/alice" -Headers $admin
Invoke-RestMethod -Method Put "$api/feeds/modules/access" -Headers $admin -ContentType 'application/json' `
    -Body (@{ group = 'build-team'; level = 'publish' } | ConvertTo-Json)

# Who is in it, and what it may do.
Invoke-RestMethod "$api/groups/build-team" -Headers $admin

# Delete it, with its memberships and grants. The name is repeated on purpose.
Invoke-RestMethod -Method Delete "$api/groups/build-team?confirm=build-team" -Headers $admin
```

A token reads every account, and makes, switches off and deletes plain users. It never changes an administrator and
never sets the password of an account that exists: those stay on the users page.

```powershell
# A local account for a machine that cannot sign in through the provider; the password has to be changed first.
Invoke-RestMethod -Method Post "$api/accounts" -Headers $admin -ContentType 'application/json' -Body (@{
        userName = 'build-agent'; displayName = 'Build agent'; password = $firstPassword
    } | ConvertTo-Json)

# Accounts nobody has signed in with for a year, switched off.
Invoke-RestMethod "$api/accounts" -Headers $admin |
    Where-Object { $_.role -eq 'user' -and $_.lastSignIn -and [datetime]$_.lastSignIn -lt (Get-Date).AddYears(-1) } |
    ForEach-Object {
        Invoke-RestMethod -Method Patch "$api/accounts/$($_.userName)" -Headers $admin -ContentType 'application/json' `
            -Body (@{ disabled = $true } | ConvertTo-Json)
    }
```

## Not here yet

Roles, password resets, links to a sign-in provider's groups and the install instructions are still set on the pages.

## What is refused, and how

| Answer | When |
|---|---|
| `401` | No key was sent, or what was sent as a Basic password or Bearer token is not a valid key. |
| `403` | A key that is not valid sent as `X-ApiKey`; a valid key that is not a service token with the admin scope; a change to an admin or super admin account, or an account asked for with another role than `user`. |
| `400` | The body is not JSON of the shape above, a value is not one of those listed, a share is not on the mount, or a delete without `?confirm=`. The `error` field says which. |
| `404` | No feed or directory has that name, or alternate name; no account or group has the name a grant was asked for; the grant id is not one of the feed's. |
| `409` | The name is taken by a feed, a directory, an alternate name, another upstream of the feed, a group or an account; a folder that cannot be chosen here; an upstream or retention on an asset directory. |
