# Contributing

感谢愿意一起改进 Miao Computer Use。

## 开发环境

- Windows 11 x64（已验证）或 Windows 10 2004+ x64（目标兼容，待实机验证）
- .NET 8 SDK
- Python 3.10+（仅测试和基准脚本；只使用标准库）

## 本地验证

```powershell
dotnet build .\plugins\miao-computer-use\src\MiaoCua\MiaoCua.csproj -c Release
.\scripts\check.ps1
```

提交前请确保：

- `scripts/check.ps1` 全部通过
- 修改了 C# 代码时补充或更新对应的 Python 回归测试
- 不提交 `artifacts/`、`dist/`、`bin/`、`obj/`、`.venv/`、截图、日志、API Key 或本地绝对路径
- 文档中的示例路径使用相对路径、环境变量或 `%LOCALAPPDATA%` 等通用占位符
- 更新插件版本时同步修改：
  - `plugins/miao-computer-use/.codex-plugin/plugin.json`
  - `plugins/miao-computer-use/src/MiaoCua/MiaoCua.csproj`
  - `plugins/miao-computer-use/src/MiaoCua/Program.cs`
  - `plugins/miao-computer-use/src/MiaoCua/Mcp/McpServer.cs`
  - `plugins/miao-computer-use/src/MiaoCua/Runtime/Metrics.cs`
  - `plugins/miao-computer-use/scripts/start-mcp.cmd`
  - `plugins/miao-computer-use/scripts/bootstrap.ps1`
  - `plugins/miao-computer-use/scripts/install.ps1`
  - `scripts/launcher_test.py`
  - `README.md`、`docs/` 中的版本化缓存路径
  - `CHANGELOG.md`

## 代码风格

- C# 遵循现有文件命名和 nullable 风格
- Python 使用 4 空格缩进，测试脚本保持仅依赖标准库
- PowerShell 保持 Windows PowerShell 5.1 兼容
- JSON 使用 2 空格缩进

## 提交与 PR

- 一个 PR 聚焦一个明确问题
- 描述中写清行为变化、验证命令和已知限制
- 涉及隐私、安全边界或工具 schema 变化时，同步更新 `SKILL.md` 与 `docs/`
