# 配置说明

## 默认本地路径

插件默认把运行时数据放在当前用户的 `%LOCALAPPDATA%\MiaoComputerUse`：

| 内容 | 默认路径 |
| --- | --- |
| 编译缓存 | `%LOCALAPPDATA%\MiaoComputerUse\bin\v0.2.2\` |
| 单活租约 | `%LOCALAPPDATA%\MiaoComputerUse\lease\` |
| 运行产物 | `%LOCALAPPDATA%\MiaoComputerUse\artifacts\` |
| 内部 agent 配置 | `%LOCALAPPDATA%\MiaoComputerUse\computer-use-agent.toml` |

设置 `MIAO_CUA_HOME` 可以整体替换上述根目录。租约、产物和默认 agent 配置都会跟随该目录。

## 启动器与预构建包

插件的 [`.mcp.json`](../plugins/miao-computer-use/.mcp.json) 调用
`plugins/miao-computer-use/scripts/start-mcp.cmd`：

1. 如果设置了 `MIAO_CUA_COMMAND`，直接运行该可执行文件。
2. 否则检查 `%LOCALAPPDATA%\MiaoComputerUse\bin\v0.2.2\MiaoCua.exe`。
3. 文件不存在时调用 `bootstrap.ps1` 执行 `dotnet publish` 并缓存结果。
4. 最终以 `--mcp` 参数启动 `MiaoCua.exe`，stdio 直接透传给 Codex。

如果目标设备没有 .NET 8 SDK，可以从 GitHub Releases 下载预构建包，然后设置：

```powershell
[Environment]::SetEnvironmentVariable("MIAO_CUA_COMMAND", "C:\path\to\MiaoCua.exe", "User")
```

用户级环境变量设置后需要重启 Codex；如果从当前终端启动 Codex，也可以只用 `$env:MIAO_CUA_COMMAND` 设置进程级变量。

也可以手动执行：

```powershell
powershell -ExecutionPolicy Bypass -File .\plugins\miao-computer-use\scripts\install.ps1
```

## 运行与隐私环境变量

| 环境变量 | 默认值 | 作用 |
| --- | --- | --- |
| `MIAO_CUA_HOME` | `%LOCALAPPDATA%\MiaoComputerUse` | 覆盖运行数据、租约和编译缓存根目录 |
| `MIAO_CUA_COMMAND` | 空 | 指定已构建的 `MiaoCua.exe`，跳过自动构建 |
| `MIAO_CUA_ARTIFACTS_DIR` | `%MIAO_CUA_HOME%\artifacts` | 覆盖 trace / summary 产物目录 |
| `MIAO_CUA_RUN_ID` | `run-<时间>-<pid>` | 为本次进程指定固定 `run_id` |
| `MIAO_CUA_SAVE_SCREENSHOTS` | `0` | 设为 `1` 才把截图写入 `artifacts/runs/<run_id>/screenshots/` |
| `MIAO_CUA_LOG_TITLES` | `0` | 设为 `1` 才把窗口标题写入 trace |
| `MIAO_CUA_DISABLE_WGC` | `0` | 设为 `1` 强制使用 `PrintWindow` 捕获路径 |
| `MIAO_CUA_DISABLE_PREWARM` | `0` | 设为 `1` 跳过启动时的 WGC 预热 |
| `MIAO_CUA_PROFILE` | `optimized` | `optimized` 或 `baseline`；后者仅用于本地 A/B |
| `MIAO_CUA_BASELINE_FIXED_WAIT_MS` | `300` | `baseline` profile 的动作后固定等待时间 |

插件的 `.mcp.json` 通过 `env_vars` 白名单把上述变量及模型配置传给 MCP 子进程。如果你新增了需要从宿主环境继承的变量，请同步更新 `.mcp.json`。

## 内部 agent 配置

`operate_window` 需要调用一个兼容 OpenAI Responses API 的模型 provider。配置读取顺序：

1. `MIAO_CUA_AGENT_CONFIG` 指向的文件
2. 设置了 `MIAO_CUA_HOME` 时读取 `%MIAO_CUA_HOME%\computer-use-agent.toml`
3. 否则读取 `%LOCALAPPDATA%\MiaoComputerUse\computer-use-agent.toml`
4. 如果新默认路径不存在，则兼容旧位置 `%MIAO_SERVICES_HOME%\computer-use-agent.toml` 或 `%LOCALAPPDATA%\MiaoServices\computer-use-agent.toml`

### 简单配置（本地或自定义 BaseURL）

只使用四个核心字段即可接入公司内网或本地部署的 Responses API 兼容服务：

```toml
model = "qwen3-vl-plus"
base_url = "http://127.0.0.1:8000/v1"
default_reasoning_effort = "medium"

# 本地无鉴权服务可以省略 API Key；远程服务可写 api_key 或 env_key。
# api_key = "<your-api-key>"
# env_key = "MY_MODEL_API_KEY"
```

远程 provider 更推荐用环境变量保存密钥：

```toml
model = "my-company-model"
base_url = "https://llm.company.internal/v1"
env_key = "COMPANY_LLM_API_KEY"
default_reasoning_effort = "max"
```

字段说明：

| 字段 | 是否必填 | 作用 |
| --- | --- | --- |
| `model` | 是 | 传给模型接口的模型名称；也兼容 `model_name` 与 `MIAO_CUA_AGENT_MODEL` |
| `base_url` | 自定义 provider 必填 | Responses API 的 base URL；MiaoCua 会请求 `{base_url}/responses`，若已以 `/responses` 结尾则直接使用 |
| `api_key` | 否 | 直接写入配置的 Bearer Key；本地或无需鉴权的服务可以省略 |
| `env_key` | 否 | 保存 API Key 的环境变量名；配置了但环境变量不存在时会明确报错 |
| `default_reasoning_effort` | 否 | 内层 Planner 默认推理强度，默认 `high`；可填 provider 自定义值或 `omit` |
| `wire_api` | 否 | 目前只支持 `responses` |
| `model_provider` | 否 | 用于摘要/日志的 provider 名称；扁平 `base_url` 配置下默认 `custom` |

行为说明：

- **API Key 可选**：没有提供 Key 时不会发送 `Authorization` 头，因此可直接连接本地或内网无鉴权模型。官方 OpenAI 地址仍会回退读取 `OPENAI_API_KEY`，缺失时会提前给出清晰错误。
- **推理强度可自定义**：`default_reasoning_effort` 不只接受 `low/medium/high/max`，也接受 provider 自定义 token（如 `thinking`、`xhigh`、`max-effort`）。设为 `omit` 时不会在请求体里发送 `reasoning` 字段。
- **覆盖顺序**：单次 `operate_window(reasoning_effort=...)` > 环境变量 `MIAO_CUA_AGENT_DEFAULT_EFFORT` > 配置文件 `default_reasoning_effort` > 回退值 `high`。
- **接口协议**：目前固定使用 OpenAI Responses API（`wire_api="responses"`），模型服务需要提供兼容的 `/responses` 接口。
- **兼容旧配置**：原有的 `model_provider = "openai"` 与 `[model_providers.<name>]` 表格格式继续可用；顶层字段优先于 provider 表。
- 不要把真实 API Key 提交到 Git；`computer-use-agent.toml` 应只保存在本机用户目录。

### Agent 环境变量

| 环境变量 | 默认值 | 作用 |
| --- | --- | --- |
| `MIAO_CUA_AGENT_CONFIG` | 自动解析 | 指定 agent TOML 配置 |
| `MIAO_CUA_AGENT_PROVIDER` | 配置值；扁平 `base_url` 时为 `custom`，否则为 `openai` | provider 名称 |
| `MIAO_CUA_AGENT_MODEL` | 配置的 `model` / `model_name` | 模型名，未配置时调用 `operate_window` 会返回配置错误 |
| `MIAO_CUA_AGENT_BASE_URL` | 配置的 `base_url` 或 provider 表 | Responses API base URL |
| `MIAO_CUA_AGENT_API_KEY` | 可选；覆盖配置中的 Key | 无鉴权本地服务可不设置；远程服务建议通过 `env_key` 或环境变量提供 |
| `MIAO_CUA_AGENT_WIRE_API` | `responses` | 目前只能为 `responses` |
| `MIAO_CUA_AGENT_DEFAULT_EFFORT` | 配置值或 `high` | 内层 Planner 默认 effort；支持 provider 自定义值；`omit` 跳过 `reasoning` 字段 |
| `MIAO_CUA_AGENT_MAX_STEPS` | `40` | 内层循环最大步数，范围 1–100 |
| `MIAO_CUA_AGENT_TIMEOUT_SECONDS` | `180` | 单次 `operate_window` 默认超时，范围 10–600 |
| `MIAO_CUA_AGENT_RETAIN_IMAGES` | `3` | 保留的最近图像数量，范围 1–8 |
| `MIAO_CUA_AGENT_MODEL_CATALOG` | 配置值 | 可选模型目录 JSON，用于诊断 effort 支持 |

## 单活租约

同一 Windows 用户下，MiaoCua 使用 `%MIAO_CUA_HOME%\lease\lease.lock` 做跨进程互斥：

- `initialize`、`tools/list` 和两个租约工具不需要租约。
- 第一次真正调用 CUA 工具时自动获取租约。
- 另一个 MiaoCua 进程调用 CUA 工具时会收到 `lease_busy`，其中包含当前占用进程的 PID 和获取时间。
- 调用 `miao_computer_use_lease_release` 会释放文件锁并清空当前进程的 observation / screenshot 状态。
- 进程退出时操作系统会自动关闭锁文件句柄，不会留下永久死锁。

租约状态文件 `lease.json` 只包含版本、PID 和获取时间，不包含窗口内容。
