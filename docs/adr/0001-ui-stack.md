# ADR 0001: UI stack

Status: Proposed (2026-12-04). Confirm with Michael before implementation.

## Context

Stoat must be native on Windows, macOS and Linux, keyboard-first, themeable from a token file, and needs four hard widgets: a code editor with syntax highlighting and a completion popup, a virtualised data grid, a lazily loaded tree, and a command palette. Michael was undecided between .NET and Rust.

## Options

**.NET 10 (LTS) + Avalonia UI (current stable).** Mature cross-platform XAML stack with styles and resource dictionaries that map directly onto design tokens. AvaloniaEdit gives a production editor (TextMate grammars, completion window, folding). TreeDataGrid covers the tree and a virtualised grid. Data access via Npgsql; DSQL auth tokens via the AWS SDK for .NET (DSQL auth token generator) with the SDK credential chain, including SSO. Single-file, trimmed builds per platform. Weakest point: native feel on macOS is good but not AppKit-exact.

**Rust + GPUI (Zed's framework) or Slint / iced.** Excellent performance and small binaries. Data access via tokio-postgres or sqlx; tokens via the AWS SDK for Rust. Weakest point: the editor and the grid would be largely custom-built, which is most of the project's risk; GPUI's public API and docs are still young.

## Proposal

.NET 10 + Avalonia, MVVM with CommunityToolkit.Mvvm, AvaloniaEdit for the editor, TreeDataGrid for tree and results, Npgsql for PostgreSQL wire protocol. Rationale: the three hardest widgets exist and are proven; theming maps one-to-one from `design/tokens.json`; the team's estate is Windows and macOS.

## Consequences

Generate `Themes/*.axaml` resource dictionaries from `design/tokens.json` at build time. Verify AvaloniaEdit and TreeDataGrid licences and current versions before adding them, and record both in `docs/DEPENDENCIES.md`. TreeDataGrid may now be part of a commercial Avalonia offering; if so, fall back to the MIT-licensed Avalonia DataGrid for results and a virtualised TreeView for the explorer, or raise the licence cost with Michael.
