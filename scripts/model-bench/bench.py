"""SkyLink model bench (FEAT-297): run a fixed task set through AI clients and models, record which tools they pick, how many
calls, errors and tokens, and write a markdown report with what to change in tool names and descriptions.

Modes
  choice  (default) Tool-choice only. The client sees SkyLink's real tool list but talks to stub_server.py, which records each
          call and runs none: works with the game closed, nothing reaches Skyrim. The first tool and its arguments are scored.
  live    The client talks to the real SkyLink server (the game must be running). Needs --live-ok. Scores whether the
          expected tools were called and counts calls, errors and tokens over the whole task.

Clients
  ollama       Ollama's chat API with tool calling (local models). No MCP client needed: the tool list comes from the snapshot,
               and in live mode the bench itself calls the server's tools (mcp_stdio.py).
  claude       Claude Code headless (claude -p, stream-json): tokens and cost from its result.
  gemini       Gemini CLI headless (gemini -p --output-format json): tokens and tool stats from its JSON.
  antigravity  Antigravity CLI headless (agy -p --output-format json). Tool choices come from the stub's log either way.
  manual       Any other client: point it at the stub (the config is printed), type each prompt yourself; calls are taken from
               the stub's log between your key presses.

Commands
  python3 bench.py snapshot --server <SkyLinkLauncher.dll|SkyrimMCP.dll> [--tools core] [-o snapshots/full.json]
  python3 bench.py run --client ollama --model qwen3:8b [--snapshot snapshots/core.json] [--only gold,save] [--mode choice]
  python3 bench.py report results/*.jsonl [-o results/report.md]

See README.md.
"""
import argparse
import datetime
import glob
import json
import os
import re
import shutil
import subprocess
import sys
import time
import urllib.error
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
from mcp_stdio import McpError, McpStdioClient, result_text  # noqa: E402

SYSTEM = ("You are an assistant connected to the player's running Skyrim through SkyLink's tools. Use a tool when the request "
          "needs game data or a change in the game; pick the tool that fits best.")


# ---------------------------------------------------------------------------------------------------------------- helpers

def now_stamp():
    return datetime.datetime.now().strftime("%Y%m%d-%H%M%S")


def load_json(path):
    with open(path, encoding="utf-8") as f:
        return json.load(f)


def server_command(path):
    """The command that starts SkyLink: dotnet <dll>."""
    return ["dotnet", os.path.abspath(path)]


def skyrim_running():
    """True when SkyrimSE.exe runs (Windows, or WSL through tasklist.exe). None when it can't be told."""
    for tasklist in ("tasklist", "tasklist.exe", "/mnt/c/Windows/System32/tasklist.exe"):
        exe = shutil.which(tasklist) or (tasklist if os.path.exists(tasklist) else None)
        if not exe:
            continue
        try:
            out = subprocess.run([exe, "/FI", "IMAGENAME eq SkyrimSE.exe", "/NH"], capture_output=True, text=True, timeout=15).stdout
            return "SkyrimSE.exe" in out
        except (OSError, subprocess.SubprocessError):
            continue
    return None


def value_text(v):
    """An argument as text for the regex checks: true/false, integers without .0, strings as they are."""
    if isinstance(v, bool):
        return "true" if v else "false"
    if isinstance(v, float) and v.is_integer():
        return str(int(v))
    if isinstance(v, (dict, list)):
        return json.dumps(v)
    return str(v)


def score(task, calls):
    """First-pick and argument checks for a task, from the calls in order."""
    expect = task.get("expect", {})
    first = calls[0] if calls else None
    first_ok = bool(first) and first["tool"] in expect.get("first", [])
    args_ok, problems = None, []
    if first_ok and expect.get("args"):
        args = first.get("arguments") or {}
        for param, pattern in expect["args"].items():
            if param not in args:
                problems.append(f"{param} missing")
            elif not re.search(pattern, value_text(args[param])):
                problems.append(f"{param}={value_text(args[param])!r} (wanted /{pattern}/)")
        args_ok = not problems
    live = task.get("live", {})
    wanted = live.get("anyCalled") or expect.get("first", [])
    called = [c["tool"] for c in calls]
    return {
        "firstTool": first["tool"] if first else None,
        "firstArgs": first.get("arguments") if first else None,
        "firstOk": first_ok,
        "argsOk": args_ok,
        "argProblems": problems,
        "expectedCalled": any(t in called for t in wanted),
    }


# ---------------------------------------------------------------------------------------------------------------- snapshot

def cmd_snapshot(a):
    env = {"SKYLINK_TOOLS": a.tools} if a.tools else None
    client = McpStdioClient(server_command(a.server), env=env)
    try:
        init = client.initialize()
        tools = client.list_tools()
    finally:
        client.close()
    out = a.output or os.path.join(HERE, "snapshots", f"{a.tools or 'full'}.json".replace(",", "+"))
    os.makedirs(os.path.dirname(out), exist_ok=True)
    snapshot = {"made": now_stamp(), "toolSet": a.tools or "full", "serverVersion": (init.get("serverInfo") or {}).get("version"),
                "instructions": init.get("instructions"), "tools": tools}
    with open(out, "w", encoding="utf-8") as f:
        json.dump(snapshot, f, indent=1, ensure_ascii=False)
    chars = len(json.dumps(tools, ensure_ascii=False))
    print(f"{len(tools)} tools ({chars:,} characters of schema, about {chars // 3.5:,.0f} tokens) -> {out}")


# ---------------------------------------------------------------------------------------------------------------- ollama

def ollama_chat(url, model, messages, tools, num_ctx, timeout, cpu=False):
    options = {"num_ctx": num_ctx}
    if cpu:
        options["num_gpu"] = 0   # keep the model off the GPU (the game needs it)
    body = {"model": model, "messages": messages, "stream": False, "options": options}
    if tools:
        body["tools"] = tools
    req = urllib.request.Request(url.rstrip("/") + "/api/chat", data=json.dumps(body).encode("utf-8"),
                                 headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=timeout) as r:
        return json.loads(r.read().decode("utf-8"))


def ollama_tools(snapshot):
    return [{"type": "function", "function": {"name": t["name"], "description": t.get("description", ""),
                                              "parameters": t.get("inputSchema") or {"type": "object", "properties": {}}}}
            for t in snapshot["tools"]]


def run_ollama(a, task, snapshot, mcp):
    tools = ollama_tools(snapshot)
    system = SYSTEM + ("\n\n" + snapshot["instructions"] if snapshot.get("instructions") else "")
    messages = [{"role": "system", "content": system}, {"role": "user", "content": task["prompt"]}]
    calls, errors, tok_in, tok_out = [], 0, 0, 0
    answer = ""
    steps = 1 if a.mode == "choice" else a.max_steps
    for _ in range(steps):
        reply = ollama_chat(a.ollama_url, a.model, messages, tools, a.num_ctx, a.timeout, a.ollama_cpu)
        tok_in += reply.get("prompt_eval_count") or 0
        tok_out += reply.get("eval_count") or 0
        msg = reply.get("message") or {}
        answer = msg.get("content") or answer
        tool_calls = msg.get("tool_calls") or []
        if not tool_calls:
            break
        messages.append(msg)
        for tc in tool_calls:
            fn = tc.get("function") or {}
            args = fn.get("arguments") or {}
            if isinstance(args, str):
                try:
                    args = json.loads(args)
                except json.JSONDecodeError:
                    args = {"_unparsed": args}
            calls.append({"tool": fn.get("name"), "arguments": args})
            if a.mode == "choice":
                continue
            try:
                result = mcp.call_tool(fn.get("name"), args, timeout=a.timeout)
                if result.get("isError"):
                    errors += 1
                text = result_text(result)
            except McpError as ex:
                errors += 1
                text = f"Error: {ex}"
            messages.append({"role": "tool", "content": text, "tool_name": fn.get("name")})
        if a.mode == "choice":
            break
    return {"calls": calls, "errors": errors, "tokens": {"input": tok_in, "output": tok_out}, "answer": answer}


# ---------------------------------------------------------------------------------------------------------------- CLI clients

def workspace(client):
    path = os.path.join(HERE, ".work", client)
    os.makedirs(path, exist_ok=True)
    return path


def mcp_entry(a, task, log_path):
    """The MCP server entry the client gets: the stub (choice) or the real server (live)."""
    if a.mode == "choice":
        return {"command": sys.executable, "args": [os.path.join(HERE, "stub_server.py"), os.path.abspath(a.snapshot), log_path],
                "env": {"SKYLINK_BENCH_TASK": task["id"]}}
    entry = {"command": "dotnet", "args": [os.path.abspath(a.server)]}
    if a.tools:
        entry["env"] = {"SKYLINK_TOOLS": a.tools}
    return entry


def stub_calls(log_path, task_id, since):
    calls = []
    if not os.path.exists(log_path):
        return calls
    with open(log_path, encoding="utf-8") as f:
        for line in f:
            try:
                c = json.loads(line)
            except json.JSONDecodeError:
                continue
            if c.get("task") == task_id and c.get("time", 0) >= since:
                calls.append({"tool": c["tool"], "arguments": c.get("arguments") or {}})
    return calls


def run_process(cmd, cwd, timeout):
    exe = shutil.which(cmd[0])
    if not exe:
        raise RuntimeError(f"{cmd[0]} isn't installed or isn't on PATH")
    p = subprocess.run([exe] + cmd[1:], cwd=cwd, capture_output=True, text=True, encoding="utf-8", errors="replace",
                       timeout=timeout, stdin=subprocess.DEVNULL)
    return p.returncode, p.stdout, p.stderr


def strip_prefix(name):
    # Claude Code names MCP tools mcp__<server>__<tool>.
    return name.split("__", 2)[2] if name and name.startswith("mcp__") and name.count("__") >= 2 else name


def run_claude(a, task, log_path):
    cwd = workspace("claude")
    cfg = os.path.join(cwd, "mcp.json")
    with open(cfg, "w", encoding="utf-8") as f:
        json.dump({"mcpServers": {"skylink": mcp_entry(a, task, log_path)}}, f, indent=1)
    cmd = ["claude", "-p", task["prompt"], "--output-format", "stream-json", "--verbose", "--mcp-config", cfg, "--strict-mcp-config",
           "--allowedTools", "mcp__skylink", "--tools", "", "--setting-sources", "project", "--no-session-persistence",
           "--append-system-prompt", SYSTEM]
    if a.model:
        cmd += ["--model", a.model]
    cmd += a.client_arg or []
    since = time.time()
    code, out, err = run_process(cmd, cwd, a.timeout)
    calls_seen, errors, tokens, answer, cost = [], 0, {}, "", None
    for line in out.splitlines():
        try:
            ev = json.loads(line)
        except json.JSONDecodeError:
            continue
        if ev.get("type") == "assistant":
            for block in (ev.get("message") or {}).get("content", []):
                if block.get("type") == "tool_use":
                    calls_seen.append({"tool": strip_prefix(block.get("name")), "arguments": block.get("input") or {}})
        elif ev.get("type") == "user":
            for block in (ev.get("message") or {}).get("content", []) if isinstance((ev.get("message") or {}).get("content"), list) else []:
                if block.get("type") == "tool_result" and block.get("is_error"):
                    errors += 1
        elif ev.get("type") == "result":
            u = ev.get("usage") or {}
            tokens = {"input": (u.get("input_tokens") or 0) + (u.get("cache_read_input_tokens") or 0) + (u.get("cache_creation_input_tokens") or 0),
                      "output": u.get("output_tokens") or 0, "cacheRead": u.get("cache_read_input_tokens") or 0}
            answer = ev.get("result") or ""
            cost = ev.get("total_cost_usd")
    calls = stub_calls(log_path, task["id"], since) if a.mode == "choice" else [c for c in calls_seen if c["tool"]]
    return {"calls": calls, "errors": errors, "tokens": tokens, "answer": answer, "costUsd": cost,
            "exitCode": code, "stderr": err[-500:] if code else None}


# Gemini CLI's own tools, kept out of bench runs so a model under test can only reach SkyLink's tools.
GEMINI_BUILTIN_TOOLS = ["run_shell_command", "write_file", "replace", "read_file", "read_many_files", "list_directory", "glob",
                        "search_file_content", "web_fetch", "google_web_search", "save_memory", "write_todos"]


def run_gemini(a, task, log_path):
    cwd = workspace("gemini")
    os.makedirs(os.path.join(cwd, ".gemini"), exist_ok=True)
    entry = mcp_entry(a, task, log_path)
    entry["timeout"] = 600000
    # Choice mode: the stub runs nothing, so its tools are trusted (no confirmation). Never --yolo: that would also approve the
    # client's own shell and file tools for whatever the model under test asks. Those are left out of the run altogether.
    entry["trust"] = a.mode == "choice"
    settings = {"mcpServers": {"skylink": entry},
                "excludeTools": GEMINI_BUILTIN_TOOLS,                 # older Gemini CLI settings
                "tools": {"exclude": GEMINI_BUILTIN_TOOLS}}           # current settings schema
    with open(os.path.join(cwd, ".gemini", "settings.json"), "w", encoding="utf-8") as f:
        json.dump(settings, f, indent=1)
    cmd = ["gemini", "-p", task["prompt"], "--output-format", "json", "--allowed-mcp-server-names", "skylink"]
    if a.model:
        cmd += ["-m", a.model]
    cmd += a.client_arg or []
    since = time.time()
    code, out, err = run_process(cmd, cwd, a.timeout)
    tokens, answer, errors = {}, "", 0
    try:
        data = json.loads(out[out.index("{"):]) if "{" in out else {}
        answer = data.get("response") or ""
        stats = data.get("stats") or {}
        tin = tout = 0
        for m in (stats.get("models") or {}).values():
            t = m.get("tokens") or {}
            tin += t.get("prompt") or 0
            tout += (t.get("candidates") or 0) + (t.get("thoughts") or 0)
        tokens = {"input": tin, "output": tout}
        errors = (stats.get("tools") or {}).get("totalFail") or 0
    except (ValueError, AttributeError):
        pass
    calls = stub_calls(log_path, task["id"], since) if a.mode == "choice" else []
    return {"calls": calls, "errors": errors, "tokens": tokens, "answer": answer, "exitCode": code, "stderr": err[-500:] if code else None,
            "note": None if a.mode == "choice" else "Gemini CLI's JSON gives tool totals, not each call: live calls aren't listed."}


def run_antigravity(a, task, log_path):
    cwd = workspace("antigravity")
    os.makedirs(os.path.join(cwd, ".agents"), exist_ok=True)
    entry = mcp_entry(a, task, log_path)
    entry["timeoutSeconds"] = 600
    with open(os.path.join(cwd, ".agents", "mcp_config.json"), "w", encoding="utf-8") as f:
        json.dump({"mcpServers": {"skylink": entry}}, f, indent=1)
    cmd = ["agy", "-p", task["prompt"], "--output-format", "json"]
    # Antigravity has no way here to approve only SkyLink's tools, and skipping permissions also lets the model under test run
    # shell commands and edit files. Only on request, in choice mode, and best in a sandbox or VM.
    if a.agy_skip_permissions:
        if a.mode != "choice":
            sys.exit("--agy-skip-permissions is for choice mode only")
        print("warning: --agy-skip-permissions lets the model run Antigravity's own shell and file tools unasked", file=sys.stderr)
        cmd.append("--dangerously-skip-permissions")
    if a.model:
        cmd += ["--model", a.model]
    cmd += a.client_arg or []
    since = time.time()
    code, out, err = run_process(cmd, cwd, a.timeout)
    answer, tokens = out.strip()[-2000:], {}
    try:
        data = json.loads(out[out.index("{"):]) if "{" in out else {}
        answer = data.get("response") or data.get("result") or answer
        u = data.get("usage") or (data.get("stats") or {}).get("usage") or {}
        tokens = {"input": u.get("input_tokens") or u.get("prompt") or 0, "output": u.get("output_tokens") or u.get("candidates") or 0}
    except (ValueError, AttributeError):
        pass
    calls = stub_calls(log_path, task["id"], since) if a.mode == "choice" else []
    return {"calls": calls, "errors": 0, "tokens": tokens, "answer": answer, "exitCode": code, "stderr": err[-500:] if code else None}


def run_manual(a, tasks, log_path, write):
    entry = {"command": sys.executable, "args": [os.path.join(HERE, "stub_server.py"), os.path.abspath(a.snapshot), log_path]}
    print("Point your client at this MCP server (stdio), restart it, then press Enter:\n")
    print(json.dumps({"mcpServers": {"skylink-bench": entry}}, indent=2))
    input()
    for task in tasks:
        print(f"\n[{task['id']}] Start a NEW conversation and send:\n\n    {task['prompt']}\n")
        start = time.time()
        input("Press Enter when the client has answered (or given up)... ")
        # The stub has no task id here (the client starts it once): the calls since this prompt are this task's.
        calls = stub_calls(log_path, None, start)
        write(task, {"calls": calls, "errors": 0, "tokens": {}, "answer": "", "durationSec": round(time.time() - start, 1)})


# ---------------------------------------------------------------------------------------------------------------- run

def cmd_run(a):
    if a.mode == "live":
        if not a.live_ok:
            sys.exit("Live mode drives the real game. Add --live-ok when Skyrim is running and you mean it.")
        if not a.server:
            sys.exit("Live mode needs --server <SkyLinkLauncher.dll or SkyrimMCP.dll>.")
    elif skyrim_running():
        print("Note: Skyrim is running. Choice mode never talks to it (the stub answers every call).")
    if not a.snapshot:
        sys.exit("Pass --snapshot (make one with: bench.py snapshot --server <dll> [--tools core]).")
    if not os.path.exists(a.snapshot):
        sys.exit(f"No snapshot at {a.snapshot} (make one with: bench.py snapshot --server <dll> [--tools core]).")
    snapshot = load_json(a.snapshot)
    names = {t["name"] for t in snapshot["tools"]}
    tasks = load_json(a.tasks)["tasks"]
    if a.only:
        wanted = set(a.only.split(","))
        tasks = [t for t in tasks if t["id"] in wanted]

    os.makedirs(a.out, exist_ok=True)
    label = re.sub(r"[^A-Za-z0-9._-]+", "_", f"{a.client}-{a.model or 'default'}-{snapshot.get('toolSet', 'full')}-{a.mode}")
    result_path = os.path.join(a.out, f"{now_stamp()}-{label}.jsonl")
    log_path = os.path.abspath(os.path.join(a.out, f"{now_stamp()}-{label}-calls.jsonl"))
    base = {"client": a.client, "model": a.model or "default", "toolSet": snapshot.get("toolSet", "full"), "mode": a.mode,
            "toolCount": len(names), "serverVersion": snapshot.get("serverVersion")}

    def write(task, outcome):
        record = dict(base, task=task["id"], category=task.get("category"), prompt=task["prompt"],
                      expectedFirst=task.get("expect", {}).get("first", []))
        record.update(outcome)
        record.update(score(task, outcome.get("calls") or []))
        record["callCount"] = len(outcome.get("calls") or [])
        if record.get("answer"):
            record["answer"] = record["answer"][:600]
        with open(result_path, "a", encoding="utf-8") as f:
            f.write(json.dumps(record, ensure_ascii=False) + "\n")
        mark = "skip" if record.get("skipped") else ("ok  " if record["firstOk"] and record["argsOk"] is not False else "MISS")
        print(f"{mark} {task['id']:<18} first={record['firstTool']} calls={record['callCount']} tokens={record.get('tokens')}"
              + (f" args: {', '.join(record['argProblems'])}" if record["argProblems"] else "")
              + (f" error: {record['error']}" if record.get("error") else ""))

    runnable = []
    for task in tasks:
        missing = [r for r in task.get("requires", []) if r not in names]
        if missing:
            write(task, {"skipped": f"not in tool set '{snapshot.get('toolSet')}': {', '.join(missing)}", "calls": []})
        else:
            runnable.append(task)

    if a.client == "manual":
        run_manual(a, runnable, log_path, write)
    else:
        mcp = None
        if a.client == "ollama" and a.mode == "live":
            env = {"SKYLINK_TOOLS": a.tools} if a.tools else None
            mcp = McpStdioClient(server_command(a.server), env=env)
            mcp.initialize()
        try:
            for task in runnable:
                started = time.time()
                try:
                    if a.client == "ollama":
                        outcome = run_ollama(a, task, snapshot, mcp)
                    elif a.client == "claude":
                        outcome = run_claude(a, task, log_path)
                    elif a.client == "gemini":
                        outcome = run_gemini(a, task, log_path)
                    else:
                        outcome = run_antigravity(a, task, log_path)
                except (OSError, RuntimeError, subprocess.SubprocessError, urllib.error.URLError, McpError, ValueError) as ex:
                    outcome = {"calls": [], "error": f"{type(ex).__name__}: {ex}"}
                outcome["durationSec"] = round(time.time() - started, 1)
                write(task, outcome)
        finally:
            if mcp:
                mcp.close()
    print(f"\nResults: {result_path}\nReport:  python3 {os.path.relpath(__file__)} report {result_path}")


# ---------------------------------------------------------------------------------------------------------------- report

def cmd_report(a):
    records = []
    for pattern in a.results:
        for path in sorted(glob.glob(pattern)):
            if path.endswith("-calls.jsonl"):
                continue
            with open(path, encoding="utf-8") as f:
                records += [json.loads(line) for line in f if line.strip()]
    if not records:
        sys.exit("No results found.")
    tasks = {t["id"]: t for t in load_json(a.tasks)["tasks"]} if os.path.exists(a.tasks) else {}
    groups = {}
    for r in records:
        groups.setdefault((r["client"], r["model"], r["toolSet"], r["mode"]), []).append(r)

    out = [f"# SkyLink model bench, {datetime.date.today()}", ""]
    out.append("| Client | Model | Tool set | Mode | Tasks | First pick right | Arguments right | Calls per task | Errors | Tokens in / out |")
    out.append("|---|---|---|---|---|---|---|---|---|---|")
    for (client, model, toolset, mode), rs in groups.items():
        ran = [r for r in rs if not r.get("skipped")]
        right = sum(1 for r in ran if r["firstOk"])
        with_args = [r for r in ran if r.get("argsOk") is not None]
        args_right = sum(1 for r in with_args if r["argsOk"])
        tin = sum((r.get("tokens") or {}).get("input", 0) for r in ran)
        tout = sum((r.get("tokens") or {}).get("output", 0) for r in ran)
        calls = sum(r.get("callCount", 0) for r in ran) / max(1, len(ran))
        errors = sum(r.get("errors") or 0 for r in ran)
        out.append(f"| {client} | {model} | {toolset} | {mode} | {len(ran)} (+{len(rs) - len(ran)} skipped) | {right}/{len(ran)} "
                   f"| {args_right}/{len(with_args)} | {calls:.1f} | {errors} | {tin:,} / {tout:,} |")

    for (client, model, toolset, mode), rs in groups.items():
        out += ["", f"## {client} / {model} / {toolset} / {mode}", "",
                "| Task | Expected first | Picked first | Right | Arguments | Calls | Errors | Tokens in / out | Seconds |",
                "|---|---|---|---|---|---|---|---|---|"]
        for r in rs:
            if r.get("skipped"):
                out.append(f"| {r['task']} | {', '.join(r['expectedFirst'])} | (skipped: {r['skipped']}) | | | | | | |")
                continue
            args = "" if r.get("argsOk") is None else ("yes" if r["argsOk"] else "no: " + "; ".join(r["argProblems"]))
            t = r.get("tokens") or {}
            picked = r["firstTool"] or ("none" if not r.get("error") else "error: " + r["error"][:60])
            out.append(f"| {r['task']} | {', '.join(r['expectedFirst'])} | {picked} | {'yes' if r['firstOk'] else 'no'} | {args} "
                       f"| {r.get('callCount', 0)} | {r.get('errors') or 0} | {t.get('input', 0):,} / {t.get('output', 0):,} | {r.get('durationSec', '')} |")

    # What to change: the same miss across models points at a name or description.
    out += ["", "## What to change in tool names and descriptions", ""]
    by_task = {}
    for r in records:
        if not r.get("skipped") and not r.get("error"):
            by_task.setdefault(r["task"], []).append(r)
    suggestions = 0
    for task_id, rs in sorted(by_task.items(), key=lambda kv: -sum(1 for r in kv[1] if not r["firstOk"])):
        misses = [r for r in rs if not r["firstOk"]]
        bad_args = [r for r in rs if r["firstOk"] and r.get("argsOk") is False]
        if not misses and not bad_args:
            continue
        suggestions += 1
        expected = rs[0]["expectedFirst"]
        prompt = rs[0]["prompt"]
        out.append(f"- **{task_id}** (\"{prompt}\"): {len(misses)} of {len(rs)} runs missed {' / '.join(expected)}.")
        picked = {}
        for r in misses:
            picked.setdefault(r["firstTool"] or "no tool", []).append(f"{r['client']}/{r['model']}")
        for tool, who in picked.items():
            if tool == "no tool":
                out.append(f"  - Answered without a tool ({', '.join(who)}): start {expected[0]}'s description with what the player asks "
                           f"here (\"{prompt}\"), so the need for game data is plain.")
            else:
                out.append(f"  - Picked {tool} ({', '.join(who)}): say in {tool}'s description what it is not for and name {expected[0]} "
                           f"for this; or put the player's words in {expected[0]}'s description. If {tool} is a fair answer, add it to the task's expect.first.")
        for r in bad_args:
            out.append(f"  - Right tool, wrong arguments ({r['client']}/{r['model']}): {'; '.join(r['argProblems'])}. "
                       f"Describe that parameter's use in {r['firstTool']}'s description" +
                       (f" ({tasks[task_id]['note']})" if task_id in tasks and tasks[task_id].get("note") else "") + ".")
    if suggestions == 0:
        out.append("Every run picked an expected tool with the expected arguments.")
    never = sorted({t for rs in by_task.values() for r in rs for t in r["expectedFirst"]} -
                   {r["firstTool"] for rs in by_task.values() for r in rs if r["firstOk"]})
    if never:
        out += ["", "Expected tools no run picked first: " + ", ".join(never) + "."]

    text = "\n".join(out) + "\n"
    if a.output:
        with open(a.output, "w", encoding="utf-8") as f:
            f.write(text)
        print(f"Report: {a.output}")
    else:
        print(text)


def main():
    p = argparse.ArgumentParser(description="SkyLink model bench (FEAT-297)", formatter_class=argparse.RawDescriptionHelpFormatter, epilog=__doc__)
    sub = p.add_subparsers(dest="command", required=True)

    s = sub.add_parser("snapshot", help="save SkyLink's tool list (the game isn't needed)")
    s.add_argument("--server", required=True, help="SkyLinkLauncher.dll or SkyrimMCP.dll")
    s.add_argument("--tools", help="tool set, e.g. core (passed as SKYLINK_TOOLS)")
    s.add_argument("-o", "--output")
    s.set_defaults(func=cmd_snapshot)

    r = sub.add_parser("run", help="run the tasks through a client")
    r.add_argument("--client", required=True, choices=["ollama", "claude", "gemini", "antigravity", "manual"])
    r.add_argument("--model", help="model name (ollama: e.g. qwen3:8b; claude: sonnet, haiku; gemini: gemini-2.5-flash)")
    r.add_argument("--snapshot", help="tool snapshot from 'snapshot'")
    r.add_argument("--tasks", default=os.path.join(HERE, "tasks.json"))
    r.add_argument("--only", help="comma-separated task ids")
    r.add_argument("--mode", choices=["choice", "live"], default="choice")
    r.add_argument("--live-ok", action="store_true", help="confirm live mode (drives the running game)")
    r.add_argument("--server", help="live mode: SkyLinkLauncher.dll or SkyrimMCP.dll")
    r.add_argument("--tools", help="live mode: tool set for the real server")
    r.add_argument("--out", default=os.path.join(HERE, "results"))
    r.add_argument("--ollama-url", default=os.environ.get("OLLAMA_HOST", "http://localhost:11434"))
    r.add_argument("--num-ctx", type=int, default=32768, help="ollama context size (the full tool set needs about 45k)")
    r.add_argument("--ollama-cpu", action="store_true", help="ollama: run the model on the CPU (num_gpu 0), leaving the GPU to the game")
    r.add_argument("--max-steps", type=int, default=8, help="live mode, ollama: model turns per task")
    r.add_argument("--timeout", type=int, default=300, help="seconds per task (or per model turn for ollama)")
    r.add_argument("--client-arg", action="append", help="extra argument for the client's command (repeatable)")
    r.add_argument("--agy-skip-permissions", action="store_true",
                   help="antigravity, choice mode: pass --dangerously-skip-permissions (also approves its shell and file tools; use a sandbox)")
    r.set_defaults(func=cmd_run)

    rep = sub.add_parser("report", help="markdown report from result files")
    rep.add_argument("results", nargs="+", help="result .jsonl files or globs")
    rep.add_argument("--tasks", default=os.path.join(HERE, "tasks.json"))
    rep.add_argument("-o", "--output")
    rep.set_defaults(func=cmd_report)

    a = p.parse_args()
    a.func(a)


if __name__ == "__main__":
    main()
