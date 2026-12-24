# Security policy

## Supported versions

Security fixes target the latest published release and the default branch. Older releases do not have a separate backport
commitment. Include the version or commit you tested in your report.

Self-contained releases bundle a specific .NET runtime. Update the DocuPatch
release to receive a newer bundled runtime; updating system .NET alone does not
update that bundle. See [distribution instructions](docs/DISTRIBUTION.md).

## Reporting a vulnerability

Email **security@docupatch.com**. Do not open a public issue or pull request containing an unaddressed vulnerability or exploit.

Include:

- The affected DocuPatch version or commit, OS, and architecture.
- Installation method and whether the problem occurs over MCP or direct mode.
- Reproduction steps, the relevant JSON request, and expected versus actual behavior.
- The potential impact and a minimal synthetic reproduction, where possible.

Do not send customer documents, personal data, credentials, or private URLs. If
sensitive material is essential to explaining the issue, describe what is needed
first so an appropriate sharing method can be agreed. Document metadata, comments,
revisions, embedded objects, screenshots, and logs can reveal private information.

We aim to acknowledge reports within 48 hours and provide a status update within
7 days. Resolution timing depends on severity and the work required. Please allow
time to investigate and coordinate public disclosure with the maintainers.

## Scope

Examples of relevant reports include:

- Malicious DOCX packages causing unexpected file access, code execution, or
  uncontrolled resource consumption.
- Package-path or relationship handling that accesses unintended files.
- Remote image fetching that bypasses network restrictions or exposes private data.
- Bypasses of enforced read-only mode or document validation boundaries.
- Dependency vulnerabilities that affect DocuPatch's actual execution paths.

The MCP server runs with the filesystem and network permissions of its process.
It is not a sandbox or a separate user-authorization boundary. MCP clients control
which tool calls they permit and how tool results are handled. Investigate suspected
boundary violations privately; ordinary formatting or command-behavior bugs can
use the public bug report template with synthetic data.
