# Stoat

Stoat is a native, cross-platform desktop browser for [AWS Aurora DSQL](https://aws.amazon.com/rds/aurora/dsql/) and local (Docker) PostgreSQL databases. It reads your AWS profiles from `~/.aws`, lists the DSQL clusters you can reach, discovers running local Docker PostgreSQL containers, introspects schemas, and runs SQL with autocomplete, typed results and actionable errors. It runs on Windows 11, macOS 14 and later, and Linux (x64 and arm64), and is built with .NET and [Avalonia UI](https://avaloniaui.net/).

## Status

Milestones M0 to M5 are complete.

- **M0, skeleton and themes:** CI on all three platforms, the design-token generator, and a three-pane shell with four themes (Campbell, Campbell Light, Monokai and One Half Dark) switchable at runtime.
- **M1, AWS context and connections:** profiles read from `~/.aws/config` and `~/.aws/credentials` and watched for changes, a profile switcher with auth-type badges and profiles you can hide, DSQL cluster listing per profile and region, saved connections with a validated form and Test connection (paste a cluster ARN to fill in the region and cluster and list the profiles in its account first), and DSQL auth tokens generated per connection and refreshed silently, with an inline banner for expiry. When you pick a profile or connection whose IAM Identity Center (SSO) session has expired, Stoat starts the AWS SSO sign-in itself and shows the device code in that banner.

- **M2, explorer:** saved connections open into Schema, Table, then Columns and an Indexes folder, read lazily from `pg_catalog` and cached per connection, with a background Refresh schema. Columns show their type, PK, FK and UQ badges and `?` when nullable; tables show row estimates; indexes still building (`CREATE INDEX ASYNC`) are marked. Permission errors appear inline with the SQLSTATE, the server message and a `GRANT` hint. Keys: Up and Down, Right opens or enters, Left closes or goes to the parent, Home and End, Enter opens. The filter searches the whole catalogue and flattens the tree to matching tables and columns. Enter or a double-click on a table opens a new tab with `SELECT * ... LIMIT 100`.
- **M3, editor:** one tab per query, each bound to a connection, with the environment colour on its top edge and the environment badge in the toolbar. Tabs show a dot while unsaved (it turns into the close button on hover), a spinner while running and an error icon after a failed run. Closing an unsaved tab asks inline: Save, Discard or Cancel. Keys: Ctrl+T new tab, Ctrl+W close, Ctrl+Tab and Ctrl+Shift+Tab cycle, Left and Right inside the tab strip, middle-click closes, Ctrl+S saves to a `.sql` file (Cmd on macOS). The editor colours keywords, strings, numbers, comments, functions, types and known schemas and tables with the theme's syntax tokens, numbers its lines, and marks the line a failed run points at. Completion opens as you type a word or a dot, or with Ctrl+Space: tables and schemas after FROM, JOIN, UPDATE and INTO, a table's columns after `alias.`, otherwise columns in scope, functions and keywords, prefix matches first. It answers from the cached catalogue; while that loads it offers keywords and fills in the rest when it arrives. Shift+Alt+F formats the selection or the whole tab as one undoable edit. Ctrl+K opens the command palette: fuzzy search over every command, `>` for commands only and `@` for tables and columns.
- **M4, running queries:** Ctrl+Enter (Cmd on macOS) runs the selection, or the statement at the caret; Ctrl+Shift+E runs EXPLAIN ANALYZE inside a transaction that is always rolled back; Esc cancels. The toolbar shows the connection and role, a live elapsed time with a note once a query passes two seconds, then the outcome, row count and time. A batch runs on one connection, so BEGIN ... COMMIT holds. On a read-only connection a write is refused before it runs, with Edit connection to change that; on PROD (and any connection set to confirm writes) a write stops at an inline guard until the connection name is typed exactly. The results grid draws only the rows in view, with a sticky header and row numbers: NULL as a muted pill, booleans and numbers in their own style, timestamps with a muted offset, and JSON as a one-line preview that opens an indented inspector under its row. Click a header to sort (ascending, descending, back to the server order), click a cell and use the arrows, Ctrl+C copies a value, pages of 25 to 500 rows, and CSV, JSON and Markdown export. Up to 10,000 rows are kept per result, a value longer than 64 KiB is cut and marked, a run keeps about 256 MB of values across its statements, and each statement keeps its first 1,000 notices; reading stops at a limit and says which. Errors open the Messages tab with the server message, SQLSTATE, line and column, the failing line with a caret, one plain-language hint and one-click fixes (replace a typo, use the closest column or table, CREATE INDEX ASYNC, go to the line); a 40001 conflict is a warning with Retry. Each connection keeps a local history of the last 500 runs (statement text with anything credential-like masked, outcome, time and row count, never result data); open one in a new tab or clear it. Closing the window with unsaved tabs asks about each one first (Save, Discard or Cancel).
- **M5, hardening and release:** signed and attested installers for every platform (see [Releases](#releases)), local crash reports with no SQL or credentials (see [Crash reports](#crash-reports)), and an accessibility pass (see [Accessibility and keyboard use](#accessibility-and-keyboard-use)).
- **Themes:** five themes ship: Campbell, Campbell Light, Campbell PowerShell (the classic PowerShell console blue with yellow accents), Monokai and One Half Dark. The theme button on the status bar opens a list: the arrows preview each theme, Enter or a click keeps one, Esc goes back. The command palette has a `Theme:` command for each, and Settings has the same list.
- **M5, settings:** Ctrl+, (Cmd+, on macOS) or Settings in the command palette opens a dialog where every change applies at once and is saved: the theme, the code font and size used by the editor and the results grid (the bundled JetBrains Mono or any installed monospaced font, 10 to 24 points), the default rows per results page, whether query history is saved (on by default) and whether PROD runs are saved too (off by default), and automatic retry of optimistic-concurrency conflicts (40001). Auto-retry is off by default; when on, Stoat retries up to the chosen limit (1 to 5) after a short, jittered wait, and only when running again cannot repeat committed work: a single statement, a conflict on the first statement, or a batch whose earlier statements all ran inside one explicit transaction that the conflict rolled back. The toolbar and Messages tab say how many times it retried; Esc cancels during the wait; the PROD write guard is asked once, before the first try.
- **Local (Docker) PostgreSQL:** Stoat automatically scans running local Docker PostgreSQL containers alongside your AWS profiles and lists them in a separate **Local PostgreSQL** section with a `LOCAL` badge (click a discovered container to open the pre-filled connection form, or switch a new connection to **Local PostgreSQL** manually). It uses the `docker` CLI to pre-fill host, port, database, username and (in memory only) `POSTGRES_PASSWORD` (plus Bitnami/libpq equivalents). Saved local connections carry a `LOCAL` badge in the explorer, toolbar and status bar. Passwords live in memory for the current session only (never written to disk, logs or crash reports), with automatic fallback to `PGPASSWORD` and `~/.pgpass` (`%APPDATA%\postgresql\pgpass.conf` on Windows, `PGPASSFILE` override), plus passwordless `trust` auth. If a saved connection still needs a password, Stoat prompts inline above the status bar.

The dependency register is in [docs/DEPENDENCIES.md](docs/DEPENDENCIES.md) and the project site lives in [docs/](docs/).

## Prerequisites

- .NET SDK 11.0.100 or a later 11.0 feature band. The version is pinned in [global.json](global.json) (`rollForward: latestFeature`).
- Linux only: `libfontconfig1`, which the Skia renderer loads. Most desktop distributions already include it.

## Build, run and test

All commands run from the repository root.

```sh
dotnet restore                     # restore packages, honouring packages.lock.json
dotnet build -c Release            # build the whole solution (Stoat.slnx)
dotnet run --project src/Stoat.App # start the application
dotnet test                        # run every test project (Microsoft.Testing.Platform, set in global.json)
```

Package versions are managed centrally in [Directory.Packages.props](Directory.Packages.props), and every project has a committed `packages.lock.json`. Setting `CI=true` turns on locked restore, which fails if the lock files are out of date, and deterministic CI build settings:

```sh
CI=true dotnet restore --locked-mode
```

After adding or upgrading a package, run `dotnet restore --force-evaluate` and commit the updated lock files.

Test results and code coverage (Cobertura) can be produced the same way CI does:

```sh
dotnet test -c Release --results-directory TestResults --report-trx --coverlet --coverlet-output-format cobertura
```

To produce a self-contained build for one platform:

```sh
dotnet publish src/Stoat.App -c Release -r linux-x64 --self-contained -o publish/linux-x64
```

Supported runtime identifiers: `win-x64`, `win-arm64`, `osx-arm64`, `osx-x64`, `linux-x64` and `linux-arm64`.

### Integration tests

Tests against a real DSQL cluster run only when `STOAT_IT_CLUSTER` is set to `<profile>:<region>:<clusterId>`; otherwise they are reported as skipped. They use your AWS profile through the SDK credential chain. The read-only check attempts a `CREATE TABLE` that should be refused; if it succeeds, the table is dropped and the test fails. `ResetOnCloseBehaviourOnARealCluster` verifies pooled connection reset behaviour (`NoResetOnClose`). The introspection tests only read the catalogue, on a read-only session, and print what they find (schemas, columns, indexes and any query that fell back to a simpler form).

```sh
STOAT_IT_CLUSTER=my-profile:ca-central-1:abcdefghijklmnopqrstuvwxyz dotnet test --project tests/Stoat.Data.Tests
```

In PowerShell:

```powershell
$env:STOAT_IT_CLUSTER = 'my-profile:ca-central-1:abcdefghijklmnopqrstuvwxyz'
dotnet test --project tests/Stoat.Data.Tests
Remove-Item Env:STOAT_IT_CLUSTER
```

## Format and lint

Code style is defined in [.editorconfig](.editorconfig). Analysers run as part of every build (`AnalysisLevel` latest-recommended, `EnforceCodeStyleInBuild`) and warnings are errors.

```sh
dotnet format Stoat.slnx --verify-no-changes   # check, as CI does
dotnet format Stoat.slnx                       # fix
```

## Solution layout

| Path | Contents |
| --- | --- |
| `src/Stoat.App` | Avalonia desktop application: windows, views, view models and theme resources |
| `src/Stoat.App/Themes/Generated` | Theme resource dictionaries generated from the design tokens (do not edit) |
| `src/Stoat.Core` | Platform-neutral logic with no UI dependency: AWS config parsing, connections, token lifecycle, settings, logging, crash reports, SQL tokenizer and formatter, statement splitting, result formatting and export, error advice, query history |
| `src/Stoat.Data` | AWS SDK and Npgsql implementations: credentials, DSQL auth tokens, cluster listing, connections, catalogue introspection, query execution |
| `tools/Stoat.TokenGen` | Build-time generator that turns the design tokens into Avalonia resources |
| `tests/` | xUnit v3 test projects, including Avalonia headless UI tests |
| `docs/` | Project site and dependency register |
| `assets/` | Logo and application icons |
| `licenses/` | Licence texts for bundled third-party assets |

## Themes and design tokens

Every colour, font, size, spacing and radius in the UI comes from a design-token file, `tokens.json`, which is maintained separately from this repository. `tools/Stoat.TokenGen` turns it into Avalonia resource dictionaries, one per theme plus shared tokens and type styles, under `src/Stoat.App/Themes/Generated`.

The generated files are committed. When the token file is present at `design/tokens.json` and is newer than the generated output, building `Stoat.App` reruns the generator automatically; otherwise, including in CI, the build uses the committed files. Consequently:

- Never edit files under `src/Stoat.App/Themes/Generated` by hand. Change the tokens and regenerate.
- Commit the regenerated files together with the change that caused them.
- UI code refers to generated resources only; it never hard-codes a colour or size. Adding a theme means adding token values, not code.

## Continuous integration

GitHub Actions workflows live in [.github/workflows](.github/workflows):

- **CI** (`ci.yml`), on every push and pull request to `main`:
  - `build-test`: locked restore, Release build and all tests on Windows, macOS, Linux x64 and Linux arm64. TRX test results and Cobertura coverage are uploaded per runner as `test-results-<runner>`.
  - `format`: `dotnet format --verify-no-changes`.
  - `publish`: self-contained builds for each supported runtime identifier, uploaded as `stoat-<rid>` (a tarball on macOS and Linux, to keep file permissions).
- **Release** (`release.yml`), on a `vX.Y.Z` tag on a commit in `main`: packages every runtime with Velopack, attests build provenance, signs with cosign, generates and attests a CycloneDX SBOM, writes `SHA256SUMS` and drafts a GitHub release. Run it by hand on `main` for a dry run that uploads the same files as workflow artifacts without releasing. See [Releases](#releases).
- **CodeQL** (`codeql.yml`): `security-and-quality` analysis of the C# code, site JavaScript and GitHub Actions workflows (excluding `obj/` build output via `.github/codeql/codeql-config.yml` and SARIF filtering for traced C# builds), on pushes, pull requests and weekly.
- **Dependabot** (`.github/dependabot.yml`): weekly NuGet and GitHub Actions updates, with Avalonia, AWS SDK and test packages grouped.

Every third-party action is pinned to a full commit SHA.

## Releases

Each release on the [releases page](https://github.com/michaelsanford/Stoat/releases) has, for every runtime:

| Platform | Installer | Portable |
| --- | --- | --- |
| Windows (x64, arm64) | `stoat-<tag>-win-<arch>-Setup.exe`: installs per user, no administrator rights needed, with Start menu and desktop shortcuts | `stoat-<tag>-win-<arch>-Portable.zip` |
| macOS 14 and later (Apple silicon, Intel) | `stoat-<tag>-osx-<arch>-Setup.pkg` | `stoat-<tag>-osx-<arch>-Portable.zip` (Stoat.app) |
| Linux (x64, arm64) | `stoat-<tag>-linux-<arch>.AppImage`: mark it executable and run it | |

Installers are built with [Velopack](https://velopack.io/). They are not code-signed with a platform certificate, so Windows SmartScreen may warn on first run (More info, then Run anyway) and macOS Gatekeeper blocks the first launch (open System Settings, Privacy and Security, then Open Anyway). Instead, every release is signed and attested so you can check it came from this repository's release workflow:

- **cosign keyless signature**: a `.bundle` next to each installer and the SBOM (Sigstore, GitHub OIDC, no long-lived keys).
- **GitHub build provenance**: each installer, the SBOM and `SHA256SUMS` are attested; `SHA256SUMS` covers every asset, so every file has provenance.
- **CycloneDX SBOM** (`stoat-<tag>-sbom.cdx.json`), also attested against each installer.

### Verifying a release

[`Verify-Release.ps1`](Verify-Release.ps1) (PowerShell 7) downloads the assets for your platform and runs every check: checksums, provenance, signatures and the SBOM. It needs [`gh`](https://cli.github.com/) and [`cosign`](https://docs.sigstore.dev/cosign/system_config/installation/) on `PATH` (`winget install GitHub.cli sigstore.cosign`, or `brew install gh cosign`); install `CycloneDX.CLI` as well for formal SBOM schema validation.

```powershell
./Verify-Release.ps1                              # latest release, this machine's runtime
./Verify-Release.ps1 -Tag v1.0.0 -Rid linux-x64   # a specific tag and runtime
./Verify-Release.ps1 -All                         # every runtime (about 1 GB)
```

By hand:

```sh
# Build provenance
gh attestation verify stoat-v1.0.0-win-x64-Setup.exe --repo michaelsanford/Stoat --signer-workflow michaelsanford/Stoat/.github/workflows/release.yml --source-ref refs/tags/v1.0.0

# cosign signature: the identity is the release workflow at that tag
cosign verify-blob   --bundle stoat-v1.0.0-win-x64-Setup.exe.bundle   --certificate-identity "https://github.com/michaelsanford/Stoat/.github/workflows/release.yml@refs/tags/v1.0.0"   --certificate-oidc-issuer "https://token.actions.githubusercontent.com"   stoat-v1.0.0-win-x64-Setup.exe
```

### Making a release

Tag a commit on `main` and push the tag; the workflow refuses tags that are not `vX.Y.Z` or not on `main`, and leaves the release as a draft to review and publish.

```sh
git tag v1.0.0 && git push origin v1.0.0
```

## Security

- Stoat never stores AWS credentials. It uses the AWS SDK default credential chain and your existing profiles in `~/.aws/config` and `~/.aws/credentials` (IAM Identity Center/SSO, assume-role, `credential_process` and static keys). Only connection metadata and preferences (theme, hidden profile names, code font, page size, auto-retry) are saved. SSO sign-in uses the AWS SDK, which keeps its token in the same cache as the AWS CLI (`~/.aws/sso/cache`).
- DSQL authentication tokens are generated per connection and kept in memory only. Access keys, session tokens and auth tokens are never written to disk, logs or crash reports.
- Connections to DSQL always use TLS with full certificate verification (`sslmode=verify-full`), certificate revocation checking (`CheckCertificateRevocation = true`), and endpoint host/region verification. There is no option to turn verification off.
- Local PostgreSQL connections are restricted to loopback (`localhost`, `127.0.0.0/8`, `::1`), Docker/local hostnames (`*.localhost`, `*.local`, `*.internal`) and private network ranges (RFC 1918 and IPv6 ULA), excluding public hosts, `0.0.0.0` and link-local metadata addresses (`169.254.0.0/16`). They negotiate TLS with `sslmode=prefer` (falling back to plain TCP when a local container does not offer TLS). Passwords are never saved to `connections.json`, logs or crash reports.
- Connections marked PROD open read-only by default and require typed confirmation before running DML, DDL, `DO`, `CALL`, `EXECUTE` or transaction control. On a writable PROD connection (or one set to confirm writes), anything else runs inside a read-only transaction first, so a write the client cannot see (`SELECT nextval(...)`, a function that inserts) is refused by the server and nothing is kept; the guard then asks for the connection name before running it for real.
- On a read-only connection every run happens inside `START TRANSACTION READ ONLY`, which the server will not make writable once it has run a query; the session is also set read-only as a second layer. Writes and statements that would switch the session back to read-write are refused before anything is sent.
- Each statement is sent to the server on its own, exactly as written: the client's statement splitter follows PostgreSQL's lexer, and the database driver's own SQL rewriting is turned off, so the server refuses any text that holds more than one statement.
- Saved settings, connections, query history, structured logs and crash reports use restrictive directory/file permissions on Unix (`0700`/`0600`). Query history is kept per connection on this machine only (`%LOCALAPPDATA%\Stoat\History`, `~/Library/Application Support/Stoat/History`, or `$XDG_DATA_HOME/stoat/history`). It holds statement text, with anything resembling a credential masked, and each run's outcome, time and row count. It never holds result data, and the History tab can clear it. Settings can turn saving off; runs on PROD connections are listed for the session but not saved unless you allow it.
- An unreadable `settings.json` or `connections.json` is never replaced: a locked file is left alone and changes apply for the session only, a corrupt file is kept beside it as `*.corrupt-<timestamp>` before defaults are used, a single saved connection this version cannot read is skipped (the file is kept the same way), and a connections file written by a newer Stoat loads but is not overwritten.
- Logs are structured JSON lines kept locally (`%LOCALAPPDATA%\Stoat\Logs`, `~/Library/Logs/Stoat`, or `$XDG_STATE_HOME/stoat/logs`); SQL text and result data are not logged at info level, and anything resembling a credential is redacted.
- Crash reports: see [Crash reports](#crash-reports). Nothing is sent automatically.

## Crash reports

If Stoat closes unexpectedly it writes a plain-text report to a `crashes` folder inside the log folder (`%LOCALAPPDATA%\Stoat\Logs\crashes`, `~/Library/Logs/Stoat/crashes`, or `$XDG_STATE_HOME/stoat/logs/crashes`) and keeps the newest 10. On the next start a banner offers the report: **Open folder**, **Copy report**, **Report on GitHub** (opens a prefilled issue in your browser for you to review and submit yourself) or **Dismiss**. Stoat never sends a report itself. The command palette also has "Open crash reports folder".

A report holds the Stoat version, operating system, architecture, .NET version, the UTC time, and the exception chain: exception types, HResults, error codes (SQLSTATE, AWS error code) and stack frames (method, source file name and line). It never holds SQL, query results, credentials, connection details, host names, profile names or account ids. Exception messages are left out, because database and AWS messages can quote values and ARNs; only a short list of framework exceptions keep theirs, with quoted values, URLs, ARNs, AWS host names, 12-digit numbers, email addresses and your home folder masked. Faulted background tasks that nobody awaited are recorded as non-fatal reports (at most three per run) and are not offered in the banner.

## Accessibility and keyboard use

- **Everything works from the keyboard.** F6 and Shift+F6 move between the panes (Explorer, Editor, Results, a banner when one is showing, the status bar); they are also "Next pane" and "Previous pane" in the command palette. Tab moves within a pane; in the editor Tab indents, so F6 is the way out. Dialogs and the command palette keep Tab inside them; Esc closes them and puts focus back where it was. Esc also closes the profile switcher and the completion list. In the results grid the arrows move between cells, Home and End go to the first and last column (with Ctrl, the first and last cell), Page Up and Page Down change page, Enter or Space opens the JSON inspector, S sorts by the selected cell's column (ascending, descending, then the server's order, like a header click) and Ctrl+C copies the cell (Cmd on macOS). In the explorer, Delete on a connection asks to delete it (with the same inline confirmation as the trash button), F2 edits it, and Shift+Enter shows or hides the details of an error row.
- **Focus is always visible.** Keyboard focus draws a 2px ring in the theme's focus colour on every control, including tree rows, tabs, dividers and the results grid; a mouse click does not.
- **Screen readers** get a name for every control, including icon-only buttons, tabs, explorer rows with their tree state and level ("Schema sales, 3 tables, expanded, level 2"), editor tabs with their connection, environment and state ("orders on orders-prod, PROD, selected, unsaved changes"), the status bar's connection and token state, and the editor. The results grid reports itself as a data grid with a summary, its sort and the selected cell ("Results, 2 rows, 3 columns, sorted by id, descending; row 1, column id: 42"), announced as you move. Runs are announced once per change (started, still running after 2 seconds, cancelling, retrying, then the result such as "SELECT, 4 rows, 340 ms" or the error with its SQLSTATE), and so are credential changes (token expiring or expired, a refresh after a problem, SSO session expired, signing in, signed in); the ticking run timer and token countdown stay on screen but are never read out. Notices and the write guard are live regions too. In the command palette, the completion list and the profile switcher, where focus stays in the text box, the row the arrows reach is read with its place ("Table sales.orders, 3 of 12").
- **Contrast** follows the rules in the design brief in every theme: text at least 4.5:1 on every surface and on the selection tint, interactive edges and the focus ring at least 3:1. Monokai keeps its canonical keyword pink (3.9:1) and comment grey (3.0:1) in the editor and uses accent cyan for links on the project site (>= 4.5:1). Status colour is never the only signal: icons and labels go with it. A test checks the generated themes on every build.
- **Reduced motion:** the only motion is the explorer chevron's turn and the spinners. Stoat follows the system setting (Windows Animation effects, macOS Reduce motion, GNOME animations) read at start-up; set `STOAT_REDUCE_MOTION=1` (or `0`) to override it, for example on other Linux desktops.

## Dependencies and licences

Stoat uses permissively licensed dependencies only (MIT, Apache-2.0, BSD or MPL-2.0); the few approved exceptions are listed with every dependency in [docs/DEPENDENCIES.md](docs/DEPENDENCIES.md).

## Licence

Stoat is released under the [MIT licence](LICENSE). Bundled third-party assets keep their own licences, in [licenses/](licenses/).
