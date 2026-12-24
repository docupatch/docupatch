"""Exercise an extracted release executable over direct mode and real MCP stdio.

Uses only Python's standard library; Python is a release-validation dependency,
not a DocuPatch runtime dependency. Also accepts a DLL for development testing.
"""
import collections
import json
import os
from pathlib import Path
import queue
import subprocess
import sys
import tempfile
import threading


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def tool_text(result):
    return "".join(part.get("text", "") for part in result.get("content", []))


class McpSession:
    def __init__(self, command, cwd, environment, read_only=False):
        self.process = subprocess.Popen(command + (["--read-only"] if read_only else []),
                                        stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                        stderr=subprocess.PIPE, text=True, encoding="utf-8",
                                        cwd=cwd, env=environment)
        self.messages = queue.Queue()
        self.errors = collections.deque(maxlen=100)
        self.next_id = 0
        threading.Thread(target=self._read, daemon=True).start()
        threading.Thread(target=lambda: self.errors.extend(self.process.stderr), daemon=True).start()

    def _read(self):
        try:
            for line in self.process.stdout:
                self.messages.put(json.loads(line))
        except Exception as error:
            self.messages.put(error)
        finally:
            self.messages.put(EOFError("MCP stdout closed"))

    def send(self, message):
        self.process.stdin.write(json.dumps({"jsonrpc": "2.0", **message}) + "\n")
        self.process.stdin.flush()

    def request(self, method, params):
        self.next_id += 1
        self.send({"id": self.next_id, "method": method, "params": params})
        while True:
            try:
                reply = self.messages.get(timeout=30)
            except queue.Empty as error:
                raise TimeoutError("MCP response timed out: " + "".join(self.errors)) from error
            if isinstance(reply, Exception):
                raise RuntimeError("Invalid MCP transport: " + "".join(self.errors)) from reply
            if reply.get("id") == self.next_id:
                require("error" not in reply, f"Unexpected protocol error: {reply}")
                return reply["result"]

    def initialize(self):
        reply = self.request("initialize", {"protocolVersion": "2025-11-25", "capabilities": {},
                                            "clientInfo": {"name": "docupatch-release-check", "version": "1.0"}})
        require("tools" in reply["capabilities"], "Server did not advertise tools")
        self.send({"method": "notifications/initialized"})

    def tool(self, name, arguments):
        return self.request("tools/call", {"name": name, "arguments": arguments})

    def close(self):
        try:
            self.process.stdin.close()
            self.process.wait(timeout=10)
        except (BrokenPipeError, subprocess.TimeoutExpired):
            self.process.kill()
            self.process.wait(timeout=5)


def run(executable):
    executable = executable.resolve(strict=True)
    command = ["dotnet", str(executable)] if executable.suffix == ".dll" else [str(executable)]
    with tempfile.TemporaryDirectory(prefix="docupatch-smoke-") as directory:
        root = Path(directory)
        environment = os.environ.copy()
        if executable.suffix != ".dll":
            # A self-contained runtime must be in the archive, not found via this machine's SDK.
            runtime = json.loads((executable.parent / "DocuPatch.runtimeconfig.json").read_text())["runtimeOptions"]
            require("framework" not in runtime and "frameworks" not in runtime and runtime.get("includedFrameworks"),
                    "Release is not self-contained")
            for key in list(environment):
                if key.startswith("DOTNET_ROOT"):
                    environment.pop(key)
            environment.update(DOTNET_ROOT=str(root), DOTNET_ROOT_X64=str(root),
                               DOTNET_ROOT_ARM64=str(root), DOTNET_MULTILEVEL_LOOKUP="0")

        # Run from outside the checkout: the bundled blank template must resolve by executable location.
        direct_path = root / "direct.docx"
        direct = {"tool": "edit", "params": {"source": str(direct_path), "template": "blank",
                  "commands": [{"p": "Direct-mode release check"}]}}
        result = subprocess.run(command + ["--direct", "--json-output"], input=json.dumps(direct) + "\n",
                                capture_output=True, text=True, encoding="utf-8", cwd=root, env=environment, timeout=30)
        require(result.returncode == 0, result.stderr)
        response = json.loads(result.stdout)
        require(response["ok"] and response["result"]["saved"] and direct_path.is_file(), "Direct creation failed")

        session = McpSession(command, root, environment)
        path = root / "mcp.docx"
        arguments = {"source": str(path), "template": "blank", "commands": [{"p": "MCP release check"}]}
        try:
            session.initialize()
            tools = session.request("tools/list", {})["tools"]
            require(sorted(t["name"] for t in tools) == ["edit", "explore", "help", "template"],
                    "Unexpected tool list (expected exactly edit, explore, help, template): "
                    + ", ".join(sorted(t["name"] for t in tools)))
            edit = next(t for t in tools if t["name"] == "edit")
            require(edit["inputSchema"]["properties"]["commands"]["type"] == "array", "Commands schema is not an array")
            require(not session.tool("help", {"command": "edit"}).get("isError"), "Help failed")
            dry = session.tool("edit", {**arguments, "dry_run": True})
            require(not dry.get("isError") and not path.exists(), "Snake-case dry run wrote a document or failed")
            unknown = session.tool("edit", {**arguments, "dry_rnu": True})
            require(unknown.get("isError") and not path.exists(), "Unknown argument was not rejected safely")
            duplicate = session.tool("edit", {**arguments, "dryRun": True, "dry_run": True})
            require(duplicate.get("isError") and not path.exists(), "Duplicate aliases were accepted")
            applied = session.tool("edit", arguments)
            require(not applied.get("isError") and path.is_file(), "MCP creation failed")
            original = path.read_bytes()
            explored = session.tool("explore", {"source": str(path), "view": "full"})
            require(not explored.get("isError") and "MCP release check" in json.dumps(explored), "MCP exploration failed")

            # Template tool over MCP, on a new synthetic template (invented names, no real data).
            template_path = root / "synthetic-template.docx"
            made = session.tool("edit", {"source": str(template_path), "template": "blank",
                                         "commands": [{"p": "Dear {{customer_name}},"},
                                                      {"p": "Your synthetic order total is {{order_total}}."}]})
            require(not made.get("isError") and template_path.is_file(), "Synthetic template creation failed")
            template_bytes = template_path.read_bytes()
            inspected = session.tool("template", {"action": "inspect", "source": str(template_path)})
            inspected_text = tool_text(inspected)
            require(not inspected.get("isError") and "customer_name" in inspected_text and "order_total" in inspected_text,
                    "Template inspect did not report both placeholders: " + inspected_text[:500])
            validated = session.tool("template", {"action": "validate", "source": str(template_path),
                                                  "data": {"customer_name": "Example Customer", "order_total": "42.00"}})
            require(not validated.get("isError"), "Template validate failed: " + tool_text(validated)[:500])
            report = json.loads(tool_text(validated))
            require(report.get("dry_run") is True and not report.get("saved") and report.get("placeholders_filled") == 2,
                    "Template validate report is not a two-placeholder dry run: " + json.dumps(report)[:500])
            require(template_path.read_bytes() == template_bytes, "Template validate changed the template")
            require(sorted(p.name for p in root.glob("*.docx")) == ["direct.docx", "mcp.docx", "synthetic-template.docx"],
                    "Template validate wrote a document")

            failure = session.tool("edit", {"source": str(path), "commands": [{"edit": "DEADBEEF", "text": "Never saved"}]})
            require(failure.get("isError") and path.read_bytes() == original, "Edit failure did not set isError or changed source")
        finally:
            session.close()

        read_only = McpSession(command, root, environment, read_only=True)
        try:
            read_only.initialize()
            rejected = read_only.tool("edit", {"source": str(path), "commands": [{"p": "Forbidden"}]})
            require(rejected.get("isError") and path.read_bytes() == original, "Read-only mode permitted an edit")
        finally:
            read_only.close()
    print("PASS: direct mode, bundled template, MCP handshake/four tools, template inspect/validate, dry run, strict arguments, error flags, read-only mode")


if __name__ == "__main__":
    if len(sys.argv) != 2:
        raise SystemExit("Usage: python scripts/smoke-test.py /path/to/DocuPatch[.exe|.dll]")
    run(Path(sys.argv[1]))
