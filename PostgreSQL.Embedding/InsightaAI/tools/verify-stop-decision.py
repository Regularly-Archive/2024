# -*- coding: utf-8 -*-
"""Stop 判定机制验证脚本（stop-decision-design.md Step 1 实弹验收）

用法: python tools/verify-stop-decision.py <sessionId> [YYYYMMDD]
判定:
  [1] 管线装配与判定轨迹（当天全部进程日志 2026MMDD_NNN.log）
  [2] 注入消息（messages.jsonl 的 system_injection + reminder 标签）
  [3] 触发时 todo 状态与最终状态
输出 PASS / NOT TRIGGERED 与证据明细。
"""
import json
import sys
from datetime import date
from pathlib import Path

sys.stdout.reconfigure(encoding="utf-8", errors="replace")

args = sys.argv[1:]
session_id = args[0] if args else ""
if not session_id:
    print("usage: python tools/verify-stop-decision.py <sessionId> [YYYYMMDD]")
    sys.exit(1)
day = args[1] if len(args) > 1 else date.today().strftime("%Y%m%d")

home = Path.home()
sess_dir = home / ".insighta" / "sessions" / session_id
jsonl = sess_dir / "messages.jsonl"
todos_path = sess_dir / "todos.json"
log_files = sorted((home / ".insighta" / "logs").glob(f"{day}_*.log"))

print(f"=== Stop Decision Verification: {session_id} ({day}) ===\n")

# [1] 管线装配与判定轨迹（日志按进程分文件：YYYYMMDD_NNN.log）
assembled, rejected, allowed = [], [], []
for f in log_files:
    for line in f.read_text(encoding="utf-8", errors="replace").splitlines():
        if session_id not in line:
            continue
        if "Stop decision pipeline assembled" in line:
            assembled.append(line.strip())
        elif "Stop check rejected" in line:
            rejected.append(line.strip())
        elif "allowing stop" in line:
            allowed.append(line.strip())

print(f"[1] Log files scanned   : {len(log_files)} (assembled/rejected/allowed for this session)")
for tag, hits in (("assembled", assembled), ("rejected ", rejected), ("allowed  ", allowed)):
    print(f"    {tag}: {len(hits)}")
    for h in hits[:4]:
        print("     ", h[h.index("[INF]") + 6:][:150] if "[INF]" in h else h[:150])

# [2] 注入消息
injections = []
if jsonl.exists():
    for i, line in enumerate(jsonl.read_text(encoding="utf-8").splitlines()):
        try:
            m = json.loads(line)
        except json.JSONDecodeError:
            continue
        if m.get("source") == "system_injection":
            text = ""
            for c in m.get("content") or []:
                if isinstance(c, dict) and c.get("text"):
                    text = c["text"]
                    break
            has_tag = "<system-reminder>" in text
            injections.append((i, has_tag, text[:90].replace("\n", " ")))

print(f"\n[2] Injection messages  : {len(injections)} found")
for idx, has_tag, head in injections:
    tag = "tag=OK " if has_tag else "tag=MISSING"
    print(f"    idx {idx} [{tag}] {head}")

# [3] todo 状态
# 加固（2026-12-01 实弹教训）：
# - utf-8-sig 剥 BOM：write_file / 部分编辑器写出的文件带 UTF-8 BOM，裸 utf-8 解析直接崩；
# - 包裹格式兼容：正式落盘是 {"todos": [...], "updatedAt": ...}（desktop 直读契约），
#   兼容裸数组（手工夹具常见）；
# - null/缺失显式区分"从未写过"与"解析失败"，解析失败给 WARN 不整错。
def load_todos(path):
    if not path.exists():
        return None, "missing"
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
    except (json.JSONDecodeError, UnicodeDecodeError) as ex:
        return None, f"broken ({ex.__class__.__name__})"
    if isinstance(data, dict):
        return data.get("todos") or [], "ok"
    if isinstance(data, list):
        return data, "ok (bare array)"
    return None, f"unexpected shape ({type(data).__name__})"

items, todos_state = load_todos(todos_path)
if todos_state == "missing":
    print("\n[3] Final todos         : never written (todos.json absent)")
elif todos_state.startswith("broken") or todos_state.startswith("unexpected"):
    print(f"\n[3] Final todos         : UNREADABLE - {todos_state}")
    print("    WARN  - store treats this as never-written (fail-open); verify intent.")
else:
    n_pending = sum(1 for t in items if t.get("status") == "pending")
    n_prog = sum(1 for t in items if t.get("status") == "in_progress")
    n_done = sum(1 for t in items if t.get("status") == "completed")
    note = f" [{todos_state}]" if todos_state != "ok" else ""
    print(f"\n[3] Final todos{note}  : {n_pending} pending / {n_prog} in_progress / {n_done} completed")
    unfinished = n_pending + n_prog

# 判定
print("\n=== VERDICT ===")
if injections:
    tags_ok = all(t[1] for t in injections)
    print("PASS - policy TRIGGERED: injection(s) landed with system_injection source.")
    if not tags_ok:
        print("WARN  - some injection missing <system-reminder> tag (format regression).")
    if allowed:
        print("NOTE  - nudge budget path exercised: model stopped again after nudge -> allowed (StoppedAfterNudge).")
elif not assembled:
    print("FAIL  - no injection AND no assembled log: pipeline not running (old build? switch off?).")
else:
    print("NOT TRIGGERED - pipeline alive but never rejected (all stops were allowed).")
    if todos_state == "missing" or todos_state.startswith("broken") or todos_state.startswith("unexpected"):
        print("  Todos state unreadable/absent -> Allow is CORRECT (fail-open semantics).")
    elif unfinished > 0:
        print(f"  CHECK  - stop was allowed with {unfinished} unfinished item(s) on disk.")
        print("    Possible causes: nudge-budget exhausted (block limit gave up),")
        print("    model cleared list then external write raced, or policy bug.")
    else:
        print("  Todos fully cleared before stopping -> CORRECT PASS-THROUGH (natural).")
