"""Generate synthetic launch fixtures using DocuPatch, with Python's standard library only.

Run after `dotnet build DocuPatch/DocuPatch.csproj`. By default, writes to a fresh
test_output directory. Pass --output-root examples to replace fixtures intentionally
(the destination before.docx files must first be removed).
"""
import argparse
import copy
import json
from pathlib import Path
import subprocess
import uuid
import xml.etree.ElementTree as ET
import zipfile

ROOT = Path(__file__).resolve().parents[1]
DLL = ROOT / "DocuPatch/bin/Debug/net10.0/DocuPatch.dll"
W = "{http://schemas.openxmlformats.org/wordprocessingml/2006/main}"
W14 = "{http://schemas.microsoft.com/office/word/2010/wordml}"


def save(path, value):
    path.write_text(json.dumps(value, indent=2) + "\n", encoding="utf-8")


def call(request, log):
    result = subprocess.run(["dotnet", str(DLL), "--direct", "--json-output"],
                            input=json.dumps(request) + "\n", capture_output=True,
                            text=True, encoding="utf-8", cwd=ROOT)
    log.with_suffix(".log").write_text(result.stderr, encoding="utf-8")
    response = json.loads(result.stdout)
    save(log.with_suffix(".json"), response)
    if result.returncode or not response["ok"]:
        raise RuntimeError(json.dumps(response, indent=2))
    return response


def xml(path, part="word/document.xml"):
    with zipfile.ZipFile(path) as package:
        return ET.fromstring(package.read(part))


def text(element):
    return "".join(t.text or "" for t in element.iter(W + "t"))


def pid(path, content):
    matches = [p for p in xml(path).iter(W + "p") if text(p) == content]
    if len(matches) != 1:
        raise ValueError(f"Expected one paragraph: {content!r}, got {len(matches)}")
    return matches[0].get(W14 + "paraId")


def tables(path):
    return list(xml(path).iter(W + "tbl"))


def rowid(row):
    return row.get(W14 + "paraId")


def cellpid(row, column):
    return row.findall(W + "tc")[column].find(W + "p").get(W14 + "paraId")


def base(title, header, font="Calibri"):
    commands = [
        {"set_metadata": {"title": title, "author": "DocuPatch examples", "subject": "Fictional demonstration", "description": "Synthetic document created for a software demonstration."}},
        {"edit_section": "document", "width": "8.5in", "height": "11in", "margins": {"top": "0.8in", "bottom": "0.8in", "left": "0.8in", "right": "0.8in"}},
    ]
    for style, size in [("Normal", 11), ("Title", 26), ("Heading1", 15), ("Heading2", 12), ("ListParagraph", 11)]:
        commands += [{"edit_style": style, "clear": ["font", "color"]},
                     {"edit_style": style, "font": font, "font_size": size, "color": "#000000", "spacing": {"after": 8, "line": 1.1}}]
    commands += [
        {"edit_style": "Heading1", "bold": True, "spacing": {"before": 15, "after": 8}},
        {"edit_style": "Heading2", "bold": True, "spacing": {"before": 10, "after": 6}},
        {"create_style": "SmallPrint", "based_on": "Normal", "font_size": 9, "color": "#555555"},
        {"set_header": "default", "content": header, "font_size": 9},
        {"set_footer": "default", "content": "DOCUPATCH EXAMPLE[TAB:right]Page {PAGE} of {NUMPAGES}", "font_size": 9},
        {"p": title, "style": "Title"},
    ]
    return commands


def table_commands(path, palette="#1F4E5F"):
    commands = []
    for table in tables(path):
        rows = table.findall(W + "tr")
        commands += [{"edit_table": rowid(rows[0]), "layout": "fixed", "borders": "single"}]
        for index, row in enumerate(rows):
            commands.append({"edit_row": rowid(row), "cant_split": True})
            for column, cell in enumerate(row.findall(W + "tc")):
                commands.append({"edit_cell": f"{rowid(row)}[{column}]", "padding": "0.09in", "valign": "center", "shading": palette if index == 0 else ("#EDF3F5" if index % 2 == 0 else "#FFFFFF"), "borders": {"style": "single", "color": "#BCC9CE", "width": 0.5}})
                for p in cell.findall(W + "p"):
                    commands.append({"edit": p.get(W14 + "paraId"), "spacing": {"before": 0, "after": 0, "line": 1.05}, "bold": index == 0, "color": "#FFFFFF" if index == 0 else "#000000"})
    return commands


def generate(root, name, commands, finish, edits, expected):
    folder = root / name
    folder.mkdir(parents=True, exist_ok=True)
    before = folder / "before.docx"
    if before.exists():
        raise FileExistsError(f"Refusing to overwrite {before}")
    call({"tool": "edit", "params": {"source": str(before), "template": "blank", "commands": commands}}, folder / "create-result")
    polish = finish(before)
    call({"tool": "edit", "params": {"source": str(before), "commands": polish}}, folder / "format-result")
    edit_commands = edits(before)
    request = {"tool": "edit", "params": {"source": f"examples/{name}/before.docx", "output": f"test_output/{name}/after.docx", "commands": edit_commands}}
    if name == "contract-amendment":
        request["params"]["preserveLayout"] = True
    save(folder / "edit.json", request)
    actual = copy.deepcopy(request)
    actual["params"].update(source=str(before), output=str(folder / "after.docx"))
    call(actual, folder / "edit-result")
    save(folder / "expected.json", expected(before))
    print(folder)


def contract_commands():
    c = base("Service agreement amendment", "AMENDMENT 01 / DRAFT", "Cambria")
    c += [
        {"p": "Commercial terms and delivery obligations", "style": "Heading2"},
        {"p": "This amendment records the revised service terms between the **Client** and the **Provider**. Capitalized terms retain the meanings given in the Agreement."},
        {"p": "Agreement means the service agreement identified by the parties. Services means the monthly reporting and support work described in that Agreement.", "style": "SmallPrint"},
        {"h1": "Amended terms"},
        {"numbered": ["Payment. Invoices are payable within **30 calendar days** of receipt. The invoice must identify the applicable service period."], "level_formats": [{"level": 0, "text": "%1.", "indent": "0.3in", "hanging": "0.3in"}]},
        {"numbered": ["Delivery. The Provider must deliver the monthly report within **10 business days** after the end of each service period."], "continue_from": "PREV"},
        {"numbered": ["Acceptance. The Client will review each report against the agreed scope. A payment or delivery amendment does not change the acceptance criteria."], "continue_from": "PREV"},
        {"add_bookmark": "PREV", "bookmark_name": "AcceptanceClause"},
        {"h1": "Terms retained"},
        {"p": "All other provisions of the Agreement remain unchanged. In particular, the definitions, confidentiality obligations, liability provisions, and dispute process are not amended by this document."},
        {"p": "Acceptance reference: ", "style": "SmallPrint"},
        {"add_field": "PREV", "field_code": "REF AcceptanceClause"},
        {"p": "Prepared for review by the parties. Execution is recorded separately.", "style": "SmallPrint"},
        {"add_page_break": "PREV"},
        {"h1": "Schedule A Fees"},
        {"p": "The following monthly charges apply to the Services. The total is the sum of the reporting fee and support fee."},
        {"table": [["Service", "Basis", "Monthly fee"], ["Monthly reporting", "One reporting cycle", "$2,400"], ["Support", "Included service window", "$600"], ["Total", "Per month", "$3,000"]], "style": "Table Grid", "width": "6.9in"},
        {"p": "Fees are stated in USD. No other charge is introduced by this amendment.", "style": "SmallPrint"},
        {"h1": "Execution"},
        {"p": r"For the Client: \_\_\_\_\_\_\_\_\_\_\_\_\_\_\_\_    Date: \_\_\_\_\_\_\_\_\_\_\_\_"},
        {"p": r"For the Provider: \_\_\_\_\_\_\_\_\_\_\_\_\_\_    Date: \_\_\_\_\_\_\_\_\_\_\_\_"},
        {"p": "Fictional contract text for a document-editing demonstration.", "style": "SmallPrint"},
    ]
    return c


def contract_edits(path):
    rows = tables(path)[0].findall(W + "tr")
    return [
        {"edit": pid(path, "Payment. Invoices are payable within 30 calendar days of receipt. The invoice must identify the applicable service period."), "find": "30 calendar days", "replace_with": "45 calendar days"},
        {"edit": pid(path, "Delivery. The Provider must deliver the monthly report within 10 business days after the end of each service period."), "find": "10 business days", "replace_with": "7 business days"},
        {"edit": cellpid(rows[1], 2), "text": "$2,800"},
        {"edit": cellpid(rows[3], 2), "text": "$3,400"},
    ]


def report_commands():
    c = base("Annual operating review", "2026 ANNUAL REVIEW / DEMONSTRATION")
    c += [
        {"create_style": "ReportLead", "based_on": "Normal", "font_size": 13, "spacing": {"after": 12, "line": 1.15}},
        {"create_style": "ReportCaption", "based_on": "Normal", "font_size": 9, "italic": True, "color": "#555555", "spacing": {"before": 6, "after": 9}},
        {"create_style": "MetricValue", "based_on": "Normal", "font_size": 22, "bold": True, "color": "#1F4E5F"},
        {"p": "2026 / PERFORMANCE AND PRIORITIES", "style": "SmallPrint"},
        {"p": "The North region completed **94.6%** of scheduled work during the year. The review below connects that result with quarterly performance, operating priorities, and the next review cycle.", "style": "ReportLead"},
        {"h1": "Year at a glance"},
        {"table": [["North completion", "Service regions", "Review cadence"], ["94.6%", "3", "Quarterly"]], "style": "Table Grid", "width": "6.9in"},
        {"p": "Completion figures are illustrative. The annual rate is the mean of the four displayed quarterly rates.", "style": "ReportCaption"},
        {"h1": "Operating priorities"},
        {"numbered": ["Improve consistency across regions."], "level_formats": [{"level": 0, "text": "%1.", "indent": "0.3in", "hanging": "0.3in"}, {"level": 1, "text": "%1.%2.", "format": "decimal", "indent": "0.8in", "hanging": "0.5in"}]},
        {"numbered": ["Review the quarterly exceptions with each regional lead.", "Carry unresolved actions into the next review."], "continue_from": "PREV", "indent_level": 1},
        {"numbered": ["Maintain a clear evidence trail for reported results."], "continue_from": "PREV", "indent_level": 0},
        {"h1": "Management perspective"},
        {"p": "The operating model combines **regional accountability** with a shared review cycle. Teams retain their local action plans while reporting progress against the same definitions and dates."},
        {"p": "The next review will focus on *repeatable delivery* and clear ownership of outstanding actions. The detailed performance table follows on a landscape page."},
        {"add_section_break": "PREV", "type": "nextPage"},
        {"edit_section": "document", "orientation": "landscape", "width": "11in", "height": "8.5in"},
        {"set_header": "default", "section": 2, "content": "2026 ANNUAL REVIEW / REGIONAL PERFORMANCE", "font_size": 9},
        {"p": "Performance by region", "style": "Title"},
        {"p": "Quarterly completion rates and annual summary", "style": "ReportLead"},
        {"table": [["Region", "Completion by quarter", "", "", "", "Annual view", ""], ["", "Q1", "Q2", "Q3", "Q4", "Full year", "Owner"], ["North", "94.0%", "95.0%", "95.4%", "94.0%", "94.6%", "Operations"], ["Central", "95.0%", "96.0%", "96.0%", "97.0%", "96.0%", "Services"], ["South", "93.0%", "94.0%", "95.0%", "96.0%", "94.5%", "Delivery"]], "style": "Table Grid", "width": "9.4in"},
        {"p": "Table 1  Completion by region and quarter", "style": "ReportCaption"},
        {"add_footnote": "PREV", "text": "The figures are synthetic. Annual percentages use an unweighted mean of the four quarterly percentages."},
        {"h1": "Reading the results"},
        {"p": "Quarterly rates should be considered alongside the action register. A stronger final quarter does not remove the need to review the causes of earlier exceptions."},
        {"p": "Regional ownership and the reporting definitions remain unchanged throughout the review. Percentage updates do not amend the governance decisions on the following page."},
        {"add_section_break": "PREV", "type": "nextPage"},
        {"edit_section": "document", "orientation": "portrait", "width": "8.5in", "height": "11in"},
        {"set_header": "default", "section": 3, "content": "2026 ANNUAL REVIEW / GOVERNANCE", "font_size": 9},
        {"p": "Governance and next steps", "style": "Title"},
        {"p": "A consistent review record makes changes traceable across the annual report, regional tables, and subsequent action plans.", "style": "ReportLead"},
        {"h1": "Reporting principles"},
        {"p": "**Definitions remain stable.** Completion means scheduled work recorded as complete within the reporting quarter. The annual rate uses the same basis for each region."},
        {"add_bookmark": "PREV", "bookmark_name": "ReportingBasis"},
        {"p": "**Changes have owners.** Each regional lead confirms updates before publication. A corrected result does not by itself close an outstanding action."},
        {"h1": "Review calendar"},
        {"table": [["Milestone", "Owner", "Timing"], ["Confirm annual figures", "Regional leads", "January"], ["Review open actions", "Operations review", "February"], ["Publish next update", "Reporting team", "April"]], "style": "Table Grid", "width": "6.9in"},
        {"p": "Table 2  Review ownership and timing", "style": "ReportCaption"},
        {"h1": "Publication note"},
        {"p": "The next edition will summarize progress against the review calendar and record any changes to regional ownership. Interim updates will retain the same reporting basis so year-to-year results remain comparable."},
        {"p": "All figures and organizational roles in this document are fictional.", "style": "SmallPrint"},
    ]
    return c


def report_finish(path):
    commands = table_commands(path)
    all_tables = tables(path)
    metric_row = all_tables[0].findall(W + "tr")[1]
    for i in range(3):
        commands.append({"edit": cellpid(metric_row, i), "style": "MetricValue", "font_size": 22, "bold": True, "color": "#1F4E5F"})
    rows = all_tables[1].findall(W + "tr")
    for i in range(7):
        commands += [{"edit_cell": f"{rowid(rows[1])}[{i}]", "shading": "#DDE8ED"},
                     {"edit": cellpid(rows[1], i), "bold": True}]
    commands += [{"edit_row": rowid(rows[1]), "header": True},
                 {"merge_cells": rowid(rows[0]), "start": 5, "count": 2},
                 {"merge_cells": rowid(rows[0]), "start": 1, "count": 4},
                 {"merge_rows": rowid(rows[0]), "column": 0, "count": 2}]
    return commands


def report_edits(path):
    all_tables = tables(path)
    metric = all_tables[0].findall(W + "tr")[1]
    north = all_tables[1].findall(W + "tr")[2]
    summary = "The North region completed 94.6% of scheduled work during the year. The review below connects that result with quarterly performance, operating priorities, and the next review cycle."
    return [
        {"edit": pid(path, summary), "find": "94.6%", "replace_with": "96.1%"},
        {"edit": cellpid(metric, 0), "text": "96.1%"},
        {"edit": cellpid(north, 4), "text": "100.0%"},
        {"edit": cellpid(north, 5), "text": "96.1%"},
        {"edit_cell": f"{rowid(north)}[5]", "shading": "#DDEEDC"},
    ]


def expected_contract(path):
    commands = contract_edits(path)
    return {"changedParagraphs": [c["edit"] for c in commands], "changedCells": [], "replacements": [
        {"id": commands[0]["edit"], "contains": "45 calendar days", "bold": "45 calendar days"},
        {"id": commands[1]["edit"], "contains": "7 business days", "bold": "7 business days"},
        {"id": commands[2]["edit"], "contains": "$2,800"},
        {"id": commands[3]["edit"], "contains": "$3,400"}], "bookmark": "AcceptanceClause", "sections": 1, "tables": 1}


def expected_report(path):
    commands = report_edits(path)
    return {"changedParagraphs": [c["edit"] for c in commands if "edit" in c], "changedCells": [{"target": commands[-1]["edit_cell"], "shading": "DDEEDC"}], "replacements": [
        {"id": commands[0]["edit"], "contains": "96.1%", "bold": "96.1%"},
        {"id": commands[1]["edit"], "contains": "96.1%", "bold": "96.1%"},
        {"id": commands[2]["edit"], "contains": "100.0%"},
        {"id": commands[3]["edit"], "contains": "96.1%"}], "bookmark": "ReportingBasis", "sections": 3, "tables": 3}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output-root", type=Path, default=ROOT / "test_output" / ("launch-examples-" + uuid.uuid4().hex))
    args = parser.parse_args()
    target = args.output_root.resolve()
    generate(target, "contract-amendment", contract_commands(), table_commands, contract_edits, expected_contract)
    generate(target, "annual-report", report_commands(), report_finish, report_edits, expected_report)
