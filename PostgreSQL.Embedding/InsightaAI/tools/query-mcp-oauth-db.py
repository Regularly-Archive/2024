"""Query/clear the MCP OAuth credential rows in insighta.db for live verification.

Usage:
  python query-mcp-oauth-db.py [server_name]           -- print row state as JSON
  python query-mcp-oauth-db.py --clear <server_name>   -- delete rows for that server

Row state JSON:
  {"row": false}                          -- no matching row / table not created yet
  {"row": true, "has_access": bool, "has_refresh": bool,
   "has_client": bool, "port": int|null}  -- matching row state
"""
import json
import os
import sqlite3
import sys

db = os.path.join(os.path.expanduser("~"), ".insighta", "insighta.db")


def main() -> None:
    args = sys.argv[1:]
    if args and args[0] == "--clear":
        if len(args) < 2:
            print(json.dumps({"error": "server_name required"}))
            sys.exit(2)
        server_name = args[1]
        if not os.path.exists(db):
            print(json.dumps({"deleted": 0}))
            return
        conn = None
        try:
            conn = sqlite3.connect(db)
            cursor = conn.execute(
                "DELETE FROM mcp_oauth_credentials WHERE server_name = ?",
                (server_name,),
            )
            conn.commit()
            print(json.dumps({"deleted": cursor.rowcount}))
        except sqlite3.OperationalError:
            # Table not created yet (pre-OAuth db) — nothing to delete.
            print(json.dumps({"deleted": 0}))
        finally:
            if conn is not None:
                conn.close()
        return

    server_name = args[0] if args else "oauth-mock"
    if not os.path.exists(db):
        print(json.dumps({"row": False}))
        return

    conn = None
    try:
        conn = sqlite3.connect(db)
        row = conn.execute(
            "SELECT access_token, refresh_token, client_id, redirect_port "
            "FROM mcp_oauth_credentials WHERE server_name = ?",
            (server_name,),
        ).fetchone()
        if row is None:
            print(json.dumps({"row": False}))
        else:
            print(json.dumps({
                "row": True,
                "has_access": bool(row[0]),
                "has_refresh": bool(row[1]),
                "has_client": bool(row[2]),
                "port": row[3],
            }))
    except sqlite3.OperationalError:
        # Table not created yet — treat as no credentials (fail closed on the check).
        print(json.dumps({"row": False}))
    finally:
        if conn is not None:
            conn.close()


if __name__ == "__main__":
    main()
