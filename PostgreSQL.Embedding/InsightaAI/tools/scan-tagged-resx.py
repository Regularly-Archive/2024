import io
import os
import re
import sys

sys.stdout.reconfigure(encoding='utf-8')

root = 'src/InsightaAI.Agent.Cli'
raw = io.open(os.path.join(root, 'Resources/CliStrings.resx'), encoding='utf-8').read()
pairs = re.findall(r'<data name="([^"]+)"[^>]*>\s*<value>([^<]*)</value>', raw)
tagged = [(n, v) for n, v in pairs if re.search(r'\[(yellow|green|dim|red|white|blue|cyan)', v)]
print('tagged entries: %d / total %d' % (len(tagged), len(pairs)))

# collect cs files
cs_files = []
for dirpath, dirs, files in os.walk(root):
    dirs[:] = [d for d in dirs if d not in ('obj', 'bin')]
    for f in files:
        if f.endswith('.cs'):
            cs_files.append(os.path.join(dirpath, f))

# line index per file
lines_by_file = {}
for p in cs_files:
    text = io.open(p, encoding='utf-8-sig').read()
    lines_by_file[p] = text.splitlines()

escape_family = ('ShowInfo', 'ShowSuccess', 'ShowWarning', 'ShowError')

for n, v in tagged:
    print('=' * 70)
    print('RESOURCE %s' % n)
    print('  value : %s' % v.strip()[:110])
    hits = 0
    for p, lines in lines_by_file.items():
        for i, line in enumerate(lines):
            if ('"%s"' % n) not in line and ('CliStrings.%s' % n) not in line:
                continue
            hits += 1
            # find renderer method: look at this line and up to 2 lines back for ShowXxx(
            ctx = lines[max(0, i - 2):i + 1]
            method = '?'
            for ctxline in reversed(ctx):
                m = re.search(r'(\w+)\(\s*(CliStrings\.Format\()?\s*"?%s"?' % re.escape(n), ctxline)
                if m and m.group(1) not in ('Format', 'Get'):
                    method = m.group(1)
                    break
            flag = ' <-- ESCAPED' if any(e + '(' in line or (method in escape_family) for e in escape_family) else ''
            rel = p.replace('\\', '/')
            print('  call  : %s:%d  via %s%s' % (rel, i + 1, method, flag))
            print('          %s' % line.strip()[:120])
    if hits == 0:
        print('  call  : (no usage found)')
