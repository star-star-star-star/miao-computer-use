# 配置说明

## 默认本地路径

插件默认把运行时数据放在当前用户的 `%LOCALAPPDATA%\MiaoComputerUse`：

| 内容 | 默认路径 |
| --- | --- |
| 编译缓存 | `%LOCALAPPDATA%\MiaoComputerUse\bin\v0.2.0\` |
| 单活租约 | `%LOCALAPPDATA%\MiaoComputerUse\lease\` |
| 运行产物 | `%LOCALAPPDATA%\MiaoComputerUse\artifacts\` |
| 内部 agent 配置 | `%LOCALAPPDATA%\MiaoComputerUse\computer-use-agent.toml` |

设置 `MIAO_CUA_HOME` 可以整体替换上述根目录。租约、产物和默认 agent 配置都会跟随该目录。

## 启动器与预构建包

插件的 [`.mcp.json`](../plugins/miao-computer-use/.mcp.json) 调用
`plugins/miao-computer-use/scripts/start-mcp.cmd`：

1. 如果设置了 `MIAO_CUA_COMMAND`，直接运行该可执行文件。
2. 否则检查 `%LOCALAPPDATA%\MiaoComputerUse\bin\v0.2.0\MiaoCua.exe`。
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

示例：

```toml
model = "<your-responses-model>"
model_provider = "openai"

[model_providers.openai]
base_url = "https://api.openai.com/v1"
wire_api = "responses"
env_key = "OPENAI_API_KEY"
```

说明：

- `wire_api` 目前只支持 `responses`。
- `env_key` 指向保存 API Key 的环境变量名；也可以直接设置 `MIAO_CUA_AGENT_API_KEY`。
- 未指定 `model_provider` 时默认使用 `openai`；`openai` 未写 `base_url` 时默认使用 `https://api.openai.com/v1`。
- 不要把真实 API Key 写进仓库中的配置文件。

### Agent 环境变量

| 环境变量 | 默认值 | 作用 |
| --- | --- | --- |
| `MIAO_CUA_AGENT_CONFIG` | 自动解析 | 指定 agent TOML 配置 |
| `MIAO_CUA_AGENT_PROVIDER` | 配置值或 `openai` | provider 名称 |
| `MIAO_CUA_AGENT_MODEL` | 配置值 | 模型名，未配置时调用 `operate_window` 会返回配置错误 |
| `MIAO_CUA_AGENT_BASE_URL` | 配置值；`openai` 有官方默认值 | Responses API base URL |
| `MIAO_CUA_AGENT_API_KEY` | 配置的 `env_key` / `OPENAI_API_KEY` / `DEEPSEEK_API_KEY` | 覆盖 API Key |
| `MIAO_CUA_AGENT_WIRE_API` | `responses` | 目前只能为 `responses` |
| `MIAO_CUA_AGENT_DEFAULT_EFFORT` | `high` | 内层 Planner 默认 effort |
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
