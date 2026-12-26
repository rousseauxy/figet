# Changelog

What each release delivered. The GitHub release for a tag is made from its section here by CI, so a tag is pushed only
once its section is written. Releases up to 1.7.1 have their notes on the GitHub releases page only.

Images: `ghcr.io/rousseauxy/figet:<version>`, `linux/amd64` and `linux/arm64`.

## 1.10.5 - 2026-12-26

No migration, no new setting, no code change: dependency updates.

- **YamlDotNet 18.1.2.** It fixes CVE-2026-142212 (high, GHSA-r5w3-c3gf-w53h): a small crafted YAML document could
  exhaust the stack and end the process.
- **OpenTelemetry 1.22.0**, from 1.21.0.

## 1.10.4 - 2026-12-16

No migration, no new setting, no code change: the image is rebuilt on the runtime base image republished on
2026-12-15.

- **glibc 2.43-2ubuntu2.8 and gcc 16-20260322-1ubuntu1.1 in the image.** They fix CVE-2026-136270 (glibc, high) and
  CVE-2026-102010 (gcc runtime libraries), which every image from 1.10.0 to 1.10.3 carried. The base image's remaining
  findings have no fixed package yet.

## 1.10.3 - 2026-12-14

No migration, no new setting.

- **An IPv4 client's address is plain IPv4.** Since 1.10.2 takes the client from `X-Forwarded-For`, the audit log
  showed IPv4 callers in the IPv4-mapped IPv6 form (`::ffff:10.1.2.3`), and so did the request log and the rate
  limits. The address is now turned back into IPv4 before anything reads it. Entries written before stay as they are.
- **The audit log fits its panel.** The detail of an entry sits under its subject instead of in a column of its own,
  which was squeezed to a sliver and made the table scroll sideways.
- **"Send a test report" sits beside "Save address"**, at the same size, with its explanation on a line below.

## 1.10.2 - 2026-12-11

No migration. One new setting, optional: `FiGet:TrustedProxies`.

- **Release notes in "What's new" fit on one line.** A row shows the first line of its notes, cut with an ellipsis;
  clicking it opens the notes in full, and clicking again folds them away. The package, versions and date stay on the
  row's first line while the notes are open.
- **The Local and Cached choice on a feed's package list counts what it shows.** The choice was applied to a page of
  50 packages of every kind after it was fetched, so a page held only the matching ones among those 50 and "of 91"
  still counted every package. It is now part of the query: the total is the number of local (or cached) packages,
  and each page fills to 50 with them.
- **The client's address behind more than one proxy.** New setting `FiGet:TrustedProxies`: the proxies in front, as
  addresses and CIDR ranges. With a load balancer in front of a cluster's router, `ASPNETCORE_FORWARDEDHEADERS_ENABLED`
  trusts one hop, so the audit log, the rate limits and a feed's allowed networks all saw the load balancer's address
  for every request. With every hop listed, the address is the client's. Nothing changes until it is set.

## 1.10.1 - 2026-12-10

No migration, no new setting.

- **On .NET 11.** Runtime 11.0.1, on Microsoft's `aspnet:11.0.1-resolute-chiseled-extra`. .NET 11 images are built
  on Ubuntu 26.04, so the base moves from noble to resolute. .NET 11 is supported until November 2028, as long as
  .NET 10. The image still starts under any UID in group 0.
- To build from source you now need the .NET 11 SDK (`global.json`).
- `Microsoft.Bcl.Cryptography` is lifted to 11.0.1, out of CVE-2026-128145 (High, denial of service, published
  2026-12-10), which Microsoft.IdentityModel brings in as 10.0.2. The runtime in the image is patched already.
- **No more intermittent 500 on the profile and admin pages.** Profile, the sign-in providers list, a group, and a
  feed's settings and retention pages filled their forms only after the last database call. When a call did not
  complete at once (seen on SQL Server), the page rendered in between with a form that had no model, and the request
  ended in a 500 ("EditForm requires either a Model parameter"). Each form is now filled as soon as its data is there.

## 1.10.0 - 2026-12-10

Tagged but never published: its CI run found the intermittent 500 fixed in 1.10.1. Everything listed above for
1.10.1 is in that release.

## 1.9.1 - 2026-12-03

No migration, no new setting, no code change.

- **Rebuilt on the fixed .NET runtime base.** The image now carries icu 74.2-1ubuntu3.2 (CVE-2025-5222, CVSS 7.0),
  from Microsoft's `aspnet:10.0.15-noble-chiseled-extra` of 2026-12-02.

## 1.9.0 - 2026-11-29

No migration, no new setting.

- **Who has access to a feed can be set from a script.** `/api/management/feeds/{name}/access` lists a feed's grants,
  grants a level to an account or a group by name (`PUT`, replacing the level it had), and takes a grant away by its
  id. It takes a service token with the admin scope, like the rest of the management API. The access page now goes
  through the same code, so both write the same audit lines.
- **Retention can be set, previewed and run from a script.** `/api/management/feeds/{name}/retention` reads and
  replaces a feed's retention and cache pruning rules, lists what the next run would remove (`/preview`), and runs
  them now (`/run`), with the same checks, removals and audit lines as the retention page and the hourly job.
- **Groups can be managed from a script.** `/api/management/groups` makes, renames and deletes groups and adds or
  removes members by user name, through the same code as the groups pages. Links to a sign-in provider's groups stay
  on the pages.
- **Accounts can be read from a script, and plain users managed.** `/api/management/accounts` lists every account
  with its role, state and last sign-in, and makes, switches off or on, and deletes plain users. A token never changes
  an administrator, never gives a role, and never sets the password of an account that exists; those stay on the
  users page.

## 1.8.4 - 2026-11-27

No migration. Two new settings, `FiGet:Connector:UpstreamSearchTtl` and `UpstreamSearchBudget`.

- **Search on a proxy feed no longer waits for the gallery every time.** A term search asked every upstream again on
  each request; on a test cluster the gallery took 1.3-2 s of each search (5 s under load) while the feed's own
  queries took milliseconds. Each upstream's answer is now kept for five minutes (`UpstreamSearchTtl`), so a repeated
  search asks nothing upstream, and concurrent searches for the same term share one upstream search. A search waits
  at most three seconds for its upstreams (`UpstreamSearchBudget`); past that it answers with what the feed holds, and
  the upstream search finishes in the background for the next one. Applies to v3 search and v2 `Search()`
  (Find-Module). Install-Module and restore never searched, so they are unchanged.

## 1.8.3 - 2026-11-26

No migration, no new setting.

- **Gallery publish dates are right on a server outside UTC.** A v2 gallery writes its publish dates as UTC without a
  time zone; they were read as the server's local time, so on a server in Brussels every cached version was dated one
  hour early in winter and two in summer. Dates already cached are corrected the next time the id is listed.
- **A gallery file that fails its own hash says so.** The download is still refused with 502, but the message now says
  the upstream's file does not match the hash it publishes, and there is no `Retry-After`: asking again gets the same
  file. It used to say "try again later". Seen for some 2017 versions on the PowerShell Gallery.

## 1.8.2 - 2026-11-26

On SQL Server, upgrading changes the collation of two columns on `PackageVersions`; the migration runs on start-up as
usual. Nothing changes on SQLite.

- **Search is several times faster on SQL Server.** `v3/query` took 1.5 to 3 seconds on an idle instance holding a
  gallery-sized feed. The search text is now compared byte for byte (it is stored lower-cased already, so results are
  the same), and a search reads the full text of only the version each result shows instead of every version's. On a
  test feed of 7,300 versions, searches went from 1.3-4.0 s to 0.1-0.7 s. The v2 `Search()` gains from the first part.

## 1.8.1 - 2026-11-26

From a load test on the work QA instance. No migration, no new required setting.

- **Requests that went wrong are logged even with the request log off.** An answer of 500 or more, a client that left
  before or during the answer, and a request slower than `FiGet:Logging:SlowRequestSeconds` (default 5) to send its
  first byte are each one warning line. These were invisible: clients saw timeouts, cut-off answers and 404s, and the
  server's log said nothing. With `FiGet:Logging:Requests` on, every line also says how the request ended and its time
  to the first byte.
- **An upstream that fails is no longer "not found".** A download of a version a proxy feed does not hold, which its
  upstream failed to serve, answers 502 (504 when it did not answer in time) with `Retry-After: 60`, so Install-Module
  reports a gallery problem rather than a missing package. A version the upstream answers it does not have is still 404.

## 1.8.0 - 2026-11-25

Upgrading adds two columns (on `PackageVersions` and `JobLeases`); the migration runs on start-up as usual.

- **Who published a version.** A push now records the token that made it - its name, or `user/key` for a personal
  key, as the audit log names it - or the signed-in account, and `/api/packages/{feed}/versions` returns it as
  `publishedBy`. Versions pushed before this release have none; cached copies stay `SYSTEM`.
- **A bell for tokens that end soon.** Signed in, the top bar shows a bell with a count when one of your personal keys
  ends within 14 days, and for an administrator also when a service token does. It leads to the page where the key
  can be replaced, and the profile page now marks such a key as the tokens page already did.
- **The jobs table says what each job did.** Under "Last run" on Admin → System: what the last run removed, sent or
  warned about, or why it failed, with how long it ran on hover. The token expiry warning is listed with the other jobs;
  it was missing. A run that throws is now recorded and logged and the job carries on at its next round.
- **HEAD on package downloads.** `HEAD` on the v3 flat container `.nupkg` and the v2 `/package/{id}/{version}` answered
  405; it now answers like `GET`, without a body and without counting a download.
- **A sign-in provider that cannot be reached** sends the person back to the sign-in page (or the profile, when
  connecting a provider) with a message, instead of an HTTP 500. The failure is in the audit log as
  `signin.external.unreachable`.
- **Notices** no longer have extra space above their first line.
- **CI makes the GitHub release** for each `v*` tag from this file, after the images are published.

## 1.7.7 - 2026-11-19

- Every JSON log line carries a UTC `Timestamp`, so a saved log can be put in order against client tests.

## 1.7.6 - 2026-11-19

- The Appearance page no longer fails (HTTP 500) before its stored theme is read, which showed on SQL Server.
- The System page and the firewall guide list the extra hosts Entra ID and Google sign-in need.
- A prerelease is marked as such on the package and version pages.
- The daily image check uses Trivy instead of osv-scanner. .NET SDK 10.0.404.

## 1.7.5 - 2026-11-13

- The release image builds on the Dockerfile's own runtime pin, so it carries ASP.NET Core 10.0.15.
- NuGet client packages 8.0.0, OpenTelemetry 1.21, and the other package and action updates of the week.

## 1.7.4 - 2026-11-11

- .NET 10.0.15 security release: runtime, SDK and Microsoft packages (CVE-2026-114146, CVE-2026-114147,
  CVE-2026-114149). OpenTelemetry 1.20.1.

## 1.7.3 - 2026-10-27

- Rebuilt on the patched base image (ca-certificates, USN-9001-1). Same code as 1.7.2.

## 1.7.2 - 2026-10-27

- .NET 10.0.14 security release: runtime, SDK and Microsoft packages.
