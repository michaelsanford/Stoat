# Dependencies

Every third-party dependency Stoat uses, with its licence. Stoat accepts permissive licences only (MIT, Apache-2.0, BSD, MPL-2.0); anything else needs the owner's approval and an entry under [Approved exceptions](#approved-exceptions). Add a row here in the same commit that adds a dependency.

Licences and versions were verified against each package's nuspec on nuget.org (`https://api.nuget.org/v3-flatcontainer/<id>/<version>/<id>.nuspec`) on 2026-12-04 (M1 packages rechecked 2026-12-05). Package versions are set centrally in [Directory.Packages.props](../Directory.Packages.props).

## In use

| Package | Version | Licence (SPDX) | Purpose | Source |
| --- | --- | --- | --- | --- |
| Avalonia | 12.2.1 | MIT | Cross-platform UI framework | https://github.com/AvaloniaUI/Avalonia |
| Avalonia.Desktop | 12.2.1 | MIT | Windows, macOS and Linux desktop platform backends (Win32, Avalonia.Native, X11) and Skia rendering | https://github.com/AvaloniaUI/Avalonia |
| Avalonia.Themes.Fluent | 12.2.1 | MIT | Base control templates, restyled by the generated token resources | https://github.com/AvaloniaUI/Avalonia |
| Avalonia.AvaloniaEdit | 12.0.0 | MIT | SQL editor control (text view, caret, selection, undo). Highlighting, gutter and completion are Stoat's own, driven by the tokens | https://github.com/AvaloniaUI/AvaloniaEdit |
| CommunityToolkit.Mvvm | 8.4.2 | MIT | MVVM source generators (observable properties, commands) | https://github.com/CommunityToolkit/dotnet |
| Npgsql | 11.0.0 | PostgreSQL | PostgreSQL wire-protocol driver for DSQL. Approved exception | https://github.com/npgsql/npgsql |
| AWSSDK.Core | 4.1.1.3 | Apache-2.0 | AWS SDK core: default credential chain and profile resolution | https://github.com/aws/aws-sdk-net |
| AWSSDK.DSQL | 4.1.1.3 | Apache-2.0 | List DSQL clusters and generate DSQL auth tokens | https://github.com/aws/aws-sdk-net |
| AWSSDK.SSO | 4.1.0.4 | Apache-2.0 | IAM Identity Center (SSO) credentials for SSO profiles | https://github.com/aws/aws-sdk-net |
| AWSSDK.SSOOIDC | 4.1.0.4 | Apache-2.0 | SSO sign-in (device and browser flows) and token refresh | https://github.com/aws/aws-sdk-net |
| AWSSDK.SecurityToken | 4.1.2 | Apache-2.0 | Assume-role profiles (`role_arn`, `source_profile`) | https://github.com/aws/aws-sdk-net |
| Microsoft.Extensions.Logging | 11.0.0 | MIT | Logging pipeline feeding the redacting JSON lines file logger | https://github.com/dotnet/runtime |
| Microsoft.Extensions.DependencyInjection | 11.0.0 | MIT | Composition root for view models and backends | https://github.com/dotnet/runtime |
| Velopack | 1.2.161 | MIT | Installer hooks (install, update, uninstall) run first in `Main`; no dependencies on net10.0 and later. Added 2026-12-05 | https://github.com/velopack/velopack |
| Microsoft.Extensions.TimeProvider.Testing | 11.0.1 | MIT | Test only: FakeTimeProvider for token lifecycle and debounce tests | https://github.com/dotnet/extensions |
| Avalonia.Headless | 12.2.1 | MIT | Test only: renders the UI without a display for UI tests | https://github.com/AvaloniaUI/Avalonia |
| Avalonia.Headless.XUnit | 12.2.1 | MIT | Test only: runs xUnit v3 tests on the Avalonia headless UI thread | https://github.com/AvaloniaUI/Avalonia |
| Avalonia.Skia | 12.2.1 | MIT | Test only: Skia renderer for headless rendering and screenshot tests | https://github.com/AvaloniaUI/Avalonia |
| xunit.v3.mtp-v2 | 3.2.2 | Apache-2.0 | Test only: test framework on Microsoft.Testing.Platform v2. Pinned to 3.x because Avalonia.Headless.XUnit 12.2.1 builds on xunit.v3 extensibility 3.2.2 | https://github.com/xunit/xunit |
| Microsoft.Testing.Extensions.TrxReport | 2.5.3 | MIT | Test only: TRX result files (`--report-trx`) | https://github.com/microsoft/testfx |
| coverlet.MTP | 10.1.1 | MIT | Test only: Cobertura code coverage (`--coverlet`) | https://github.com/coverlet-coverage/coverlet |
| AngleSharp | 1.11.0 | MIT | Test only: parses the project site (`docs/index.html`) to check translations and CSP rules. Added 2026-12-06 | https://github.com/AngleSharp/AngleSharp |

### Transitive dependencies

The full resolved graph is recorded in each project's `packages.lock.json`. As of 2026-12-04 every transitive package is MIT or Apache-2.0 (SkiaSharp 3.119.4, HarfBuzzSharp 8.3.1.3, Tmds.DBus.Protocol, MicroCom.Runtime, Microsoft.Testing.Platform, Microsoft.Extensions.*, AWSSDK.Extensions.Numerics, System.IO.Hashing and others), except Avalonia.Angle.Windows.Natives (the ANGLE OpenGL ES implementation on Windows), which is BSD-3-Clause. Avalonia.BuildServices (MIT) sends anonymous build telemetry; CI sets `AVALONIA_TELEMETRY_OPTOUT=1`.

### Bundled assets

| Asset | Version | Licence (SPDX) | Purpose | Source |
| --- | --- | --- | --- | --- |
| JetBrains Mono | 2.304 | OFL-1.1 | Monospaced font for the editor and results, embedded in the application. Licence text in [licenses/JetBrainsMono-OFL.txt](../licenses/JetBrainsMono-OFL.txt) | https://github.com/JetBrains/JetBrainsMono |

### Build tooling

| Tool | Version | Licence (SPDX) | Purpose | Source |
| --- | --- | --- | --- | --- |
| .NET SDK | 11.0.100 | MIT | Compiler, runtime and build tooling, pinned in `global.json` | https://github.com/dotnet/sdk |
| vpk (Velopack CLI) | 1.2.161 | MIT | Release workflow only: builds the Windows Setup.exe and portable zip, the macOS .pkg and the Linux AppImage. Local tool in `.config/dotnet-tools.json` | https://github.com/velopack/velopack |
| CycloneDX (dotnet-CycloneDX) | 6.3.2 | Apache-2.0 | Release workflow only: CycloneDX SBOM of the application's packages. Local tool in `.config/dotnet-tools.json` | https://github.com/CycloneDX/cyclonedx-dotnet |
| cosign | from `sigstore/cosign-installer` | Apache-2.0 | Release workflow only: keyless signatures (Sigstore, GitHub OIDC) for every installer and the SBOM | https://github.com/sigstore/cosign |

## Considered and not added

Avalonia.Controls.DataGrid (12.1.2, MIT) was planned for the M4 results grid and not added: Stoat draws its own grid (`Controls/ResultsGrid`), which renders only the visible rows of a page, keeps the header and row numbers sticky, and styles each cell from its typed value with the theme's tokens.

AvaloniaEdit.TextMate and TextMateSharp were considered for M3 and not added: Stoat highlights with its own SQL tokenizer, so the colours come straight from the tokens and the same lexer drives completion and formatting.

## Approved exceptions

Approved by the owner on 2026-12-04:

- **Npgsql: PostgreSQL licence.** A permissive, BSD-style licence (OSI approved) that is not on the default list. Npgsql is the standard .NET PostgreSQL driver and DSQL speaks the PostgreSQL wire protocol.
- **JetBrains Mono: OFL-1.1.** The SIL Open Font Licence allows bundling and redistribution with software; the font may not be sold on its own and modified versions may not use the reserved name. The licence text ships in `licenses/`.

## Rejected

- **Avalonia.Controls.TreeDataGrid.** Now part of the commercial Avalonia Accelerate Pro offering; the MIT-licensed original repository is archived and no longer maintained. Replaced by Avalonia.Controls.DataGrid for results and a virtualised `TreeView` for the explorer (see [ADR 0001](adr/0001-ui-stack.md)).
- **FluentAssertions.** Commercial licence from version 8. Tests use xUnit's built-in assertions instead.
- **Microsoft.Testing.Extensions.CodeCoverage.** Proprietary Microsoft .NET Library licence (checked 2026-12-05 in the 18.12.0 package). Coverage uses coverlet.MTP (MIT) instead.
