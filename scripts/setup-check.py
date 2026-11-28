"""Checks `dotnet SkyLinkLauncher.dll --setup / --check / --remove` (FEAT-299) against fake client config files.

    python3 scripts/setup-check.py <path to SkyLinkLauncher.dll>

Builds a throwaway home folder (SKYLINK_SETUP_ROOT points the launcher at it) with config files for each client, some with other
servers, unknown keys, 4-space or tab indentation, CRLF line endings, a BOM or comments; runs setup, setup again, check and remove;
and checks that only SkyLink's entry changed. Never touches the real config files.
"""
import json
import os
import shutil
import subprocess
import sys
import tempfile

failures = []


def check(what, ok, detail=""):
    print(("PASS " if ok else "FAIL ") + what + ("" if ok else f"  [{detail}]"))
    if not ok:
        failures.append(what)


def write(path, text, bom=False):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "wb") as f:
        f.write((b"\xef\xbb\xbf" if bom else b"") + text.encode("utf-8"))


def read(path):
    with open(path, "rb") as f:
        return f.read()


def run(launcher, root, *args):
    env = dict(os.environ, SKYLINK_SETUP_ROOT=root)
    p = subprocess.run(["dotnet", launcher, *args, "--launcher", launcher] if args[0] != "--check" else ["dotnet", launcher, *args],
                       env=env, capture_output=True, text=True, timeout=60, stdin=subprocess.DEVNULL)
    return p.returncode, p.stdout + p.stderr


def main(launcher):
    launcher = os.path.abspath(launcher)
    root = tempfile.mkdtemp(prefix="skylink-setup-check-")
    try:
        home = os.path.join(root, "home")
        appdata = os.path.join(root, "AppData", "Roaming")
        local = os.path.join(root, "AppData", "Local")
        desktop = os.path.join(appdata, "Claude", "claude_desktop_config.json")
        store = os.path.join(local, "Packages", "Claude_pzs8sxrjxfjjc", "LocalCache", "Roaming", "Claude", "claude_desktop_config.json")
        gemini = os.path.join(home, ".gemini", "settings.json")
        antigravity = os.path.join(home, ".gemini", "config", "mcp_config.json")
        cursor = os.path.join(home, ".cursor", "mcp.json")
        vscode = os.path.join(appdata, "Code", "User", "mcp.json")
        codex = os.path.join(home, ".codex", "config.toml")

        # Claude Desktop: SkyLink already there as "skyrim" with an old path, another server, preferences; 2-space, CRLF.
        write(desktop, json.dumps({
            "mcpServers": {"skyrim": {"command": "dotnet", "args": ["C:\\old\\SkyLinkLauncher.dll"], "env": {"KEEP": "1"}},
                           "other": {"command": "node", "args": ["x.js"]}},
            "preferences": {"sidebarMode": "chat", "nested": {"a": [1, 2, 3]}},
        }, indent=2).replace("\n", "\r\n") + "\r\n")
        # Store install: only preferences, a BOM and 4-space indentation.
        write(store, json.dumps({"preferences": {"x": True}}, indent=4) + "\n", bom=True)
        # Gemini CLI: auth settings, tab indentation.
        write(gemini, json.dumps({"security": {"auth": {"selectedType": "oauth-personal"}}}, indent="\t") + "\n")
        # Antigravity: installed (folder) but no config file yet.
        os.makedirs(os.path.join(home, ".gemini", "antigravity-cli"), exist_ok=True)
        # Cursor: a file with comments: must not be rewritten.
        write(cursor, '{\n  // my servers\n  "mcpServers": {}\n}\n')
        # VS Code: servers + inputs.
        write(vscode, json.dumps({"servers": {"github": {"type": "http", "url": "https://example.invalid"}}, "inputs": []}, indent=2) + "\n")
        # Codex: another server and a setting.
        write(codex, 'model = "o4"\n\n[mcp_servers.docs]\ncommand = "npx"\nargs = ["-y", "docs-mcp"]\n')

        before = {p: read(p) for p in [desktop, store, gemini, cursor, vscode, codex]}

        code, out = run(launcher, root, "--setup", "--dry-run")
        check("dry run writes nothing", all(read(p) == b for p, b in before.items()) and not os.path.exists(antigravity), out[-500:])

        code, out = run(launcher, root, "--setup")
        check("without --yes and no terminal, nothing is written", all(read(p) == b for p, b in before.items()), out[-500:])

        code, out = run(launcher, root, "--setup", "--yes")
        print(out)
        d = json.loads(read(desktop).decode("utf-8"))
        check("Desktop: the existing SkyLink entry ('skyrim') is updated in place, its env kept",
              d["mcpServers"]["skyrim"]["args"] == [launcher] and d["mcpServers"]["skyrim"]["env"] == {"KEEP": "1"} and "skylink" not in d["mcpServers"], d)
        check("Desktop: other entries and keys untouched", d["mcpServers"]["other"] == {"command": "node", "args": ["x.js"]}
              and d["preferences"] == {"sidebarMode": "chat", "nested": {"a": [1, 2, 3]}}, d)
        check("Desktop: CRLF kept", b"\r\n" in read(desktop) and b"\n" not in read(desktop).replace(b"\r\n", b""))
        check("Desktop: a backup was made", any(f.startswith("claude_desktop_config.json.skylink-backup-") for f in os.listdir(os.path.dirname(desktop))))
        s = read(store)
        check("Store install: BOM and 4-space indentation kept", s.startswith(b"\xef\xbb\xbf") and b'\n    "preferences"' in s, s[:80])
        check("Store install: entry added", json.loads(s[3:].decode())["mcpServers"]["skylink"]["args"] == [launcher])
        g = read(gemini).decode()
        check("Gemini: tab indentation kept, timeout set, auth kept", '\n\t"security"' in g and json.loads(g)["mcpServers"]["skylink"]["timeout"] == 600000
              and json.loads(g)["security"]["auth"]["selectedType"] == "oauth-personal", g)
        check("Antigravity: file created with timeoutSeconds", os.path.exists(antigravity) and json.loads(read(antigravity))["mcpServers"]["skylink"]["timeoutSeconds"] == 600)
        check("Cursor: a file with comments is left alone", read(cursor) == before[cursor] and "has comments" in out)
        v = json.loads(read(vscode))
        check("VS Code: servers entry with type stdio, inputs kept", v["servers"]["skylink"]["type"] == "stdio" and v["inputs"] == [] and "github" in v["servers"], v)
        c = read(codex).decode()
        check("Codex: section appended, the rest kept", c.startswith('model = "o4"\n\n[mcp_servers.docs]') and "[mcp_servers.skylink]" in c
              and f"args = ['{launcher}']" in c and "tool_timeout_sec = 600" in c, c)

        after_first = {p: read(p) for p in [desktop, store, gemini, antigravity, vscode, codex]}
        code, out = run(launcher, root, "--setup", "--yes")
        check("setup again changes nothing", all(read(p) == b for p, b in after_first.items()) and out.count("Already set up") >= 6, out[-800:])

        code, out = run(launcher, root, "--check")
        print(out)
        check("check finds the entries", out.count("OK: points at this launcher.") >= 6, out[-800:])

        code, out = run(launcher, root, "--setup", "--yes", "--client", "gemini-cli", "--tools", "core")
        check("--tools goes into the entry's args", json.loads(read(gemini))["mcpServers"]["skylink"]["args"] == [launcher, "--tools", "core"])

        code, out = run(launcher, root, "--remove", "--yes")
        print(out)
        d = json.loads(read(desktop).decode("utf-8"))
        check("remove: Desktop's SkyLink entry gone, others kept", "skyrim" not in d["mcpServers"] and "other" in d["mcpServers"] and "preferences" in d, d)
        c = read(codex).decode()
        check("remove: Codex section gone, the rest kept", "skylink" not in c and "[mcp_servers.docs]" in c and c.startswith('model = "o4"'), c)
        v = json.loads(read(vscode))
        check("remove: VS Code keeps github", "skylink" not in v["servers"] and "github" in v["servers"])
    finally:
        shutil.rmtree(root, ignore_errors=True)

    print(f"\n{len(failures)} failed" if failures else "\nall passed")
    return 1 if failures else 0


if __name__ == "__main__":
    if len(sys.argv) != 2:
        print(__doc__)
        sys.exit(2)
    sys.exit(main(sys.argv[1]))
