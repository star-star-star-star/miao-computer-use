from __future__ import annotations

import argparse
import json
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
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


class ReadinessState:
    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.step = 0
        self.requests = 0
        self.saw_coordinate_contract = False
        self.saw_zoom_guard_contract = False
        self.saw_skeleton_in_look_now = False
        self.wait_result: dict[str, Any] = {}
        self.crop_result: dict[str, Any] = {}
        self.click_result: dict[str, Any] = {}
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


def _call(step: int, name: str, arguments: dict[str, Any]) -> dict[str, Any]:
    return {
        "id": f"resp_readiness_{step}",
        "output": [
            {
                "type": "function_call",
                "id": f"fc_readiness_{step}",
                "status": "completed",
                "arguments": json.dumps(
                    arguments, ensure_ascii=False, separators=(",", ":")
                ),
                "call_id": f"call_readiness_{step}",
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


def _finish(step: int, success: bool, summary: str) -> dict[str, Any]:
    return _call(step, "finish", {"success": success, "summary": summary})


def make_handler(state: ReadinessState):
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
                state.requests += 1
                payload = _latest_output_json(request)
                instructions = str(request.get("instructions") or "")
                if step == 0:
                    state.saw_coordinate_contract = (
                        "pixels in the exact attached image" in instructions
                        and "region_x/region_y/region_width/region_height" in instructions
                    )
                    state.saw_zoom_guard_contract = (
                        "Zoom shortcuts (Ctrl+plus/equal" in instructions
                    )
                    response = _call(
                        step,
                        "look_now",
                        {"include_media": False, "image_format": "jpeg"},
                    )
                elif step == 1:
                    scene = payload.get("scene") or {}
                    page = scene.get("page") or {}
                    image = scene.get("image") or {}
                    visual = scene.get("visual") or {}
                    state.saw_skeleton_in_look_now = bool(
                        payload.get("ok") is True
                        and page.get("skeleton_likely") is True
                        and visual.get("skeleton_likely") is True
                        and image.get("coordinate_space") == "image_pixels"
                    )
                    response = _call(
                        step,
                        "wait_for",
                        {
                            "condition": "page_ready",
                            "stable_polls": 2,
                            "poll_ms": 150,
                            "timeout_seconds": 12,
                        },
                    )
                elif step == 2:
                    scene = payload.get("scene") or {}
                    page = scene.get("page") or {}
                    image = scene.get("image") or {}
                    visual = scene.get("visual") or {}
                    state.wait_result = {
                        "ok": payload.get("ok"),
                        "satisfied": payload.get("satisfied"),
                        "polls": payload.get("polls"),
                        "elapsed_ms": payload.get("elapsed_ms"),
                        "settled": scene.get("settled"),
                        "skeleton_likely": page.get("skeleton_likely"),
                        "rendered_content_likely": visual.get("rendered_content_likely"),
                        "image": image,
                    }
                    ok = (
                        payload.get("ok") is True
                        and payload.get("satisfied") is True
                        and int(payload.get("polls") or 0) >= 2
                        and scene.get("settled") is False
                        and page.get("skeleton_likely") is False
                        and visual.get("rendered_content_likely") is True
                        and image.get("coordinate_space") == "image_pixels"
                    )
                    if ok:
                        response = _call(
                            step,
                            "look_now",
                            {
                                "include_media": False,
                                "image_format": "jpeg",
                                "region_x": 160,
                                "region_y": 120,
                                "region_width": 220,
                                "region_height": 180,
                                "zoom": 2,
                            },
                        )
                    else:
                        state.error = f"page_ready failed skeleton readiness: {payload}"
                        response = _finish(step, False, state.error)
                elif step == 3:
                    scene = payload.get("scene") or {}
                    image = scene.get("image") or {}
                    crop = image.get("crop") or {}
                    state.crop_result = {
                        "ok": payload.get("ok"),
                        "region_inspected": payload.get("region_inspected"),
                        "image": image,
                        "visual": scene.get("visual"),
                    }
                    ok = (
                        payload.get("ok") is True
                        and payload.get("region_inspected") is True
                        and image.get("is_crop") is True
                        and image.get("coordinate_space") == "image_pixels"
                        and int(image.get("width") or 0) > 0
                        and int(image.get("height") or 0) > 0
                        and int(crop.get("width") or 0) > 0
                        and int(crop.get("height") or 0) > 0
                        and int(image.get("width") or 0) < int(image.get("full_width") or 0)
                    )
                    if ok:
                        response = _call(step, "click", {"x": 110, "y": 90})
                    else:
                        state.error = f"look_now region crop failed: {payload}"
                        response = _finish(step, False, state.error)
                elif step == 4:
                    resolved = payload.get("resolved_target") or {}
                    scene = payload.get("scene") or {}
                    image = scene.get("image") or {}
                    state.click_result = {
                        "ok": payload.get("ok"),
                        "resolved_target": resolved,
                        "post_image": image,
                    }
                    full_x = float(resolved.get("full_x") or -1)
                    full_y = float(resolved.get("full_y") or -1)
                    ok = (
                        payload.get("ok") is True
                        and resolved.get("kind") == "point"
                        and resolved.get("coordinate_space") == "crop_pixels"
                        and abs(full_x - 215.0) <= 2.0
                        and abs(full_y - 165.0) <= 2.0
                        and image.get("is_crop") is False
                    )
                    if ok:
                        response = _finish(
                            step,
                            True,
                            "skeleton readiness and cropped-coordinate mapping verified",
                        )
                    else:
                        state.error = f"crop click mapping failed: {payload}"
                        response = _finish(step, False, state.error)
                else:
                    state.error = f"unexpected extra request at step {step}"
                    response = _finish(step, False, state.error)

            encoded = json.dumps(response, ensure_ascii=False).encode("utf-8")
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(encoded)))
            self.end_headers()
            self.wfile.write(encoded)

    return Handler


def main() -> int:
    ensure_utf8_stdout()
    parser = argparse.ArgumentParser(
        description="Skeleton readiness and crop coordinate regression test."
    )
    parser.add_argument("--dll", type=Path, default=None)
    args = parser.parse_args()
    dll = find_dll() if args.dll is None else args.dll.resolve()

    run_id = new_run_id("agent-readiness")
    report_dir = ARTIFACTS_ROOT / "benchmarks" / run_id
    report_dir.mkdir(parents=True, exist_ok=True)
    state = ReadinessState()
    server = ThreadingHTTPServer(("127.0.0.1", 0), make_handler(state))
    port = server.server_address[1]
    threading.Thread(target=server.serve_forever, daemon=True).start()

    demo: DemoWindow | None = None
    client: McpClient | None = None
    report: dict[str, Any] = {
        "run_id": run_id,
        "dll": str(dll),
        "mode": "skeleton_readiness_and_region_crop",
        "status": "error",
    }
    try:
        demo = DemoWindow(
            dll,
            duration=60,
            animate_large=True,
            skeleton_ms=4000,
            title=f"Miao Readiness Test {run_id[-6:]}",
        )
        demo.start()
        client = McpClient(
            dll,
            env_overrides={
                "MIAO_CUA_RUN_ID": run_id,
                "MIAO_CUA_ARTIFACTS_DIR": str(ARTIFACTS_ROOT),
                "MIAO_CUA_AGENT_CONFIG": str(report_dir / "no-config.toml"),
                "MIAO_CUA_AGENT_PROVIDER": "mock",
                "MIAO_CUA_AGENT_MODEL": "mock-model",
                "MIAO_CUA_AGENT_BASE_URL": f"http://127.0.0.1:{port}",
                "MIAO_CUA_AGENT_API_KEY": "mock-test-key",
                "MIAO_CUA_AGENT_WIRE_API": "responses",
                "MIAO_CUA_AGENT_DEFAULT_EFFORT": "high",
                "MIAO_CUA_AGENT_MAX_STEPS": "8",
                "MIAO_CUA_AGENT_TIMEOUT_SECONDS": "30",
            },
        )
        client.initialize()
        target = None
        for _ in range(40):
            windows = client.call_tool_ok("list_windows", {})["meta"]["windows"]
            target = next(
                (window for window in windows if window["id"] == demo.payload["hwnd"]),
                None,
            )
            if target is not None:
                break
            time.sleep(0.05)
        assert target is not None, "Demo window not found."

        result = client.call_tool_ok(
            "operate_window",
            {
                "window_id": target["id"],
                "goal": "Wait for the skeleton to finish and inspect a cropped region.",
                "max_steps": 8,
                "timeout_seconds": 30,
            },
            timeout=45,
        )
        meta = result["meta"]
        assert not result["images"], "operate_window must not return screenshots."
        assert meta["success"] is True, meta
        assert state.error is None, state.error
        assert meta["model_calls"] == 5, meta
        assert meta["tool_counts"].get("look_now") == 2, meta
        assert meta["tool_counts"].get("wait_for") == 1, meta
        assert meta["tool_counts"].get("click") == 1, meta
        assert meta["skill_errors"] == 0, meta
        assert state.saw_coordinate_contract, "Planner instructions missed coordinate contract."
        assert state.saw_zoom_guard_contract, "Planner instructions missed zoom guard."
        assert state.saw_skeleton_in_look_now, "look_now did not expose skeleton metadata."
        assert state.wait_result.get("satisfied") is True, state.wait_result
        assert state.wait_result.get("settled") is False, state.wait_result
        assert state.wait_result.get("skeleton_likely") is False, state.wait_result
        assert state.wait_result.get("rendered_content_likely") is True, state.wait_result
        assert state.crop_result.get("region_inspected") is True, state.crop_result
        assert (state.crop_result.get("image") or {}).get("is_crop") is True, state.crop_result
        assert state.click_result.get("ok") is True, state.click_result

        report.update(
            {
                "status": "ok",
                "agent_result": meta,
                "wait_result": state.wait_result,
                "crop_result": state.crop_result,
                "click_result": state.click_result,
                "checks": [
                    "static loading skeleton is exposed by look_now metadata",
                    "wait_for(page_ready) does not settle on the static skeleton",
                    "content-rich animated page becomes ready without waiting for full visual stillness",
                    "look_now region crop returns image-local coordinates and crop metadata",
                    "click in crop pixels maps back to the full screenshot automatically",
                    "Planner instructions document image-pixel coordinates and zoom guard",
                ],
            }
        )
        write_json(report_dir / "agent_readiness_report.json", report)
        print(json.dumps(report, ensure_ascii=False, indent=2))
        return 0
    except Exception as exc:
        report["error"] = repr(exc)
        if client is not None:
            report["mcp_stderr"] = client.stderr_tail()
        if demo is not None:
            report["demo_stderr"] = demo.stderr_tail()
        write_json(report_dir / "agent_readiness_report.json", report)
        print(json.dumps(report, ensure_ascii=False, indent=2), file=sys.stderr)
        return 1
    finally:
        if client is not None:
            client.close()
        if demo is not None:
            demo.close()
        server.shutdown()
        server.server_close()


if __name__ == "__main__":
    raise SystemExit(main())
