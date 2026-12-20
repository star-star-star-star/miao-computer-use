# 架构说明

```text
Codex plugin marketplace
        │
        └─ plugins/miao-computer-use/.mcp.json
                 │
                 └─ scripts/start-mcp.cmd
                          ├─ bootstrap.ps1（首次运行编译并缓存）
                          └─ MiaoCua.exe --mcp
                                   │
                                   ├─ McpServer + SingleInstanceLease
                                   ├─ CompositeCuaToolService
                                   │    ├─ CuaService（截图、UIA、输入、稳定等待）
                                   │    └─ InternalAgentRunner（operate_window）
                                   ├─ CaptureManager / WGC / PrintWindow / GDI
                                   ├─ WindowManager + InputInjector + UiaInspector
                                   └─ MetricsCollector
```

## 1. 插件与启动

插件目录 `plugins/miao-computer-use` 是完整安装单元：

- `.codex-plugin/plugin.json` 注册 Skill 和 `.mcp.json`
- `.mcp.json` 以 `cwd: "./"` 启动 `cmd.exe`，再调用相对路径 `./scripts/start-mcp.cmd`
- `start-mcp.cmd` 使用缓存的 `MiaoCua.exe`；首次运行通过 `bootstrap.ps1` 构建到 `%LOCALAPPDATA%\MiaoComputerUse\bin\v0.2.0\`
- `MIAO_CUA_COMMAND` 可以覆盖默认二进制路径，用于预构建包或本地开发

因为所有相对路径都位于插件目录内，Codex 把插件复制到缓存目录后仍可正常工作。

## 2. 抓帧与输入

### 抓帧

- 目标窗口优先使用常驻 `Windows.Graphics.Capture` 会话和 `Direct3D11CaptureFramePool`
- 最近帧会被缓存；稳定态观测可直接返回缓存帧
- `force_fresh=true` 时等待新帧
- WGC 初始化或首帧失败时回退到 `PrintWindow`，必要时再回退到屏幕裁剪
- 缩放使用 GDI+ Bilinear；默认 JPEG quality 80、最大 `1280x800`，文字关键帧可选 PNG

### 变化检测与动作稳定

每次输入动作会为窗口记录 pending action。下一次观测会自动等待画面达到稳定条件：

- 默认 `quiet_ms=80`
- 默认 `timeout_ms=1000`
- 持续动画页面可以显式传 `wait_for_stable=false` 或更低超时

### 输入

- 鼠标、键盘、滚轮、拖拽均通过 Windows `SendInput`
- 文本使用 Unicode 批量输入
- Windows / Meta 键快捷键默认禁用
- 坐标是最近返回截图中的像素坐标，而不是物理屏幕坐标；缩放和局部裁切会自动映射

### UI Automation

- 默认只截图，不抓取 UIA
- `include_text=true` 返回结构化控件树与 `element_index`
- 支持 `set_value`、`perform_secondary_action`，以及元素坐标回退
- UIA 比截图慢得多，因此只在需要精确文本、值或语义定位时启用

## 3. `operate_window` 内部 agent

`operate_window` 把一个固定窗口和目标交给插件内部的模型循环，外层模型不会收到逐步截图。

```text
Planner（唯一接模型，默认 high）
  └─ 语义技能
       ├─ observe / look_now / wait_for / navigate
       ├─ click / type_text / press_key / scroll
       ├─ activate_window / media_control
       └─ finish
            │
            ▼
MotorController（确定性）
  ├─ PerceptionService：截图、结构化 UIA、GSMTC 媒体状态、页面状态
  ├─ AgentActuator：校验后的 SendInput / UIA 动作
  └─ 动作后自动感知与后置条件复核
```

### 分层职责

| 层 | 是否接模型 | 职责 |
| --- | --- | --- |
| Planner | 是 | 根据目标和场景快照选择语义技能或 `finish` |
| Perception | 否 | 生成 `SceneSnapshot`、结构化元素、页面状态与媒体状态 |
| Motor | 否 | 语义目标解析、技能编排、自动感知、后置条件、护栏 |
| Actuator | 否 | 只执行已校验的底层输入动作 |
| GSMTC Adapter | 否 | 对唯一匹配的浏览器媒体会话执行播放/暂停/跳转 |

### 护栏

- 同一 `skill:error` 累计 3 次触发 `repeated_error_guard`
- 连续 4 次只读场景签名不变触发 `no_progress_guard`
- 在执行前拦截浏览器缩放快捷键
- 动作后停靠指针，清除网页悬停浮层
- Planner 只返回纯文本时给一次 `finish` 协议纠正机会

## 4. 单活租约

`SingleInstanceLease` 通过独占打开本地文件实现跨进程互斥：

- 首次真实工具调用尝试获取租约
- 获取失败返回 `lease_busy`，附带占用进程 PID 与时间
- `miao_computer_use_lease_status` 可在不抢锁的情况下查看状态
- `miao_computer_use_lease_release` 释放租约并重置当前 MCP 会话状态
- 进程崩溃或退出时由操作系统关闭文件句柄，自动释放锁

每个 harness 仍拥有自己的 MCP 子进程；租约保证同一时刻只有一个 harness 能执行 CUA 操作。

## 5. 可观测性与隐私

- 每次工具调用生成 `request_id`
- 每个进程生成 `run_id`
- trace 记录工具名、耗时、分段指标和错误码
- 默认不保存截图、不记录窗口标题、不记录输入正文
- 模型请求错误会先对 API Key 做脱敏

详见 [runtime-evidence.md](runtime-evidence.md)。
