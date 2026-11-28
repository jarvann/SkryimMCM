"""Self-test of the model bench (FEAT-297), with no AI and no game:

    python3 selftest.py <path to SkyrimMCP.dll or SkyLinkLauncher.dll>

1. snapshot: lists the real server's tools (the game isn't needed).
2. stub_server.py: answers an MCP client from the snapshot and logs the call.
3. run --client ollama --mode choice against a fake Ollama (a local HTTP server that answers with a tool call picked by
   keywords), so the driver, scoring and result file are exercised end to end.
4. report: the markdown has the summary, a per-task table and the "what to change" list.
"""
import http.server
import json
import os
import subprocess
import sys
import tempfile
import threading

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
from mcp_stdio import McpStdioClient, result_text  # noqa: E402

failures = []


def check(what, ok, detail=""):
    print(("PASS " if ok else "FAIL ") + what + ("" if ok else f"  [{detail}]"))
    if not ok:
        failures.append(what)


# Keyword -> (tool, arguments): a "model" that is right on some tasks and wrong on others.
PICKS = [("gold", ("get_gold_count", {})), ("wearing", ("get_inventory", {"page": 1})), ("whiterun", ("teleport", {"location": "Whiterun"})),
         ("heavy", ("get_inventory", {"page": 1})), ("call it beforedragon", ("save_game", {"saveName": "BeforeDragon"}))]


class FakeOllama(http.server.BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        prompt = body["messages"][-1]["content"].lower()
        assert body.get("tools"), "no tools sent"
        msg = {"role": "assistant", "content": ""}
        for word, (tool, args) in PICKS:
            if word in prompt:
                msg["tool_calls"] = [{"function": {"name": tool, "arguments": args}}]
                break
        else:
            msg["content"] = "I can't tell."
        data = json.dumps({"message": msg, "prompt_eval_count": 1234, "eval_count": 56}).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)


def main(dll):
    work = tempfile.mkdtemp(prefix="skylink-bench-selftest-")
    snap = os.path.join(work, "core.json")
    bench = [sys.executable, os.path.join(HERE, "bench.py")]

    p = subprocess.run(bench + ["snapshot", "--server", dll, "--tools", "core", "-o", snap], capture_output=True, text=True, timeout=120)
    check("snapshot of the core set", p.returncode == 0 and os.path.exists(snap), p.stdout + p.stderr)
    snapshot = json.load(open(snap, encoding="utf-8"))
    check("snapshot has tools and instructions", 30 <= len(snapshot["tools"]) <= 70 and snapshot.get("instructions"), len(snapshot["tools"]))

    log = os.path.join(work, "calls.jsonl")
    stub = McpStdioClient([sys.executable, os.path.join(HERE, "stub_server.py"), snap, log], env={"SKYLINK_BENCH_TASK": "t1"})
    stub.initialize()
    listed = stub.list_tools()
    reply = stub.call_tool("get_gold_count", {"x": 1})
    stub.close()
    check("stub lists the snapshot's tools", len(listed) == len(snapshot["tools"]))
    entry = json.loads(open(log, encoding="utf-8").readline())
    check("stub logs the call with its task, runs nothing", entry["tool"] == "get_gold_count" and entry["task"] == "t1"
          and "did not run" in result_text(reply), entry)

    server = http.server.HTTPServer(("127.0.0.1", 0), FakeOllama)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    out = os.path.join(work, "results")
    p = subprocess.run(bench + ["run", "--client", "ollama", "--model", "fake", "--snapshot", snap, "--out", out,
                                "--ollama-url", f"http://127.0.0.1:{server.server_port}"], capture_output=True, text=True, timeout=300)
    server.shutdown()
    print(p.stdout[-1500:])
    results = [f for f in os.listdir(out) if f.endswith(".jsonl") and not f.endswith("-calls.jsonl")] if os.path.isdir(out) else []
    check("run wrote a result file", p.returncode == 0 and len(results) == 1, p.stderr[-800:])
    if results:
        rows = {r["task"]: r for r in (json.loads(l) for l in open(os.path.join(out, results[0]), encoding="utf-8"))}
        check("right first pick scored", rows["gold"]["firstOk"] is True and rows["gold"]["tokens"]["input"] == 1234)
        check("wrong first pick scored", rows["wearing"]["firstOk"] is False and rows["wearing"]["firstTool"] == "get_inventory")
        check("argument check passes", rows["whiterun"]["argsOk"] is True and rows["save"]["argsOk"] is True)
        check("argument check fails (page=1 for totals)", rows["inventory-totals"]["argsOk"] is False and rows["inventory-totals"]["argProblems"])
        check("no tool is scored as a miss", rows["quests"]["firstTool"] is None and rows["quests"]["firstOk"] is False)
        check("tasks needing tools outside the set are skipped", "skipped" in rows["new-follower"])
        report = os.path.join(work, "report.md")
        p = subprocess.run(bench + ["report", os.path.join(out, results[0]), "-o", report], capture_output=True, text=True, timeout=60)
        text = open(report, encoding="utf-8").read() if os.path.exists(report) else ""
        check("report has summary, task table and suggestions", "| ollama | fake | core | choice |" in text and "| gold |" in text
              and "What to change" in text and "Picked get_inventory" in text and "Right tool, wrong arguments" in text, text[:1500])
        print("\n" + text[:2500])

    print(f"\n{len(failures)} failed" if failures else "\nall passed")
    return 1 if failures else 0


if __name__ == "__main__":
    if len(sys.argv) != 2:
        print(__doc__)
        sys.exit(2)
    sys.exit(main(sys.argv[1]))
