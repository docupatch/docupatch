# Heavily formatted annual report

A three-page fictional annual operating review: portrait overview, landscape
performance schedule, and portrait governance page.

[Before](before.docx) · [After](after.docx) · [Exact edit request](edit.json)

## The request

> Correct North's Q4 completion rate from 94.0% to 100.0%. Update its annual rate
> from 94.6% to 96.1% in the regional table, opening summary, and headline metrics
> table. Give the revised annual-result cell pale green shading. Retain the rest
> of the content, formatting, and page setup. Validate first and save a separate copy.

The annual figure is the unweighted mean of the four displayed quarters:
`(94.0 + 95.0 + 95.4 + 100.0) / 4 = 96.1`.

## Formatting exercised

- Custom lead, caption, and large metric styles, with mixed bold and italic runs.
- Native multilevel numbering, including `1.1` and `1.2` labels.
- Three fixed-layout tables with shaded headers, alternating fills, cell padding,
  controlled borders, and repeating header rows.
- A seven-column landscape table with horizontal header spans and a vertical merge.
- Three sections with portrait/landscape/portrait geometry and distinct headers.
- Native page fields, a footnote, and a reporting-basis bookmark.

Four paragraph edits update the values; one cell-property edit changes the fill.
The batch does not use `preserveLayout`, because it intentionally changes cell
formatting. Regression checks allow only those changes: every other part of the
body structure and all non-body package parts must remain unchanged. The committed
source and result each rendered as three pages during the visual check in Word.

Run from the repository root:

```powershell
./examples/run-demo.ps1 -Example annual-report
```

See the [shared walkthrough](../README.md) for MCP use, individual requests,
regression checks, and fixture regeneration. All figures and organizational roles
are fictional.
