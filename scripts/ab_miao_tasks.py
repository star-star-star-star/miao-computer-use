from __future__ import annotations

import argparse
import json
import sys
import time
from pathlib import Path
from typing import Any, Callable

sys.path.insert(0, str(Path(__file__).resolve().parent))

from mcp_harness import (  # noqa: E402
    ARTIFACTS_ROOT,
    McpClient,
    TaskWindow,
    ensure_utf8_stdout,
    find_dll,
    new_run_id,
    summarize,
    write_json,
)


def read_state(state_path: Path) -> dict[str, Any]:
    return json.loads(state_path.read_text(encoding="utf-8"))


def wait_state(
    state_path: Path,
    predicate: Callable[[dict[str, Any]], bool],
    timeout: float = 2.0,
) -> dict[str, Any]:
    deadline = time.perf_counter() + timeout
    last: dict[str, Any] = {}
    while time.perf_counter() < deadline:
        try:
            last = read_state(state_path)
            if predicate(last):
                return last
        except Exception:
            pass
        time.sleep(0.02)
    try:
        return read_state(state_path)
    except Exception:
        return last


def run_miao_tasks(
    dll: Path,
    task_meta: dict[str, Any],
    run_id: str,
    artifacts_root: Path = ARTIFACTS_ROOT,
    profile: str = "optimized",
    extra_env: dict[str, str] | None = None,
) -> dict[str, Any]:
    env_overrides = {
        "MIAO_CUA_RUN_ID": run_id,
        "MIAO_CUA_ARTIFACTS_DIR": str(artifacts_root),
        "MIAO_CUA_PROFILE": profile,
    }
    if extra_env:
        env_overrides.update(extra_env)
    client = McpClient(
        dll,
        env_overrides=env_overrides,
    )
    task_started = time.perf_counter()
    try:
        client.initialize()
        target = None
        for _ in range(40):
            windows = client.call_tool_ok("list_windows", {})["meta"]["windows"]
            target = next(
                (window for window in windows if window["id"] == task_meta["hwnd"]),
                None,
            )
            if target is not None:
                break
            time.sleep(0.05)
        if target is None:
            raise RuntimeError(f"Task window not found: {task_meta}")

        window_id = target["id"]
        state_path = Path(task_meta["state_path"])
        initial_state = wait_state(state_path, lambda _state: True)

        cold_started = time.perf_counter()
        initial = client.call_tool_ok(
            "get_window_state",
            {
                "window_id": window_id,
                "include_screenshot": True,
                "include_text": False,
                "max_width": 1280,
                "max_height": 800,
                "quiet_ms": 80,
                "timeout_ms": 1000,
            },
        )
        cold_ms = (time.perf_counter() - cold_started) * 1000.0
        initial_meta = initial["meta"]
        current_image = dict(initial_meta["image"])
        current_frame = dict(initial_meta["source"]["frame_bounds"])
        current_screenshot_id = initial_meta["screenshot_id"]

        def to_image_point(control_name: str) -> tuple[float, float]:
            control = task_meta["controls"][control_name]
            x = (
                (control["x"] - current_frame["left"])
                * current_image["width"]
                / current_frame["width"]
            )
            y = (
                (control["y"] - current_frame["top"])
                * current_image["height"]
                / current_frame["height"]
            )
            return x, y

        def refresh_screenshot() -> tuple[float, dict[str, Any]]:
            nonlocal current_image, current_frame, current_screenshot_id
            started = time.perf_counter()
            result = client.call_tool_ok(
                "get_window_state",
                {
                    "window_id": window_id,
                    "include_screenshot": True,
                    "include_text": False,
                    "max_width": 1280,
                    "max_height": 800,
                    "quiet_ms": 80,
                    "timeout_ms": 1000,
                },
            )
            elapsed_ms = (time.perf_counter() - started) * 1000.0
            meta = result["meta"]
            current_screenshot_id = meta["screenshot_id"]
            current_image = dict(meta["image"])
            current_frame = dict(meta["source"]["frame_bounds"])
            if not result["images"]:
                raise RuntimeError("Screenshot refresh returned no image.")
            return elapsed_ms, meta

        steps: list[dict[str, Any]] = []

        def observation_fields(meta: dict[str, Any]) -> dict[str, Any]:
            image = meta.get("image") or {}
            return {
                "server_total_ms": meta.get("total_ms"),
                "server_setup_ms": meta.get("setup_ms"),
                "server_capture_ms": meta.get("capture_ms"),
                "server_readback_ms": meta.get("readback_ms"),
                "server_resize_ms": meta.get("resize_ms"),
                "server_encode_ms": meta.get("encode_ms"),
                "server_wait_ms": meta.get("wait_ms"),
                "image_bytes": image.get("bytes"),
                "image_mime": image.get("mime_type"),
            }

        def click_control(control_name: str) -> None:
            image_x, image_y = to_image_point(control_name)
            started = time.perf_counter()
            result = client.call_tool_ok(
                "click",
                {
                    "window_id": window_id,
                    "screenshot_id": current_screenshot_id,
                    "x": image_x,
                    "y": image_y,
                    "button": "left",
                    "click_count": 1,
                },
            )
            action_call_ms = (time.perf_counter() - started) * 1000.0
            refresh_ms, refresh_meta = refresh_screenshot()
            steps.append(
                {
                    "op": "click",
                    "target": control_name,
                    "action_call_ms": round(action_call_ms, 3),
                    "refresh_call_ms": round(refresh_ms, 3),
                    "server_action_ms": result["meta"].get("action_ms"),
                    "server_settle_ms": refresh_meta.get("settle_ms"),
                    **observation_fields(refresh_meta),
                }
            )

        def type_text(text: str) -> None:
            started = time.perf_counter()
            result = client.call_tool_ok(
                "type_text",
                {"window_id": window_id, "text": text, "chunk_size": 128},
            )
            action_call_ms = (time.perf_counter() - started) * 1000.0
            refresh_ms, refresh_meta = refresh_screenshot()
            steps.append(
                {
                    "op": "type_text",
                    "text_length": len(text),
                    "action_call_ms": round(action_call_ms, 3),
                    "refresh_call_ms": round(refresh_ms, 3),
                    "server_action_ms": result["meta"].get("action_ms"),
                    "server_settle_ms": refresh_meta.get("settle_ms"),
                    **observation_fields(refresh_meta),
                }
            )

        def press_key(key: str) -> None:
            started = time.perf_counter()
            result = client.call_tool_ok(
                "press_key",
                {"window_id": window_id, "key": key},
            )
            action_call_ms = (time.perf_counter() - started) * 1000.0
            refresh_ms, refresh_meta = refresh_screenshot()
            steps.append(
                {
                    "op": "press_key",
                    "key": key,
                    "action_call_ms": round(action_call_ms, 3),
                    "refresh_call_ms": round(refresh_ms, 3),
                    "server_action_ms": result["meta"].get("action_ms"),
                    "server_settle_ms": refresh_meta.get("settle_ms"),
                    **observation_fields(refresh_meta),
                }
            )

        def run_task(
            name: str,
            actions: list[tuple[str, str]],
            predicate: Callable[[dict[str, Any]], bool],
        ) -> dict[str, Any]:
            step_start = len(steps)
            started = time.perf_counter()
            for op, value in actions:
                if op == "click":
                    click_control(value)
                elif op == "type":
                    type_text(value)
                elif op == "key":
                    press_key(value)
                else:
                    raise ValueError(f"Unsupported A/B action: {op}")
            duration_ms = (time.perf_counter() - started) * 1000.0
            verify_started = time.perf_counter()
            final_state = wait_state(state_path, predicate)
            verification_ms = (time.perf_counter() - verify_started) * 1000.0
            task_steps = steps[step_start:]
            return {
                "ok": predicate(final_state),
                "duration_ms": round(duration_ms, 3),
                "verification_ms": round(verification_ms, 3),
                "actions": len(task_steps),
                "steps": task_steps,
                "final_state": final_state,
            }

        tasks: dict[str, Any] = {}
        tasks["fill_and_submit"] = run_task(
            "fill_and_submit",
            [
                ("click", "nameInput"),
                ("type", "Miao Tester"),
                ("click", "emailInput"),
                ("type", "miao@example.com"),
                ("click", "expressCheck"),
                ("click", "submitButton"),
            ],
            lambda state: (
                state.get("name") == "Miao Tester"
                and state.get("email") == "miao@example.com"
                and state.get("express") is True
                and state.get("status")
                == "Status: submitted Miao Tester <miao@example.com> express=True"
                and state.get("submissions") == 1
            ),
        )
        tasks["edit_and_resubmit"] = run_task(
            "edit_and_resubmit",
            [
                ("click", "emailInput"),
                ("key", "Control_L+a"),
                ("type", "updated@example.com"),
                ("click", "expressCheck"),
                ("click", "submitButton"),
            ],
            lambda state: (
                state.get("email") == "updated@example.com"
                and state.get("express") is False
                and state.get("status")
                == "Status: submitted Miao Tester <updated@example.com> express=False"
                and state.get("submissions") == 2
            ),
        )
        tasks["search_and_select"] = run_task(
            "search_and_select",
            [
                ("click", "searchInput"),
                ("type", "Item 17"),
                ("key", "Return"),
            ],
            lambda state: state.get("selected") == "Item 17",
        )

        metrics = client.call_tool_ok("get_metrics", {})["meta"]["metrics"]
        all_steps = [step for task in tasks.values() for step in task["steps"]]
        step_totals = [
            float(step["action_call_ms"]) + float(step["refresh_call_ms"])
            for step in all_steps
        ]
        total_duration_ms = sum(float(task["duration_ms"]) for task in tasks.values())
        return {
            "plugin": "miao_computer_use",
            "run_id": run_id,
            "profile": profile,
            "target": {
                "id": window_id,
                "title": target.get("title"),
                "initial_state": initial_state,
            },
            "cold_initial_observation": {
                "client_ms": round(cold_ms, 3),
                "server_ms": initial_meta.get("total_ms"),
                "setup_ms": initial_meta.get("setup_ms"),
                "setup_detail": initial_meta.get("setup_detail"),
                "backend": initial_meta.get("backend"),
                "image": initial_meta.get("image"),
                "profile": initial_meta.get("profile"),
            },
            "tasks": tasks,
            "summary": {
                "profile": profile,
                "all_ok": all(task["ok"] for task in tasks.values()),
                "tasks": len(tasks),
                "total_duration_ms": round(total_duration_ms, 3),
                "steps": len(all_steps),
                "step_ms": summarize(step_totals),
            },
            "server_metrics": metrics,
            "elapsed_harness_ms": round((time.perf_counter() - task_started) * 1000.0, 3),
        }
    finally:
        client.close()


def main() -> int:
    ensure_utf8_stdout()
    parser = argparse.ArgumentParser(description="Run Miao Computer Use A/B tasks.")
    parser.add_argument("--dll", type=Path, default=None)
    parser.add_argument("--title", default=None)
    parser.add_argument("--duration", type=int, default=120)
    parser.add_argument("--output", type=Path, default=None)
    parser.add_argument("--profile", choices=["optimized", "baseline"], default="optimized")
    args = parser.parse_args()
    dll = find_dll() if args.dll is None else args.dll.resolve()
    run_id = new_run_id("ab-miao")
    ab_dir = ARTIFACTS_ROOT / "ab"
    ab_dir.mkdir(parents=True, exist_ok=True)
    state_path = ab_dir / f"miao_task_state_{run_id}.json"
    window = TaskWindow(
        dll,
        duration=args.duration,
        title=args.title or f"Miao AB {args.profile.title()} {run_id[-6:]}",
        state_path=state_path,
    )
    report: dict[str, Any] = {}
    try:
        window.start()
        report = run_miao_tasks(
            dll,
            window.payload,
            run_id,
            ARTIFACTS_ROOT,
            profile=args.profile,
        )
        output_path = args.output or (ab_dir / "miao_result.json")
        report["report_path"] = str(output_path)
        write_json(output_path, report)
        print(json.dumps(report, ensure_ascii=False, indent=2))
        return 0 if report["summary"]["all_ok"] else 1
    except Exception as exc:
        report = {"plugin": "miao_computer_use", "run_id": run_id, "error": repr(exc)}
        write_json(ab_dir / "miao_result.json", report)
        print(json.dumps(report, ensure_ascii=False, indent=2), file=sys.stderr)
        return 1
    finally:
        window.close()


if __name__ == "__main__":
    raise SystemExit(main())
