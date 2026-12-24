# Contract amendment

A two-page fictional service agreement amendment with numbered obligations,
emphasized deadlines, a fee schedule, retained definitions, an acceptance bookmark,
and a native Word REF cross-reference.

[Before](before.docx) · [After](after.docx) · [Exact edit request](edit.json)

## The request

> Change the payment deadline from 30 to 45 calendar days. Change the monthly-report
> delivery deadline from 10 to 7 business days. Increase the monthly reporting fee
> from $2,400 to $2,800 and update the monthly total from $3,000 to $3,400. Keep the
> support fee, all other terms, clause numbering, cross-reference, and formatting.
> Validate first, then save a separate copy.

The batch makes four targeted edits with `preserveLayout: true`. The deadline
replacements retain their bold formatting; the pricing edits target the paragraphs
inside the appropriate cells. No table or numbering definition is recreated.

The tests verify that the acceptance clause and its REF field, definitions,
unamended terms, signature lines, styles, table properties, headers, and footer
survive unchanged. The $600 support fee stays intact, and the revised line items
sum to the $3,400 total.

Run from the repository root:

```powershell
./examples/run-demo.ps1 -Example contract-amendment
```

See the [shared walkthrough](../README.md) for MCP use, individual requests,
regression checks, and fixture regeneration. The text is a software demonstration,
not a contract template for execution.
