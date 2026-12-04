#!/usr/bin/env python3
"""P5 一次性迁移：删除 memory_entries 的 legacy `project` 列。

背景：ProjectId/ProjectName 双列已接管项目绑定，legacy `project` 列退役。
项目列 DROP 属一次性运维操作，不进运行时代码（EnsureSchema 只加列不删列）。

用法：
    python tools/migrate-drop-legacy-project-column.py           # 执行
    python tools/migrate-drop-legacy-project-column.py --check   # 仅检查不执行

- 目标库默认 ~/.insighta/memories/memories.db，可用 --db 覆盖（迁移测试库等）。
- 幂等：列不存在时跳过。
- 需要 SQLite >= 3.35（python 3.11+ 内置版本均满足）。
"""
import argparse
import os
import sqlite3
import sys

DEFAULT_DB = os.path.join(
    os.path.expanduser("~"), ".insighta", "memories", "memories.db")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--db", default=DEFAULT_DB, help="sqlite db path")
    parser.add_argument("--check", action="store_true", help="check only")
    args = parser.parse_args()

    if not os.path.exists(args.db):
        print(f"db not found: {args.db}")
        return 1

    conn = sqlite3.connect(args.db)
    try:
        columns = [row[1] for row in conn.execute(
            "PRAGMA table_info(memory_entries)")]
        if "project" not in columns:
            print("already migrated: no legacy 'project' column")
            return 0

        if args.check:
            print(f"would DROP COLUMN project from memory_entries ({args.db})")
            return 0

        # 迁移前备份 db 文件（含 -wal/-shm 时提示先关库）
        backup = args.db + ".pre-drop-project.bak"
        conn.close()
        import shutil
        shutil.copy2(args.db, backup)
        print(f"backup: {backup}")

        conn = sqlite3.connect(args.db)
        # SQLite 要求先删引用列的索引，否则 ALTER TABLE DROP COLUMN 直接报错：
        # "error in index idx_memory_team after drop column: no such column: project"
        conn.execute("DROP INDEX IF EXISTS idx_memory_team;")
        conn.execute("ALTER TABLE memory_entries DROP COLUMN project;")
        conn.execute("""
            CREATE INDEX IF NOT EXISTS idx_memory_team
            ON memory_entries (project_id, scope, updated_at DESC);
        """)
        conn.commit()
        columns = [row[1] for row in conn.execute(
            "PRAGMA table_info(memory_entries)")]
        assert "project" not in columns
        print(f"dropped column 'project' ({args.db})")
        return 0
    except sqlite3.OperationalError as exc:
        print(f"sqlite error: {exc}")
        return 1
    finally:
        conn.close()


if __name__ == "__main__":
    sys.exit(main())
