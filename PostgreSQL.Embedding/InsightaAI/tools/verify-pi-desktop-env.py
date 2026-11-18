"""Verify the pi resolver/probe fix under the desktop hang environment.

Reproduces the two ingredients of the original hang (session d7f012ad3d50):
  1. PATH polluted with the desktop project's node_modules/.bin (npm-run-dev chain),
     so the project pi shim shadows the global one;
  2. Default IPC policy with stdin held open by the host (parked permission reader).

Before the fix: resolver fell through to `npm root -g`, which hung forever inheriting
the host stdin pipe -> delegate stuck "queued". After the fix: the project-layout shim
resolves directly (no npm probe), and the probe itself obeys the child stdin contract.

Usage: python tools/verify-pi-desktop-env.py [cli-command...]
  Default CLI: installed `insighta`. Pass e.g.
  `dotnet src/InsightaAI.Agent.Cli/bin/Debug/net9.0/InsightaAI.Agent.Cli.dll`
  to verify a build before updating the global tool.
"""
import json, os, subprocess, sys, threading, time

DESKTOP_BIN = r'D:\Projects\2024\PostgreSQL.Embedding\InsightaAI.Agent.Desktop\node_modules\.bin'
TASK = ('Use the delegate tool to delegate to the pi-coder subagent with exactly this task: '
        '"Reply with exactly PI-RESOLVER-FIX-OK and nothing else. Do not use any tools." '
        'Then report the subagent reply verbatim. Do not answer yourself; you must delegate.')

cli = sys.argv[1:] or ['insighta']
env = os.environ.copy()
if os.path.isdir(DESKTOP_BIN):
    env['PATH'] = DESKTOP_BIN + os.pathsep + env.get('PATH', '')
    print('PATH polluted with:', DESKTOP_BIN, flush=True)
else:
    print('WARNING: desktop .bin not found; pollution ingredient missing:', DESKTOP_BIN, flush=True)

proc = subprocess.Popen(
    cli + ['run', TASK, '--permission-policy', 'default'],
    stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
    text=True, encoding='utf-8', bufsize=1, env=env)

stderr_lines = []
def drain_stderr():
    for line in proc.stderr:
        stderr_lines.append(line.rstrip())
threading.Thread(target=drain_stderr, daemon=True).start()

def kill_tree():
    subprocess.run(['taskkill', '/PID', str(proc.pid), '/T', '/F'],
                   capture_output=True)

watchdog_hit = []
def watchdog():
    time.sleep(240)
    watchdog_hit.append(True)
    kill_tree()
threading.Thread(target=watchdog, daemon=True).start()

approvals = 0
delegate_start = delegate_end = None
delegate_is_error = None
delegate_details = None
terminal = None
session_id = None

# stdin stays open for the whole run (desktop Default behavior); we only write responses.
for line in proc.stdout:
    line = line.strip()
    if not line:
        continue
    try:
        frame = json.loads(line)
    except json.JSONDecodeError:
        continue
    t = frame.get('type') or frame.get('$type')
    if t == 'permission.request':
        approvals += 1
        resp = {'type': 'permission.response', 'id': frame['id'], 'decision': 'allowAlways'}
        proc.stdin.write(json.dumps(resp) + '\n')
        proc.stdin.flush()
        print(f"APPROVED tool={frame.get('tool')} source={frame.get('source')}", flush=True)
    elif t == 'ask.request':
        resp = {'type': 'ask.response', 'id': frame['id'], 'answer': 'yes'}
        proc.stdin.write(json.dumps(resp) + '\n')
        proc.stdin.flush()
    elif t == 'run.started':
        session_id = frame.get('sessionId')
        print('run.started session:', session_id, flush=True)
    elif t == 'agent.event':
        # Agent 事件包在信封里：{"type":"agent.event","event":{"$type":"agentToolStart",...}}
        e = frame.get('event') or {}
        et = e.get('$type')
        if et == 'agentToolStart' and e.get('toolName') == 'delegate':
            delegate_start = time.monotonic()
            print('delegate ToolStart', flush=True)
        elif et == 'agentToolEnd' and e.get('toolName') == 'delegate':
            delegate_end = time.monotonic()
            delegate_is_error = e.get('isError')
            delegate_details = e.get('details')
            print(f"delegate ToolEnd isError={delegate_is_error} "
                  f"preview={str(e.get('resultPreview'))[:160]}", flush=True)
    elif t in ('run.completed', 'run.failed'):
        terminal = t
        print(f'EVENT {t}: {json.dumps(frame, ensure_ascii=False)[:260]}', flush=True)

proc.wait()
duration = (delegate_end - delegate_start) if (delegate_start and delegate_end) else None
print('--- SUMMARY ---')
print('exit:', proc.returncode, '| terminal:', terminal, '| approvals:', approvals)
print('delegate duration (s):', round(duration, 1) if duration is not None else 'NEVER ENDED')
if delegate_details is not None:
    print('delegate details:', json.dumps(delegate_details, ensure_ascii=False)[:400])
if watchdog_hit:
    print('WATCHDOG: killed after 240s (hang reproduced)')
if stderr_lines:
    print('stderr tail:', ' | '.join(stderr_lines[-5:])[:600])

ok = (proc.returncode == 0 and terminal == 'run.completed' and not watchdog_hit
      and delegate_end is not None and delegate_is_error is False
      and duration is not None and duration < 180)
print('VERDICT:', 'PASS' if ok else 'FAIL')
sys.exit(0 if ok else 1)