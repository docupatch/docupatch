---
name: Bug Report
about: Report a reproducible DocuPatch defect
title: '[Bug] '
labels: bug
assignees: ''
---

<!-- For security findings, email security@docupatch.com instead of filing a public issue.
Use synthetic documents only. Inspect DOCX metadata, comments, revisions, hidden
content, links, and embedded objects; redact private paths and URLs in logs. -->

## Description

Describe the problem and which document content or structure it affects.

## Environment

- DocuPatch release version or source commit:
- OS and architecture (for example, Windows x64 or macOS ARM64):
- Installation method (release archive, NuGet tool, or source build):
- MCP client and version, or direct mode:
- .NET SDK/runtime version, if using a source build or NuGet tool:
- Document authoring/viewing software and version, if relevant:

## Steps to reproduce

1. Describe or attach a minimal synthetic input document.
2. Provide the exploration and edit requests, including relevant options.
3. Explain how to observe the failure, including whether reopening changes it.

### Exact JSON request

```json
```

State whether this is an MCP argument object or a direct-mode tool/params request.
Keep IDs consistent with the supplied synthetic document.

## Expected behavior

Describe the intended result and what should remain unchanged.

## Actual behavior

Include the error code or relevant response, and any unexpected changes to text,
formatting, document structure, or source/output files. Note the dry-run result if tested.

## Reproduction material

- [ ] Attachments are synthetic and checked for hidden content and identifying metadata.
- [ ] Logs and screenshots contain no credentials, private URLs, or identifying paths.

If no attachment is needed, explain how to reproduce using the bundled blank
template or one of the repository examples. For layout differences, include the
renderer, fonts, and before/after screenshots when possible.
