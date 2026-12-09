# AGENTS.md

MPIC is a .NET 10 Windows service that checks the mail → Megaplan CRM integration. Code comments, logs, README and DEPLOY are in Russian; keep user-facing log messages Russian.

## Commands
- Build everything: `dotnet build MPIC.slnx -c Release` (the solution is the XML `.slnx`, not a `.sln`).
- Publish for the server: `dotnet publish .\MPIC\MPIC.csproj -c Release -o .\publish`.
- There are no test projects, lint config, or CI. A clean build is the only verification step; do not invent a `dotnet test` command.
- The build always prints NU1902/NU1903 warnings for `System.Security.Cryptography.Pkcs` 10.0.0. They are pre-existing, not a regression.
- Do not use `dotnet run --project MPIC` as a dev loop: the host immediately connects to the real IMAP/SMTP/Megaplan APIs and can send real emails to `RecipientEmail`.

## Deployment
- Deploy/update the server with `.\updateMPIC.ps1` from the repo root (documented in `DEPLOY.md` §4). It publishes, stops the `MPIC` service on `192.168.1.196` via WinRM, copies into `C:\MPIC` over the `C$` admin share, verifies `MPIC.dll` size, starts the service and checks that `Logs\app_YYYYMMDD.log` appears. Needs SMB access to `C$` and WinRM under the current account; `-DryRun` runs only the preflight checks.
- The remote folder is never wiped: robocopy runs with `/E`, not `/MIR`, and `processed_letters.json`, `notification_state.json`, `Megaplan\Token\*` and `Logs\` are excluded. `/MIR` deletes exactly those runtime files — verified locally that neither `/XD Megaplan\Token` (relative or absolute) nor `/XF token.json` protects them, because robocopy purges the whole extra directory. Never reintroduce `/MIR`.
- The script derives the UNC path from `$RemoteLocalPath` (`C:\MPIC` → `\\<host>\C$\MPIC`); change the path in one place only. If the service does not reach `Stopped` within 60 s the copy is aborted, and the service is started again from the `catch` block.
- The previous local build is kept in `publish_prev` for rollback: copy it back over `publish` and rerun with `-SkipPublish`.
- Script logs: `C:\Temp\MPIC_Update_*.log` (UTF-8) and the full robocopy log `C:\Temp\MPIC_Robocopy_*.log`. Any new runtime state file added to the app must also be added to `$ExcludeFiles`/`$StateFiles` in `updateMPIC.ps1` and to the state table in `DEPLOY.md`.
- Install path on the server is `C:\MPIC` (the service's `PathName`); keep the script, `DEPLOY.md` and the real service in agreement.

## Configuration
- `Program.cs` clears all default config sources. Only these are read, in order: `MPIC/appsettings.json` (required), user secrets (`UserSecretsId=mpic-monitor`), environment variables. There are no `appsettings.{Environment}.json` files and CLI args are ignored.
- Secrets are never committed; passwords are empty strings in `appsettings.json`. Set them with `dotnet user-secrets` (see README) or env vars.
- Env var nesting uses `__`: `MPIC__Username`, `MPIC__Password`, `MPIC__BaseApUrl`, `MPIC__MonitoredMailboxes__0__Password`, `MPIC__NotificationSettings__SenderPassword`.
- Settings bind to `RootSettings` (section `MPIC`) in `MPIC/Settings.cs`.

## Runtime state
- `Program.Main` forces `Directory.SetCurrentDirectory(AppContext.BaseDirectory)` because Windows services start in `C:\Windows\System32`. `ProcessedLetterStore`, `NotificationManager` and `EmailService` resolve state paths from `AppContext.BaseDirectory`; the Megaplan token/mapping paths still rely on the changed CWD, so they only work when the app owns the process.
- Files next to `MPIC.exe`: `processed_letters.json` (schema `version: 2` — per-mailbox `uid_validity` + `last_seen_uid` watermark and letter records), `notification_state.json` (monitor-error throttle keys), `Megaplan/Token/token.json` + `token_exp_at.txt` (API token cache), `Logs/app_YYYYMMDD.log`.
- All of the above are runtime state: never commit them, and never delete them during a deploy. To force re-checking a letter, remove that letter's record from `processed_letters.json` while the service is stopped.
- The old `processed_letters.json` schema (one entry per mailbox) is detected by the missing/different `version` and dropped on load; the UID watermark is then seeded from the mailbox, so history is never backfilled.
- `Resources/**` is copied to the output preserving its relative path: `Resources/Megaplan/Mapping/deal_mapping_rules.json` lands as `Megaplan/Mapping/deal_mapping_rules.json` next to the exe. Code reads it by relative path, so running from another directory without the CWD change breaks normalization.
- `publish/` exists locally but is gitignored; never hand-edit it, rebuild it. `publish_prev/` is the previous build that `updateMPIC.ps1` keeps for rollback (also gitignored).

## Architecture
- `MPIC` is the only entrypoint: `Program.cs` → `MpicWorker : BackgroundService`. `MegaplanSync.Core` / `.ApiClient` / `.Logging` are a deliberately trimmed library (deal reading only), not the full MegaplanSync project — do not restore removed projects.
- Cycle: `EmailReader.GetNewEmailsAsync` returns letters with `UID > last_seen_uid` (seeds the watermark on first run or when `UIDVALIDITY` changes) → ignored senders are dropped → `ProcessedLetterStore` records the rest as pending and computes the description snippet once → letters older than `MaxTimeToCreateDealAfterLetter` get a verdict: `ApiService.GetAndMapDealsUpdatedAfter` fetches `/deal` pages sorted by `timeUpdated`, then `EnrichContractorsAsync` re-fetches `contactInfo` for contractors the list returned as short refs → `DealMatcher` assigns deals 1:1 (created in `[letter time, now]`, or `[letter time, letter time + DealMatchMaxDelayMinutes]` when that setting is > 0; contractor email match first, then the letter's first words as a contiguous token sequence inside `deal.description`) → `DigestBuilder` sends one SMTP digest of unreported `no_deal` letters. No blocking waits inside a cycle. Letter time is the IMAP `INTERNALDATE` (falls back to the `Date` header when absent).
- IMAP, API and SMTP calls share `RetryPolicy` (defaults 3/3/2 attempts, `RetryDelaySeconds` pause); `AuthenticationException` is treated as non-transient. `ApiService` throws instead of returning a partial list when the API returns nothing, so a failure cannot masquerade as "no deals".
- `MegaplanSync.Logging.Logger.Instance` is a separate file logger singleton (`Logs/`). It is distinct from `Microsoft.Extensions.Logging.ILogger<MpicWorker>` (console/Event Log); use the custom `ILogger` for file-visible logs.
- Digest de-duplication is per mailbox + `Message-ID` (UID fallback) via `LetterRecord.NotifiedUtc`. Monitor errors (IMAP/API) are throttled per source + error type in `notification_state.json`. Recovery/success notifications do not exist by design — do not reintroduce them.

## Gotchas
- The Megaplan list endpoint (`/deal`) expands `contractor` only once per contractor per response: the first occurrence is a full object, and every later deal of the same contractor gets a short ref `{contentType,id}` with no `contactInfo` (verified against the live API; dotted fields like `contractor.contactInfo` are rejected with 422). Email matching silently degrades to one deal per sender per cycle, so `ApiService.EnrichContractorsAsync` re-fetches such contractors by id. Do not remove it.
- `DealMatcher.NormalizeText` drops `<style>/<script>/<head>` bodies and invisible characters (U+2800, U+2007, U+034F, zero-width), and the description fallback compares word tokens instead of a raw substring: marketing letters otherwise produce a CSS/punctuation-noise snippet that never matches `deal.description`.
- Sender ↔ contractor matching is case-insensitive on the full address (`Trim().ToLowerInvariant()`); `+tags` are not collapsed and `Reply-To` is ignored. A deal covers only one letter, so repeated letters from one sender need repeated deals.
- `description` ("Суть") is requested from `/deal` and must stay wired in three places: `Deal.Description`, `DealPayload.fieldsBlock`, `deal_mapping_rules.json`. Body snippets are normalized on both sides (hidden blocks removed, HTML stripped, invisible chars removed, whitespace collapsed, lowercased) and compared as word tokens; a snippet shorter than `DealDescriptionSnippetMinLength` never enables the fallback.
- Token auth POSTs form data (`username`, `password`, `grant_type=password`) to `{BaseApUrl}/auth/access_token`; URLs are built by string concatenation, and `BaseApUrl` in DEPLOY.md ends with `/`, so double slashes are normal there.
- `MaxTimeToCreateDealAfterLetter` is minutes and now means "minimum letter age before a verdict", not a success deadline: a deal created after the letter but before the check counts as success. `DealMatchMaxDelayMinutes` > 0 additionally caps the window at "letter time + N minutes" so a letter with a genuinely missing deal cannot steal the next letter's deal. `RunIntervalMinutes <= 0` stops the service after one cycle.
- On the server only .NET Runtime 10.0 x64 is required (framework-dependent publish, no SDK). Install/update steps and files that must survive upgrades are in `DEPLOY.md`.
