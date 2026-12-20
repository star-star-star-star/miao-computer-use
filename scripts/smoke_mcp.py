from __future__ import annotations

import argparse
import json
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from mcp_harness import (  # noqa: E402
    ARTIFACTS_ROOT,
    DemoWindow,
    McpClient,
    ensure_utf8_stdout,
    find_dll,
    find_uia_element,
    image_kind,
    new_run_id,
    write_json,
)


def main() -> int:
    ensure_utf8_stdout()
    parser = argparse.ArgumentParser(description="End-to-end smoke test for Miao Computer Use MCP server.")
    parser.add_argument("--dll", type=Path, default=None)
    args = parser.parse_args()
    dll = find_dll() if args.dll is None else args.dll.resolve()
    run_id = new_run_id("smoke")
    report_directory = ARTIFACTS_ROOT / "benchmarks" / run_id
    report_directory.mkdir(parents=True, exist_ok=True)

    demo: DemoWindow | None = None
    client: McpClient | None = None
    report: dict[str, object] = {
        "run_id": run_id,
        "dll": str(dll),
        "checks": [],
    }
    try:
        demo = DemoWindow(dll, duration=90, animate=False, title=f"Miao CUA Smoke {run_id[-6:]}")
        demo.start()
        client = McpClient(
            dll,
            env_overrides={
                "MIAO_CUA_RUN_ID": run_id,
                "MIAO_CUA_ARTIFACTS_DIR": str(ARTIFACTS_ROOT),
            },
        )
        init = client.initialize()
        assert init["serverInfo"]["name"] == "miao-computer-use", init
        report["initialize"] = init
        report["checks"].append("initialize")

        tools = client.request("tools/list")["result"]["tools"]
        tool_names = {tool["name"] for tool in tools}
        required_tools = {
            "list_windows",
            "operate_window",
            "get_window_state",
            "click",
            "press_key",
            "type_text",
            "scroll",
            "drag",
            "activate_window",
            "set_value",
            "perform_secondary_action",
            "get_metrics",
            "miao_computer_use_lease_status",
            "miao_computer_use_lease_release",
        }
        missing = required_tools - tool_names
        assert not missing, f"Missing tools: {sorted(missing)}"
        report["tools"] = sorted(tool_names)
        report["checks"].append("tools/list")

        target = None
        windows_meta: dict = {}
        for _ in range(40):
            windows_meta = client.call_tool_ok("list_windows", {})["meta"]
            target = next(
                (window for window in windows_meta["windows"] if window["id"] == demo.payload["hwnd"]),
                None,
            )
            if target is not None:
                break
            time.sleep(0.1)
        assert target is not None, f"Demo window {demo.payload} not found: {windows_meta}"
        report["target_window"] = target
        report["checks"].append("list_windows")

        initial = client.call_tool_ok(
            "get_window_state",
            {
                "window_id": target["id"],
                "include_screenshot": True,
                "include_text": True,
                "image_format": "jpeg",
                "quality": 80,
                "max_width": 1280,
                "max_height": 800,
                "quiet_ms": 80,
                "timeout_ms": 1000,
            },
        )
        meta = initial["meta"]
        tree = initial["texts"][0] if initial["texts"] else ""
        assert meta.get("observation_id"), meta
        assert meta.get("screenshot_id"), meta
        assert initial["images"], "Expected an image block from get_window_state."
        mime, screenshot_bytes = initial["images"][0]
        kind = image_kind(screenshot_bytes)
        assert kind in ("jpeg", "png"), f"Unexpected screenshot bytes: {kind}"
        assert "UI Automation tree" in tree, tree[:500]
        screenshot_path = report_directory / f"initial.{kind}"
        screenshot_path.write_bytes(screenshot_bytes)
        report["initial_state"] = {
            "backend": meta.get("backend"),
            "warning": meta.get("warning"),
            "image": meta.get("image"),
            "source": meta.get("source"),
            "accessibility": meta.get("accessibility"),
            "setup_ms": meta.get("setup_ms"),
            "setup_detail": meta.get("setup_detail"),
            "total_ms": meta.get("total_ms"),
            "mime": mime,
            "image_kind": kind,
            "image_bytes": len(screenshot_bytes),
            "screenshot_path": str(screenshot_path),
        }

        button = find_uia_element(tree, automation_id="demoButton")
        assert button and button["bounds"], f"demoButton not found in UIA tree:\n{tree}"
        frame = meta["source"]["frame_bounds"]
        image = meta["image"]
        bx, by, bw, bh = button["bounds"]
        image_x = (bx + bw / 2 - frame["left"]) * image["width"] / frame["width"]
        image_y = (by + bh / 2 - frame["top"]) * image["height"] / frame["height"]

        coord_click = client.call_tool_ok(
            "click",
            {
                "window_id": target["id"],
                "screenshot_id": meta["screenshot_id"],
                "x": image_x,
                "y": image_y,
                "button": "left",
                "click_count": 1,
            },
        )
        assert coord_click["meta"].get("method") == "sendinput_mouse", coord_click["meta"]
        report["coordinate_click"] = {
            "action_ms": coord_click["meta"].get("action_ms"),
            "total_ms": coord_click["meta"].get("total_ms"),
            "screenshot_point": [round(image_x, 2), round(image_y, 2)],
        }
        report["checks"].append("coordinate_click")

        refresh_after_coord = client.call_tool_ok(
            "get_window_state",
            {
                "window_id": target["id"],
                "include_screenshot": False,
                "include_text": True,
                "quiet_ms": 80,
                "timeout_ms": 1000,
            },
        )
        tree = refresh_after_coord["texts"][0]
        assert "Clicks: 1" in tree, f"Counter did not update after coordinate click:\n{tree}"
        report["settle_after_coordinate_click"] = {
            "wait_ms": refresh_after_coord["meta"].get("wait_ms"),
            "settle_ms": refresh_after_coord["meta"].get("settle_ms"),
            "settled": refresh_after_coord["meta"].get("settled"),
            "total_ms": refresh_after_coord["meta"].get("total_ms"),
        }
        report["checks"].append("coordinate_click_refresh")

        button = find_uia_element(tree, automation_id="demoButton")
        assert button, f"demoButton not found after refresh:\n{tree}"
        element_click = client.call_tool_ok(
            "click",
            {
                "window_id": target["id"],
                "observation_id": refresh_after_coord["meta"]["observation_id"],
                "element_index": button["index"],
                "button": "left",
            },
        )
        assert element_click["meta"].get("method") in (
            "uia_invoke",
            "sendinput_element_center",
        ), element_click["meta"]
        refresh_after_element = client.call_tool_ok(
            "get_window_state",
            {
                "window_id": target["id"],
                "include_screenshot": False,
                "include_text": True,
                "quiet_ms": 80,
                "timeout_ms": 1000,
            },
        )
        tree = refresh_after_element["texts"][0]
        assert "Clicks: 2" in tree, f"Counter did not update after element click:\n{tree}"
        report["element_click"] = {
            "method": element_click["meta"].get("method"),
            "action_ms": element_click["meta"].get("action_ms"),
            "refresh_total_ms": refresh_after_element["meta"].get("total_ms"),
        }
        report["checks"].append("element_click_refresh")

        text_box = find_uia_element(tree, automation_id="demoText")
        assert text_box, f"demoText not found in UIA tree:\n{tree}"
        focus_click = client.call_tool_ok(
            "click",
            {
                "window_id": target["id"],
                "observation_id": refresh_after_element["meta"]["observation_id"],
                "element_index": text_box["index"],
            },
        )
        refresh_after_focus = client.call_tool_ok(
            "get_window_state",
            {
                "window_id": target["id"],
                "include_screenshot": False,
                "include_text": True,
                "quiet_ms": 80,
                "timeout_ms": 1000,
            },
        )
        typed_text = "hello 喵 123"
        type_result = client.call_tool_ok(
            "type_text",
            {"window_id": target["id"], "text": typed_text},
        )
        refresh_after_type = client.call_tool_ok(
            "get_window_state",
            {
                "window_id": target["id"],
                "include_screenshot": False,
                "include_text": True,
                "quiet_ms": 80,
                "timeout_ms": 1000,
            },
        )
        tree = refresh_after_type["texts"][0]
        typed_box = find_uia_element(tree, automation_id="demoText")
        assert typed_box and typed_box["value"] == typed_text, (
            f"Text box value mismatch: {typed_box}\n{tree}"
        )
        report["type_text"] = {
            "focus_method": focus_click["meta"].get("method"),
            "typed": typed_text,
            "value": typed_box["value"],
            "tokens": type_result["meta"].get("events"),
        }
        report["checks"].append("type_text")

        new_value = "set_value works"
        set_result = client.call_tool_ok(
            "set_value",
            {
                "window_id": target["id"],
                "observation_id": refresh_after_type["meta"]["observation_id"],
                "element_index": typed_box["index"],
                "value": new_value,
            },
        )
        refresh_after_set = client.call_tool_ok(
            "get_window_state",
            {
                "window_id": target["id"],
                "include_screenshot": False,
                "include_text": True,
                "quiet_ms": 80,
                "timeout_ms": 1000,
            },
        )
        tree = refresh_after_set["texts"][0]
        value_box = find_uia_element(tree, automation_id="demoText")
        assert value_box and value_box["value"] == new_value, (
            f"set_value mismatch: {value_box}\n{tree}"
        )
        report["set_value"] = {
            "method": set_result["meta"].get("method"),
            "value": value_box["value"],
        }
        report["checks"].append("set_value")

        focus_again = client.call_tool_ok(
            "click",
            {
                "window_id": target["id"],
                "observation_id": refresh_after_set["meta"]["observation_id"],
                "element_index": value_box["index"],
            },
        )
        refresh_before_key = client.call_tool_ok(
            "get_window_state",
            {
                "window_id": target["id"],
                "include_screenshot": False,
                "include_text": True,
                "quiet_ms": 80,
                "timeout_ms": 1000,
            },
        )
        key_result = client.call_tool_ok(
            "press_key",
            {"window_id": target["id"], "key": "End"},
        )
        suffix_result = client.call_tool_ok(
            "type_text",
            {"window_id": target["id"], "text": "!"},
        )
        refresh_after_key = client.call_tool_ok(
            "get_window_state",
            {
                "window_id": target["id"],
                "include_screenshot": False,
                "include_text": True,
                "quiet_ms": 80,
                "timeout_ms": 1000,
            },
        )
        tree_after_key = refresh_after_key["texts"][0]
        key_box = find_uia_element(tree_after_key, automation_id="demoText")
        assert key_box and key_box["value"] == new_value + "!", (
            f"press_key/type_text mismatch: {key_box}\n{tree_after_key}"
        )
        report["press_key"] = {
            "focus_method": focus_again["meta"].get("method"),
            "key_events": key_result["meta"].get("events"),
            "suffix_events": suffix_result["meta"].get("events"),
            "value": key_box["value"],
        }
        report["checks"].append("press_key")

        metrics = client.call_tool_ok("get_metrics", {})["meta"]
        assert metrics["metrics"]["requests"] > 0, metrics
        report["server_metrics"] = metrics["metrics"]
        report["checks"].append("get_metrics")
        report["status"] = "ok"
        write_json(report_directory / "smoke_report.json", report)
        print(json.dumps(report, ensure_ascii=False, indent=2))
        return 0
    except Exception as exc:
        report["status"] = "error"
        report["error"] = repr(exc)
        if client is not None:
            report["mcp_stderr"] = client.stderr_tail()
        if demo is not None:
            report["demo_stderr"] = demo.stderr_tail()
        write_json(report_directory / "smoke_report.json", report)
        print(json.dumps(report, ensure_ascii=False, indent=2), file=sys.stderr)
        return 1
    finally:
        if client is not None:
            client.close()
        if demo is not None:
            demo.close()


if __name__ == "__main__":
    raise SystemExit(main())
