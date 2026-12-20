from __future__ import annotations

import base64
import json
import os
import queue
import re
import subprocess
import sys
import threading
import time
import uuid
from collections import deque
from datetime import datetime
from pathlib import Path
from typing import Any

CREATE_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)
ROOT = Path(__file__).resolve().parents[1]
ARTIFACTS_ROOT = ROOT / "artifacts"


def ensure_utf8_stdout() -> None:
    try:
        sys.stdout.reconfigure(encoding="utf-8")
        sys.stderr.reconfigure(encoding="utf-8")
    except Exception:
        pass


def find_dll() -> Path:
    candidates: list[Path] = []
    env_dll = os.environ.get("MIAO_CUA_DLL")
    if env_dll:
        candidates.append(Path(env_dll))
    candidates.extend(
        [
            ROOT / "dist" / "MiaoCua.dll",
            ROOT / "plugins" / "miao-computer-use" / "src" / "MiaoCua" / "bin" / "Release"
            / "net8.0-windows10.0.19041.0" / "MiaoCua.dll",
            ROOT / "plugins" / "miao-computer-use" / "src" / "MiaoCua" / "bin" / "Debug"
            / "net8.0-windows10.0.19041.0" / "MiaoCua.dll",
        ]
    )
    for candidate in candidates:
        if candidate.exists():
            return candidate.resolve()
    raise FileNotFoundError(
        "MiaoCua.dll was not found. Run `dotnet build` or pass --dll <path>."
    )


def new_run_id(prefix: str) -> str:
    return f"{prefix}-{datetime.now():%Y%m%d-%H%M%S}-{uuid.uuid4().hex[:6]}"


def percentile(values: list[float], p: float) -> float:
    if not values:
        return 0.0
    ordered = sorted(values)
    if len(ordered) == 1:
        return ordered[0]
    rank = p / 100.0 * (len(ordered) - 1)
    low = int(rank)
    high = min(len(ordered) - 1, low + 1)
    if low == high:
        return ordered[low]
    weight = rank - low
    return ordered[low] * (1 - weight) + ordered[high] * weight


def summarize(values: list[float]) -> dict[str, float]:
    if not values:
        return {"count": 0, "avg": 0.0, "p50": 0.0, "p95": 0.0, "min": 0.0, "max": 0.0}
    return {
        "count": len(values),
        "avg": round(sum(values) / len(values), 3),
        "p50": round(percentile(values, 50), 3),
        "p95": round(percentile(values, 95), 3),
        "min": round(min(values), 3),
        "max": round(max(values), 3),
    }


def image_kind(data: bytes) -> str:
    if data.startswith(b"\x89PNG\r\n\x1a\n"):
        return "png"
    if data.startswith(b"\xff\xd8\xff"):
        return "jpeg"
    return "unknown"


def _pump_lines(stream, target_queue: queue.Queue[str | None]) -> None:
    try:
        for line in stream:
            target_queue.put(line)
    except Exception:
        pass
    finally:
        target_queue.put(None)


def _pump_stderr(stream, target: deque[str]) -> None:
    try:
        for line in stream:
            target.append(line.rstrip())
    except Exception:
        pass


class DemoWindow:
    def __init__(
        self,
        dll: Path,
        *,
        duration: int = 90,
        animate: bool = False,
        animate_large: bool = False,
        skeleton_ms: int = 0,
        title: str | None = None,
        width: int = 640,
        height: int = 420,
    ) -> None:
        self.dll = dll
        self.duration = duration
        self.animate = animate
        self.animate_large = animate_large
        self.skeleton_ms = max(0, skeleton_ms)
        self.title = title or f"Miao CUA Demo {uuid.uuid4().hex[:8]}"
        self.width = width
        self.height = height
        self.proc: subprocess.Popen[str] | None = None
        self.payload: dict[str, Any] = {}
        self._queue: queue.Queue[str | None] = queue.Queue()
        self._stderr: deque[str] = deque(maxlen=200)

    def start(self) -> "DemoWindow":
        command = [
            "dotnet",
            str(self.dll),
            "--demo-window",
            "--duration",
            str(self.duration),
            "--title",
            self.title,
            "--width",
            str(self.width),
            "--height",
            str(self.height),
        ]
        if self.animate:
            command.append("--animate")
        if self.animate_large:
            command.append("--animate-large")
        if self.skeleton_ms > 0:
            command.extend(["--skeleton-ms", str(self.skeleton_ms)])
        self.proc = subprocess.Popen(
            command,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
            errors="replace",
            bufsize=1,
            creationflags=CREATE_NO_WINDOW,
        )
        threading.Thread(
            target=_pump_lines, args=(self.proc.stdout, self._queue), daemon=True
        ).start()
        threading.Thread(
            target=_pump_stderr, args=(self.proc.stderr, self._stderr), daemon=True
        ).start()
        deadline = time.perf_counter() + 12.0
        while True:
            remaining = deadline - time.perf_counter()
            if remaining <= 0:
                raise TimeoutError(
                    f"Demo window did not report readiness. stderr: {self.stderr_tail()}"
                )
            line = self._queue.get(timeout=remaining)
            if line is None:
                raise RuntimeError(
                    f"Demo window exited early. stderr: {self.stderr_tail()}"
                )
            line = line.strip()
            if not line:
                continue
            try:
                payload = json.loads(line)
            except json.JSONDecodeError:
                continue
            if payload.get("ready"):
                self.payload = payload
                return self

    def stderr_tail(self) -> str:
        return "\n".join(self._stderr)

    def close(self) -> None:
        if self.proc is None:
            return
        if self.proc.poll() is None:
            self.proc.terminate()
            try:
                self.proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                self.proc.kill()
                self.proc.wait(timeout=5)
        for stream in (self.proc.stdout, self.proc.stderr):
            try:
                if stream:
                    stream.close()
            except Exception:
                pass
        self.proc = None

    def __enter__(self) -> "DemoWindow":
        return self.start()

    def __exit__(self, *_: object) -> None:
        self.close()


class TaskWindow:
    def __init__(
        self,
        dll: Path,
        *,
        duration: int = 180,
        title: str | None = None,
        state_path: Path | None = None,
    ) -> None:
        self.dll = dll
        self.duration = duration
        self.title = title or f"Miao AB Task {uuid.uuid4().hex[:8]}"
        self.state_path = state_path or (
            ARTIFACTS_ROOT / "ab" / f"task_state_{uuid.uuid4().hex[:8]}.json"
        )
        self.proc: subprocess.Popen[str] | None = None
        self.payload: dict[str, Any] = {}
        self._queue: queue.Queue[str | None] = queue.Queue()
        self._stderr: deque[str] = deque(maxlen=200)

    def start(self) -> "TaskWindow":
        self.state_path.parent.mkdir(parents=True, exist_ok=True)
        if self.state_path.exists():
            self.state_path.unlink()
        command = [
            "dotnet",
            str(self.dll),
            "--task-window",
            "--duration",
            str(self.duration),
            "--title",
            self.title,
            "--state-path",
            str(self.state_path),
        ]
        self.proc = subprocess.Popen(
            command,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
            errors="replace",
            bufsize=1,
            creationflags=CREATE_NO_WINDOW,
        )
        threading.Thread(
            target=_pump_lines, args=(self.proc.stdout, self._queue), daemon=True
        ).start()
        threading.Thread(
            target=_pump_stderr, args=(self.proc.stderr, self._stderr), daemon=True
        ).start()
        deadline = time.perf_counter() + 12.0
        while True:
            remaining = deadline - time.perf_counter()
            if remaining <= 0:
                raise TimeoutError(
                    f"Task window did not report readiness. stderr: {self.stderr_tail()}"
                )
            line = self._queue.get(timeout=remaining)
            if line is None:
                raise RuntimeError(
                    f"Task window exited early. stderr: {self.stderr_tail()}"
                )
            line = line.strip()
            if not line:
                continue
            try:
                payload = json.loads(line)
            except json.JSONDecodeError:
                continue
            if payload.get("ready"):
                self.payload = payload
                return self

    def stderr_tail(self) -> str:
        return "\n".join(self._stderr)

    def close(self) -> None:
        if self.proc is None:
            return
        if self.proc.poll() is None:
            self.proc.terminate()
            try:
                self.proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                self.proc.kill()
                self.proc.wait(timeout=5)
        for stream in (self.proc.stdout, self.proc.stderr):
            try:
                if stream:
                    stream.close()
            except Exception:
                pass
        self.proc = None

    def __enter__(self) -> "TaskWindow":
        return self.start()

    def __exit__(self, *_: object) -> None:
        self.close()


class McpClient:
    def __init__(
        self,
        dll: Path | None = None,
        env_overrides: dict[str, str] | None = None,
        *,
        command: list[str] | None = None,
        cwd: Path | None = None,
    ) -> None:
        if command is None:
            if dll is None:
                raise ValueError("McpClient requires either dll or command.")
            command = ["dotnet", str(dll), "--mcp"]
        environment = os.environ.copy()
        if env_overrides:
            environment.update(env_overrides)
        self.dll = dll
        self.proc = subprocess.Popen(
            command,
            cwd=str(cwd) if cwd is not None else None,
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
            errors="replace",
            bufsize=1,
            creationflags=CREATE_NO_WINDOW,
            env=environment,
        )
        self._queue: queue.Queue[str | None] = queue.Queue()
        self._responses: dict[Any, dict[str, Any]] = {}
        self._stderr: deque[str] = deque(maxlen=400)
        self._notifications: list[dict[str, Any]] = []
        self._next_id = 0
        threading.Thread(
            target=_pump_lines, args=(self.proc.stdout, self._queue), daemon=True
        ).start()
        threading.Thread(
            target=_pump_stderr, args=(self.proc.stderr, self._stderr), daemon=True
        ).start()

    def stderr_tail(self) -> str:
        return "\n".join(self._stderr)

    def _send(self, payload: dict[str, Any]) -> None:
        if self.proc.stdin is None:
            raise RuntimeError("MCP stdin is closed.")
        self.proc.stdin.write(json.dumps(payload, ensure_ascii=False) + "\n")
        self.proc.stdin.flush()

    def notify(self, method: str, params: dict[str, Any] | None = None) -> None:
        message: dict[str, Any] = {"jsonrpc": "2.0", "method": method}
        if params is not None:
            message["params"] = params
        self._send(message)

    def request(
        self, method: str, params: dict[str, Any] | None = None, timeout: float = 30.0
    ) -> dict[str, Any]:
        self._next_id += 1
        request_id = self._next_id
        payload: dict[str, Any] = {"jsonrpc": "2.0", "id": request_id, "method": method}
        if params is not None:
            payload["params"] = params
        self._send(payload)
        deadline = time.perf_counter() + timeout
        while True:
            if request_id in self._responses:
                return self._responses.pop(request_id)
            remaining = deadline - time.perf_counter()
            if remaining <= 0:
                raise TimeoutError(
                    f"MCP request '{method}' timed out after {timeout}s. stderr: {self.stderr_tail()}"
                )
            line = self._queue.get(timeout=remaining)
            if line is None:
                raise RuntimeError(
                    f"MCP server closed stdout while waiting for '{method}'. stderr: {self.stderr_tail()}"
                )
            line = line.strip()
            if not line:
                continue
            try:
                message = json.loads(line)
            except json.JSONDecodeError as exc:
                raise RuntimeError(f"MCP server wrote non-JSON line: {line!r}") from exc
            message_id = message.get("id")
            if message_id is None:
                self._notifications.append(message)
                continue
            self._responses[message_id] = message

    def initialize(self, timeout: float = 30.0) -> dict[str, Any]:
        response = self.request(
            "initialize",
            {
                "protocolVersion": "2024-11-05",
                "capabilities": {},
                "clientInfo": {"name": "miao-cua-python-harness", "version": "0.1.0"},
            },
            timeout=timeout,
        )
        if "error" in response:
            raise RuntimeError(f"initialize failed: {response['error']}")
        self.notify("notifications/initialized", {})
        return response["result"]

    def call_tool(
        self, name: str, arguments: dict[str, Any], timeout: float = 30.0
    ) -> dict[str, Any]:
        response = self.request(
            "tools/call", {"name": name, "arguments": arguments}, timeout=timeout
        )
        if "error" in response:
            raise RuntimeError(f"JSON-RPC error calling {name}: {response['error']}")
        return response["result"]

    @staticmethod
    def parse_tool_result(result: dict[str, Any]) -> dict[str, Any]:
        metadata: dict[str, Any] | None = None
        images: list[tuple[str, bytes]] = []
        texts: list[str] = []
        for block in result.get("content", []):
            block_type = block.get("type")
            if block_type == "text":
                text = block.get("text", "")
                if metadata is None:
                    try:
                        parsed = json.loads(text)
                        if isinstance(parsed, dict):
                            metadata = parsed
                            continue
                    except json.JSONDecodeError:
                        pass
                texts.append(text)
            elif block_type == "image":
                mime = block.get("mimeType", "image/jpeg")
                images.append((mime, base64.b64decode(block.get("data", ""))))
        return {
            "meta": metadata or {},
            "images": images,
            "texts": texts,
            "is_error": bool(result.get("isError")),
        }

    def call_tool_ok(
        self, name: str, arguments: dict[str, Any], timeout: float = 30.0
    ) -> dict[str, Any]:
        parsed = self.parse_tool_result(self.call_tool(name, arguments, timeout=timeout))
        if parsed["is_error"]:
            raise RuntimeError(f"Tool '{name}' returned error: {parsed['meta']}")
        return parsed

    def close(self) -> None:
        if self.proc is None:
            return
        try:
            if self.proc.stdin:
                self.proc.stdin.close()
        except Exception:
            pass
        if self.proc.poll() is None:
            self.proc.terminate()
            try:
                self.proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                self.proc.kill()
                self.proc.wait(timeout=5)
        for stream in (self.proc.stdout, self.proc.stderr):
            try:
                if stream:
                    stream.close()
            except Exception:
                pass
        self.proc = None


UIA_LINE_RE = re.compile(r"^\s*\[(\d+)\]\s+(\S+)(?:\s+\"([^\"]*)\")?(.*)$")


def find_uia_element(
    tree: str, *, automation_id: str | None = None, name_contains: str | None = None
) -> dict[str, Any] | None:
    for line in tree.splitlines():
        if automation_id and f"id={automation_id}" not in line:
            continue
        if name_contains and name_contains not in line:
            continue
        match = UIA_LINE_RE.match(line)
        if not match:
            continue
        index = int(match.group(1))
        control_type = match.group(2)
        element_name = match.group(3) or ""
        rest = match.group(4)
        bounds: tuple[int, int, int, int] | None = None
        bounds_match = re.search(r"bounds=(-?\d+),(-?\d+),(\d+),(\d+)", rest)
        if bounds_match:
            bounds = tuple(int(value) for value in bounds_match.groups())  # type: ignore[assignment]
        value_match = re.search(r'value="([^"]*)"', rest)
        focused = " focused" in rest
        return {
            "index": index,
            "control_type": control_type,
            "name": element_name,
            "bounds": bounds,
            "value": value_match.group(1) if value_match else None,
            "focused": focused,
            "line": line,
        }
    return None


def write_json(path: Path, payload: Any) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")
