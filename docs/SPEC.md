# Stoat specification

Stoat browses and queries AWS Aurora DSQL clusters. It reads AWS profiles from `~/.aws`, lists the user's DSQL clusters, introspects schemas, and runs SQL with autocomplete, typed results and actionable errors. Each milestone ends in a runnable build; do them in order.

## M0. Skeleton and themes

Solution layout, CI build for Windows, macOS and Linux, and a token generator that turns `design/tokens.json` into native theme resources for Campbell, Campbell Light, Monokai and One Half Dark. Empty three-pane window (Explorer, Editor, Results) with resizable 1px dividers and a status bar. Theme switch at runtime, persisted per user. App icon from `assets/logo/icons/` (`stoat.ico`, `stoat.icns`, PNGs for Linux).

Done when: the window matches `design/pages/AppShell.html` structurally in all four themes and no colour in UI code bypasses the generated resources.

## M1. AWS context and connections

Parse `~/.aws/config` and `~/.aws/credentials` (default, named profiles, `sso-session` blocks, `role_arn`/`source_profile`, `credential_process`); watch for changes. Profile switcher with auth-type badges (SSO, ROLE, PROC, KEYS) and a warning on static keys. For the selected profile and region, list DSQL clusters. Connection form per `design/components/ConnectionForm`: name, environment (PROD, STG, DEV), profile, region, cluster, derived endpoint, role (`admin` with `dsql:DbConnectAdmin` or a custom role with `dsql:DbConnect`), token lifetime, read-only, confirm writes. Test connection. Persist connection metadata only, in the platform's app-data folder.

Auth: generate a DSQL auth token per new connection (default 15 min). Refresh silently before expiry; on failure show the bottom banner per `design/components/AuthStatus` (expiring, refreshing, SSO expired, disconnected). Handle the 60-minute DSQL connection cap by reconnecting on next use. SSO expiry offers sign-in (device or browser flow through the SDK) and never discards tabs or results.

## M2. Explorer

Tree: Cluster, Schema, Table, then Columns and an Indexes folder, per `design/components/ObjectTree`. Lazy introspection from `information_schema` and `pg_catalog`, cached per cluster, background refresh. Inline metadata: column type, PK, FK, UQ, nullability, row estimates. Permission errors inline. Full keyboard model and filter. Tolerate clusters without foreign keys or sequences. Enter or double-click on a table opens a new tab with `SELECT * ... LIMIT 100` and runs it.

## M3. Editor and autocomplete

Tabs per `design/components/QueryTabs` with environment accent and badge, dirty and running states, inline close confirmation. Editor per `design/components/QueryEditor`: token-coloured SQL highlighting, gutter, error-line marker. Completion per `design/components/Autocomplete`: context-aware (tables after FROM/JOIN/UPDATE/INTO, columns after `alias.`, columns in scope, functions, keywords), ranked prefix first, under 50 ms from cache, keyword-only while introspecting. Format SQL. Command palette (`Ctrl+K` / `Cmd+K`) per `design/components/CommandPalette`.

## M4. Execution and results

Toolbar per `design/components/ExecutionBar`: Run (statement at cursor or selection), Explain (EXPLAIN ANALYZE), Format, Cancel, live elapsed time and row count. PROD write guard with typed cluster name. Results grid per `design/components/ResultsGrid`: virtualised, typed rendering (NULL pill, booleans, timestamps, JSON inspector), sort, keyboard navigation, pagination, export to CSV, JSON and Markdown. Messages tab per `design/components/ErrorPanel`: SQLSTATE, line and column caret, one-line hint, one-click fixes where possible, Retry for optimistic-concurrency conflicts (40001). Map DSQL-specific errors (transaction row limit, `CREATE INDEX ASYNC`) from real driver output, not from the prototype's illustrative codes. Query history per connection.

## M5. Hardening and release

Accessibility pass (keyboard-only use, screen-reader names, focus rings, contrast as in `design/BRAND.md`). Crash reporting without SQL or credentials. Signed and notarised macOS build, signed Windows installer, Linux AppImage or Flatpak. Settings: theme, fonts, default page size, auto-retry for 40001.
