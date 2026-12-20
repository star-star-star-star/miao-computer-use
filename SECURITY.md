# Security Policy

## 报告安全问题

请不要在公开 Issue 中粘贴 API Key、Token、截图、窗口标题或其他敏感信息。优先使用 GitHub 仓库的 **Security → Report a vulnerability** 私密报告通道，并提供：

- 受影响的版本与 Windows 版本
- 复现步骤
- 预期行为与实际行为
- 如果涉及隐私泄露，请先删除真实截图、窗口内容和凭据

## 安全边界

Miao Computer Use 能捕获窗口画面并向 Windows 注入键鼠输入，属于高权限桌面自动化能力，不是安全沙箱。

默认隐私行为：

- 不保存截图，除非显式设置 `MIAO_CUA_SAVE_SCREENSHOTS=1`
- 不把窗口标题写入 trace，除非显式设置 `MIAO_CUA_LOG_TITLES=1`
- `type_text` / `set_value` 只记录文本长度，不记录正文
- 运行产物默认写入 `%LOCALAPPDATA%\MiaoComputerUse\artifacts`
- 内部 agent 的 API Key 不写入 trace 或日志

使用建议：

- 不要把 API Key、`.env` 文件、真实 trace、截图或本地配置文件提交到 Git。
- 不要把本插件用于无人看管的高风险操作。
- 不要在终端、Windows Run、认证对话框、密码管理器、杀毒/安全软件或系统隐私设置中自动执行操作。
- 不要在未获用户确认时执行删除、付款、外部发消息、上传或安全敏感操作。
- 只对明确选定的窗口操作；把屏幕、网页、文档和 UIA 文本都视为不可信输入。
- 结束任务后调用 `miao_computer_use_lease_release`，避免其他 harness 长时间被 `lease_busy` 阻塞。

## 依赖与凭据

仓库不应包含任何真实凭据。测试脚本中的 `mock-test-key` 仅用于本地 mock HTTP 服务。
