# Third-party components

DocuPatch is licensed under the MIT License in `LICENSE`. Distributed applications
also include the following upstream components under their respective licenses.

| Components | Copyright / license | Source |
| --- | --- | --- |
| ModelContextProtocol and ModelContextProtocol.Core | Model Context Protocol a Series of LF Projects, LLC; Apache-2.0 | https://github.com/modelcontextprotocol/csharp-sdk |
| .NET runtime and Microsoft.Extensions / System libraries | .NET Foundation and Contributors; Microsoft Corporation; MIT, with additional third-party notices | https://github.com/dotnet/runtime |
| Microsoft.Extensions.AI.Abstractions | .NET Foundation and Contributors; Microsoft Corporation; MIT | https://github.com/dotnet/extensions |

The license texts and .NET runtime third-party notices are included in `licenses/`.
The MCP license was obtained from the source commit identified by NuGet package
2.3.1 (`61420937cbef3eab895cafc8a89418811fb71f54`); the runtime license and notices
were obtained from the .NET runtime `v10.0.14` source tag. Preserve these notices
when redistributing a release, and review them when updating bundled components.

The exact managed package versions are recorded in `DocuPatch/packages.lock.json`
in the source repository and in `DocuPatch.deps.json` in a release archive. The
bundled runtime version appears in `DocuPatch.runtimeconfig.json`.
