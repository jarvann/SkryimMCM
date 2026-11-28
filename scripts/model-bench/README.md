# SkyLink model bench (FEAT-297)

A repeatable set of player requests, run through different AI clients and models. For each task it records which tool the
model picked first (and with which arguments), how many calls it made, errors, and tokens where the client reports them.
The report has a table per client and model and a list of what to change in tool names and descriptions.

## Safety

- **choice mode** (the default) never talks to the game. The client gets SkyLink's real tool list from a snapshot, but its
  calls go to `stub_server.py`, which records them and runs none. Use it with Skyrim closed.
- **live mode** drives the running game through the real server. It refuses to start without `--live-ok`. Save first.

## What you need

- Python 3.9 or newer (no packages to install).
- A built SkyLink server: `SkyrimMCP.dll` or `SkyLinkLauncher.dll` (Release build, or
  `SkyrimMCP/bin/Debug/net10.0/win-x64/SkyrimMCP.dll`), and the .NET 10 runtime to list its tools.
- The clients you want to test (below). Run the bench on the same side as the client: Windows Python for Windows clients
  (the client starts `stub_server.py` with the same Python).

## Quick start

```
cd scripts/model-bench
python3 bench.py snapshot --server <path>/SkyrimMCP.dll                 # snapshots/full.json (~200 tools)
python3 bench.py snapshot --server <path>/SkyrimMCP.dll --tools core    # snapshots/core.json (~50 tools)

python3 bench.py run --client ollama --model qwen3:8b --snapshot snapshots/core.json
python3 bench.py run --client claude --model haiku --snapshot snapshots/full.json
python3 bench.py run --client gemini --model gemini-2.5-flash --snapshot snapshots/full.json

python3 bench.py report results/*.jsonl -o results/report.md
```

`--only gold,save,whiterun` runs some tasks; `--client-arg <arg>` (repeatable) passes extra arguments to the client's
command. Tasks that need a tool the snapshot's set leaves out (for example `spawn_npc` in `core`) are skipped and say so.

## Clients

### Ollama (local models)

The bench calls Ollama's chat API with tool calling directly (no MCP bridge needed): the tools come from the snapshot,
and in live mode the bench calls the server's tools itself through `mcp_stdio.py`.

1. Install Ollama (https://ollama.com) and pull a model that supports tools: `ollama pull qwen3:8b` (or `llama3.1:8b`,
   `mistral-nemo`, `qwen2.5:14b`).
2. `python3 bench.py run --client ollama --model qwen3:8b --snapshot snapshots/core.json`

- The full tool list is about 45,000 tokens (222 tools in 1.7): use `snapshots/core.json` (about 9,000) for models with small contexts, and
  `--num-ctx` (default 32768) to give Ollama room. A model whose context is too small silently loses the start of the list.
- `--ollama-cpu` keeps the model on the CPU (Ollama's `num_gpu` 0), so a live test leaves the GPU to Skyrim. Tool-choice tests
  run with the game closed and can use the GPU.
- `--ollama-url` or `OLLAMA_HOST` for another machine (default `http://localhost:11434`).
- Tokens: Ollama's `prompt_eval_count` and `eval_count`.

### Claude (Claude Code headless)

Runs `claude -p` with `--output-format stream-json`, a bench-only MCP config (`--strict-mcp-config`), no built-in tools
(`--tools ""`), no user hooks (`--setting-sources project`, run in `.work/claude`) and `--allowedTools mcp__skylink`.

- `--model haiku`, `sonnet`, `opus` or a full model ID. Each task costs a little: the result records `costUsd`.
- Tokens from Claude Code's result (input includes cache reads and writes). Claude Code may load MCP tools on demand
  (tool search), so its input tokens can be well below the full schema size: that is the client, not SkyLink.

### Gemini CLI

Runs `gemini -p ... --output-format json --allowed-mcp-server-names skylink` in `.work/gemini`, whose `.gemini/settings.json`
the bench writes for each task. In choice mode the stub server is trusted (its tools run without asking; it runs nothing),
and Gemini CLI's own tools (shell, files, web) are excluded, so the model under test can't reach the computer. `--yolo` is
never used.

1. `npm install -g @google/gemini-cli`, then run `gemini` once to sign in.
2. Trust the folder `scripts/model-bench/.work/gemini` when Gemini CLI asks (or in its trusted folders): an untrusted folder's
  MCP servers aren't loaded.
3. `python3 bench.py run --client gemini --model gemini-2.5-flash --snapshot snapshots/full.json`

Tokens and failed tool calls come from Gemini's JSON stats. In live mode its JSON gives tool totals but not each call, so
only the counts are recorded.

### Google Antigravity (agy)

Runs `agy -p ... --output-format json` in `.work/antigravity`, with the stub in that workspace's `.agents/mcp_config.json`;
permissions are left on by default, so Antigravity may stop to ask before a SkyLink call. `--agy-skip-permissions` (choice
mode only) passes `--dangerously-skip-permissions`, which also lets the model run Antigravity's own shell and file tools
unasked: use it only in a sandbox or VM. What's needed:

1. `agy` on PATH, and signed in once in an interactive `agy` session (headless runs can't sign in).
2. Trust the workspace `scripts/model-bench/.work/antigravity` if asked.
3. `--model` is passed as `--model <name>`; check `agy --help` for the names your account has.

Known issue (Antigravity CLI issues #76, #318): `agy -p` may print nothing, or hang, when its output isn't a terminal. The
tool choices are still recorded (the stub logs them); only the answer and token counts are lost. If it hangs, use manual
mode with the Antigravity app or CLI instead.

### Any other client (manual)

`python3 bench.py run --client manual --snapshot snapshots/full.json` prints an MCP server entry for the stub. Add it to the
client, restart the client, then type each prompt in a new conversation and press Enter when it has answered. Calls are
taken from the stub's log between key presses. No tokens are recorded.

## Live mode

```
python3 bench.py run --client ollama --model qwen3:8b --snapshot snapshots/core.json --mode live --live-ok \
    --server <Skyrim>/Data/SKSE/Plugins/SkyLinkAI_Launcher/SkyLinkLauncher.dll --tools core --ollama-cpu
```

The task's `live.anyCalled` (or `expect.first`) must be called at some point; calls, errors and tokens count over the whole
task (Ollama: up to `--max-steps` model turns). Some tasks change the game (lockpicks, weather, teleport, save): run them in
a test save.

## Files

- `tasks.json`: the tasks. Each has a prompt, `expect.first` (any of these first tools counts as right), `expect.args`
  (parameter -> regular expression, matched against the value as text), `requires` (tools the set must have) and for live
  runs `live.anyCalled` / `live.answerMatches`. Add tasks freely; ids are used in reports.
- `results/<time>-<client>-<model>-<set>-<mode>.jsonl`: one line per task (first tool and arguments, all calls, errors,
  tokens, seconds, the answer's start). `...-calls.jsonl` is the stub's raw log.
- `results/report.md` (from `report`): a summary row per client/model/set/mode, a table per run, and "What to change in tool
  names and descriptions": for each task some runs missed, which tool they picked instead (or none) and where to make the
  description clearer; right tools with wrong arguments; expected tools no run picked first.
- `snapshots/`, `results/` and `.work/` are not committed.

## Checking the bench itself

- `python3 selftest.py <SkyrimMCP.dll>`: snapshot, stub, a run against a fake Ollama, and the report. No AI, no game.
- `python3 server_checks.py <SkyrimMCP.dll>`: SkyLink's tool sets and token care, no game.
- `dotnet SkyrimMCP.dll --self-check`: token estimates, picture sizes, tool sets, question cards.
