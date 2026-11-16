import subprocess, time, os, json, threading, queue

cli = os.path.abspath('src/InsightaAI.Agent.Cli/bin/Debug/net9.0/InsightaAI.Agent.Cli.exe')
out_file = r'D:\Projects\2024\PostgreSQL.Embedding\InsightaAI.Agent.Desktop\docs\smoke-abort.jsonl'
task = ('Use delegate_batch to run these two tasks in parallel: '
        '1) agent_id=explorer, task=Read every .cs file in src/InsightaAI.Agent/Tools/ and summarize each one. '
        '2) agent_id=explorer, task=Read every .cs file in src/InsightaAI.LLM/ and summarize each one. '
        'After both complete, write a report.')

proc = subprocess.Popen(
    [cli, 'run', task],
    stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
    text=True, encoding='utf-8', bufsize=1, cwd=os.getcwd()
)

frames = []
q = queue.Queue()
abort_flag = threading.Event()

def reader():
    for line in proc.stdout:
        line = line.strip()
        if line:
            frames.append(line)
            q.put(line)
    q.put(None)

def allow_all_permissions():
    """Respond allow to every permission.request until abort."""
    while not abort_flag.is_set():
        try:
            line = q.get(timeout=0.5)
        except queue.Empty:
            continue
        if line is None:
            break
        try:
            obj = json.loads(line)
        except json.JSONDecodeError:
            continue
        if obj.get('type') == 'permission.request':
            req_id = obj['id']
            resp = json.dumps({'type': 'permission.response', 'id': req_id, 'decision': 'allow'})
            try:
                proc.stdin.write(resp + '\n')
                proc.stdin.flush()
            except (BrokenPipeError, OSError):
                break

t = threading.Thread(target=reader, daemon=True)
t.start()
perm_thread = threading.Thread(target=allow_all_permissions, daemon=True)
perm_thread.start()

# Wait for structured running snapshot (details with status=running)
print('Waiting for running progress snapshot with details...')
deadline = time.time() + 45
running_seen = False
while time.time() < deadline:
    time.sleep(0.5)
    for line in frames[-10:]:
        if 'agentToolProgress' in line and '"details"' in line and '"running"' in line:
            running_seen = True
            break
    if running_seen:
        break

if running_seen:
    print('Running snapshot seen, waiting 2s then aborting...')
    time.sleep(2)
else:
    print('WARNING: no running snapshot seen within deadline, aborting anyway...')

# Stop permission responder and close stdin
abort_flag.set()
time.sleep(0.5)
print('Closing stdin (abort)...')
try:
    proc.stdin.close()
except OSError:
    pass

# Collect remaining frames
try:
    proc.wait(timeout=30)
except subprocess.TimeoutExpired:
    print('WARNING: process did not exit within 30s, killing')
    proc.kill()
    proc.wait()

t.join(timeout=3)
with open(out_file, 'w', encoding='utf-8') as f:
    f.write('\n'.join(frames) + '\n')

print(f'ExitCode: {proc.returncode}, Frames: {len(frames)}')
aborted = [l for l in frames if '"aborted"' in l]
cancelled = [l for l in frames if 'run.cancelled' in l]
print(f'Aborted frames: {len(aborted)}, run.cancelled: {len(cancelled)}')
if not aborted and not cancelled:
    print('NOTE: cancellation may not propagate through nested LLM calls (known limitation)')
    if frames:
        last = json.loads(frames[-1])
        print('Last frame type:', last.get('type', '?'))