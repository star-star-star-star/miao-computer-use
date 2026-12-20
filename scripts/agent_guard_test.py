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


class GuardState:
    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.mode = "repeated_error"
        self.step = 0
        self.requests = 0
        self.finish_nudge_seen = False
        self.zoom_errors: list[str] = []


def _function_call(step: int, name: str, arguments: dict[str, Any]) -> dict[str, Any]:
    return {
        "id": f"resp_guard_{step}",
        "output": [
            {
                "type": "function_call",
                "id": f"fc_guard_{step}",
                "status": "completed",
                "arguments": json.dumps(arguments, ensure_ascii=False, separators=(",", ":")),
                "call_id": f"call_guard_{step}",
                "name": name,
            }
        ],
        "usage": {
            "input_tokens": 100,
            "input_tokens_details": {"cached_tokens": 50},
            "output_tokens": 15,
            "output_tokens_details": {"reasoning_tokens": 3},
            "total_tokens": 115,
        },
    }


def _message_response(step: int, text: str) -> dict[str, Any]:
    return {
        "id": f"resp_guard_{step}",
        "output": [
            {
                "type": "message",
                "role": "assistant",
                "content": [{"type": "output_text", "text": text}],
            }
        ],
        "usage": {
            "input_tokens": 100,
            "input_tokens_details": {"cached_tokens": 50},
            "output_tokens": 15,
            "output_tokens_details": {"reasoning_tokens": 3},
            "total_tokens": 115,
        },
    }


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


def make_handler(state: GuardState):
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
                if state.mode == "repeated_error":
                    response = _function_call(
                        step,
                        "click",
                        {"automation_id": "missingControl"},
                    )
                elif state.mode == "no_progress":
                    response = _function_call(
                        step,
                        "observe",
                        {
                            "include_screenshot": True,
                            "include_text": False,
                            "wait_for_stable": False,
                        },
                    )
                elif state.mode == "finish_nudge":
                    if step == 0:
                        response = _message_response(
                            step,
                            "The task is complete, but this response intentionally omits finish.",
                        )
                    elif step == 1:
                        state.finish_nudge_seen = (
                            "previous response contained no skill call"
                            in json.dumps(request.get("input") or [], ensure_ascii=False).lower()
                        )
                        response = _function_call(
                            step,
                            "finish",
                            {
                                "success": True,
                                "summary": "Recovered after finish-protocol nudge.",
                            },
                        )
                    else:
                        response = _function_call(
                            step,
                            "finish",
                            {"success": False, "summary": f"Unexpected finish_nudge step {step}"},
                        )
                elif state.mode == "zoom_guard":
                    if step == 0:
                        response = _function_call(step, "press_key", {"key": "Control_L+Equal"})
                    elif step in (1, 2):
                        error = payload.get("error") or {}
                        code = str(error.get("code") or "")
                        state.zoom_errors.append(code)
                        if step == 1:
                            response = _function_call(step, "press_key", {"key": "Control_L+minus"})
                        elif all(code == "browser_zoom_blocked" for code in state.zoom_errors):
                            response = _function_call(
                                step,
                                "finish",
                                {
                                    "success": True,
                                    "summary": "Zoom guard blocked both shortcuts without actuator input.",
                                },
                            )
                        else:
                            response = _function_call(
                                step,
                                "finish",
                                {"success": False, "summary": f"Unexpected zoom errors: {state.zoom_errors}"},
                            )
                    else:
                        response = _function_call(
                            step,
                            "finish",
                            {"success": False, "summary": f"Unexpected zoom_guard step {step}"},
                        )
                else:
                    response = _function_call(
                        step,
                        "finish",
                        {"success": False, "summary": f"Unknown guard mode {state.mode}"},
                    )
            payload = json.dumps(response, ensure_ascii=False).encode("utf-8")
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)

    return Handler


def main() -> int:
    ensure_utf8_stdout()
    parser = argparse.ArgumentParser(description="Deterministic Planner guardrail tests.")
    parser.add_argument("--dll", type=Path, default=None)
    args = parser.parse_args()
    dll = find_dll() if args.dll is None else args.dll.resolve()

    run_id = new_run_id("agent-guard")
    report_dir = ARTIFACTS_ROOT / "benchmarks" / run_id
    report_dir.mkdir(parents=True, exist_ok=True)
    state = GuardState()
    server = ThreadingHTTPServer(("127.0.0.1", 0), make_handler(state))
    port = server.server_address[1]
    threading.Thread(target=server.serve_forever, daemon=True).start()

    demo: DemoWindow | None = None
    client: McpClient | None = None
    report: dict[str, Any] = {
        "run_id": run_id,
        "dll": str(dll),
        "mode": "guardrails",
        "status": "error",
    }
    try:
        demo = DemoWindow(dll, duration=90, title=f"Miao Guard Test {run_id[-6:]}")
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
                "MIAO_CUA_AGENT_MAX_STEPS": "12",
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

        repeated = client.call_tool_ok(
            "operate_window",
            {
                "window_id": target["id"],
                "goal": "Repeated target error guard test.",
                "max_steps": 12,
                "timeout_seconds": 30,
            },
            timeout=45,
        )["meta"]
        assert repeated["success"] is False, repeated
        assert repeated["stop_reason"] == "repeated_error_guard", repeated
        assert repeated["model_calls"] == 3, repeated
        assert repeated["skill_errors"] == 3, repeated
        assert repeated["error_counts"].get("click:target_not_found") == 3, repeated

        with state.lock:
            state.mode = "no_progress"
            state.step = 0
        no_progress = client.call_tool_ok(
            "operate_window",
            {
                "window_id": target["id"],
                "goal": "No-progress read-only guard test.",
                "max_steps": 12,
                "timeout_seconds": 30,
            },
            timeout=45,
        )["meta"]
        assert no_progress["success"] is False, no_progress
        assert no_progress["stop_reason"] == "no_progress_guard", no_progress
        assert no_progress["model_calls"] == 4, no_progress
        assert no_progress["skill_errors"] == 0, no_progress
        assert no_progress["tool_counts"].get("observe") == 4, no_progress

        with state.lock:
            state.mode = "finish_nudge"
            state.step = 0
            state.finish_nudge_seen = False
        finish_nudge = client.call_tool_ok(
            "operate_window",
            {
                "window_id": target["id"],
                "goal": "Finish-protocol nudge test.",
                "max_steps": 6,
                "timeout_seconds": 30,
            },
            timeout=45,
        )["meta"]
        assert finish_nudge["success"] is True, finish_nudge
        assert finish_nudge["stop_reason"] == "finish", finish_nudge
        assert finish_nudge["finish_nudges"] == 1, finish_nudge
        assert finish_nudge["model_calls"] == 2, finish_nudge
        assert finish_nudge["tool_counts"].get("finish") == 1, finish_nudge
        assert finish_nudge["skill_errors"] == 0, finish_nudge
        assert state.finish_nudge_seen is True, finish_nudge
        finish_trace = [
            json.loads(line)
            for line in Path(finish_nudge["agent_trace_path"])
            .read_text(encoding="utf-8")
            .splitlines()
            if line.strip()
        ]
        assert any(
            row.get("phase") == "planner"
            and row.get("status") == "nudge"
            and row.get("reason") == "model_final_text_without_finish"
            for row in finish_trace
        ), finish_trace

        with state.lock:
            state.mode = "zoom_guard"
            state.step = 0
            state.zoom_errors = []
        zoom_guard = client.call_tool_ok(
            "operate_window",
            {
                "window_id": target["id"],
                "goal": "Zoom shortcut guard test.",
                "max_steps": 6,
                "timeout_seconds": 30,
            },
            timeout=45,
        )["meta"]
        assert zoom_guard["success"] is True, zoom_guard
        assert zoom_guard["stop_reason"] == "finish", zoom_guard
        assert zoom_guard["model_calls"] == 3, zoom_guard
        assert zoom_guard["tool_counts"].get("press_key") == 2, zoom_guard
        assert zoom_guard["skill_errors"] == 2, zoom_guard
        assert zoom_guard["error_counts"].get("press_key:browser_zoom_blocked") == 2, zoom_guard
        assert zoom_guard["finish_nudges"] == 0, zoom_guard
        assert state.zoom_errors == ["browser_zoom_blocked", "browser_zoom_blocked"], (
            state.zoom_errors
        )
        zoom_trace = [
            json.loads(line)
            for line in Path(zoom_guard["agent_trace_path"])
            .read_text(encoding="utf-8")
            .splitlines()
            if line.strip()
        ]
        zoom_rows = [
            row
            for row in zoom_trace
            if row.get("phase") == "skill" and row.get("tool") == "press_key"
        ]
        assert len(zoom_rows) == 2, zoom_rows
        assert all(row.get("actuator_calls") == 0 for row in zoom_rows), zoom_rows

        report.update(
            {
                "status": "ok",
                "repeated_error": repeated,
                "no_progress": no_progress,
                "finish_nudge": finish_nudge,
                "zoom_guard": zoom_guard,
                "checks": [
                    "same skill/error stopped on the 3rd occurrence",
                    "identical read-only scene stopped on the 4th occurrence",
                    "guards avoid consuming remaining max_steps",
                    "plain-text completion gets one finish-protocol nudge and succeeds",
                    "zoom shortcuts are blocked before any actuator input",
                    "trace and summary include guard stop reasons and error counts",
                ],
            }
        )
        write_json(report_dir / "agent_guard_report.json", report)
        print(json.dumps(report, ensure_ascii=False, indent=2))
        return 0
    except Exception as exc:
        report["error"] = repr(exc)
        if client is not None:
            report["mcp_stderr"] = client.stderr_tail()
        write_json(report_dir / "agent_guard_report.json", report)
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
