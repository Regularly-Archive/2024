import json, subprocess, sys, threading, time

CLI = r'src\InsightaAI.Agent.Cli\bin\Debug\net9.0\InsightaAI.Agent.Cli.dll'
TASK = ('Use the delegate tool to delegate to the explorer subagent: have it use glob to count '
        '.cs files under src/InsightaAI.Agents.Subagents (pattern **/*.cs), then report the count. '
        'Do not do the counting yourself; you must delegate.')

proc = subprocess.Popen(
    ['dotnet', CLI, 'run', TASK, '--permission-policy', 'default'],
    stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
    text=True, encoding='utf-8', bufsize=1)

tagged, untagged = [], []
completed = None

def watchdog():
    time.sleep(110)
    proc.kill()

threading.Thread(target=watchdog, daemon=True).start()

for line in proc.stdout:
    line = line.strip()
    if not line:
        continue
    try:
        frame = json.loads(line)
    except json.JSONDecodeError:
        continue
    t = frame.get('type')
    if t == 'permission.request':
        src = frame.get('source')
        (tagged if src else untagged).append(frame)
        resp = {'type': 'permission.response', 'id': frame['id'], 'decision': 'allow'}
        proc.stdin.write(json.dumps(resp) + '\n')
        proc.stdin.flush()
        print(f"APPROVED tool={frame.get('tool')} source={src} inv={frame.get('invocationId')}", flush=True)
    elif t == 'ask.request':
        resp = {'type': 'ask.response', 'id': frame['id'], 'answer': 'yes'}
        proc.stdin.write(json.dumps(resp) + '\n')
        proc.stdin.flush()
        print(f"ANSWERED ask source={frame.get('source')}", flush=True)
    elif t in ('run.started', 'run.completed', 'run.failed'):
        completed = t
        print(f"EVENT {t}: {json.dumps(frame, ensure_ascii=False)[:260]}", flush=True)

proc.wait()
err = proc.stderr.read()
print('--- SUMMARY ---')
print('exit:', proc.returncode, '| terminal event:', completed)
print('tagged approvals:', len(tagged), '| untagged approvals:', len(untagged))
for f in tagged:
    print('  ', f.get('source'), '|', f.get('invocationId'), '|', f.get('tool'))
ok = (proc.returncode == 0 and completed == 'run.completed'
      and len(tagged) >= 1 and all(f.get('invocationId') for f in tagged)
      and all(str(f.get('source', '')).startswith('subagent:') for f in tagged))
print('VERDICT:', 'PASS' if ok else 'FAIL')
if err.strip():
    print('stderr:', err[:600])
sys.exit(0 if ok else 1)