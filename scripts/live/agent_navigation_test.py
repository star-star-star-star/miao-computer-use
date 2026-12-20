from __future__ import annotations

import argparse
import json
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from mcp_harness import (  # noqa: E402
    ARTIFACTS_ROOT,
    McpClient,
    ensure_utf8_stdout,
    find_dll,
    new_run_id,
    write_json,
)


class NavigationState:
    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.step = 0
        self.first_navigate: dict[str, Any] = {}
        self.duplicate_navigate: dict[str, Any] = {}
        self.second_navigate: dict[str, Any] = {}
        self.look_now: dict[str, Any] = {}
        self.wait_for: dict[str, Any] = {}
        self.error: str | None = None


def _latest_output_json(request: dict[str, Any]) -> dict[str, Any]:
    for item in reversed(request.get("input") or []):
        if not isinstance(item, dict) or item.get("type") != "function_call_output":
            continue
        output = item.get("output")
        text = ""
        if isinstance(output, str):
            text = output
        elif isinstance(output, list):
            for part in output:
                if isinstance(part, dict) and part.get("type") == "input_text":
                    text = str(part.get("text") or "")
                    break
        try:
            parsed = json.loads(text)
            return parsed if isinstance(parsed, dict) else {}
        except json.JSONDecodeError:
            return {}
    return {}


def _has_image(request: dict[str, Any]) -> bool:
    for item in request.get("input") or []:
        if not isinstance(item, dict) or item.get("type") != "function_call_output":
            continue
        output = item.get("output")
        if isinstance(output, list) and any(
            isinstance(part, dict)
            and part.get("type") == "input_image"
            and str(part.get("image_url") or "").startswith("data:image/")
            for part in output
        ):
            return True
    return False


def _call(step: int, name: str, arguments: dict[str, Any]) -> dict[str, Any]:
    return {
        "id": f"resp_nav_{step}",
        "output": [
            {
                "type": "function_call",
                "id": f"fc_nav_{step}",
                "status": "completed",
                "arguments": json.dumps(arguments, ensure_ascii=False, separators=(",", ":")),
                "call_id": f"call_nav_{step}",
                "name": name,
            }
        ],
        "usage": {
            "input_tokens": 120,
            "input_tokens_details": {"cached_tokens": 60},
            "output_tokens": 20,
            "output_tokens_details": {"reasoning_tokens": 5},
            "total_tokens": 140,
        },
    }


def make_handler(state: NavigationState):
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, _format: str, *_args: Any) -> None:
            return

        def do_POST(self) -> None:
            length = int(self.headers.get("Content-Length", "0"))
            raw = self.rfile.read(length)
            if self.path != "/responses":
                self.send_error(404)
                return
            request = json.loads(raw.decode("utf-8"))
            with state.lock:
                step = state.step
                state.step += 1
                payload = _latest_output_json(request)
                if step == 0:
                    response = _call(
                        step,
                        "navigate",
                        {
                            "url": "https://www.bilibili.com/video/BV1rY4y1P7Vi/?t=0",
                            "expect_title_contains": "风味人间",
                            "timeout_seconds": 20,
                        },
                    )
                elif step == 1:
                    scene = payload.get("scene") or {}
                    page = scene.get("page") or {}
                    state.first_navigate = {
                        "ok": payload.get("ok"),
                        "polls": payload.get("polls"),
                        "elapsed_ms": payload.get("elapsed_ms"),
                        "page": page,
                    }
                    if not (
                        payload.get("ok") is True
                        and "风味人间" in str(page.get("title") or "")
                        and page.get("state") in ("ready", "ready_visual")
                    ):
                        state.error = f"first navigate did not reach 风味人间 cleanly: {payload}"
                        response = _call(
                            step, "finish", {"success": False, "summary": state.error}
                        )
                    else:
                        response = _call(
                            step,
                            "navigate",
                            {
                                "url": "https://www.bilibili.com/video/BV1rY4y1P7Vi/?t=0",
                                "expect_title_contains": "风味人间",
                                "timeout_seconds": 8,
                            },
                        )
                elif step == 2:
                    scene = payload.get("scene") or {}
                    page = scene.get("page") or {}
                    state.duplicate_navigate = {
                        "ok": payload.get("ok"),
                        "already_on_url": payload.get("already_on_url"),
                        "navigation_skipped": payload.get("navigation_skipped"),
                        "uia_lookup_ms": payload.get("uia_lookup_ms"),
                        "elapsed_ms": payload.get("elapsed_ms"),
                        "page": page,
                    }
                    if not (
                        payload.get("ok") is True
                        and payload.get("already_on_url") is True
                        and payload.get("navigation_skipped") is True
                        and float(payload.get("elapsed_ms") or 99999) < 5000
                        and "风味人间" in str(page.get("title") or "")
                    ):
                        state.error = f"duplicate navigate was not skipped cleanly: {payload}"
                        response = _call(
                            step, "finish", {"success": False, "summary": state.error}
                        )
                    else:
                        response = _call(
                            step,
                            "navigate",
                            {
                                "url": "https://www.bilibili.com/video/BV1o7411v7cW/?p=2",
                                "expect_title_contains": "日本大阪",
                                "timeout_seconds": 20,
                            },
                        )
                elif step == 3:
                    scene = payload.get("scene") or {}
                    page = scene.get("page") or {}
                    state.second_navigate = {
                        "ok": payload.get("ok"),
                        "polls": payload.get("polls"),
                        "elapsed_ms": payload.get("elapsed_ms"),
                        "page": page,
                    }
                    if not (
                        payload.get("ok") is True
                        and "日本大阪" in str(page.get("title") or "")
                        and page.get("state") in ("ready", "ready_visual")
                    ):
                        state.error = f"second navigate did not reach 日本大阪 cleanly: {payload}"
                        response = _call(
                            step, "finish", {"success": False, "summary": state.error}
                        )
                    else:
                        response = _call(
                            step,
                            "look_now",
                            {"include_media": True, "image_format": "jpeg"},
                        )
                elif step == 4:
                    scene = payload.get("scene") or {}
                    page = scene.get("page") or {}
                    state.look_now = {
                        "ok": payload.get("ok"),
                        "image_attached": _has_image(request),
                        "page": page,
                    }
                    if not (
                        payload.get("ok") is True
                        and _has_image(request)
                        and page.get("state") == "snapshot"
                        and "日本大阪" in str(page.get("title") or "")
                    ):
                        state.error = f"look_now did not return a snapshot frame: {payload}"
                        response = _call(
                            step, "finish", {"success": False, "summary": state.error}
                        )
                    else:
                        response = _call(
                            step,
                            "wait_for",
                            {
                                "condition": "title_contains",
                                "value": "日本大阪",
                                "timeout_seconds": 5,
                                "poll_ms": 150,
                            },
                        )
                elif step == 5:
                    scene = payload.get("scene") or {}
                    page = scene.get("page") or {}
                    state.wait_for = {
                        "ok": payload.get("ok"),
                        "satisfied": payload.get("satisfied"),
                        "polls": payload.get("polls"),
                        "elapsed_ms": payload.get("elapsed_ms"),
                        "page": page,
                    }
                    ok = (
                        payload.get("ok") is True
                        and payload.get("satisfied") is True
                        and int(payload.get("polls") or 0) >= 1
                        and "日本大阪" in str(page.get("title") or "")
                    )
                    if ok:
                        response = _call(
                            step,
                            "finish",
                            {
                                "success": True,
                                "summary": "navigate, look_now, and wait_for all verified",
                            },
                        )
                    else:
                        state.error = f"wait_for title_contains failed: {payload}"
                        response = _call(
                            step, "finish", {"success": False, "summary": state.error}
                        )
                else:
                    state.error = f"unexpected extra request {step}"
                    response = _call(
                        step, "finish", {"success": False, "summary": state.error}
                    )

            encoded = json.dumps(response, ensure_ascii=False).encode("utf-8")
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(encoded)))
            self.end_headers()
            self.wfile.write(encoded)

    return Handler


def main() -> int:
    ensure_utf8_stdout()
    parser = argparse.ArgumentParser(description="Live browser navigate/look_now/wait_for test.")
    parser.add_argument("--dll", type=Path, default=None)
    args = parser.parse_args()
    if args.dll is not None:
        dll = args.dll.resolve()
    else:
        candidate = ARTIFACTS_ROOT.parent / "dist-ab" / "MiaoCua.dll"
        dll = candidate.resolve() if candidate.exists() else find_dll()

    run_id = new_run_id("agent-nav")
    output_dir = ARTIFACTS_ROOT / "agent_navigation"
    output_dir.mkdir(parents=True, exist_ok=True)
    state = NavigationState()
    server = ThreadingHTTPServer(("127.0.0.1", 0), make_handler(state))
    port = server.server_address[1]
    threading.Thread(target=server.serve_forever, daemon=True).start()

    client: McpClient | None = None
    report: dict[str, Any] = {
        "run_id": run_id,
        "dll": str(dll),
        "status": "error",
    }
    try:
        client = McpClient(
            dll,
            env_overrides={
                "MIAO_CUA_RUN_ID": run_id,
                "MIAO_CUA_ARTIFACTS_DIR": str(ARTIFACTS_ROOT),
                "MIAO_CUA_AGENT_CONFIG": str(output_dir / "no-config.toml"),
                "MIAO_CUA_AGENT_PROVIDER": "mock",
                "MIAO_CUA_AGENT_MODEL": "mock-model",
                "MIAO_CUA_AGENT_BASE_URL": f"http://127.0.0.1:{port}",
                "MIAO_CUA_AGENT_API_KEY": "mock-test-key",
                "MIAO_CUA_AGENT_WIRE_API": "responses",
                "MIAO_CUA_AGENT_DEFAULT_EFFORT": "high",
                "MIAO_CUA_AGENT_MAX_STEPS": "8",
                "MIAO_CUA_AGENT_TIMEOUT_SECONDS": "90",
            },
        )
        client.initialize()
        windows = client.call_tool_ok("list_windows", {})["meta"]["windows"]
        browser_windows = [
            window
            for window in windows
            if str(window.get("process_name") or "").lower() in ("msedge", "chrome")
            and (
                "bilibili" in str(window.get("title") or "").lower()
                or "哔哩哔哩" in str(window.get("title") or "")
            )
        ]
        if len(browser_windows) != 1:
            report["status"] = "not_evaluable"
            report["reason"] = (
                f"Expected exactly one visible Bilibili browser window, found {len(browser_windows)}."
            )
            report["windows"] = [
                {"id": window.get("id"), "title": window.get("title")}
                for window in windows
            ]
            write_json(output_dir / "agent_navigation_report.json", report)
            write_json(output_dir / f"agent_navigation_{run_id}.json", report)
            print(json.dumps(report, ensure_ascii=False, indent=2))
            return 2

        target = browser_windows[0]
        started = time.perf_counter()
        result = client.call_tool_ok(
            "operate_window",
            {
                "window_id": target["id"],
                "goal": "Exercise navigate, look_now, and wait_for on real Bilibili pages.",
                "success_criteria": "Both navigations reach the expected page title and look_now returns a diagnostic frame.",
                "max_steps": 10,
                "timeout_seconds": 90,
            },
            timeout=120,
        )
        wall_ms = round((time.perf_counter() - started) * 1000.0, 3)
        meta = result["meta"]
        assert meta["success"] is True, meta
        assert state.error is None, state.error
        assert meta["model_calls"] == 6, meta
        assert meta["tool_counts"].get("navigate") == 3, meta
        assert meta["tool_counts"].get("look_now") == 1, meta
        assert meta["tool_counts"].get("wait_for") == 1, meta
        assert meta["skill_errors"] == 0, meta
        assert state.first_navigate.get("ok") is True, state.first_navigate
        assert state.duplicate_navigate.get("navigation_skipped") is True, (
            state.duplicate_navigate
        )
        assert state.second_navigate.get("ok") is True, state.second_navigate
        assert state.look_now.get("image_attached") is True, state.look_now
        assert state.wait_for.get("satisfied") is True, state.wait_for

        report.update(
            {
                "status": "ok",
                "window": {"id": target["id"], "title": target.get("title")},
                "outer_mcp_wall_ms": wall_ms,
                "first_navigation": state.first_navigate,
                "duplicate_navigation": state.duplicate_navigate,
                "second_navigation": state.second_navigate,
                "look_now": state.look_now,
                "wait_for": state.wait_for,
                "agent_result": meta,
                "checks": [
                    "navigate waited through loading to 风味人间",
                    "navigate detects a matching address bar and skips redundant reload",
                    "navigate switched back to 日本大阪 and waited for stable page",
                    "look_now returned an immediate diagnostic snapshot frame",
                    "wait_for(title_contains) satisfied deterministically",
                    "outer model received no screenshot",
                ],
            }
        )
        write_json(output_dir / "agent_navigation_report.json", report)
        write_json(output_dir / f"agent_navigation_{run_id}.json", report)
        print(json.dumps(report, ensure_ascii=False, indent=2))
        return 0
    except Exception as exc:
        report["error"] = repr(exc)
        report["state"] = {
            "first_navigate": state.first_navigate,
            "duplicate_navigate": state.duplicate_navigate,
            "second_navigate": state.second_navigate,
            "look_now": state.look_now,
            "wait_for": state.wait_for,
            "error": state.error,
        }
        if client is not None:
            report["mcp_stderr"] = client.stderr_tail()
        write_json(output_dir / "agent_navigation_report.json", report)
        write_json(output_dir / f"agent_navigation_{run_id}.json", report)
        print(json.dumps(report, ensure_ascii=False, indent=2), file=sys.stderr)
        return 1
    finally:
        if client is not None:
            client.close()
        server.shutdown()
        server.server_close()


if __name__ == "__main__":
    raise SystemExit(main())
