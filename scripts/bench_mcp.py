from __future__ import annotations

import argparse
import json
import re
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
    find_uia_element,
    new_run_id,
    summarize,
    write_json,
)


def find_demo_window(client: McpClient, hwnd: int) -> dict[str, Any]:
    for _ in range(40):
        windows = client.call_tool_ok("list_windows", {})["meta"]["windows"]
        target = next((window for window in windows if window["id"] == hwnd), None)
        if target is not None:
            return target
        time.sleep(0.1)
    raise RuntimeError(f"Demo window 0x{hwnd:X} was not found by list_windows.")


def measure_state_calls(
    client: McpClient,
    target: dict[str, Any],
    *,
    iterations: int,
    arguments: dict[str, Any],
) -> dict[str, Any]:
    client_roundtrip: list[float] = []
    client_meta_total: list[float] = []
    wait_ms: list[float] = []
    settle_ms: list[float] = []
    setup_ms: list[float] = []
    capture_ms: list[float] = []
    readback_ms: list[float] = []
    resize_ms: list[float] = []
    encode_ms: list[float] = []
    frame_age_ms: list[float] = []
    image_bytes: list[float] = []
    backends: set[str] = set()
    warnings: set[str] = set()
    counters = {"with_image": 0}

    for _ in range(iterations):
        call_args = {"window_id": target["id"], **arguments}
        started = time.perf_counter()
        result = client.call_tool_ok("get_window_state", call_args)
        elapsed_ms = (time.perf_counter() - started) * 1000.0
        meta = result["meta"]
        client_roundtrip.append(elapsed_ms)
        if meta.get("total_ms") is not None:
            client_meta_total.append(float(meta["total_ms"]))
        for destination, key in (
            (wait_ms, "wait_ms"),
            (settle_ms, "settle_ms"),
            (setup_ms, "setup_ms"),
            (capture_ms, "capture_ms"),
            (readback_ms, "readback_ms"),
            (resize_ms, "resize_ms"),
            (encode_ms, "encode_ms"),
            (frame_age_ms, "frame_age_ms"),
        ):
            value = meta.get(key)
            if value is not None:
                destination.append(float(value))
        if meta.get("image", {}).get("bytes") is not None:
            image_bytes.append(float(meta["image"]["bytes"]))
        if meta.get("backend"):
            backends.add(str(meta["backend"]))
        if meta.get("warning"):
            warnings.add(str(meta["warning"]))
        if result["images"]:
            counters["with_image"] += 1

    return {
        "iterations": iterations,
        "client_roundtrip_ms": summarize(client_roundtrip),
        "server_total_ms": summarize(client_meta_total),
        "wait_ms": summarize(wait_ms),
        "settle_ms": summarize(settle_ms),
        "setup_ms": summarize(setup_ms),
        "capture_ms": summarize(capture_ms),
        "readback_ms": summarize(readback_ms),
        "resize_ms": summarize(resize_ms),
        "encode_ms": summarize(encode_ms),
        "frame_age_ms": summarize(frame_age_ms),
        "image_bytes": summarize(image_bytes),
        "backends": sorted(backends),
        "warnings": sorted(warnings),
        "images_returned": counters["with_image"],
    }


def measure_list_windows(client: McpClient, iterations: int) -> dict[str, Any]:
    timings: list[float] = []
    server_timings: list[float] = []
    for _ in range(iterations):
        started = time.perf_counter()
        result = client.call_tool_ok("list_windows", {})
        timings.append((time.perf_counter() - started) * 1000.0)
        if result["meta"].get("total_ms") is not None:
            server_timings.append(float(result["meta"]["total_ms"]))
    return {
        "iterations": iterations,
        "client_roundtrip_ms": summarize(timings),
        "server_total_ms": summarize(server_timings),
    }


def measure_action_loop(
    client: McpClient,
    target: dict[str, Any],
    *,
    iterations: int,
    quiet_ms: int,
    timeout_ms: int,
) -> dict[str, Any]:
    initial = client.call_tool_ok(
        "get_window_state",
        {
            "window_id": target["id"],
            "include_screenshot": False,
            "include_text": True,
            "max_tree_nodes": 300,
        },
    )
    tree = initial["texts"][0]
    counter_match = None
    for line in tree.splitlines():
        if "id=counterLabel" in line:
            counter_match = re.search(r"Clicks:\s*(\d+)", line)
            break
    starting_counter = int(counter_match.group(1)) if counter_match else 0
    observation_id = initial["meta"]["observation_id"]
    click_total: list[float] = []
    refresh_total: list[float] = []
    loop_total: list[float] = []
    action_server_ms: list[float] = []
    settle_ms: list[float] = []
    wait_ms: list[float] = []
    counter = 0
    methods: set[str] = set()

    for _ in range(iterations):
        button = find_uia_element(tree, automation_id="demoButton")
        if button is None:
            raise RuntimeError(f"demoButton not found in UIA tree:\n{tree}")
        loop_started = time.perf_counter()
        click_started = time.perf_counter()
        click_result = client.call_tool_ok(
            "click",
            {
                "window_id": target["id"],
                "observation_id": observation_id,
                "element_index": button["index"],
                "button": "left",
            },
        )
        click_ms = (time.perf_counter() - click_started) * 1000.0
        click_meta = click_result["meta"]
        if click_meta.get("method"):
            methods.add(str(click_meta["method"]))
        if click_meta.get("action_ms") is not None:
            action_server_ms.append(float(click_meta["action_ms"]))
        click_total.append(click_ms)

        refresh_started = time.perf_counter()
        refresh_result = client.call_tool_ok(
            "get_window_state",
            {
                "window_id": target["id"],
                "include_screenshot": False,
                "include_text": True,
                "quiet_ms": quiet_ms,
                "timeout_ms": timeout_ms,
                "max_tree_nodes": 300,
            },
        )
        refresh_ms = (time.perf_counter() - refresh_started) * 1000.0
        refresh_total.append(refresh_ms)
        loop_total.append((time.perf_counter() - loop_started) * 1000.0)
        counter += 1
        refresh_meta = refresh_result["meta"]
        if refresh_meta.get("settle_ms") is not None:
            settle_ms.append(float(refresh_meta["settle_ms"]))
        if refresh_meta.get("wait_ms") is not None:
            wait_ms.append(float(refresh_meta["wait_ms"]))
        tree = refresh_result["texts"][0]
        observation_id = refresh_meta["observation_id"]
        expected_counter = starting_counter + counter
        if f"Clicks: {expected_counter}" not in tree:
            raise RuntimeError(f"Counter did not reach {expected_counter}:\n{tree}")

    return {
        "iterations": iterations,
        "starting_counter": starting_counter,
        "ending_counter": starting_counter + iterations,
        "quiet_ms": quiet_ms,
        "timeout_ms": timeout_ms,
        "click_roundtrip_ms": summarize(click_total),
        "refresh_roundtrip_ms": summarize(refresh_total),
        "action_to_settled_state_ms": summarize(loop_total),
        "server_action_ms": summarize(action_server_ms),
        "server_settle_ms": summarize(settle_ms),
        "server_wait_ms": summarize(wait_ms),
        "methods": sorted(methods),
    }


def measure_coordinate_action_screenshot_loop(
    client: McpClient,
    target: dict[str, Any],
    *,
    iterations: int,
    quiet_ms: int,
    timeout_ms: int,
) -> dict[str, Any]:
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
            "max_tree_nodes": 300,
        },
    )
    meta = initial["meta"]
    tree = initial["texts"][0]
    counter_match = None
    for line in tree.splitlines():
        if "id=counterLabel" in line:
            counter_match = re.search(r"Clicks:\s*(\d+)", line)
            break
    starting_counter = int(counter_match.group(1)) if counter_match else 0
    button = find_uia_element(tree, automation_id="demoButton")
    if button is None or not button["bounds"]:
        raise RuntimeError(f"demoButton not found in UIA tree:\n{tree}")
    frame = meta["source"]["frame_bounds"]
    image = meta["image"]
    bx, by, bw, bh = button["bounds"]
    image_x = (bx + bw / 2 - frame["left"]) * image["width"] / frame["width"]
    image_y = (by + bh / 2 - frame["top"]) * image["height"] / frame["height"]
    screenshot_id = meta["screenshot_id"]

    click_total: list[float] = []
    refresh_total: list[float] = []
    loop_total: list[float] = []
    action_server_ms: list[float] = []
    settle_ms: list[float] = []
    wait_ms: list[float] = []
    encode_ms: list[float] = []
    methods: set[str] = set()

    for _ in range(iterations):
        loop_started = time.perf_counter()
        click_started = time.perf_counter()
        click_result = client.call_tool_ok(
            "click",
            {
                "window_id": target["id"],
                "screenshot_id": screenshot_id,
                "x": image_x,
                "y": image_y,
                "button": "left",
            },
        )
        click_total.append((time.perf_counter() - click_started) * 1000.0)
        click_meta = click_result["meta"]
        if click_meta.get("method"):
            methods.add(str(click_meta["method"]))
        if click_meta.get("action_ms") is not None:
            action_server_ms.append(float(click_meta["action_ms"]))

        refresh_started = time.perf_counter()
        refresh_result = client.call_tool_ok(
            "get_window_state",
            {
                "window_id": target["id"],
                "include_screenshot": True,
                "include_text": False,
                "image_format": "jpeg",
                "quality": 80,
                "max_width": 1280,
                "max_height": 800,
                "quiet_ms": quiet_ms,
                "timeout_ms": timeout_ms,
            },
        )
        refresh_total.append((time.perf_counter() - refresh_started) * 1000.0)
        loop_total.append((time.perf_counter() - loop_started) * 1000.0)
        refresh_meta = refresh_result["meta"]
        if refresh_meta.get("settle_ms") is not None:
            settle_ms.append(float(refresh_meta["settle_ms"]))
        if refresh_meta.get("wait_ms") is not None:
            wait_ms.append(float(refresh_meta["wait_ms"]))
        if refresh_meta.get("encode_ms") is not None:
            encode_ms.append(float(refresh_meta["encode_ms"]))
        if not refresh_result["images"]:
            raise RuntimeError("Screenshot refresh returned no image.")
        screenshot_id = refresh_meta["screenshot_id"]

    verification = client.call_tool_ok(
        "get_window_state",
        {
            "window_id": target["id"],
            "include_screenshot": False,
            "include_text": True,
            "max_tree_nodes": 300,
        },
    )
    tree = verification["texts"][0]
    expected_counter = starting_counter + iterations
    if f"Clicks: {expected_counter}" not in tree:
        raise RuntimeError(f"Counter did not reach {expected_counter}:\n{tree}")

    return {
        "iterations": iterations,
        "starting_counter": starting_counter,
        "ending_counter": expected_counter,
        "quiet_ms": quiet_ms,
        "timeout_ms": timeout_ms,
        "click_roundtrip_ms": summarize(click_total),
        "refresh_roundtrip_ms": summarize(refresh_total),
        "action_to_settled_screenshot_ms": summarize(loop_total),
        "server_action_ms": summarize(action_server_ms),
        "server_settle_ms": summarize(settle_ms),
        "server_wait_ms": summarize(wait_ms),
        "server_encode_ms": summarize(encode_ms),
        "methods": sorted(methods),
    }


def main() -> int:
    ensure_utf8_stdout()
    parser = argparse.ArgumentParser(description="Latency benchmark for Miao Computer Use MCP server.")
    parser.add_argument("--dll", type=Path, default=None)
    parser.add_argument("--iterations", type=int, default=25)
    parser.add_argument("--action-iterations", type=int, default=12)
    parser.add_argument("--quiet-ms", type=int, default=80)
    parser.add_argument("--timeout-ms", type=int, default=1000)
    parser.add_argument("--width", type=int, default=640)
    parser.add_argument("--height", type=int, default=420)
    args = parser.parse_args()
    dll = find_dll() if args.dll is None else args.dll.resolve()
    run_id = new_run_id("bench")
    report_directory = ARTIFACTS_ROOT / "benchmarks" / run_id
    report_directory.mkdir(parents=True, exist_ok=True)

    demo: DemoWindow | None = None
    client: McpClient | None = None
    report: dict[str, Any] = {
        "run_id": run_id,
        "dll": str(dll),
        "iterations": args.iterations,
        "action_iterations": args.action_iterations,
        "quiet_ms": args.quiet_ms,
        "demo_width": args.width,
        "demo_height": args.height,
    }

    try:
        demo = DemoWindow(
            dll,
            duration=120,
            animate=False,
            title=f"Miao CUA Bench {run_id[-6:]}",
            width=args.width,
            height=args.height,
        )
        demo.start()
        client = McpClient(
            dll,
            env_overrides={
                "MIAO_CUA_RUN_ID": run_id,
                "MIAO_CUA_ARTIFACTS_DIR": str(ARTIFACTS_ROOT),
            },
        )
        client.initialize()
        target = find_demo_window(client, demo.payload["hwnd"])
        report["target_window"] = {
            "id": target["id"],
            "title": target["title"],
            "bounds": target["bounds"],
            "dpi": target.get("dpi"),
        }

        cold_started = time.perf_counter()
        cold = client.call_tool_ok(
            "get_window_state",
            {
                "window_id": target["id"],
                "include_screenshot": True,
                "include_text": False,
                "image_format": "jpeg",
                "quality": 80,
                "max_width": 1280,
                "max_height": 800,
            },
        )
        cold_ms = (time.perf_counter() - cold_started) * 1000.0
        report["cold_first_observation"] = {
            "client_roundtrip_ms": round(cold_ms, 3),
            "server_total_ms": cold["meta"].get("total_ms"),
            "backend": cold["meta"].get("backend"),
            "warning": cold["meta"].get("warning"),
            "setup_ms": cold["meta"].get("setup_ms"),
            "setup_detail": cold["meta"].get("setup_detail"),
        }

        for _ in range(5):
            client.call_tool_ok(
                "get_window_state",
                {
                    "window_id": target["id"],
                    "include_screenshot": True,
                    "include_text": False,
                    "image_format": "jpeg",
                    "quality": 80,
                    "max_width": 1280,
                    "max_height": 800,
                },
            )

        report["cases"] = {}
        report["cases"]["list_windows"] = measure_list_windows(client, args.iterations)
        report["cases"]["state_cached_jpeg"] = measure_state_calls(
            client,
            target,
            iterations=args.iterations,
            arguments={
                "include_screenshot": True,
                "include_text": False,
                "image_format": "jpeg",
                "quality": 80,
                "max_width": 1280,
                "max_height": 800,
            },
        )
        report["cases"]["state_resized_jpeg"] = measure_state_calls(
            client,
            target,
            iterations=max(5, args.iterations // 2),
            arguments={
                "include_screenshot": True,
                "include_text": False,
                "image_format": "jpeg",
                "quality": 80,
                "max_width": 512,
                "max_height": 320,
            },
        )
        report["cases"]["state_cached_png"] = measure_state_calls(
            client,
            target,
            iterations=max(5, args.iterations // 2),
            arguments={
                "include_screenshot": True,
                "include_text": False,
                "image_format": "png",
                "max_width": 1280,
                "max_height": 800,
            },
        )
        report["cases"]["state_uia_only"] = measure_state_calls(
            client,
            target,
            iterations=args.iterations,
            arguments={
                "include_screenshot": False,
                "include_text": True,
                "max_tree_nodes": 300,
            },
        )
        report["cases"]["state_screenshot_and_uia"] = measure_state_calls(
            client,
            target,
            iterations=max(5, args.iterations // 2),
            arguments={
                "include_screenshot": True,
                "include_text": True,
                "image_format": "jpeg",
                "quality": 80,
                "max_width": 1280,
                "max_height": 800,
                "max_tree_nodes": 300,
            },
        )
        report["cases"]["action_click_then_settle"] = measure_action_loop(
            client,
            target,
            iterations=args.action_iterations,
            quiet_ms=args.quiet_ms,
            timeout_ms=args.timeout_ms,
        )
        report["cases"]["action_coordinate_then_screenshot"] = measure_coordinate_action_screenshot_loop(
            client,
            target,
            iterations=args.action_iterations,
            quiet_ms=args.quiet_ms,
            timeout_ms=args.timeout_ms,
        )

        demo.close()
        demo = None

        animated = DemoWindow(
            dll,
            duration=90,
            animate=True,
            title=f"Miao CUA Fresh {run_id[-6:]}",
            width=args.width,
            height=args.height,
        )
        animated.start()
        demo = animated
        animated_target = find_demo_window(client, animated.payload["hwnd"])
        animated_warm = client.call_tool_ok(
            "get_window_state",
            {
                "window_id": animated_target["id"],
                "include_screenshot": True,
                "include_text": False,
                "image_format": "jpeg",
                "quality": 80,
                "max_width": 1280,
                "max_height": 800,
                "timeout_ms": 1000,
            },
        )
        report["animated_cold"] = {
            "server_total_ms": animated_warm["meta"].get("total_ms"),
            "backend": animated_warm["meta"].get("backend"),
            "warning": animated_warm["meta"].get("warning"),
            "setup_ms": animated_warm["meta"].get("setup_ms"),
            "setup_detail": animated_warm["meta"].get("setup_detail"),
        }
        for _ in range(5):
            client.call_tool_ok(
                "get_window_state",
                {
                    "window_id": animated_target["id"],
                    "include_screenshot": True,
                    "include_text": False,
                    "force_fresh": True,
                    "image_format": "jpeg",
                    "quality": 80,
                    "max_width": 1280,
                    "max_height": 800,
                    "timeout_ms": 1000,
                },
            )
        report["cases"]["state_fresh_jpeg_animated"] = measure_state_calls(
            client,
            animated_target,
            iterations=args.iterations,
            arguments={
                "include_screenshot": True,
                "include_text": False,
                "force_fresh": True,
                "image_format": "jpeg",
                "quality": 80,
                "max_width": 1280,
                "max_height": 800,
                "timeout_ms": 1000,
            },
        )

        metrics = client.call_tool_ok("get_metrics", {})["meta"]
        report["server_metrics"] = metrics["metrics"]
        report["status"] = "ok"
        report["report_path"] = str(report_directory / "benchmark_report.json")
        write_json(report_directory / "benchmark_report.json", report)
        print(json.dumps(report, ensure_ascii=False, indent=2))
        return 0
    except Exception as exc:
        report["status"] = "error"
        report["error"] = repr(exc)
        if client is not None:
            report["mcp_stderr"] = client.stderr_tail()
        if demo is not None:
            report["demo_stderr"] = demo.stderr_tail()
        write_json(report_directory / "benchmark_report.json", report)
        print(json.dumps(report, ensure_ascii=False, indent=2), file=sys.stderr)
        return 1
    finally:
        if client is not None:
            client.close()
        if demo is not None:
            demo.close()


if __name__ == "__main__":
    raise SystemExit(main())
