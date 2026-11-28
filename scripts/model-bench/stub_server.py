"""A stand-in MCP server for tool-choice tests (FEAT-297): it lists SkyLink's real tools (from a snapshot made by
`bench.py snapshot`) and answers every call without running it, logging the call. Any MCP client can be pointed at it with
the game closed: nothing reaches Skyrim.

    python3 stub_server.py <snapshot.json> <calls.jsonl>

Each call is one line in calls.jsonl: {"time", "tool", "arguments", "task"} (task from SKYLINK_BENCH_TASK, set by bench.py).
"""
import json
import os
import sys
import time

REPLY = ("Tool-choice test: SkyLink recorded this call but did not run it (the game isn't connected). Don't call more tools: "
         "answer in one sentence with what you would do next.")


def main(snapshot_path, log_path):
    with open(snapshot_path, encoding="utf-8") as f:
        snapshot = json.load(f)
    tools = snapshot["tools"]
    names = {t["name"] for t in tools}

    def send(message):
        sys.stdout.write(json.dumps(message, ensure_ascii=False) + "\n")
        sys.stdout.flush()

    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue
        try:
            msg = json.loads(line)
        except json.JSONDecodeError:
            continue
        method, mid = msg.get("method"), msg.get("id")
        if mid is None:
            continue  # notifications (initialized, cancelled): nothing to answer
        if method == "initialize":
            requested = (msg.get("params") or {}).get("protocolVersion") or "2025-06-18"
            result = {"protocolVersion": requested, "capabilities": {"tools": {"listChanged": False}},
                      "serverInfo": {"name": "SkyLink AI (tool-choice stub)", "version": snapshot.get("serverVersion", "?")}}
            if snapshot.get("instructions"):
                result["instructions"] = snapshot["instructions"]
            send({"jsonrpc": "2.0", "id": mid, "result": result})
        elif method == "tools/list":
            send({"jsonrpc": "2.0", "id": mid, "result": {"tools": tools}})
        elif method == "tools/call":
            params = msg.get("params") or {}
            name = params.get("name")
            with open(log_path, "a", encoding="utf-8") as log:
                log.write(json.dumps({"time": time.time(), "tool": name, "arguments": params.get("arguments") or {},
                                      "task": os.environ.get("SKYLINK_BENCH_TASK")}, ensure_ascii=False) + "\n")
            if name not in names:
                send({"jsonrpc": "2.0", "id": mid, "result": {"content": [{"type": "text", "text": f"Unknown tool: {name}"}], "isError": True}})
            else:
                send({"jsonrpc": "2.0", "id": mid, "result": {"content": [{"type": "text", "text": REPLY}]}})
        elif method == "ping":
            send({"jsonrpc": "2.0", "id": mid, "result": {}})
        elif method in ("resources/list", "prompts/list"):
            send({"jsonrpc": "2.0", "id": mid, "result": {method.split("/")[0]: []}})
        else:
            send({"jsonrpc": "2.0", "id": mid, "error": {"code": -32601, "message": f"Method not found: {method}"}})


if __name__ == "__main__":
    if len(sys.argv) != 3:
        print(__doc__)
        sys.exit(2)
    main(sys.argv[1], sys.argv[2])
