"""Checks of SkyLink's server-side features that need no game (FEAT-297/298/312): run from WSL or Windows against a built
SkyrimMCP.dll. Starts the server several times with different settings and checks the tool sets, token care (notes, held
replies, parts), the hidden-tool message and the reply escaping.

    python3 server_checks.py <path to SkyrimMCP.dll>

Never talks to the game: every tool called here answers without it.
"""
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from mcp_stdio import McpStdioClient, result_text  # noqa: E402

failures = []


def check(what, ok, detail=""):
    print(("PASS " if ok else "FAIL ") + what + ("" if ok else f"  [{detail}]"))
    if not ok:
        failures.append(what)


def session(dll, env=None):
    client = McpStdioClient(["dotnet", dll], env=env)
    client.initialize()
    return client


def main(dll):
    # Tool sets.
    c = session(dll)
    full = [t["name"] for t in c.list_tools()]
    c.close()
    check("full set is the default (150+ tools)", len(full) > 150, len(full))

    c = session(dll, {"SKYLINK_TOOLS": "core"})
    core = [t["name"] for t in c.list_tools()]
    check("core set is small (30-70 tools)", 30 <= len(core) <= 70, len(core))
    check("core keeps check_connection and get_token_use", "check_connection" in core and "get_token_use" in core)
    hidden = c.call_tool("spawn_npc", {"name": "x"})
    check("a hidden tool says it's left out of the set", hidden.get("isError") and "isn't in SkyLink's current tool set" in result_text(hidden),
          result_text(hidden)[:200])
    c.close()

    c = session(dll, {"SKYLINK_TOOLS": "core,character,-teleport,GetCrashLog"})
    names = [t["name"] for t in c.list_tools()]
    check("groups add, '-name' removes", "spawn_npc" in names and "family_story" in names and "teleport" not in names, len(names))
    c.close()

    # Token care: a tiny limit holds an ordinary reply; GetHeldReply hands it over whole or in parts.
    c = session(dll, {"SKYLINK_REPLY_TOKEN_LIMIT": "200"})
    r = c.call_tool("get_sky_link_settings", {})
    text = result_text(r)
    held = json.loads(text) if text.startswith("{") else {}
    check("a reply over the limit is held", held.get("held", "").startswith("r") and held.get("approxTokens", 0) > 200, text[:200])
    check("no \\u0027 escapes in replies", "\\u0027" not in text, text[:200])
    if held.get("held"):
        if held.get("parts"):
            p1 = c.call_tool("get_held_reply", {"id": held["held"], "part": 1})
            check("part 1 of a held reply comes back", "part 1 of" in result_text(p1), result_text(p1)[:200])
        whole = c.call_tool("get_held_reply", {"id": held["held"]})
        check("the whole held reply comes back", "available" in result_text(whole) and not whole.get("isError"), result_text(whole)[:200])
        again = c.call_tool("get_held_reply", {"id": held["held"]})
        check("a held reply is handed over once", again.get("isError"), result_text(again)[:200])
    use = json.loads(result_text(c.call_tool("get_token_use", {})))
    check("get_token_use counts the calls", use["replies"]["calls"] >= 2 and use["replies"].get("held", 0) >= 1, json.dumps(use["replies"]))
    check("get_token_use names the client", (use.get("client") or "").startswith("skylink-model-bench"), use.get("client"))
    reset = json.loads(result_text(c.call_tool("get_token_use", {"reset": True})))
    after = json.loads(result_text(c.call_tool("get_token_use", {})))
    check("reset starts counting again", "reset" in reset and after["replies"]["calls"] <= 1, json.dumps(after["replies"]))
    c.close()

    # The note on a large reply: with the hold limit off, a reply over the note threshold carries a tokenCare note (once).
    c = session(dll, {"SKYLINK_REPLY_TOKEN_LIMIT": "0", "SKYLINK_REPLY_NOTE_ABOVE": "100"})
    first = c.call_tool("get_sky_link_settings", {})
    second = c.call_tool("get_sky_link_settings", {})
    check("a large reply carries a tokenCare note", len(first.get("content", [])) == 2 and "tokenCare" in result_text(first), result_text(first)[-300:])
    check("the note is said once per tool", len(second.get("content", [])) == 1)
    r = c.call_tool("get_token_use", {})
    check("get_token_use is never held or noted", len(r.get("content", [])) == 1)
    c.close()

    print(f"\n{len(failures)} failed" if failures else "\nall passed")
    return 1 if failures else 0


if __name__ == "__main__":
    if len(sys.argv) != 2:
        print(__doc__)
        sys.exit(2)
    sys.exit(main(sys.argv[1]))
