from __future__ import annotations

import argparse
import json
import sys
import time
from pathlib import Path
from typing import Any

sys.path.insert(0, str(Path(__file__).resolve().parent))

from mcp_harness import (  # noqa: E402
    ARTIFACTS_ROOT,
    DemoWindow,
    McpClient,
    ensure_utf8_stdout,
    find_dll,
    new_run_id,
    write_json,
)


def main() -> int:
    ensure_utf8_stdout()
    parser = argparse.ArgumentParser(description="Single-active lease regression test.")
    parser.add_argument("--dll", type=Path, default=None)
    args = parser.parse_args()
    dll = find_dll() if args.dll is None else args.dll.resolve()

    run_id = new_run_id("lease")
    output_dir = ARTIFACTS_ROOT / "benchmarks" / run_id
    output_dir.mkdir(parents=True, exist_ok=True)
    shared_home = output_dir / "miao-home"
    report: dict[str, Any] = {
        "run_id": run_id,
        "dll": str(dll),
        "checks": [],
        "status": "error",
    }

    demo: DemoWindow | None = None
    first: McpClient | None = None
    second: McpClient | None = None
    try:
        demo = DemoWindow(dll, duration=60, title=f"Miao Lease Smoke {run_id[-6:]}")
        demo.start()
        common_env = {
            "MIAO_CUA_HOME": str(shared_home),
            "MIAO_CUA_ARTIFACTS_DIR": str(ARTIFACTS_ROOT),
        }
        first = McpClient(
            dll,
            env_overrides={**common_env, "MIAO_CUA_RUN_ID": f"{run_id}-a"},
        )
        second = McpClient(
            dll,
            env_overrides={**common_env, "MIAO_CUA_RUN_ID": f"{run_id}-b"},
        )
        first.initialize()
        second.initialize()

        tool_names = {
            tool["name"] for tool in first.request("tools/list")["result"]["tools"]
        }
        assert "miao_computer_use_lease_status" in tool_names, tool_names
        assert "miao_computer_use_lease_release" in tool_names, tool_names
        report["checks"].append("lease_tools_listed")

        initial = first.call_tool_ok("miao_computer_use_lease_status", {})["meta"]
        assert initial["active"] is False, initial
        assert initial["held_by_this_process"] is False, initial
        report["checks"].append("initially_inactive")

        first.call_tool_ok("list_windows", {})
        first_status = first.call_tool_ok("miao_computer_use_lease_status", {})["meta"]
        assert first_status["active"] is True, first_status
        assert first_status["held_by_this_process"] is True, first_status
        owner_pid = first_status["owner"]["pid"]
        assert owner_pid == first.proc.pid, (owner_pid, first.proc.pid)
        report["first_owner"] = first_status
        report["checks"].append("first_client_acquires_lease")

        second_view = second.call_tool_ok("miao_computer_use_lease_status", {})["meta"]
        assert second_view["active"] is True, second_view
        assert second_view["held_by_this_process"] is False, second_view
        assert second_view["owner"]["pid"] == owner_pid, second_view
        report["second_view"] = second_view
        report["checks"].append("second_client_observes_owner")

        blocked = second.parse_tool_result(second.call_tool("list_windows", {}))
        assert blocked["is_error"] is True, blocked
        assert blocked["meta"]["error"]["code"] == "lease_busy", blocked
        assert str(owner_pid) in blocked["meta"]["error"]["message"], blocked
        report["blocked_result"] = blocked["meta"]
        report["checks"].append("second_client_blocked_with_lease_busy")

        released = first.call_tool_ok("miao_computer_use_lease_release", {})["meta"]
        assert released["ok"] is True and released["released"] is True, released
        after_release = first.call_tool_ok("miao_computer_use_lease_status", {})["meta"]
        assert after_release["active"] is False, after_release
        report["checks"].append("explicit_release_clears_lease")

        second.call_tool_ok("list_windows", {})
        second_status = second.call_tool_ok("miao_computer_use_lease_status", {})["meta"]
        assert second_status["active"] is True, second_status
        assert second_status["held_by_this_process"] is True, second_status
        assert second_status["owner"]["pid"] == second.proc.pid, second_status
        report["checks"].append("second_client_takes_over")

        second.close()
        deadline = time.monotonic() + 5.0
        while time.monotonic() < deadline:
            status_after_exit = first.call_tool_ok(
                "miao_computer_use_lease_status", {}
            )["meta"]
            if status_after_exit["active"] is False:
                break
            time.sleep(0.05)
        assert status_after_exit["active"] is False, status_after_exit
        first.call_tool_ok("list_windows", {})
        report["checks"].append("process_exit_releases_lease")

        report["status"] = "ok"
        write_json(output_dir / "lease_report.json", report)
        print(json.dumps(report, ensure_ascii=False, indent=2))
        return 0
    except Exception as exc:
        report["error"] = repr(exc)
        if first is not None:
            report["first_stderr"] = first.stderr_tail()
        if second is not None:
            report["second_stderr"] = second.stderr_tail()
        write_json(output_dir / "lease_report.json", report)
        print(json.dumps(report, ensure_ascii=False, indent=2), file=sys.stderr)
        return 1
    finally:
        if second is not None:
            second.close()
        if first is not None:
            first.close()
        if demo is not None:
            demo.close()


if __name__ == "__main__":
    raise SystemExit(main())
