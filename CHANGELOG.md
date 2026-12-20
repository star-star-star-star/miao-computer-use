# Changelog

## 0.2.2

- 新增 `bilibili-computer-use` 同伴 skill，记录 B 站 SPA 加载、视频播放验证、动态发布流程与隐私裁切经验
- 主 `miao-computer-use` skill 增加 B 站场景的同伴 skill 路由提示

## 0.2.1

- `operate_window` 支持在 `computer-use-agent.toml` 中直接配置 `model`、`base_url`、`api_key` / `env_key` 与 `default_reasoning_effort`
- 自定义 Responses API 端点可以省略 API Key，便于连接本地或内网无鉴权模型
- 推理强度支持 provider 自定义 token；设为 `omit` 时跳过请求体中的 `reasoning` 字段
- 保持对旧 `model_provider` / `[model_providers.<name>]` 配置格式的兼容

## 0.2.0

首个公开整理版本：

- 插件自包含 Skill、MCP 配置、C# 运行时源码和启动脚本
- 首次启动自动构建并缓存 `MiaoCua.exe`
- 提供 `MiaoCua-win-x64` 预构建 Release
- 增加跨进程单活租约与 `miao_computer_use_lease_status` / `miao_computer_use_lease_release`
- 默认运行产物改到 `%LOCALAPPDATA%\MiaoComputerUse\artifacts`
- 内部 agent 配置默认路径改为 `%LOCALAPPDATA%\MiaoComputerUse\computer-use-agent.toml`，并兼容旧路径
- 新增 GitHub Actions CI、Release、公开文档与 MIT License
