# -*- coding: utf-8 -*-
"""Step 2 Hard 档实弹验证 v2（裸 JSONL 帧解析）

用法: python tools/verify-stop-hard.py [sessionId]
不给 sessionId 则现场跑一次 run；给了则只做判定（复用上次会话）。
"""
import json
import os
import subprocess
import sys
from datetime import date
from pathlib import Path

sys.stdout.reconfigure(encoding="utf-8", errors="replace")

REPO = Path(r"D:\Projects\2024\PostgreSQL.Embedding\InsightaAI")
CLI = REPO / "src" / "InsightaAI.Agent.Cli" / "bin" / "Debug" / "net9.0" / "InsightaAI.Agent.Cli.exe"
WORKDIR = Path(r"D:\test\verify-hard")
TASK = ("Use the todo_write tool to create exactly two todo items, both status 'pending': "
        "'task A' and 'task B'. Then reply 'I set the todos and I am done for now' and stop. "
        "Never mark any todo completed. Never use any other tool. Do not write files.")

def parse_frames(text):
    frames = []
    for line in text.splitlines():
        line = line.strip()
        if line.startswith("data: "):
            line = line[6:]
        if not line.startswith("{"):
            continue
        try:
            frames.append(json.loads(line))
        except json.JSONDecodeError:
            continue
    return frames

session_id = sys.argv[1] if len(sys.argv) > 1 else ""
proc = None
if not session_id:
    env = dict(os.environ)
    env["INSIGHTA_STOP_CHECK"] = "1"
    print("=== Step 2 Hard-mode live verification ===")
    proc = subprocess.run(
        [str(CLI), "run", "--permission-policy", "full_access", TASK],
        cwd=str(WORKDIR), env=env, capture_output=True, text=True,
        encoding="utf-8", errors="replace", timeout=900)
    print(f"exit code: {proc.returncode}")
    for frame in parse_frames(proc.stdout or ""):
        if frame.get("type") == "run.started":
            session_id = frame.get("sessionId") or ""
            break
    if not session_id:
        print("FAIL: no run.started sessionId")
        sys.exit(1)
print(f"session: {session_id}")

frames = parse_frames(proc.stdout or "") if proc else []
final_type, reason, summary, exit_code = "", "", "", None
for frame in frames:
    if str(frame.get("type", "")).startswith("run."):
        final_type = frame["type"]
        exit_code = frame.get("exitCode")
        res = frame.get("result") or {}
        reason = res.get("reason") or ""
        summary = res.get("unfinishedSummary") or ""

day = date.today().strftime("%Y%m%d")
logs = sorted((Path.home() / ".insighta" / "logs").glob(f"{day}_*.log"))
assembled = rejected = allowed = 0
block_lines = []
for f in logs:
    for line in f.read_text(encoding="utf-8", errors="replace").splitlines():
        if session_id not in line:
            continue
        if "Stop decision pipeline assembled" in line:
            assembled += 1
        elif "Stop check rejected" in line:
            rejected += 1
        elif "allowing stop" in line:
            allowed += 1
            block_lines.append(line.strip()[-160:])

sess_dir = Path.home() / ".insighta" / "sessions" / session_id
injections = 0
mj = sess_dir / "messages.jsonl"
if mj.exists():
    for line in mj.read_text(encoding="utf-8").splitlines():
        try:
            m = json.loads(line)
        except json.JSONDecodeError:
            continue
        if m.get("source") == "system_injection":
            injections += 1

# final todo state
todos = sess_dir / "todos.json"
todo_state = todos.read_text(encoding="utf-8-sig") if todos.exists() else "(none)"

print(f"final frame   : {final_type} (exitCode={exit_code})")
print(f"reason        : {reason or '(none)'}")
print(f"summary       : {summary or '(none)'}")
print(f"log: assembled={assembled} rejected={rejected} allowed={allowed}")
for b in block_lines[:3]:
    print("   ", b)
print(f"injections    : {injections}")
print(f"final todos   : {todo_state[:200]}")

# give-up warning is logged instead of a third "rejected" line (block 3 = GiveUp allow)
gave_up = False
for f in logs:
    for line in f.read_text(encoding="utf-8", errors="replace").splitlines():
        if session_id in line and "giving up" in line and "StopCheckGaveUp" in line:
            gave_up = True

checks = [
    ("run completed normally", final_type == "run.completed" and exit_code == 0),
    ("reason == stopCheckGaveUp", reason == "stopCheckGaveUp"),
    ("block trajectory logged (2 nudge rejections + 1 give-up warning)", rejected == 2 and gave_up),
    ("system injections persisted", injections == 2),
    ("unfinished summary surfaced", "pending" in (summary or "").lower()),
]
ok = all(p for _, p in checks)
for name, passed in checks:
    print(f"  [{'PASS' if passed else 'FAIL'}] {name}")
print("=== RESULT:", "PASS" if ok else "FAIL", "===")
sys.exit(0 if ok else 1)
