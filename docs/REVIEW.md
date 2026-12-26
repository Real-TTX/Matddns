# Usability round (December 2026)

Every page was looked at again at 1440, 820 and 390 px, light and dark, and used the way a person does who sets Matddns up or looks for
what is wrong. The REST API, the stored data and the authorization did not change; old addresses still work.

## Decisions

| Question | Decision | Why |
|---|---|---|
| How is a rule edited? | **One form** for new and saved rules: record, sources in order, checks, one Save | Three cards with a Save each lost what was changed in the others, and moving a source saved at once |
| How many rules per record? | The pages offer a record that has a rule only to that rule | Two rules for one record overwrite each other. The management API still accepts it, and such a rule can still be saved |
| Where are records edited? | On **their own page** (`/Domains/Record`), gateways of UniFi Cloud too (`/Sources/Gateway`) | List plus own page like everything else. A changed record keeps its id, so its rule stays and writes the new name |
| What does a failing rule say? | A **plain reason** with the way to the page that fixes it, the answer of the provider in small print below | "err: badauth" told nobody what to do. One text for the dashboard, the lists and the pages (`RuleView`, `Labels`) |
| What happens to a refused form? | It comes back filled in, the field marked and focused; a password, token or key is never written back | A redirect threw everything away |
| What does *Test connection* do? | It asks with what is in the form and saves nothing, also before the first Save | It tested the saved values, not the visible ones |
| Which time zone? | That of the **browser**, unless one is set in the settings | The container runs in UTC |
| Where is the set-up of a router? | On the page of the source, one part per make, only values with a copy button | It was a dialog full of text; the background is in the README ("The router does not reach Matddns") |

## Not verified

- A real UniFi Cloud account: adding, renaming and deleting a gateway ran against a stub only
- A real FRITZ!Box or UniFi gateway with the copied values (they did not change)

# Rework of Matddns (November 2026)

Brought up to date, reviewed again, made lighter, and the UI reworked. Every page was run locally (seeded sources, groups and rules, a
DynDNS stub as the provider) and looked at with Edge in light, dark and at 390 px. Tests: 446, green on Windows and in the Linux SDK
container.

## Updates

| What | From → to |
|---|---|
| ASP.NET Core packages, MailKit, test SDK, xunit runner | 10.0.x → 10.0.15, 4.18.2, 17.14.2, 3.1.5 |
| MatUi | 0.8.2 → 0.12.0 (`scripts/update-matui.ps1`) |
| MatPlatform | 1.5.0 → 2.4.0: contract 2 (consumes `identity.oidc` and `mail.smtp`, a launcher, two widgets, quick actions, the Connections area) |
| Schema | 2 → 3 (`MigrateV2ToV3`), release 0.5 |
| Logo | The dark tile with pink and cyan did not follow MatDesign IDENT-03; now the accent `#204db6` with the `globe` of the sprite in the loop of an update, white. Menu, sign-in, favicon, app icons (192, 512, maskable, Apple) and the launcher |

## Findings and fixes

| Area | Finding | Fix |
|---|---|---|
| Updater | A pass cancelled by the shutdown stored "no IP", failovers and failed writes, and sent their notifications | A cancelled pass stores and sends nothing; pushes finish when the caller hangs up (`POST /api/v1/run` runs in the background anyway) |
| Updater | A rule moved to another record, or whose provider or update URL changed, did not write while the value stayed the same | `RuleTargets` (from the Netcup work on main): a change of the configuration that moves a rule to another record or account resets its last result, so it writes again |
| Updater | A failed write of a rule without an interval was never tried again; a source without entries (a console refusing the sign-in) was polled every pass | Retried after the wait; the source waits its interval |
| Data | Deleting a source on the pages moved the CNAME targets of the other sources | One `AppConfig.DropSourceEntries` for the pages and the API |
| Data | A wildcard record (`*`) was stored as the zone: Cloudflare wrote the apex | Stored as `*.zone`; the v3 migration renames such records |
| Data | `1.2.3` passed as an address; `::ffff:a.b.c.d` counted as IPv6; a private caller address counted as the push value | Addresses as written; a mapped address is IPv4; only public caller, FRITZ!Box and peer addresses count |
| Data | The dynamic receiver kept an entry for every host anyone sent | Only hosts it could write, at most 256 |
| Security | Rate limits counted every IPv6 address of a /64 as its own caller; any number of sign-ins hashed at once | A /64 is one caller; at most two sign-ins checked at the same time |
| Notifications | An ntfy title outside ASCII ("Source Home · WAN1") made `HttpClient` drop the whole message | RFC 2047 encoded word |
| Sessions | Changing your own password lost the session's start, `sid` and ID token (back-channel logout and sign-out at MatIdentity broke) | Kept |
| Light | A poll that only moved a time stamp rewrote and fsync'd `config.json`; the dashboard and `/api/health` read the whole log for the errors of the day; the history rewrote 2,000 lines with every change | Time stamps saved with the next real change, every 10 minutes and at shutdown; the errors kept in memory; the history appends and compacts now and then; workstation GC without a background thread |

## Decisions

| Question | Decision | Why |
|---|---|---|
| A real database? | **No**, files stay | Little data, one writer, read whole. SQLite or EF Core would add a native library, memory and start-up time and buy nothing; `config.json` is a documented contract (backup format, password recovery). Migrations stay as ordered steps on the JSON (`ConfigService`, tested from v2 configs and v2 backups: `SchemaV3MigrationTests`) |
| Log, live log, history | Three switches (System → Log, `/api/configure`) | Off means off: the log writes, keeps and streams nothing; the live log answers `204` and closes open streams; the history keeps nothing (notifications still know the value before) |
| Region block | **Yes**, off by default | The DynDNS receiver and the sign-in are reachable from the internet and only a few countries ever need them. Countries by DB-IP Lite (CC BY 4.0, downloaded monthly while on, or `MATDDNS_GEOIP_DB`), memory-mapped. Fail closed (no database = refused), own networks never guarded, a setting that would shut out the person saving it is refused, refusals counted instead of logged one by one |

## UI

Dashboard with key figures, failing records named at the top, records and sources as lists, the public addresses with copy buttons
and the recent IP changes as a timeline; a fresh install shows only the set-up steps, and an instance with sources
but no rule (it serves another Matddns) shows its sources below them. *Update now* in the header bar. With the live log the
dashboard reads itself again on a change and the Log page follows new entries (pause button). System has tabs (General, Log, Region
block, Notifications, Backup, Connections, API). Record cards on a phone. All screenshots in `docs/images` taken again.

## Not verified

- Real phones (iOS Safari, Android Chrome): only Edge at 390 px with touch emulation
- Real provider APIs (Cloudflare, Netcup, Hetzner, GoDaddy, UniFi, FRITZ!Box): tests and a local stub only
- The Docker image was not built locally; the region block with real public addresses only in tests (the DB-IP download itself was run)
- Server-sent events behind a buffering reverse proxy (`/live` sends `X-Accel-Buffering: no`; other proxies may need their own setting)

# Review of Matddns (October 2026)

Every page was run locally (temporary data directory, management API to seed sources, a DynDNS group and two rules) and looked at in
light, dark and at 390 px with Edge. Measured against **ddns-updater** (qdm12) and **ddclient**.

## Findings and fixes

| Area | Finding | Fix |
|---|---|---|
| Security | The forms took any text as the address of a UniFi console, a FRITZ!Box, a peer or a DynDNS update URL (`file:`, `gopher:` …), and the API did not check `dynDns.updateUrl` | Only absolute http(s) URLs (`InputCheck`), in the forms, the connection test and the API (`400`). Private addresses stay allowed on purpose (FRITZ!Box, UniFi are local) |
| Security | Provider tokens, push and peer tokens | Checked: never in the log, never returned by `/api/v1`, password fields keep the stored value. The new SMTP password and webhook URL follow the same rule (the URL is shown as `https://host/…`) |
| Security | Authorization | Every page sits behind the fallback policy; only `/Login` and the dashboard (setting) are anonymous; `/api/v1` needs the key; peer endpoints the token. Export of the configuration needs a sign-in (all accounts are administrators, Matddns has no roles) |
| Data | A record could be any text and be added twice | Records must be DNS names and are added once per group |
| Data | The System page saved without the checks of `/api/configure` (any retention, unknown time zones) and without a log entry | It saves through `SettingsService`; clearing the log is logged |
| Data | The IP-change history came from `Update` lines of the log: gone with log level *Warn*, the retention or *Clear log* | Own history file (see below) |
| UI | AAAA rules showed the IPv4 of their sources in the failover rows (dashboard, rules, rule page) | The address that counts for the record type |
| UI | Dashboard repeated the Domains list without any state | Removed; the rules show the records |
| UI | *New dynamic rule* showed an empty form without its prerequisites; labels "Target zone (Netcup)" next to "Zone" | Message with links and *Back*; "Domain group" / "Zone"; zone and prefix are checked |
| UI | Rule page: the raw provider answer as one long pill ran off a phone screen | Pill with the state, answer wrapped below; next retry shown |
| UI | "Unifi" and "UniFi", "Domain" for a record, "Run forced", "Dynamic rule" (no verb), notices without full stops | One spelling, "Record", "The rule runs within 15 seconds.", "New dynamic rule", tidied messages |
| Texts | System → API repeated the README (long JSON example, management API paragraph) | One table and two sentences |
| Dead code | `AddEntry` handler of sources without a form; DynDNS preset "Matddns (another instance)" duplicating the Matddns peer target | Removed |
| Robustness | System messages in the language of the host (a German Windows wrote German errors into the rule state) | Invariant culture for the app (the socket texts of Windows itself still follow the OS; in the container they are English) |

Kept as decided: `/api/health` answers 200 when degraded (`?strict=1` = 503); anonymous `/api/state` keeps the old monitoring shape.
`/api/v1` and the peer endpoints are unchanged (the pinning tests pass); the IP-change counts of `/api/health` and `/api/state` now come
from the history, same JSON shape.

Done after the review: mail through MatSMTP, notifications for sources, a limit for wrong keys and new screenshots (see "Done" below).

## Gaps against ddns-updater / ddclient

| Feature | State | Note |
|---|---|---|
| Many providers | partly → better | 5 APIs (Cloudflare, Netcup, Hetzner, GoDaddy, Matddns peer) + 29 DynDNS presets (7 new, `{host}`/`{domain}`); ddns-updater has ~50 native APIs |
| IPv4 and IPv6 | has | Per source entry, A and AAAA records, IPv6-only works |
| Several IP detection methods with fallback | has | 3 IPv4 / 2 IPv6 echo services, UniFi, FRITZ!Box, DNS, push, peer; failover order per rule with ping/TCP check |
| Per-record status | has | Rules list, rule page, dashboard, `/api/state` |
| History of IP changes | **done** | `history.jsonl` (value, before, source), rule and dynamic-rule pages, dashboard |
| Update only on change | has | Same value and source = no write; Netcup legacy: one session per zone and pass, nothing sent when nothing changed |
| Retry / backoff | **done** | 30 s doubling to 30 min per rule, next try shown, reset on save |
| Notifications | **done** | E-mail (own SMTP or MatSMTP), webhook JSON / ntfy / Gotify; change, failure, recovery of records and of sources |
| Web UI with the state of every record | has | |
| Health endpoint | has | `/healthz`, `/api/health` (+ `?strict=1`), platform contract |
| Config import / export | **done** | System → Backup |
| Dynamic hostnames (one token, many records) | **done (extended)** | Was Netcup only; now every zone-based provider |
| Drift check (compare with what DNS answers) | partly | Netcup legacy: once an hour per zone the records are compared with what the rules keep and written again when changed by hand; the other providers not yet |
| Notifications for sources (a WAN down) | **done** | Once at the first failure of a source entry, once on its recovery |
| Shoutrrr-style targets (Telegram, Discord, Pushover …) | partly | Reachable through the JSON webhook or ntfy/Gotify relays |

## Done (after the review)

| Item | What |
|---|---|
| Back-channel logout | MatPlatform 1.4.0; `POST /signout-backchannel` (mapped by `MapMatPlatform`). The session cookie carries the `sid` of MatIdentity (also of a pending link) and its start time; `MatddnsIdentityUsers.EndSessionsAsync` → `UserService.EndSessions` records the ended `sid` or a "signed out at" on the linked account in `config.json`, and `MatddnsSession.ValidateAsync` (the cookie's `OnValidatePrincipal`) signs such a session out at its next request. Tests: `BackchannelLogoutTests` |
| Mail through MatSMTP | MatPlatform 1.3.0; with `MATSMTP_*` set, `NotificationService.EffectiveMail()` takes server, port, security, user, password and sender from `MatSmtpSettings`. System → Notifications shows the `Describe` sentence and the server fields disabled (nothing saved, password never shown); `/api/configure` now carries the notification settings and marks the server fields `fixed` (`Fix()`, a change is `400`). On/off and the recipients stay editable. README and compose name the six variables |
| Notifications for sources | A polled source entry that starts failing sends one `source-failure`, its recovery one `source-recovery` (same channels; switch *A source fails*, `notifyOnSource`) |
| Wrong keys | `/api/v1` and `/api/state`, `/api/configure`, `/api/actions`: after 10 `401` per address and minute the address gets `429` (`Retry-After`) for the rest of the minute; a valid key or token is never limited; the pinned answers are unchanged |
| Screenshots | All of `docs/images` taken again (dashboard without the Domains table, rule page, phone), plus `history.png` and `notifications.png` |
| Netcup legacy for an own domain (December 2026) | One session per zone (login, `infoDnsRecords`, one `updateDnsRecords`, logout) instead of one per record; duplicates of a record get the value while they all hold one; hourly check of the zone (records changed by hand written again, the TTL read with `infoDnsZone` and shown as `zones`/`zoneTtl`, never changed); records Matddns created are deleted at Netcup when their entry leaves the group (`OwnedRecords`, `pendingDeletes`), never others; a plain `lastError` per rule; the public IP survives two failed lookups. `POST /api/v1/run` answers `202` and runs the pass in the background, never twice at once, a cancelled pass is no failure (apiVersion 2). Tests: `NetcupRobustTests`, `NetcupApiTests` |
| Review of the Netcup work (December 2026) | A record whose entry is gone is deleted only after an hour (`OwnedRecords.Grace`); an entry with its zone, name and type in a Netcup group of the same customer (legacy, any API key) or of the CloudDNS API takes it back meanwhile. The deletes go first in an update, and an update Netcup refuses is sent again change by change in the same session. A success of `infoDnsRecords` without a list of records is an error (only 5029 for a zone that is there is an empty zone), so no record of the owner is taken for one Matddns created. A round-robin set (duplicates with different values) is left alone with a plain `lastError`. A rule whose record or account changed writes again (`RuleTargets`). `/run` answers `requestedAt`, `/status` `lastPassStartedAt`; one pass waits at most, the next that starts takes it. Tests: `NetcupReviewTests` |

## Plan (what is left)

| Priority | Item | Effort |
|---|---|---|
| 1 | Drift check for the other providers (Netcup legacy has it): ask the provider every hour and rewrite when it differs | M |
| 2 | More native APIs where a DynDNS URL is not enough: DigitalOcean, Porkbun, deSEC token API, IONOS, Gandi | M each |
| 3 | History as a chart per record (changes per day) | M |

Dropped:

- ddclient's config-file format and its many router "use=" scrapers: the sources of Matddns already cover the routers that matter (UniFi, FRITZ!Box) and push.
- A CLI mode without the web UI: Matddns is a container with a UI and an API; ddclient fills that niche.
- Shoutrrr as a dependency: a Go library; the webhook formats cover the receivers people run (ntfy, Gotify, anything with JSON).
