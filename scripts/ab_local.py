from __future__ import annotations

import argparse
import json
import sys
import time
from pathlib import Path
from typing import Any

sys.path.insert(0, str(Path(__file__).resolve().parent))

from ab_miao_tasks import run_miao_tasks  # noqa: E402
from mcp_harness import (  # noqa: E402
    ARTIFACTS_ROOT,
    ROOT,
    TaskWindow,
    ensure_utf8_stdout,
    find_dll,
    new_run_id,
    summarize,
    write_json,
)


def aggregate_profile(reports: list[dict[str, Any]]) -> dict[str, Any]:
    totals: list[float] = []
    step_totals: list[float] = []
    action_calls: list[float] = []
    refresh_calls: list[float] = []
    cold_client: list[float] = []
    cold_server: list[float] = []
    cold_setup: list[float] = []
    per_task: dict[str, list[float]] = {}
    stages: dict[str, list[float]] = {
        "setup_ms": [],
        "capture_ms": [],
        "readback_ms": [],
        "resize_ms": [],
        "encode_ms": [],
        "wait_ms": [],
        "settle_ms": [],
        "action_ms": [],
        "image_bytes": [],
    }
    all_ok = True

    for report in reports:
        all_ok = all_ok and bool(report.get("summary", {}).get("all_ok"))
        totals.append(float(report["summary"]["total_duration_ms"]))
        cold = report.get("cold_initial_observation", {})
        if cold.get("client_ms") is not None:
            cold_client.append(float(cold["client_ms"]))
        if cold.get("server_ms") is not None:
            cold_server.append(float(cold["server_ms"]))
        if cold.get("setup_ms") is not None:
            cold_setup.append(float(cold["setup_ms"]))

        for task_name, task in report.get("tasks", {}).items():
            per_task.setdefault(task_name, []).append(float(task["duration_ms"]))
            for step in task.get("steps", []):
                action_calls.append(float(step["action_call_ms"]))
                refresh_calls.append(float(step["refresh_call_ms"]))
                step_totals.append(
                    float(step["action_call_ms"]) + float(step["refresh_call_ms"])
                )
                for stage, field in (
                    ("setup_ms", "server_setup_ms"),
                    ("capture_ms", "server_capture_ms"),
                    ("readback_ms", "server_readback_ms"),
                    ("resize_ms", "server_resize_ms"),
                    ("encode_ms", "server_encode_ms"),
                    ("wait_ms", "server_wait_ms"),
                    ("settle_ms", "server_settle_ms"),
                    ("action_ms", "server_action_ms"),
                    ("image_bytes", "image_bytes"),
                ):
                    value = step.get(field)
                    if value is not None:
                        stages[stage].append(float(value))

    return {
        "repetitions": len(reports),
        "all_ok": all_ok,
        "total_duration_ms": summarize(totals),
        "per_task_ms": {
            name: summarize(values) for name, values in sorted(per_task.items())
        },
        "step_ms": summarize(step_totals),
        "action_call_ms": summarize(action_calls),
        "refresh_call_ms": summarize(refresh_calls),
        "cold_initial_observation_ms": {
            "client": summarize(cold_client),
            "server": summarize(cold_server),
            "setup": summarize(cold_setup),
        },
        "stages": {
            name: summarize(values) for name, values in stages.items() if values
        },
    }


def ratio(baseline: float | None, optimized: float | None) -> float | None:
    if baseline is None or optimized is None or optimized <= 0:
        return None
    return round(float(baseline) / float(optimized), 3)


def main() -> int:
    ensure_utf8_stdout()
    parser = argparse.ArgumentParser(
        description="Run local baseline vs optimized task A/B."
    )
    parser.add_argument("--dll", type=Path, default=None)
    parser.add_argument("--repetitions", type=int, default=1)
    parser.add_argument("--baseline-fixed-wait-ms", type=int, default=300)
    args = parser.parse_args()
    if args.dll is not None:
        dll = args.dll.resolve()
    else:
        ab_candidate = ROOT / "dist-ab" / "MiaoCua.dll"
        dll = ab_candidate if ab_candidate.exists() else find_dll()
    repetitions = max(1, args.repetitions)
    run_id = new_run_id("local-ab")
    ab_dir = ARTIFACTS_ROOT / "ab"
    ab_dir.mkdir(parents=True, exist_ok=True)

    reports_by_profile: dict[str, list[dict[str, Any]]] = {
        "baseline": [],
        "optimized": [],
    }
    errors: dict[str, str] = {}

    for repetition in range(1, repetitions + 1):
        order = ["baseline", "optimized"]
        if repetition % 2 == 0:
            order.reverse()
        for profile in order:
            state_path = ab_dir / f"local_{run_id}_{profile}_r{repetition}_state.json"
            title = (
                f"Miao LocalAB {profile[:4].title()} R{repetition} {run_id[-5:]}"
            )
            window = TaskWindow(
                dll,
                duration=300,
                title=title,
                state_path=state_path,
            )
            try:
                window.start()
                extra_env = None
                if profile == "baseline":
                    extra_env = {
                        "MIAO_CUA_BASELINE_FIXED_WAIT_MS": str(
                            args.baseline_fixed_wait_ms
                        )
                    }
                report = run_miao_tasks(
                    dll,
                    window.payload,
                    f"{run_id}-{profile}-r{repetition}",
                    ARTIFACTS_ROOT,
                    profile=profile,
                    extra_env=extra_env,
                )
                report_path = ab_dir / f"local_ab_{profile}_r{repetition}.json"
                report["report_path"] = str(report_path)
                write_json(report_path, report)
                reports_by_profile[profile].append(report)
            except Exception as exc:
                errors[f"{profile}-r{repetition}"] = repr(exc)
            finally:
                window.close()
            if f"{profile}-r{repetition}" in errors:
                break
        if errors:
            break

    baseline = (
        aggregate_profile(reports_by_profile["baseline"])
        if reports_by_profile["baseline"]
        else None
    )
    optimized = (
        aggregate_profile(reports_by_profile["optimized"])
        if reports_by_profile["optimized"]
        else None
    )

    comparison: dict[str, Any] = {}
    if baseline is not None and optimized is not None:
        per_task = {}
        for task_name in sorted(set(baseline["per_task_ms"]) | set(optimized["per_task_ms"])):
            base_task = baseline["per_task_ms"].get(task_name, {})
            opt_task = optimized["per_task_ms"].get(task_name, {})
            per_task[task_name] = {
                "baseline_avg_ms": base_task.get("avg"),
                "optimized_avg_ms": opt_task.get("avg"),
                "baseline_p50_ms": base_task.get("p50"),
                "optimized_p50_ms": opt_task.get("p50"),
                "avg_speedup": ratio(base_task.get("avg"), opt_task.get("avg")),
                "p50_speedup": ratio(base_task.get("p50"), opt_task.get("p50")),
            }
        comparison = {
            "total_avg_speedup": ratio(
                baseline["total_duration_ms"].get("avg"),
                optimized["total_duration_ms"].get("avg"),
            ),
            "total_p50_speedup": ratio(
                baseline["total_duration_ms"].get("p50"),
                optimized["total_duration_ms"].get("p50"),
            ),
            "step_p50_speedup": ratio(
                baseline["step_ms"].get("p50"),
                optimized["step_ms"].get("p50"),
            ),
            "step_p95_speedup": ratio(
                baseline["step_ms"].get("p95"),
                optimized["step_ms"].get("p95"),
            ),
            "per_task": per_task,
        }

    summary = {
        "run_id": run_id,
        "dll": str(dll),
        "repetitions": repetitions,
        "baseline_fixed_wait_ms": args.baseline_fixed_wait_ms,
        "method": {
            "baseline": (
                "Fresh WGC capture session per observation; no frame cache; default PNG; "
                "HighQualityBilinear resize; fixed post-action wait (baseline_fixed_wait_ms); "
                "no visual stability detection."
            ),
            "optimized": (
                "Persistent WGC session with latest-frame cache; default JPEG q80; Bilinear resize; "
                "action-triggered visual stability detection (quiet_ms=80, timeout_ms=1000)."
            ),
        },
        "baseline": baseline,
        "optimized": optimized,
        "comparison": comparison,
        "errors": errors,
        "status": "ok" if not errors and baseline and optimized and baseline["all_ok"] and optimized["all_ok"] else "error",
    }
    summary_path = ab_dir / "local_ab_summary.json"
    write_json(summary_path, summary)

    compact = {
        "status": summary["status"],
        "run_id": run_id,
        "summary_path": str(summary_path),
        "baseline_total_ms": baseline["total_duration_ms"] if baseline else None,
        "optimized_total_ms": optimized["total_duration_ms"] if optimized else None,
        "baseline_step_ms": baseline["step_ms"] if baseline else None,
        "optimized_step_ms": optimized["step_ms"] if optimized else None,
        "comparison": comparison,
        "errors": errors,
    }
    print(json.dumps(compact, ensure_ascii=False, indent=2))
    return 0 if summary["status"] == "ok" else 1


if __name__ == "__main__":
    raise SystemExit(main())
