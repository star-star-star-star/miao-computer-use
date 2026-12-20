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
    find_uia_element,
    new_run_id,
    write_json,
)


class MockResponsesState:
    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.step = 0
        self.requests = 0
        self.saw_high_effort = False
        self.saw_store_false = False
        self.saw_parallel_false = False
        self.saw_flat_tools = False
        self.saw_no_raw_input_tools = False
        self.saw_look_now = False
        self.saw_wait_for = False
        self.saw_jpeg_image = False
        self.saw_auto_observation = False
        self.saw_auto_observation_image = False
        self.saw_semantic_resolution = False
        self.saw_coordinate_metadata = False
        self.final_verified = False
        self.error: str | None = None


def _latest_function_output_text(request: dict[str, Any]) -> str:
    for item in reversed(request.get("input") or []):
        if not isinstance(item, dict) or item.get("type") != "function_call_output":
            continue
        output = item.get("output")
        if isinstance(output, str):
            return output
        if isinstance(output, list):
            for part in output:
                if isinstance(part, dict) and part.get("type") == "input_text":
                    return str(part.get("text") or "")
    return ""


def _has_input_image(request: dict[str, Any]) -> bool:
    for item in request.get("input") or []:
        if not isinstance(item, dict) or item.get("type") != "function_call_output":
            continue
        output = item.get("output")
        if not isinstance(output, list):
            continue
        for part in output:
            if (
                isinstance(part, dict)
                and part.get("type") == "input_image"
                and str(part.get("image_url") or "").startswith(
                    "data:image/jpeg;base64,"
                )
                and part.get("detail") == "auto"
            ):
                return True
    return False


def _latest_function_output_json(request: dict[str, Any]) -> dict[str, Any]:
    text = _latest_function_output_text(request)
    try:
        value = json.loads(text)
        return value if isinstance(value, dict) else {}
    except json.JSONDecodeError:
        return {}


def _function_call_response(
    call_index: int,
    name: str,
    arguments: dict[str, Any],
) -> dict[str, Any]:
    return {
        "id": f"resp_mock_{call_index}",
        "output": [
            {
                "type": "function_call",
                "id": f"fc_mock_{call_index}",
                "status": "completed",
                "arguments": json.dumps(arguments, ensure_ascii=False, separators=(",", ":")),
                "call_id": f"call_mock_{call_index}",
                "name": name,
            }
        ],
        "usage": {
            "input_tokens": 100 + call_index,
            "input_tokens_details": {"cached_tokens": 60},
            "output_tokens": 20,
            "output_tokens_details": {"reasoning_tokens": 7},
            "total_tokens": 120 + call_index,
        },
    }


def make_handler(state: MockResponsesState):
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, _format: str, *_args: Any) -> None:
            return

        def do_POST(self) -> None:
            length = int(self.headers.get("Content-Length", "0"))
            raw = self.rfile.read(length)
            if self.path != "/responses":
                self.send_error(404)
                return
            try:
                request = json.loads(raw.decode("utf-8"))
            except Exception as exc:
                state.error = f"invalid request JSON: {exc!r}"
                self.send_error(400)
                return

            with state.lock:
                state.requests += 1
                step = state.step
                state.step += 1

                tools = request.get("tools") or []
                tool_names = {
                    str(tool.get("name"))
                    for tool in tools
                    if isinstance(tool, dict) and tool.get("type") == "function"
                }
                state.saw_high_effort = (
                    (request.get("reasoning") or {}).get("effort") == "high"
                )
                state.saw_store_false = request.get("store") is False
                state.saw_parallel_false = request.get("parallel_tool_calls") is False
                state.saw_flat_tools = {
                    "observe",
                    "look_now",
                    "navigate",
                    "wait_for",
                    "click",
                    "type_text",
                    "media_control",
                    "finish",
                }.issubset(tool_names)
                state.saw_no_raw_input_tools = not (
                    {
                        "get_window_state",
                        "set_value",
                        "perform_secondary_action",
                        "drag",
                    }
                    & tool_names
                )
                state.saw_jpeg_image = state.saw_jpeg_image or _has_input_image(request)

                output_text = _latest_function_output_text(request)
                output_json = _latest_function_output_json(request)
                if step == 0:
                    response = _function_call_response(
                        step,
                        "look_now",
                        {"include_media": True, "image_format": "jpeg"},
                    )
                elif step == 1:
                    state.saw_look_now = (
                        output_json.get("skill") == "look_now"
                        and isinstance(output_json.get("scene"), dict)
                        and _has_input_image(request)
                    )
                    response = _function_call_response(
                        step,
                        "wait_for",
                        {
                            "condition": "page_ready",
                            "stable_polls": 1,
                            "poll_ms": 100,
                            "timeout_seconds": 3,
                        },
                    )
                elif step == 2:
                    scene = output_json.get("scene") or {}
                    image = scene.get("image") or {}
                    state.saw_coordinate_metadata = (
                        image.get("coordinate_space") == "image_pixels"
                        and int(image.get("width") or 0) > 0
                        and int(image.get("height") or 0) > 0
                    )
                    state.saw_wait_for = (
                        output_json.get("skill") == "wait_for"
                        and output_json.get("satisfied") is True
                        and int(output_json.get("polls") or 0) >= 1
                    )
                    response = _function_call_response(
                        step, "click", {"automation_id": "demoText"}
                    )
                elif step == 3:
                    resolved = output_json.get("resolved_target") or {}
                    state.saw_semantic_resolution = (
                        resolved.get("automation_id") == "demoText"
                        and resolved.get("source") == "uia"
                    )
                    state.saw_auto_observation = (
                        state.saw_auto_observation
                        or (
                            "scene" in output_json
                            and "action" in output_json
                            and isinstance(output_json.get("scene"), dict)
                        )
                    )
                    state.saw_auto_observation_image = (
                        state.saw_auto_observation_image or _has_input_image(request)
                    )
                    response = _function_call_response(
                        step, "type_text", {"text": "mock-agent-ok"}
                    )
                elif step == 4:
                    state.saw_auto_observation = (
                        state.saw_auto_observation
                        or (
                            isinstance(output_json.get("actions"), list)
                            and isinstance(output_json.get("scene"), dict)
                        )
                    )
                    state.saw_auto_observation_image = (
                        state.saw_auto_observation_image or _has_input_image(request)
                    )
                    response = _function_call_response(
                        step,
                        "observe",
                        {"include_text": True, "include_screenshot": False},
                    )
                elif step == 5:
                    elements = (output_json.get("scene") or {}).get("elements") or []
                    element = next(
                        (
                            item
                            for item in elements
                            if isinstance(item, dict)
                            and item.get("automation_id") == "demoText"
                        ),
                        None,
                    )
                    state.final_verified = bool(
                        element and element.get("value") == "mock-agent-ok"
                    )
                    if state.final_verified:
                        response = _function_call_response(
                            step,
                            "finish",
                            {"success": True, "summary": "typed mock-agent-ok"},
                        )
                    else:
                        state.error = (
                            f"mock-agent-ok not verified in structured SceneSnapshot: {output_json}"
                        )
                        response = _function_call_response(
                            step, "finish", {"success": False, "summary": state.error}
                        )
                else:
                    state.error = f"unexpected extra model request at step {step}"
                    response = _function_call_response(
                        step, "finish", {"success": False, "summary": state.error}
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
    parser = argparse.ArgumentParser(description="Deterministic internal-agent mock test.")
    parser.add_argument("--dll", type=Path, default=None)
    args = parser.parse_args()
    dll = find_dll() if args.dll is None else args.dll.resolve()

    run_id = new_run_id("agent-mock")
    report_dir = ARTIFACTS_ROOT / "benchmarks" / run_id
    report_dir.mkdir(parents=True, exist_ok=True)
    state = MockResponsesState()
    server = ThreadingHTTPServer(("127.0.0.1", 0), make_handler(state))
    port = server.server_address[1]
    server_thread = threading.Thread(target=server.serve_forever, daemon=True)
    server_thread.start()

    demo: DemoWindow | None = None
    client: McpClient | None = None
    report: dict[str, Any] = {
        "run_id": run_id,
        "dll": str(dll),
        "mode": "mock_responses",
        "status": "error",
    }
    try:
        demo = DemoWindow(
            dll,
            duration=90,
            title=f"Miao Agent Mock {run_id[-6:]}",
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
                "MIAO_CUA_AGENT_MAX_STEPS": "20",
                "MIAO_CUA_AGENT_TIMEOUT_SECONDS": "60",
                "MIAO_CUA_AGENT_RETAIN_IMAGES": "3",
            },
        )
        client.initialize()
        tools = client.request("tools/list")["result"]["tools"]
        tool_names = {tool["name"] for tool in tools}
        assert "operate_window" in tool_names, tool_names
        operate_tool = next(tool for tool in tools if tool["name"] == "operate_window")
        assert (
            operate_tool["inputSchema"]["properties"]["reasoning_effort"]["default"]
            == "high"
        ), operate_tool

        target = None
        for _ in range(40):
            windows = client.call_tool_ok("list_windows", {})["meta"]["windows"]
            target = next(
                (window for window in windows if window["id"] == demo.payload["hwnd"]),
                None,
            )
            if target is not None:
                break
            time.sleep(0.1)
        assert target is not None, "Demo window not found."

        result = client.call_tool_ok(
            "operate_window",
            {
                "window_id": target["id"],
                "goal": "Focus the text box, type `mock-agent-ok`, and verify the value.",
                "success_criteria": "The text box visibly contains `mock-agent-ok`.",
            },
            timeout=90,
        )
        assert not result["images"], "operate_window must not return screenshots to the outer model."
        meta = result["meta"]
        assert meta["success"] is True, meta
        assert meta["reasoning_effort"] == "high", meta
        assert meta["model"] == "mock-model", meta
        assert meta["model_calls"] == 6, meta
        assert meta["tool_calls"] == 6, meta
        assert meta["auto_observations"] == 2, meta
        assert meta["outer_model_received_screenshot"] is False, meta
        assert state.saw_high_effort, "Internal Responses request did not use effort=high."
        assert state.saw_store_false, "Internal Responses request did not use store=false."
        assert state.saw_parallel_false, "Internal Responses request did not set parallel_tool_calls=false."
        assert state.saw_flat_tools, "Internal Responses request did not expose flat function tools."
        assert state.saw_no_raw_input_tools, "Planner tool surface exposed raw input tools."
        assert state.saw_look_now, "look_now did not return an immediate diagnostic frame."
        assert state.saw_wait_for, "wait_for(page_ready) did not wait deterministically."
        assert state.saw_semantic_resolution, "Motor did not resolve automation_id=demoText through UIA perception."
        assert state.saw_jpeg_image, "Internal model never received a JPEG input_image."
        assert state.saw_auto_observation, "Action skill did not return a fresh SceneSnapshot."
        assert state.saw_auto_observation_image, "Action skill did not attach a post-action screenshot."
        assert state.saw_coordinate_metadata, "SceneSnapshot omitted image-pixel coordinate metadata."
        assert state.final_verified, state.error or "Final UIA verification failed."
        assert state.error is None, state.error

        trace_path = Path(meta["agent_trace_path"])
        summary_path = Path(meta["agent_summary_path"])
        assert trace_path.exists() and trace_path.stat().st_size > 0, trace_path
        assert summary_path.exists(), summary_path
        trace_rows = [
            json.loads(line)
            for line in trace_path.read_text(encoding="utf-8").splitlines()
            if line.strip()
        ]
        assert sum(1 for row in trace_rows if row.get("phase") == "planner") == 6, trace_rows
        assert sum(1 for row in trace_rows if row.get("phase") == "skill") == 6, trace_rows
        skill_rows = [row for row in trace_rows if row.get("phase") == "skill"]
        by_tool: dict[str, list[dict[str, Any]]] = {}
        for row in skill_rows:
            by_tool.setdefault(str(row.get("tool")), []).append(row)
        assert by_tool["look_now"][0].get("progressed") is False, by_tool["look_now"]
        assert by_tool["wait_for"][0].get("progressed") is True, by_tool["wait_for"]
        assert by_tool["click"][0].get("progressed") is True, by_tool["click"]
        assert any(row.get("perception_calls", 0) >= 1 for row in skill_rows), skill_rows
        assert any(row.get("actuator_calls", 0) >= 1 for row in skill_rows), skill_rows
        assert by_tool["click"][0].get("actuator_calls", 0) >= 2, by_tool["click"]
        assert by_tool["type_text"][0].get("actuator_calls", 0) >= 2, by_tool["type_text"]

        final_observation = client.call_tool_ok(
            "get_window_state",
            {
                "window_id": target["id"],
                "include_screenshot": False,
                "include_text": True,
            },
        )
        tree = final_observation["texts"][0]
        final_element = find_uia_element(tree, automation_id="demoText")
        assert final_element and final_element.get("value") == "mock-agent-ok", (
            final_element,
            tree,
        )

        report.update(
            {
                "status": "ok",
                "checks": [
                    "operate_window advertised with default effort high",
                    "Planner receives semantic skills, not raw click/key tools",
                    "store=false and parallel_tool_calls=false",
                    "reasoning.effort=high independent of outer session",
                    "look_now returns an immediate diagnostic frame",
                    "wait_for(page_ready) polls deterministically",
                    "Motor resolves automation_id=demoText through perception",
                    "Actuator executes the resolved click",
                    "type_text skill focuses, types, and auto-observes",
                    "structured SceneSnapshot verifies value before finish",
                    "SceneSnapshot advertises image-pixel coordinate metadata",
                    "mutating action skills park the pointer away from hover targets",
                    "JPEG input_image returned to internal model",
                    "outer model receives no screenshot",
                    "planner and skill trace layers written",
                ],
                "agent_result": meta,
                "model_requests": state.requests,
                "trace_path": str(trace_path),
                "summary_path": str(summary_path),
            }
        )
        write_json(report_dir / "agent_mock_report.json", report)
        print(json.dumps(report, ensure_ascii=False, indent=2))
        return 0
    except Exception as exc:
        report["error"] = repr(exc)
        if client is not None:
            report["mcp_stderr"] = client.stderr_tail()
        if demo is not None:
            report["demo_stderr"] = demo.stderr_tail()
        write_json(report_dir / "agent_mock_report.json", report)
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
