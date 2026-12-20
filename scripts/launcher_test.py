from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any

sys.path.insert(0, str(Path(__file__).resolve().parent))

from mcp_harness import (  # noqa: E402
    ARTIFACTS_ROOT,
    ROOT,
    McpClient,
    ensure_utf8_stdout,
    new_run_id,
    write_json,
)


def main() -> int:
    ensure_utf8_stdout()
    parser = argparse.ArgumentParser(
        description="Cold-start test for the self-contained plugin MCP launcher."
    )
    parser.add_argument("--version", default="0.2.1")
    args = parser.parse_args()

    run_id = new_run_id("launcher")
    output_dir = ARTIFACTS_ROOT / "benchmarks" / run_id
    output_dir.mkdir(parents=True, exist_ok=True)
    shared_home = output_dir / "miao-home"
    plugin_root = ROOT / "plugins" / "miao-computer-use"
    report: dict[str, Any] = {
        "run_id": run_id,
        "plugin_root": str(plugin_root),
        "shared_home": str(shared_home),
        "checks": [],
        "status": "error",
    }

    client: McpClient | None = None
    try:
        client = McpClient(
            env_overrides={
                "MIAO_CUA_HOME": str(shared_home),
                "MIAO_CUA_ARTIFACTS_DIR": str(ARTIFACTS_ROOT),
                "MIAO_CUA_RUN_ID": run_id,
            },
            command=["cmd.exe", "/d", "/s", "/c", "call", "./scripts/start-mcp.cmd"],
            cwd=plugin_root,
        )
        init = client.initialize(timeout=120.0)
        assert init["serverInfo"]["name"] == "miao-computer-use", init
        report["server_info"] = init["serverInfo"]
        report["checks"].append("cold_start_initialize")

        tools = client.request("tools/list")["result"]["tools"]
        tool_names = {tool["name"] for tool in tools}
        for required in (
            "list_windows",
            "get_window_state",
            "operate_window",
            "miao_computer_use_lease_status",
            "miao_computer_use_lease_release",
        ):
            assert required in tool_names, (required, sorted(tool_names))
        report["tool_count"] = len(tool_names)
        report["checks"].append("tools_list")

        windows = client.call_tool_ok("list_windows", {})
        assert "windows" in windows["meta"], windows["meta"]
        report["checks"].append("list_windows")

        cached_exe = shared_home / "bin" / f"v{args.version}" / "MiaoCua.exe"
        assert cached_exe.is_file(), cached_exe
        report["cached_exe"] = str(cached_exe)
        report["checks"].append("auto_build_cache_created")

        report["status"] = "ok"
        write_json(output_dir / "launcher_report.json", report)
        print(json.dumps(report, ensure_ascii=False, indent=2))
        return 0
    except Exception as exc:
        report["error"] = repr(exc)
        if client is not None:
            report["mcp_stderr"] = client.stderr_tail()
        write_json(output_dir / "launcher_report.json", report)
        print(json.dumps(report, ensure_ascii=False, indent=2), file=sys.stderr)
        return 1
    finally:
        if client is not None:
            client.close()


if __name__ == "__main__":
    raise SystemExit(main())
