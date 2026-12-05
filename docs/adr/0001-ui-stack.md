# ADR 0001: UI stack

Status: Accepted (2026-12-04), as amended below.

## Context

Stoat must be native on Windows, macOS and Linux, keyboard-first, themeable from a token file, and needs four hard widgets: a code editor with syntax highlighting and a completion popup, a virtualised data grid, a lazily loaded tree, and a command palette. Michael was undecided between .NET and Rust.

## Options

**.NET 10 (LTS) + Avalonia UI (current stable).** Mature cross-platform XAML stack with styles and resource dictionaries that map directly onto design tokens. AvaloniaEdit gives a production editor (TextMate grammars, completion window, folding). TreeDataGrid covers the tree and a virtualised grid. Data access via Npgsql; DSQL auth tokens via the AWS SDK for .NET (DSQL auth token generator) with the SDK credential chain, including SSO. Single-file, trimmed builds per platform. Weakest point: native feel on macOS is good but not AppKit-exact.

**Rust + GPUI (Zed's framework) or Slint / iced.** Excellent performance and small binaries. Data access via tokio-postgres or sqlx; tokens via the AWS SDK for Rust. Weakest point: the editor and the grid would be largely custom-built, which is most of the project's risk; GPUI's public API and docs are still young.

## Proposal

.NET 10 + Avalonia, MVVM with CommunityToolkit.Mvvm, AvaloniaEdit for the editor, TreeDataGrid for tree and results, Npgsql for PostgreSQL wire protocol. Rationale: the three hardest widgets exist and are proven; theming maps one-to-one from `design/tokens.json`; the team's estate is Windows and macOS.

## Consequences

Generate `Themes/*.axaml` resource dictionaries from `design/tokens.json` at build time. Verify AvaloniaEdit and TreeDataGrid licences and current versions before adding them, and record both in `docs/DEPENDENCIES.md`. TreeDataGrid may now be part of a commercial Avalonia offering; if so, fall back to the MIT-licensed Avalonia DataGrid for results and a virtualised TreeView for the explorer, or raise the licence cost with Michael.

## Amendment (2026-12-04)

Accepted by the owner with the following changes to the proposal. The sections above are kept as originally written.

**Runtime: .NET 11 (STS) instead of .NET 10 (LTS).** The solution targets `net11.0` and pins SDK 11.0.100 in `global.json` (`rollForward: latestFeature`). .NET 11 is a standard-term release, but its end of support (2028-11-14) is the same date as .NET 10 LTS, so the choice carries no shorter support window. 11.0.100 is the SDK installed for the team. Avalonia 12.2.1 is the UI framework version.

**TreeDataGrid: not used.** TreeDataGrid is now part of the commercial Avalonia Accelerate Pro offering, and the MIT-licensed original repository is archived. As the Consequences section anticipated, Stoat falls back to the MIT-licensed `Avalonia.Controls.DataGrid` for the results grid and a virtualised `TreeView` for the explorer. Both are recorded, with their licences, in `docs/DEPENDENCIES.md`.

**Generated themes are committed.** The token source (`design/tokens.json`) is maintained outside this repository. `tools/Stoat.TokenGen` generates the Avalonia resource dictionaries into `src/Stoat.App/Themes/Generated`, and those files are committed. The build regenerates them only when the token file is present and newer than the outputs; CI and anyone without the token source build from the committed files. Consequences: the generated files must never be edited by hand; a token change lands as a regenerated diff in the same commit; and reviewers can see every colour, size and font change in the generated output.
