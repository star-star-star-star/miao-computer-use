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


class ConfigMockState:
    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.requests: list[dict[str, Any]] = []
        self.error: str | None = None


def _finish_response(index: int) -> dict[str, Any]:
    return {
        "id": f"resp_config_{index}",
        "output": [
            {
                "type": "function_call",
                "id": f"fc_config_{index}",
                "status": "completed",
                "arguments": json.dumps(
                    {"success": True, "summary": "configured model responded"},
                    ensure_ascii=False,
                    separators=(",", ":"),
                ),
                "call_id": f"call_config_{index}",
                "name": "finish",
            }
        ],
        "usage": {
            "input_tokens": 10,
            "output_tokens": 5,
            "total_tokens": 15,
        },
    }


def make_handler(state: ConfigMockState):
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, _format: str, *_args: Any) -> None:
            return

        def do_POST(self) -> None:
            length = int(self.headers.get("Content-Length", "0"))
            raw = self.rfile.read(length)
            try:
                request = json.loads(raw.decode("utf-8"))
            except Exception as exc:
                state.error = f"invalid request JSON: {exc!r}"
                self.send_error(400)
                return

            with state.lock:
                index = len(state.requests)
                state.requests.append(
                    {
                        "path": self.path,
                        "authorization": self.headers.get("Authorization"),
                        "model": request.get("model"),
                        "reasoning": request.get("reasoning"),
                        "has_reasoning": "reasoning" in request,
                        "store": request.get("store"),
                        "parallel_tool_calls": request.get("parallel_tool_calls"),
                    }
                )

            payload = json.dumps(
                _finish_response(index),
                ensure_ascii=False,
                separators=(",", ":"),
            ).encode("utf-8")
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)

    return Handler


def clean_env(config_path: Path, run_id: str) -> dict[str, str]:
    return {
        "MIAO_CUA_RUN_ID": run_id,
        "MIAO_CUA_ARTIFACTS_DIR": str(ARTIFACTS_ROOT),
        "MIAO_CUA_AGENT_CONFIG": str(config_path),
        "MIAO_CUA_AGENT_PROVIDER": "",
        "MIAO_CUA_AGENT_MODEL": "",
        "MIAO_CUA_AGENT_BASE_URL": "",
        "MIAO_CUA_AGENT_API_KEY": "",
        "MIAO_CUA_AGENT_WIRE_API": "",
        "MIAO_CUA_AGENT_DEFAULT_EFFORT": "",
        "MIAO_CUA_AGENT_MAX_STEPS": "6",
        "MIAO_CUA_AGENT_TIMEOUT_SECONDS": "30",
        "MIAO_CUA_AGENT_RETAIN_IMAGES": "3",
        "OPENAI_API_KEY": "",
        "DEEPSEEK_API_KEY": "",
    }


def find_target(client: McpClient, hwnd: int) -> dict[str, Any]:
    for _ in range(40):
        windows = client.call_tool_ok("list_windows", {})["meta"]["windows"]
        target = next((window for window in windows if window["id"] == hwnd), None)
        if target is not None:
            return target
        time.sleep(0.1)
    raise RuntimeError(f"Demo window {hwnd} was not found.")


def run_case(
    dll: Path,
    report_dir: Path,
    case_name: str,
    config_text: str,
    *,
    expected_model: str,
    expected_provider: str,
    expected_effort: str,
    expected_auth: str | None,
    expect_reasoning_field: bool,
) -> dict[str, Any]:
    state = ConfigMockState()
    server = ThreadingHTTPServer(("127.0.0.1", 0), make_handler(state))
    port = server.server_address[1]
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        config_path = report_dir / f"{case_name}.toml"
        config_path.write_text(
            config_text.format(port=port),
            encoding="utf-8",
        )
        demo = DemoWindow(
            dll,
            duration=60,
            title=f"Miao Config {case_name} {time.time_ns() % 100000}",
        ).start()
        client: McpClient | None = None
        try:
            client = McpClient(
                dll,
                env_overrides=clean_env(config_path, f"agent-config-{case_name}"),
            )
            client.initialize()
            tools = client.request("tools/list")["result"]["tools"]
            operate_tool = next(tool for tool in tools if tool["name"] == "operate_window")
            effort_schema = operate_tool["inputSchema"]["properties"]["reasoning_effort"]
            assert effort_schema.get("type") == "string", effort_schema
            assert effort_schema.get("default") == expected_effort, effort_schema
            assert "enum" not in effort_schema, effort_schema

            target = find_target(client, demo.payload["hwnd"])
            result = client.call_tool_ok(
                "operate_window",
                {
                    "window_id": target["id"],
                    "goal": "Finish immediately to test model configuration.",
                    "success_criteria": "The model returns a successful finish call.",
                },
                timeout=30,
            )
            assert not result["images"], "operate_window must not return screenshots."
            meta = result["meta"]
            assert meta.get("success") is True, meta
            assert meta.get("model") == expected_model, meta
            assert meta.get("provider") == expected_provider, meta
            assert meta.get("reasoning_effort") == expected_effort, meta
            assert state.error is None, state.error
            assert len(state.requests) == 1, state.requests
            request = state.requests[0]
            assert request["path"] == "/v1/responses", request
            assert request["authorization"] == expected_auth, request
            assert request["model"] == expected_model, request
            assert request["has_reasoning"] is expect_reasoning_field, request
            if expect_reasoning_field:
                assert request["reasoning"] == {"effort": expected_effort}, request
            assert request["store"] is False, request
            assert request["parallel_tool_calls"] is False, request
            return {
                "schema_default": effort_schema.get("default"),
                "request": request,
                "agent_result": meta,
            }
        finally:
            if client is not None:
                client.close()
            demo.close()
    finally:
        server.shutdown()
        server.server_close()
        thread.join(timeout=2)


def main() -> int:
    ensure_utf8_stdout()
    parser = argparse.ArgumentParser(description="Agent config-file regression test.")
    parser.add_argument("--dll", type=Path, default=None)
    args = parser.parse_args()
    dll = find_dll() if args.dll is None else args.dll.resolve()

    run_id = new_run_id("agent-config")
    report_dir = ARTIFACTS_ROOT / "benchmarks" / run_id
    report_dir.mkdir(parents=True, exist_ok=True)
    report: dict[str, Any] = {
        "run_id": run_id,
        "dll": str(dll),
        "status": "error",
        "cases": {},
    }
    try:
        report["cases"]["flat_no_auth_custom_effort"] = run_case(
            dll,
            report_dir,
            "flat-no-auth",
            """
model = "local-responses-model"
base_url = "http://127.0.0.1:{port}/v1"
default_reasoning_effort = "max-thinking"
""",
            expected_model="local-responses-model",
            expected_provider="custom",
            expected_effort="max-thinking",
            expected_auth=None,
            expect_reasoning_field=True,
        )
        report["cases"]["flat_config_api_key_and_omit"] = run_case(
            dll,
            report_dir,
            "flat-api-key",
            """
model = "remote-responses-model"
base_url = "http://127.0.0.1:{port}/v1"
api_key = "config-test-key"
default_reasoning_effort = "omit"
""",
            expected_model="remote-responses-model",
            expected_provider="custom",
            expected_effort="omit",
            expected_auth="Bearer config-test-key",
            expect_reasoning_field=False,
        )
        report["cases"]["legacy_provider_table"] = run_case(
            dll,
            report_dir,
            "legacy-table",
            """
model = "legacy-responses-model"
model_provider = "legacy"
default_reasoning_effort = "high"

[model_providers.legacy]
base_url = "http://127.0.0.1:{port}/v1"
wire_api = "responses"
""",
            expected_model="legacy-responses-model",
            expected_provider="legacy",
            expected_effort="high",
            expected_auth=None,
            expect_reasoning_field=True,
        )
        report["status"] = "ok"
        write_json(report_dir / "agent_config_report.json", report)
        print(json.dumps(report, ensure_ascii=False, indent=2))
        return 0
    except Exception as exc:
        report["error"] = repr(exc)
        write_json(report_dir / "agent_config_report.json", report)
        print(json.dumps(report, ensure_ascii=False, indent=2), file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
