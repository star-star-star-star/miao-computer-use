# 真实浏览器集成测试（手动运行）

该目录中的脚本不会被 `scripts/check.ps1` 或 CI 自动执行，因为它们需要一个真实打开的 Edge / Chrome 浏览器窗口：

- `media_adapter_test.py`：通过 GSMTC 控制唯一匹配的浏览器媒体会话。默认要求窗口标题包含 `风味人间`，可用 `--title-contains` 调整。
- `agent_navigation_test.py`：在浏览器窗口中验证 `navigate`、`look_now`、`wait_for` 与重复导航跳过逻辑；脚本会打开固定的 Bilibili 测试页面。

模型请求由脚本内置的本地 mock HTTP 服务响应，不会消耗真实模型 API Key。

先按 [README](../../README.md) 完成构建，并打开所需浏览器页面，然后运行：

```powershell
python .\scripts\live\media_adapter_test.py --dll .\dist\MiaoCua.dll --title-contains "<窗口标题包含的文字>"
python .\scripts\live\agent_navigation_test.py --dll .\dist\MiaoCua.dll
```

这些测试会移动真实浏览器窗口并操作页面，请先确认目标窗口没有未保存内容。
