# Third-party notices

AgentMonitor's MITNC-1.0 license applies to its original work only. The components below retain their own licenses; the project license does not replace or add exclusions to those components. No third-party library source has been modified.

| Component | Version used | License | Upstream |
|---|---|---|---|
| .NET / Windows Desktop Runtime | 10.0.16 | MIT and bundled third-party notices | https://github.com/dotnet/dotnet |
| Microsoft.Data.Sqlite / Microsoft.Data.Sqlite.Core | 10.0.16 | MIT | https://github.com/dotnet/efcore |
| Microsoft.Diagnostics.Tracing.TraceEvent | 4.0.2 | MIT | https://github.com/microsoft/perfview |
| Microsoft.Diagnostics.NETCore.Client | 0.2.661903 | MIT | https://github.com/dotnet/diagnostics |
| Microsoft.Extensions.DependencyInjection.Abstractions | 8.0.2 | MIT | https://github.com/dotnet/runtime |
| Microsoft.Extensions.Logging.Abstractions | 8.0.3 | MIT | https://github.com/dotnet/runtime |
| System.Reflection.TypeExtensions | 4.7.0 | MIT | https://github.com/dotnet/runtime |
| WPF UI / WPF UI Abstractions | 4.3.0 | MIT, with upstream notices for incorporated resources | https://github.com/lepoco/wpfui |
| SQLitePCLRaw (bundle, core, provider and native package) | 2.1.14 | Apache-2.0 | https://github.com/ericsink/SQLitePCL.raw |
| SQLite native database engine | As bundled by SQLitePCLRaw.lib.e_sqlite3 2.1.14 | Public domain dedication, reproduced in the upstream NOTICE | https://sqlite.org/copyright.html |

Full license texts and notices are preserved in `third-party/`. During a self-contained build, `scripts/Build.ps1` copies these into the distribution's `licenses/` directory together with license/notice files from the resolved NuGet packages and .NET SDK. The root project LICENSE and this notice are included in the distribution and copied by the installer.

Sources of the preserved texts:

- `dotnet-LICENSE.txt`: dotnet/dotnet at commit `70751fcf866e05a69b085a8d9e233b5da81aef80` (the Microsoft.Data.Sqlite package's repository commit).
- `TraceEvent-LICENSE.txt`: microsoft/perfview tag `v4.0.2`.
- `DiagnosticsClient-LICENSE.txt`: dotnet/diagnostics at commit `d7b455b46332b31fd9ba3a3f3e020387984c511a` (the package's repository commit).
- `WPF-UI-LICENSE.md` and `WPF-UI-ThirdPartyNotices.txt`: unmodified files from the WPF-UI 4.3.0 NuGet package.
- `SQLitePCLRaw-LICENSE.TXT` and `SQLitePCLRaw-NOTICE.TXT`: unmodified upstream SQLitePCL.raw license and notice, declaring Apache 2.0 and the SQLite public domain dedication. The package declares Apache-2.0 in its NuGet metadata.

The marketing site's wordmark, diagram, interface illustration and copy are original AgentMonitor assets. GitHub's mark identifies the repository link. Product names mentioned on the site belong to their respective owners; no affiliation or endorsement is implied.
