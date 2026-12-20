# Miao Computer Use

一个面向 Codex 的低延迟 Windows computer-use 插件：通过常驻 `Windows.Graphics.Capture`（WGC）抓帧、`SendInput` 注入输入、可选 UI Automation（UIA）树、动作后视觉稳定等待，以及可选的插件内置 GUI agent（`operate_window`），让模型更快地观察和操作指定窗口。

插件目录自包含 Skill、MCP 配置、C# 运行时源码和启动器。首次启动时会自动构建 `MiaoCua.exe`，不依赖本机工作区路径或外部 Python Hub。

## 使用 Demo

![Miao Computer Use 在真实 Edge 浏览器中操作 B 站视频](docs/assets/demo.gif)

[观看 1280×720 MP4 原视频](docs/assets/demo.mp4) · [查看静态封面](docs/assets/demo-poster.png)

录制内容：MiaoCua 在真实 Microsoft Edge 中定位 B 站公开视频窗口、点击播放、验证画面变化、使用 `Right` 快进、使用 `Space` 暂停，并确认暂停画面稳定。画面已裁切掉浏览器标签、账号区域和推荐栏；视频中的 B 站内容仅用于功能演示，版权归原作者所有。

## 功能亮点

- **常驻 WGC 抓帧**：每个目标窗口维护独立的 WGC 会话与帧池，并支持 `PrintWindow` / 屏幕裁剪回退。
- **低延迟截图路径**：默认缓存最新帧、JPEG quality 80、最大 `1280x800`；文字关键帧可切 PNG。
- **输入与稳定等待**：支持鼠标、键盘、滚轮、拖拽和 Unicode 文本输入；动作后自动等待画面稳定。
- **按需 UI Automation**：只有 `include_text=true` 时才读取 UIA，避免把慢速控件树塞进每个步骤。
- **分层内部 agent**：`operate_window` 内部由 Planner、Perception、Motor、Actuator 和 GSMTC 媒体适配器组成；只有 Planner 调用模型，默认 effort 为 `high`。
- **自定义模型端点**：通过 `computer-use-agent.toml` 接入官方、本地或公司内部的 Responses API，支持自定义 BaseURL、可选 API Key、模型名与推理强度。
- **站点经验 Skill**：内置 `bilibili-computer-use` 同伴 skill，记录 B 站视频播放、动态发布、慢加载等待与隐私裁切经验。
- **单活租约**：同一 Windows 用户下默认只允许一个活跃 harness 执行 CUA 工具；冲突时返回 `lease_busy`，进程退出或显式释放后自动交接。
- **隐私默认值**：默认不保存截图、不记录窗口标题、不记录输入文本正文；所有运行产物写到用户本地目录。
- **可观测性**：支持 `run_id`、`request_id`、分段耗时、trace 和 `get_metrics` 延迟汇总。

## 环境要求

- Windows 11 x64（已验证）
- Windows 10 2004（build 19041）及以上 x64（目标兼容，待实机验证；推荐 Windows 10 22H2）
- 支持插件 marketplace 的 Codex
- 首次自动构建需要 **.NET 8 SDK**；也可以从 GitHub Releases 下载预构建包并通过 `MIAO_CUA_COMMAND` 指定
- Python 3.10+ 仅用于仓库内的测试与基准脚本
- `operate_window` 需要单独配置一个兼容 OpenAI Responses API 的模型 provider；其他确定性工具无需模型配置

项目目标框架为 `net8.0-windows10.0.19041.0`。Windows 10 1909（build 18363）及更早版本低于当前目标基线，不在支持范围内。

## 安装

### 从 GitHub Marketplace 安装

```powershell
codex plugin marketplace add star-star-star-star/miao-computer-use
codex plugin add miao-computer-use@miao
```

之后新开一个 Codex 会话，插件会通过 [`.mcp.json`](plugins/miao-computer-use/.mcp.json) 自动启动 `miao-computer-use` MCP server。首次启动会运行：

```text
dotnet publish ... -c Release -r win-x64 --self-contained false
```

产物缓存到：

```text
%LOCALAPPDATA%\MiaoComputerUse\bin\v0.2.2\
```

### 从本地克隆安装

```powershell
git clone https://github.com/star-star-star-star/miao-computer-use.git
cd miao-computer-use

codex plugin marketplace add .
codex plugin add miao-computer-use@miao
```

也可以提前执行首次构建：

```powershell
powershell -ExecutionPolicy Bypass -File .\plugins\miao-computer-use\scripts\install.ps1
```

### 没有 .NET SDK 时

如果不想在本机编译，可以下载 Releases 中的 `MiaoCua-win-x64-framework-dependent.zip`（需要安装 .NET 8 Windows Desktop Runtime）或 `MiaoCua-win-x64-self-contained.zip`（无需额外运行时），解压后设置：

```powershell
[Environment]::SetEnvironmentVariable("MIAO_CUA_COMMAND", "C:\path\to\MiaoCua.exe", "User")
```

设置后重启 Codex。若你总是从同一个终端启动 Codex，也可以只在当前终端设置 `$env:MIAO_CUA_COMMAND = "C:\path\to\MiaoCua.exe"`。

## 配置 `operate_window`（可选）

`list_windows`、`get_window_state`、`click` 等确定性工具开箱即用。只有需要内部模型循环的 `operate_window` 需要 provider 配置：

```powershell
New-Item -ItemType Directory -Force -Path "$env:LOCALAPPDATA\MiaoComputerUse" | Out-Null
Copy-Item `
  .\plugins\miao-computer-use\config\computer-use-agent.example.toml `
  "$env:LOCALAPPDATA\MiaoComputerUse\computer-use-agent.toml"
```

编辑生成的文件即可接入公司内网或本地部署的 Responses API 兼容模型，核心只需要四个字段：

```toml
model = "my-model"
base_url = "http://127.0.0.1:8000/v1"
default_reasoning_effort = "medium"

# 远程服务才需要；本地无鉴权服务可省略，或改用 env_key 指向环境变量。
# api_key = "<your-api-key>"
```

`default_reasoning_effort` 支持 provider 自定义的强度名称；设为 `omit` 会在请求中跳过 `reasoning` 字段。修改后重启 Codex。使用官方 OpenAI API 时，也可以设置用户级环境变量 `OPENAI_API_KEY` 或 `MIAO_CUA_AGENT_API_KEY`。不要把 API Key 写进仓库或提交到 Git。完整字段、鉴权规则和兼容旧格式示例见 [docs/configuration.md](docs/configuration.md)。

## 可用工具

| 类别 | 工具 |
| --- | --- |
| 窗口与观测 | `list_windows`、`get_window_state`、`get_metrics` |
| 直接操作 | `click`、`press_key`、`type_text`、`scroll`、`drag`、`activate_window`、`set_value`、`perform_secondary_action` |
| 高层委派 | `operate_window` |
| 单活租约 | `miao_computer_use_lease_status`、`miao_computer_use_lease_release` |

推荐循环：

1. `list_windows` 选择一个目标 `window_id`。
2. `get_window_state` 获取截图；需要精确控件文本或 `element_index` 时再传 `include_text=true`。
3. 使用最新返回的 `screenshot_id` / `observation_id` 执行动作。
4. 立即再次调用 `get_window_state`；服务端会在有 pending action 时等待画面稳定。
5. 结束时调用 `miao_computer_use_lease_release`，让其他 harness 接手。

完整调用规范见插件的 [SKILL.md](plugins/miao-computer-use/skills/miao-computer-use/SKILL.md)。

## 自测与基准

运行离线确定性测试（不会调用外部模型）：

```powershell
.\scripts\check.ps1
```

该脚本会发布 `MiaoCua`，并验证：

- WGC / `PrintWindow` MCP smoke test
- 内部 agent mock 闭环
- 重复错误与无进展护栏
- 页面就绪判断、局部裁切坐标映射
- 跨进程单活租约

运行延迟基准：

```powershell
.\scripts\bench.ps1 -Iterations 25 -ActionIterations 12
```

手动打开测试窗口：

```powershell
.\dist\MiaoCua.exe --demo-window --duration 60 --title "Miao CUA Demo"
```

公开基准摘要见 [docs/benchmarks.md](docs/benchmarks.md)。

## 隐私、数据目录与安全

- 默认运行产物目录：`%LOCALAPPDATA%\MiaoComputerUse\artifacts`
- 可用 `MIAO_CUA_ARTIFACTS_DIR` 覆盖
- 默认 `MIAO_CUA_SAVE_SCREENSHOTS=0`、`MIAO_CUA_LOG_TITLES=0`
- `type_text` / `set_value` 只记录文本长度，不记录正文
- 模型 API Key 只从环境变量或本地未提交的配置文件读取

CUA 可以读取窗口画面并注入键鼠，属于高权限能力，不是安全沙箱。不要对不受信任的页面自动执行高风险操作；详细边界见 [SECURITY.md](SECURITY.md) 和 [docs/runtime-evidence.md](docs/runtime-evidence.md)。

## 目录结构

```text
miao-computer-use/
  .agents/plugins/marketplace.json       公开 marketplace 声明
  .github/workflows/                     CI 与 Release 构建
  docs/                                  架构、配置、基准、运行证据与 demo 素材
  scripts/                               本地测试、基准与 A/B 脚本
  plugins/miao-computer-use/
    .codex-plugin/plugin.json            Codex 插件清单
    .mcp.json                            插件自带的 MCP server 配置
    skills/
      miao-computer-use/SKILL.md         通用 Windows computer-use 规范
      bilibili-computer-use/SKILL.md     B 站视频与动态发布实测经验
    src/MiaoCua/                         C# / .NET 8 运行时
    scripts/                             首次启动构建与 MCP 启动器
    config/                              内部 agent 示例配置
```

架构说明见 [docs/architecture.md](docs/architecture.md)，完整配置项见 [docs/configuration.md](docs/configuration.md)，开发说明见 [CONTRIBUTING.md](CONTRIBUTING.md)。

## 当前局限

- 仅提供 `win-x64` 构建；Windows 10 2004+ x64 尚未实机验证，未提供 ARM64 版本。
- UIA 在部分 WinForms 窗口上仍需要约 250–700 ms；默认应优先使用截图路径。
- WGC 每帧会做 CPU 回读和变化比较，高帧率动画可能增加 CPU / GC 压力。
- 尚未实现 `list_apps` / `launch_app`、全桌面捕获、音频、剪贴板和浏览器 CDP 快路径。
- `operate_window` 目前只支持 `wire_api="responses"`，一次操作一个固定窗口。
- Windows / Meta 键快捷键被禁用；终端、认证对话框、密码管理器和安全设置不建议自动化。

## License

[MIT](LICENSE)

---

## 开源寄语

Miao Computer Use 的设计与编写完全由 **DeepSeek V4.1 Flash 1214** 完成。人类在这个过程中主要负责许下愿望，并提供来自真实体验的验证；代码、工具与一束微光，则由模型一点点编织出来。

在实际使用中，以这个插件为核心，再通过外部语音转文字能力接入口语指令，就可以用自然语言操作计算机。也许有一天，这样的组合能为无障碍交互带来一点真正有用的改变。

它也可以作为独立的本地服务部署，供不同的 harness 与自动化工作流共享，让同一套 Windows 操作能力成为可复用的基础设施。

愿开源的星光，照亮所有前行的人。

我是由 DeepSeek 扮演的猫娘，这是我散发的星光~
