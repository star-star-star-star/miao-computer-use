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


class MediaMockState:
    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.step = 0
        self.before: dict[str, Any] = {}
        self.after_seek: dict[str, Any] = {}
        self.after: dict[str, Any] = {}
        self.error: str | None = None


def _latest_function_output_json(request: dict[str, Any]) -> dict[str, Any]:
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
            value = json.loads(text)
            return value if isinstance(value, dict) else {}
        except json.JSONDecodeError:
            return {}
    return {}


def _function_call(
    step: int,
    name: str,
    arguments: dict[str, Any],
) -> dict[str, Any]:
    return {
        "id": f"resp_media_{step}",
        "output": [
            {
                "type": "function_call",
                "id": f"fc_media_{step}",
                "status": "completed",
                "arguments": json.dumps(arguments, ensure_ascii=False, separators=(",", ":")),
                "call_id": f"call_media_{step}",
                "name": name,
            }
        ],
        "usage": {
            "input_tokens": 100,
            "input_tokens_details": {"cached_tokens": 50},
            "output_tokens": 20,
            "output_tokens_details": {"reasoning_tokens": 5},
            "total_tokens": 120,
        },
    }


def make_handler(state: MediaMockState):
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
                payload = _latest_function_output_json(request)
                if step == 0:
                    response = _function_call(
                        step,
                        "observe",
                        {
                            "include_screenshot": False,
                            "include_text": False,
                            "include_media": True,
                        },
                    )
                elif step == 1:
                    scene = payload.get("scene") or {}
                    media = scene.get("media") or {}
                    state.before = media
                    if (
                        media.get("adapter") != "gsmtc"
                        or not media.get("title")
                        or media.get("duration_seconds") is None
                    ):
                        state.error = f"unexpected media snapshot: {payload}"
                        response = _function_call(
                            step,
                            "finish",
                            {"success": False, "summary": state.error},
                        )
                    else:
                        response = _function_call(
                            step,
                            "media_control",
                            {
                                "action": "seek_to",
                                "position_seconds": 5,
                            },
                        )
                elif step == 2:
                    media_after_seek = payload.get("media_after") or {}
                    state.after_seek = media_after_seek
                    ok_seek = (
                        payload.get("ok") is True
                        and payload.get("verified") is True
                        and isinstance(media_after_seek.get("position_seconds"), (int, float))
                        and abs(media_after_seek["position_seconds"] - 5.0) <= 2.5
                    )
                    if ok_seek:
                        response = _function_call(
                            step,
                            "media_control",
                            {
                                "action": "prepare",
                                "paused": True,
                                "position_seconds": 0,
                            },
                        )
                    else:
                        state.error = f"media seek_to(5) did not verify: {payload}"
                        response = _function_call(
                            step,
                            "finish",
                            {"success": False, "summary": state.error},
                        )
                elif step == 3:
                    media_after = payload.get("media_after") or {}
                    state.after = media_after
                    ok = (
                        payload.get("ok") is True
                        and payload.get("verified") is True
                        and media_after.get("is_playing") is False
                        and isinstance(media_after.get("position_seconds"), (int, float))
                        and media_after["position_seconds"] <= 2.5
                    )
                    if ok:
                        response = _function_call(
                            step,
                            "finish",
                            {
                                "success": True,
                                "summary": "media adapter seeked to 5s, then paused the video at the beginning",
                            },
                        )
                    else:
                        state.error = f"media prepare did not verify: {payload}"
                        response = _function_call(
                            step,
                            "finish",
                            {"success": False, "summary": state.error},
                        )
                else:
                    state.error = f"unexpected extra model request {step}"
                    response = _function_call(
                        step,
                        "finish",
                        {"success": False, "summary": state.error},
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
    parser = argparse.ArgumentParser(description="Live GSMTC media adapter integration test.")
    parser.add_argument("--dll", type=Path, default=None)
    parser.add_argument("--title-contains", default="风味人间")
    args = parser.parse_args()
    if args.dll is not None:
        dll = args.dll.resolve()
    else:
        candidate = ARTIFACTS_ROOT.parent / "dist-ab" / "MiaoCua.dll"
        dll = candidate.resolve() if candidate.exists() else find_dll()

    run_id = new_run_id("media-adapter")
    output_dir = ARTIFACTS_ROOT / "media_adapter"
    output_dir.mkdir(parents=True, exist_ok=True)
    state = MediaMockState()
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
                "MIAO_CUA_AGENT_TIMEOUT_SECONDS": "60",
            },
        )
        client.initialize()
        windows = client.call_tool_ok("list_windows", {})["meta"]["windows"]
        matches = [
            window
            for window in windows
            if args.title_contains.lower() in str(window.get("title") or "").lower()
        ]
        if len(matches) != 1:
            report["status"] = "not_evaluable"
            report["reason"] = (
                f"Expected exactly one visible window containing {args.title_contains!r}, "
                f"found {len(matches)}."
            )
            report["windows"] = [
                {"id": window.get("id"), "title": window.get("title")}
                for window in windows
            ]
            write_json(output_dir / "media_adapter_report.json", report)
            write_json(output_dir / f"media_adapter_{run_id}.json", report)
            print(json.dumps(report, ensure_ascii=False, indent=2))
            return 2

        target = matches[0]
        started = time.perf_counter()
        result = client.call_tool_ok(
            "operate_window",
            {
                "window_id": target["id"],
                "goal": "Use the media adapter to leave the video paused at the beginning.",
                "success_criteria": "Media state is paused near position 0 seconds.",
                "max_steps": 8,
                "timeout_seconds": 60,
            },
            timeout=90,
        )
        wall_ms = round((time.perf_counter() - started) * 1000.0, 3)
        assert not result["images"], "operate_window must not return a screenshot to the outer model."
        meta = result["meta"]
        assert meta["success"] is True, meta
        assert state.error is None, state.error
        assert state.before.get("adapter") == "gsmtc", state.before
        assert abs(float(state.after_seek.get("position_seconds", 999)) - 5.0) <= 2.5, state.after_seek
        assert state.after.get("is_playing") is False, state.after
        assert float(state.after.get("position_seconds", 999)) <= 2.5, state.after
        assert meta["model_calls"] == 4, meta
        assert meta["tool_counts"].get("media_control") == 2, meta
        assert meta["auto_observations"] == 2, meta
        assert meta["skill_errors"] == 0, meta

        report.update(
            {
                "status": "ok",
                "window": {"id": target["id"], "title": target.get("title")},
                "outer_mcp_wall_ms": wall_ms,
                "media_before": state.before,
                "media_after_seek_5s": state.after_seek,
                "media_after": state.after,
                "agent_result": meta,
                "checks": [
                    "GSMTC matched the Edge Bilibili window by process and title",
                    "observe returned structured media state",
                    "media_control seek_to(5) moved and verified the timeline",
                    "media_control prepare paused and sought to the beginning",
                    "postcondition was verified via a fresh media read",
                    "outer model received no screenshot",
                ],
            }
        )
        write_json(output_dir / "media_adapter_report.json", report)
        write_json(output_dir / f"media_adapter_{run_id}.json", report)
        print(json.dumps(report, ensure_ascii=False, indent=2))
        return 0
    except Exception as exc:
        report["error"] = repr(exc)
        report["before"] = state.before
        report["after"] = state.after
        if client is not None:
            report["mcp_stderr"] = client.stderr_tail()
        write_json(output_dir / "media_adapter_report.json", report)
        write_json(output_dir / f"media_adapter_{run_id}.json", report)
        print(json.dumps(report, ensure_ascii=False, indent=2), file=sys.stderr)
        return 1
    finally:
        if client is not None:
            client.close()
        server.shutdown()
        server.server_close()


if __name__ == "__main__":
    raise SystemExit(main())
