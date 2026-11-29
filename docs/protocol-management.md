# Package management API in FiGet

Implementation notes for `/api/packages/{feed}`, the part of the replaced server's management API that scripts
call to see what a feed holds, find the latest version, and clean up. It sits beside the NuGet protocols
rather than replacing them: clients install through `/nuget/{feed}`, scripts manage through this.

## Where the contract comes from

1. **The reference client**, the reference server's open-source command-line client: its client class builds these URLs and its model
   files (`PackageVersionInfo`, `PackageStatus`, `BasicFeedInfo`) describe the JSON.
2. **The scripts that exist**, read for which fields they use: a CI version fallback reads `versions` and sorts
   on `published`, taking `version`; a clean-up script reads `latest` and `versions`, filters on `publishedBy`,
   and posts `delete` for everything but the latest.
3. **The reference client run against FiGet** (below), which found a call the first two did not show.

The build plan's own sketch (§4.5) had `latest` answer a single object. The client reads a list, and so does
FiGet.

## Routes

| Method | Path | Scope | Answer |
|---|---|---|---|
| GET | `` (the feed itself) | Read | `{"id", "name", "feedType": "nuget", "packageType": "nuget"}` |
| GET | `/versions?name=&version=` | Read | Every stored version, newest first; `name` and `version` narrow it. `[]` when nothing matches. |
| GET | `/latest?name=&stableOnly=` | Read | A list with one entry per package: the highest listed version, or the highest listed stable one. |
| GET | `/download?name=&version=` | Read | The `.nupkg`. `version` may also be `latest` (the version `/latest?stableOnly=true` reports) or `latest-unstable` (the highest listed, prerelease included). 404 when the feed does not store that version. |
| GET | `/changes?days=` | Read | What changed among the packages this feed holds, over the last `days` (1 to 90, 7 by default; anything else is clamped, never refused). See below. |
| POST | `/delete?name=&version=` | Delete | 200; 404 when not found. |
| POST | `/status?name=&version=` | Delete | Body `{"listed": true\|false}`. 200. |
| PUT, POST | `/upload`, `/upload/{fileName}` | Push | The body is the package. 201; 409 when the version exists and the feed does not allow overwrite. |

Credentials as everywhere else: `X-ApiKey` (what the scripts send), `X-NuGet-ApiKey`, Basic or Bearer. Reads
follow the feed's anonymous-read setting.

### Service tokens

**FiGet's own**, under `/api/management/tokens`; nothing of the reference API is mirrored. The caller is a service
token with the admin scope, treated as an administrator and not a super administrator.

| Method | Path | Answer |
|---|---|---|
| GET | `` | Every service token: `id`, `name`, `prefix`, `scopes`, `feed` (absent for all feeds), `createdUtc`, `expiresUtc`, `lastUsedUtc`, `revokedUtc`, `active`, and `daysLeft` for one that ends. Never a secret. Personal keys are not listed. |
| POST | `` | Body `{"name", "scopes": ["read"\|"push"\|"delete"], "feed"?, "expiresInDays"?}`. 201 with the token and its secret in `token`, once. 400 with `{"error"}` naming what is wrong; 403 for the `admin` scope. |
| DELETE | `/{id}` | 204, also when it was already revoked. 404 for an id that is not a service token; 403 for a token with the admin scope. |

Decisions:

- **The API never makes or revokes an admin token.** A key that can make admin keys can make more of itself. The
  ceiling rule that stops an administrator on the page making one stops the API the same way, by the same code.
- **A body is read after the caller is checked.** A stranger who posts garbage learns that credentials are required,
  not what a valid body looks like.
- **Refusals follow the feeds.** No key: 401 with a Basic challenge. A key that is not one, sent as an API key
  header: 403. A valid key that may not do this: 403. Requests without a valid key count against the anonymous
  rate limit.
- **The audit line is the page's.** `token.create` and `token.revoke` read the same whoever made the token; who did
  is the actor, `token:<name>` here.

### Feeds and asset directories

**FiGet's own**, under `/api/management/feeds`, behind the same gate as the tokens (a service token with the admin
scope). The rules are `FeedAdminService`'s, the code the admin pages call, so the API cannot make a feed the pages
would refuse, or the other way round. `{name}` may be an alternate name a rename left behind.

| Method | Path | Answer |
|---|---|---|
| GET | `` | Every feed and directory, by name. |
| GET | `/{name}` | One, with its `aliases`. |
| POST | `` | Body `{"name", "kind": "package"\|"directory", "purpose"?, "gallery"?, "anonymousRead"?, "anonymousList"?, "allowOverwrite"?, "onDelete": "unlist"\|"delete"?, "folder": {"share", "inside"?, "writes"?}?}`. 201 with the feed. 400 for a bad name, kind, purpose, `onDelete`, a folder on a package feed, or a share not on the mount; 409 for a name already taken. |
| PATCH | `/{name}` | Any of `anonymousRead`, `anonymousList`, `allowOverwrite`, `onDelete`, `mergePushedIds`, `purpose`, `chartColor` (0 automatic, 1 to 8), `allowedNetworks` (a list; `[]` for any address). What is left out keeps its value. 200 with the feed. |
| PUT | `/{name}/folder` | Body `{"share", "inside"?, "writes"?}`; an empty `share` moves the directory back to FiGet's own storage. 409 when there is no shares mount, the configuration sets the folder, or it is a package feed. |
| POST | `/{name}/rename` | Body `{"name", "keepOldName"?}`. 200 with the feed under its new name; 409 when taken. |
| DELETE | `/{name}?confirm={name}` | 204. Everything it holds goes with it. 400 without the name repeated. |

A feed is `name`, `kind`, `proxy`, `purpose`, `anonymousRead`, `chartColor`, `allowedNetworks` (absent for any),
`upstreams` (names), `url` (the v3 index, or a directory's content root) and `created`; a package feed adds
`allowOverwrite`, `onDelete` and `mergePushedIds`, a directory `anonymousList` and `folder`.

Decisions:

- **A folder is a share's name, never a path.** The same resolver as the pages: anything not on the mount right now
  is refused, and the answer never contains a path on the server. A directory whose folder the configuration sets
  says `fromConfiguration` and cannot be moved here.
- **A refused network list changes nothing.** A PATCH applies its network list first and stops there if it is
  refused, so a request that also loosens `anonymousRead` does not half-apply.
- **A delete repeats the name.** As it is typed on the page: a script whose variable came out empty or wrong
  deletes nothing.
- **Not here yet:** grants, retention and instructions. They are set on the pages.
- **The audit lines are the pages'.** `feed.create`, `feed.settings`, `feed.networks`, `feed.folder`,
  `feed.rename`, `feed.delete`, with the same detail, because the same code writes it.

### Upstreams

Under `/api/management/feeds/{name}/upstreams`, same gate. The rules are `UpstreamAdminService`'s, the code the
upstreams page uses. An upstream is addressed by its `id`, because its name can change.

| Method | Path | Answer |
|---|---|---|
| GET | `` | The feed's upstreams in the order they are asked: `id`, `name`, `url`, `protocol` (`v2`\|`v3`), `enabled`, `allow`, `deny`, `credentialRef`. |
| POST | `` | Body `{"name", "gallery"?, "url"?, "protocol"?, "allow"?, "deny"?, "credentialRef"?}`: either `gallery` (`nuget.org`, `PowerShell Gallery`, `Chocolatey community`) or `url` with `protocol` (v3 by default). 201 with the upstream; a curated feed becomes a proxy. 400 for a missing name or address, an unknown gallery or protocol, a credential reference outside `FIGET_UPSTREAM_*`, or an address that is not http(s) or is on a block the server never fetches from; 409 for a name the feed already has, or an asset directory. |
| PATCH | `/{id}` | Any of the same fields and `enabled`; what is left out keeps its value, `credentialRef: ""` removes the credential. A different address, protocol or credential drops what was cached from the old source. 200 with the upstream. |
| POST | `/{id}/move` | Body `{"direction": "up"\|"down"}`. 200 with the new order; already first or last is not an error. |
| DELETE | `/{id}` | 204. The listings cached from it go; packages already cached stay. A feed that loses its last upstream is curated again. |

Decisions:

- **The address is checked for an administrator too.** http or https only, and an address literal on the
  link-local or reserved blocks is refused (`FetchAddresses`, the rule the asset fetcher and the webhook use).
  A host name is not resolved, then or later: unlike a URL anyone may hand the asset fetcher, an upstream is an
  administrator's choice of server, and private networks are allowed because internal galleries live there.
- **A token is an administrator here.** The page lets a feed manager add only the known galleries without a
  credential; the API has no feed managers, so it never needs that narrower rule.
- **Audit lines are the page's:** `upstream.add`, `upstream.update`, `upstream.move`, `upstream.remove`.

### Access

Under `/api/management/feeds/{name}/access`, same gate. The rules are `FeedGrantService`'s, the code the access page
uses. An account or group is named by its user name or group name (ignoring case); a grant is addressed by its `id`.

| Method | Path | Answer |
|---|---|---|
| GET | `` | The feed's grants, accounts first, then groups: `id`, `kind` (`user`\|`group`), `name`, `level` (`read`\|`publish`\|`manage`). |
| PUT | `` | Body `{"user"\|"group", "level"}`: exactly one of `user` or `group`. Grants the level, replacing the one that account or group had on the feed. 200 with the grant. 400 for neither or both, or another level; 404 for an account or group that does not exist. |
| DELETE | `/{id}` | 204. 404 when it is not a grant of this feed. |

Decisions:

- **Set, not add.** An account or group has at most one grant per feed, so PUT replaces it and running a script twice
  changes nothing. There is no `none` level: taking access away is a DELETE, which a script has to mean.
- **Only the grant itself.** What a member gets through another group, through an administrator role or through the
  feed's anonymous read is not this route's to change, and the list shows only the feed's own grants.
- **Audit lines are the page's:** `access.set`, `access.remove`, under the account or group name with the level.

### Retention

Under `/api/management/feeds/{name}/retention`, same gate. Saving is `RetentionSettingsService`'s, what is removed is
`RetentionService`'s: the code the retention page and the hourly job use. An asset directory has none (409).

| Method | Path | Answer |
|---|---|---|
| GET | `` | `keepStable`, `keepPrerelease`, `perMajorVersion`, `keepIfUsedWithinDays`, `pruneCachedAfterDays` (null: no rule), and `deletionBehavior` (`unlist`\|`delete`, the feed's, which decides what happens to an older pushed version). |
| PUT | `` | The same five fields, the whole policy: a field left out or null is no rule. 200 with the rules. 400 for a stable count under 1, a negative prerelease count, or a number of days under 1. |
| GET | `/preview` | What a run would remove now, in order: `count`, `freedBytes`, `maxPerRun`, and `versions` (`id`, `version`, `reason` `olderStable`\|`olderPrerelease`\|`unusedCache`, `action` `unlist`\|`delete`, `prerelease`, `listed`, `origin` `pushed`\|`cached`, `lastUsedUtc`, `size`). Nothing changes. |
| POST | `/run` | Runs the rules now, at most `maxPerRun` versions: `unlisted`, `deleted`, `pruned`, `freedBytes`, `more` (true: the next run carries on). |

Decisions:

- **PUT is the whole policy.** A null already means "no rule", so a PATCH could not tell "leave it" from "remove it";
  a script sends the policy it wants, and sending it twice changes nothing.
- **The delete behaviour stays a feed setting** (`onDelete` on the feed): it also decides what a client's delete does.
- **Audit lines are the page's:** `feed.retention` with the rules, `retention.run` with the counts.

### Groups

Under `/api/management/groups`, same gate. The rules are `GroupAdminService`'s, the code the groups pages use. A group
is addressed by its name (unique, ignoring case); a member by user name.

| Method | Path | Answer |
|---|---|---|
| GET | `` | Every group: `name`, `description`, `members` (a count). |
| POST | `` | Body `{"name", "description"?}`. 201 with the group. 400 for a name outside letters, digits, dot, dash and underscore (64 at most, starting with a letter or digit); 409 for a name another group has. |
| GET | `/{group}` | `name`, `description`, `created`, `members` (`userName`, `displayName`, `fromProvider`), `grants` (`feed`, `kind` `package`\|`directory`, `level`). |
| PATCH | `/{group}` | `name`, `description` or both; what is left out keeps its value. Members and grants follow a rename. 200 with the group. |
| DELETE | `/{group}?confirm={group}` | 204. Its memberships and every grant to it go too. 400 without the name repeated. |
| PUT | `/{group}/members/{user}` | Adds the account, as a member an admin added. 200 with the group; already a member is not an error. |
| DELETE | `/{group}/members/{user}` | Takes it out. 200 with the group; not a member is not an error. |

Decisions:

- **A member added here is an admin's.** A sign-in provider's groups claim never takes it away again; a member the
  provider added shows `fromProvider: true`, and the next sign-in with that provider may remove it.
- **Links to a provider's groups stay on the group's page**, with the provider's settings beside them.
- **Audit lines are the pages':** `group.create`, `group.update`, `group.delete`, `group.member.add`, `group.member.remove`.

### Accounts

Under `/api/management/accounts`, same gate, with less reach than the pages. A token reads every account, but it
changes only plain users, through `AccountService` as an admin would: it can never touch an admin or a super admin.

| Method | Path | Answer |
|---|---|---|
| GET | `` | Every account: `userName`, `displayName`, `email`, `role` (`user`\|`admin`\|`superadmin`), `disabled`, `mustChangePassword`, `created`, `lastSignIn`. |
| GET | `/{user}` | The same, with `groups` (names). |
| POST | `` | Body `{"userName", "password", "displayName"?, "email"?}`. A plain user whose password is a first one, to be changed at the first sign-in. 201 with the account. 400 for a name outside the user-name rule or a password under 12 characters; 403 for any `role` but `user`; 409 for a name taken. |
| PATCH | `/{user}` | Body `{"disabled": true\|false}`, nothing else. Off ends its sessions. 200 with the account; 403 for an admin or super admin. |
| DELETE | `/{user}?confirm={user}` | 204. 403 for an admin or super admin; 400 without the name repeated. |

Decisions:

- **Plain users only.** Roles, passwords of existing accounts and every change to an administrator stay on the users
  page, where a person signed in as an admin makes them. A leaked token can then switch off or delete plain users, but
  cannot make itself an administrator, set a password it knows on someone else's account, or lock the administrators
  out.
- **No password reset.** A user who has forgotten theirs is reset on the page; most accounts sign in through a
  provider and have no FiGet password to forget.
- **Audit lines are the page's:** `user.create`, `user.disable`, `user.enable`, `user.delete`.

## A version

```json
{
  "purl": "pkg:nuget/Newtonsoft.Json@13.0.3",
  "name": "Newtonsoft.Json",
  "version": "13.0.3",
  "totalDownloads": 12,
  "downloads": 4,
  "published": "2026-09-13T10:41:07.12Z",
  "publishedBy": "SYSTEM",
  "size": 2439485,
  "listed": true,
  "sha512": "…",
  "deprecated": false
}
```

## What changed

FiGet's own route - the reference server has nothing like it, so no client expects another shape. It answers the
question a scheduled report asks: *has anything we depend on moved?*

```json
{
  "feed": "modules",
  "from": "2026-09-09T06:00:00Z",
  "to": "2026-09-16T06:00:00Z",
  "days": 7,
  "truncated": false,
  "changes": [
    {
      "name": "PnP.PowerShell",
      "version": "3.4.1",
      "previousVersion": "3.3.0",
      "breaking": true,
      "published": "2026-09-15T08:12:00Z",
      "kind": "upstream",
      "upstream": "gallery",
      "authors": "PnP"
    }
  ]
}
```

- **`kind`** is `pushed` (pushed to this feed), `cached` (fetched from an upstream and kept here) or `upstream` (an
  upstream offers it and nobody here has fetched it). The third is the point of the route: it is the warning that the
  gallery has moved ahead of what this feed serves.
- **Only ids this feed holds.** A gallery publishing something nobody here uses is not this feed's news; that is what
  separates this from reading a gallery's own feed of recent packages.
- **`previousVersion`** is the next highest listed version this feed holds, and **`breaking`** says its major version
  grew - the one thing worth marking before a fleet installs it. Neither says anything about 0.x, where a minor
  version may break just as thoroughly.
- **One row per id**: among the versions an upstream published inside the window and above what this feed holds, the
  highest. A gallery that has been ahead for a year would otherwise be news every day.
- **Unlisted versions are left out**, on both sides: a version this feed no longer offers is not news.
- **`truncated`** says the window held more than the report carries (500 per group).
- **No upstream is contacted.** The upstream half is read from the stored catalogues, so a route any reader may call
  cannot turn into traffic a gallery has to carry. Keeping those catalogues current is a scheduled sweep's job.
- Absent rather than empty: `previousVersion`, `upstream`, `authors` and `releaseNotes` are omitted when there is
  nothing to say, so a reader need not tell `""` from "nothing".

## Decisions

- **Stored versions only.** On a proxy feed, `versions` and `latest` list what was pushed and what was cached,
  not what only the upstream offers. That is what the replaced server does, and what a clean-up script is
  about: what this server holds. The NuGet endpoints remain the place for the merged view.
- **Unlisted versions are listed**, with `listed: false`. A clean-up script needs to see them most of all.
- **`latest` uses the one version-list rule** every NuGet listing uses, so it cannot name a different latest
  version than a client would install.
- **`publishedBy`** is `SYSTEM` for a version cached from an upstream, which is how the reference server labels
  one. For a pushed version it is who pushed it: the token's name (`user/key` for a personal key, as the audit log
  writes it), or the signed-in account's user name for an upload from the pages. Versions pushed before 1.8.0 have none,
  and the field is left out. (A second, larger instance was seen to label cached versions `Anonymous` instead, so a
  script filtering on the exact word needs checking.)
- **Hashes:** only `sha512`, the hash NuGet itself uses, converted to hexadecimal. MD5, SHA-1 and SHA-256 are
  not computed for packages and are left out.
- **`delete` removes the version and its file**, whatever the feed's NuGet delete setting says: that setting may
  only unlist, and this API has a separate call for listing, so a delete here is a delete.
- **`status`** can list and unlist. A download override (`allow`) and deprecation have nothing in FiGet to act on;
  a request setting either is refused with 400 rather than accepted and ignored.
- **Not implemented:** `metadata`, `audit`, `promote`, `repackage`. Promotion between feeds was decided against.
- **An asset directory is not a package feed** here either: every route answers 404 for one.

## Verified with the reference client

The reference client (2.4.2) against a local instance, with two real packages (Newtonsoft.Json 13.0.1 and 13.0.3): `packages
upload` twice, `versions`, `list` (which is `latest`), `download` (byte-identical to the upload), `status
unlisted` (the latest moves to 13.0.1) and back to listed, and `delete`; all exit 0. `status deprecated` is
refused with the 400 above, as intended.

The first run failed `download` and `delete` with 404 before either request was sent: the client first asks
`GET /api/packages/{feed}` what kind of feed it is, to decide whether packages take qualifiers. That route now
exists, with a test.

The scripts' own reading of the answers was replayed too: `versions` sorted on `published` descending picks
13.0.3 and casts to `[version]`, and `latest` read as `.Version` gives 13.0.3.
