# 运行证据与 Trace 契约

## ID

- `run_id`：`MIAO_CUA_RUN_ID`，未设置时生成 `run-YYYYMMDD-HHmmss-<pid>`
- `request_id`：每次 `tools/call` 生成递增的 `req-00001`
- `agent_run_id`：`operate_window` 生成 `agent-<outer_request_id>`
- 分层请求 ID：感知为 `agent-<outer_request_id>-perc-<序号>`，动作为 `agent-<outer_request_id>-act-<序号>`
- `frame_id`：进程内单调递增
- 观测 ID：`obs-000001` / `shot-000001`

## 默认产物目录

默认根目录为 `%LOCALAPPDATA%\MiaoComputerUse\artifacts`，可用 `MIAO_CUA_ARTIFACTS_DIR` 覆盖：

```text
artifacts/
  runs/<run_id>/
    manifest.json
    trace.jsonl
    summary.json
    agent_runs/<agent_run_id>/
      trace.jsonl
      summary.json
    screenshots/                # 仅 MIAO_CUA_SAVE_SCREENSHOTS=1 时生成
  benchmarks/<run_id>/
    smoke_report.json
    agent_mock_report.json
    agent_config_report.json
    agent_guard_report.json
    agent_readiness_report.json
    lease_report.json
    benchmark_report.json
```

## 记录内容

- `manifest.json`：`run_id`、启动时间、PID、版本、产物目录和隐私开关
- `trace.jsonl`：每次工具调用一行，包括耗时、分段耗时、结果状态和错误码
- `summary.json`：按工具与阶段汇总 count / avg / p50 / p95
- `operate_window` trace：区分 `phase="planner"` 与 `phase="skill"`，记录 usage、请求 ID、`progressed`、签名短哈希和护栏计数

## 隐私规则

- 默认不保存截图
- 默认不把窗口标题写入 trace，只有 `MIAO_CUA_LOG_TITLES=1` 才记录
- `type_text` / `set_value` 只记录文本长度，不记录正文
- `operate_window` 不把 goal 正文、窗口标题或模型 API Key 写入 agent trace
- 进展签名的文本部分只记录截断哈希
- trace 不记录 base64 图像、像素或剪贴板数据
- `lease.json` 只包含 PID、版本和获取时间

## 失败分类

- `code regression`：MCP smoke、mock agent、护栏或租约回归失败
- `environment unavailable`：WGC 不可用、窗口最小化、桌面锁定、权限不足
- `external dependency unavailable`：模型 API 或网络超时
- `data missing`：目标窗口已关闭、观测 ID 过期、元素索引越界
- `lease_busy`：另一个 MiaoCua 进程持有当前用户的单活租约
