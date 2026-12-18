# Third-party notices

License texts kept in this folder for packages that ship in PlantSim's programs. The CLI
release package also copies each NuGet package's own license and notice files
(`scripts/package_release.py`, `notices/`).

| Package | Version | License | Used by | Notes |
| --- | --- | --- | --- | --- |
| SQLitePCLRaw (bundle_e_sqlite3, core, lib.e_sqlite3, provider.e_sqlite3) | 2.1.12 | Apache-2.0 ([Apache-2.0.txt](Apache-2.0.txt)) | Runtime (session store) | Through Microsoft.Data.Sqlite |
| ModelContextProtocol.AspNetCore | 2.4.0 | Apache-2.0 ([Apache-2.0.txt](Apache-2.0.txt)) | Web (the `/mcp` endpoint, `PlantSimMcp.cs`) | The official MCP C# SDK, © Model Context Protocol a Series of LF Projects, LLC; <https://csharp.sdk.modelcontextprotocol.io/>. Stable release of 2026-11-07, adopted 2026-12-17 |
| ModelContextProtocol, ModelContextProtocol.Core | 2.4.0 | Apache-2.0 ([Apache-2.0.txt](Apache-2.0.txt)) | Web (with the above); tests use its client | Dependencies of ModelContextProtocol.AspNetCore |
| Microsoft.Extensions.AI.Abstractions | 10.11.0 | MIT ([MIT.txt](MIT.txt)) | Web (with the above) | © Microsoft Corporation; a dependency of ModelContextProtocol.Core |

The .NET runtime and ASP.NET Core shared framework carry their own notices
(`THIRD-PARTY-NOTICES.TXT` in the runtime); other NuGet packages (Npgsql, Anthropic,
Microsoft.Data.Sqlite) carry theirs in their packages.
