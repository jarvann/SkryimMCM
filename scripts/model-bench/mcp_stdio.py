"""A small MCP client over stdio (FEAT-297): starts a server command, does the initialize handshake, lists tools and calls them.

Used by bench.py (the Ollama driver and tool-choice mode) and usable on its own:

    python3 mcp_stdio.py --list  dotnet <path>/SkyrimMCP.dll
    python3 mcp_stdio.py --call get_token_use '{}'  dotnet <path>/SkyrimMCP.dll

Server-to-client requests (elicitation/create, roots/list, ping) are answered: elicitation with "cancel" unless an
elicit_handler is given, so a server that asks the player falls back to asking in text.
"""
import json
import os
import queue
import subprocess
import sys
import threading
import time


class McpError(Exception):
    pass


class McpStdioClient:
    def __init__(self, command, env=None, capabilities=None, client_name="skylink-model-bench", elicit_handler=None, log=None):
        self.command = command
        self.capabilities = capabilities or {}
        self.client_name = client_name
        self.elicit_handler = elicit_handler
        self.log = log
        full_env = dict(os.environ)
        if env:
            full_env.update(env)
        self.proc = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                     env=full_env, bufsize=0)
        self._next_id = 0
        self._responses = {}
        self._cond = threading.Condition()
        self.stderr_lines = []
        self.server_info = None
        self.server_capabilities = None
        self.instructions = None
        threading.Thread(target=self._read_stdout, daemon=True).start()
        threading.Thread(target=self._read_stderr, daemon=True).start()

    # ------------------------------------------------------------ plumbing

    def _send(self, message):
        line = json.dumps(message, ensure_ascii=False) + "\n"
        if self.log:
            self.log("> " + line.strip()[:500])
        self.proc.stdin.write(line.encode("utf-8"))
        self.proc.stdin.flush()

    def _read_stderr(self):
        for raw in self.proc.stderr:
            self.stderr_lines.append(raw.decode("utf-8", "replace").rstrip())

    def _read_stdout(self):
        for raw in self.proc.stdout:
            line = raw.decode("utf-8", "replace").strip()
            if not line:
                continue
            if self.log:
                self.log("< " + line[:500])
            try:
                msg = json.loads(line)
            except json.JSONDecodeError:
                continue
            if "method" in msg and "id" in msg:
                self._answer_server_request(msg)
            elif "id" in msg:
                with self._cond:
                    self._responses[msg["id"]] = msg
                    self._cond.notify_all()
        with self._cond:
            self._cond.notify_all()

    def _answer_server_request(self, msg):
        method = msg.get("method")
        if method == "elicitation/create":
            result = {"action": "cancel"}
            if self.elicit_handler:
                try:
                    result = self.elicit_handler(msg.get("params") or {})
                except Exception as ex:  # a broken handler must not hang the server
                    print(f"elicit handler failed: {ex}", file=sys.stderr)
            self._send({"jsonrpc": "2.0", "id": msg["id"], "result": result})
        elif method == "ping":
            self._send({"jsonrpc": "2.0", "id": msg["id"], "result": {}})
        elif method == "roots/list":
            self._send({"jsonrpc": "2.0", "id": msg["id"], "result": {"roots": []}})
        else:
            self._send({"jsonrpc": "2.0", "id": msg["id"], "error": {"code": -32601, "message": f"not supported: {method}"}})

    def request(self, method, params=None, timeout=60):
        self._next_id += 1
        rid = self._next_id
        message = {"jsonrpc": "2.0", "id": rid, "method": method}
        if params is not None:
            message["params"] = params
        self._send(message)
        deadline = time.time() + timeout
        with self._cond:
            while rid not in self._responses:
                left = deadline - time.time()
                if left <= 0:
                    raise McpError(f"{method}: no answer within {timeout} s")
                if self.proc.poll() is not None:
                    raise McpError(f"{method}: the server exited (code {self.proc.returncode}). stderr: " + " | ".join(self.stderr_lines[-5:]))
                self._cond.wait(min(left, 0.5))
            reply = self._responses.pop(rid)
        if "error" in reply:
            raise McpError(f"{method}: {reply['error'].get('message')}")
        return reply.get("result")

    def notify(self, method, params=None):
        message = {"jsonrpc": "2.0", "method": method}
        if params is not None:
            message["params"] = params
        self._send(message)

    # ------------------------------------------------------------ MCP

    def initialize(self, protocol_version="2025-06-18"):
        result = self.request("initialize", {
            "protocolVersion": protocol_version,
            "capabilities": self.capabilities,
            "clientInfo": {"name": self.client_name, "version": "1.0"},
        }, timeout=60)
        self.server_info = result.get("serverInfo")
        self.server_capabilities = result.get("capabilities")
        self.instructions = result.get("instructions")
        self.notify("notifications/initialized")
        return result

    def list_tools(self):
        tools, cursor = [], None
        while True:
            result = self.request("tools/list", {"cursor": cursor} if cursor else {})
            tools.extend(result.get("tools", []))
            cursor = result.get("nextCursor")
            if not cursor:
                return tools

    def call_tool(self, name, arguments=None, timeout=120):
        return self.request("tools/call", {"name": name, "arguments": arguments or {}}, timeout=timeout)

    def close(self):
        try:
            self.proc.stdin.close()
        except OSError:
            pass
        try:
            self.proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            self.proc.kill()


def result_text(result):
    """The text of a tools/call result (text blocks joined; pictures as a placeholder)."""
    parts = []
    for block in (result or {}).get("content", []):
        if block.get("type") == "text":
            parts.append(block.get("text", ""))
        elif block.get("type") == "image":
            parts.append(f"[picture, {len(block.get('data', ''))} base64 characters]")
    return "\n".join(parts)


def main(argv):
    if len(argv) < 2:
        print(__doc__)
        return 2
    if argv[0] == "--list":
        client = McpStdioClient(argv[1:])
        try:
            client.initialize()
            tools = client.list_tools()
            print(f"{len(tools)} tools, {len(json.dumps(tools))} characters of schema")
            for t in tools:
                print(t["name"])
        finally:
            client.close()
        return 0
    if argv[0] == "--call" and len(argv) >= 4:
        client = McpStdioClient(argv[3:])
        try:
            client.initialize()
            print(result_text(client.call_tool(argv[1], json.loads(argv[2]))))
        finally:
            client.close()
        return 0
    print(__doc__)
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
